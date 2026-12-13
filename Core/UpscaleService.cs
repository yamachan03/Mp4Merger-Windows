using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Mp4Merger.Core
{
    /// Frame-by-frame upscaling with Real-ESRGAN. This has no counterpart in the
    /// macOS build, which relies on ffmpeg alone.
    public class UpscaleService
    {
        /// Reading a file's details reports no progress, so it gets a plain
        /// limit. Generous, for a file still coming down from cloud sync.
        private static readonly TimeSpan ProbeLimit = TimeSpan.FromMinutes(2);

        /// How long Real-ESRGAN may go without finishing a frame. Far longer
        /// than the default: what it is given is a frame of the source at its own
        /// size, upscaled four times, so one frame of a 4K source is 15360x8640
        /// and a weak GPU can spend minutes on it -- the first one longest, with
        /// the model and Vulkan still loading. Cutting it off wrongly throws away
        /// every frame extracted so far, which can be hours of work, while
        /// noticing a real hang late only costs the wait.
        private static readonly TimeSpan UpscalerAllowance = TimeSpan.FromMinutes(20);

        private readonly string _ffmpegPath;
        private readonly string _realesrganPath;
        private readonly string _lang;

        /// `lang` is the user's language. Everything this class reports reaches
        /// the screen -- the step it is on, how many frames are done, why it gave
        /// up -- so it reads the same dictionary the rest of the app does.
        public UpscaleService(string ffmpegPath, string realesrganPath, string lang)
        {
            _ffmpegPath = ffmpegPath;
            _realesrganPath = realesrganPath;
            _lang = lang;
        }

        /// Normalizes resolution and AI mode, migrating older combined resolution
        /// values ("AI_1x", "AI_4x", "AI_Anime") from earlier config files and
        /// preventing an impossible "4x without AI" state.
        public static (string Resolution, string AiMode) NormalizeOptions(string? resolution, string? aiMode)
        {
            string res = resolution ?? "Original";
            string ai = aiMode ?? "None";

            if (res == "AI_1x") return ("Original", "Detail");
            if (res == "AI_4x") return ("4x", "Detail");
            if (res == "AI_Anime") return ("4x", "Smooth");

            ai = ai switch
            {
                "Detail" => "Detail",
                "Smooth" => "Smooth",
                _ => "None"
            };

            res = res switch
            {
                "1080p" => "1080p",
                "4K" => "4K",
                "4x" => "4x",
                _ => "Original"
            };

            // Native 4x output exists only when Real-ESRGAN runs.
            if (res == "4x" && ai == "None") res = "Original";

            return (res, ai);
        }

        public static bool IsAiEnabled(string? aiMode) =>
            aiMode == "Detail" || aiMode == "Smooth";

        public static string ModelForAiMode(string aiMode) =>
            aiMode == "Smooth" ? "realesrgan-x4plus-anime" : "realesrgan-x4plus";

        /// A rate ffprobe reports (`30000/1001`, or a plain number), in frames per
        /// second. 0 when there is nothing usable, which includes the `0/0` some
        /// streams report.
        public static double ParseFrameRate(string? rate)
        {
            if (string.IsNullOrWhiteSpace(rate)) return 0;

            string[] parts = rate.Split('/');
            if (parts.Length == 2)
            {
                return double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
                    && den > 0 && num > 0
                    ? num / den : 0;
            }

            return double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain)
                && plain > 0 ? plain : 0;
        }

        /// The rate the rebuilt video is written at, given what ffprobe reported.
        ///
        /// It has to be `avg_frame_rate`, the real picture rate. `r_frame_rate` is
        /// the lowest rate that can express every timestamp, so for interlaced or
        /// telecined footage it is the FIELD rate -- twice the pictures there
        /// really are (measured on a camcorder .mpg: 59.94 against 29.97).
        /// Extraction writes one PNG per picture, so writing them back at the
        /// field rate played the video at exactly 2x: it ran out halfway and the
        /// rest was black with the audio still going, because the audio keeps the
        /// real length (found on a long video, 2026-12-13).
        ///
        /// Some streams report `avg_frame_rate` as `0/0`, so `r_frame_rate` stays
        /// as the fallback, and 30 as the last resort.
        public static string RebuildFrameRate(string? average, string? baseRate)
        {
            if (ParseFrameRate(average) > 0) return average!;
            if (ParseFrameRate(baseRate) > 0) return baseRate!;
            return "30";
        }

        /// Scale filter applied when rebuilding video from Real-ESRGAN's 4x frames,
        /// or null when keeping native 4x output.
        public static string? ScaleFilterFor(string resolution, int sourceWidth, int sourceHeight) =>
            resolution switch
            {
                "1080p" => "scale=-2:1080:flags=lanczos",
                "4K" => "scale=-2:2160:flags=lanczos",
                "4x" => null,
                _ => (sourceWidth > 0 && sourceHeight > 0)
                    ? $"scale={sourceWidth}:{sourceHeight}:flags=lanczos"
                    : null
            };

        private string StalledMessage(double? position)
        {
            string minutes = ((int)StallGuard.Limit.TotalMinutes)
                .ToString(CultureInfo.InvariantCulture);
            return position is { } seconds
                ? Localizer.GetDynamic("FfmpegStalled", _lang, StallGuard.FormatPosition(seconds), minutes)
                : Localizer.GetDynamic("FfmpegStalledAtStart", _lang, minutes);
        }

        private string UpscalerStalledMessage(TimeSpan allowance) =>
            Localizer.GetDynamic("AiUpscalerStalled", _lang,
                ((int)allowance.TotalMinutes).ToString(CultureInfo.InvariantCulture));

        public async Task UpscaleVideoAsync(
            string inputVideo,
            string outputVideo,
            string modelName,
            string targetResolution,
            Action<double, string> reportProgress,
            CancellationToken token,
            bool hevc = false)
        {
            var workDirectory = WorkDir.Create();
            string framesDir = Path.Combine(workDirectory.FullName, "frames");
            string upscaledDir = Path.Combine(workDirectory.FullName, "upscaled");
            string audioFile = Path.Combine(workDirectory.FullName, "audio.m4a");
            Directory.CreateDirectory(framesDir);
            Directory.CreateDirectory(upscaledDir);

            try
            {
                // 1. Source details. ffprobe reports these directly, so there is
                //    no need to parse them back out of ffmpeg's log.
                var info = await GetVideoInfoAsync(inputVideo, token).ConfigureAwait(false);
                // Not `r_frame_rate`: on interlaced footage that is the field
                // rate and the rebuilt video came out at 2x. See RebuildFrameRate.
                string frameRate = RebuildFrameRate(info.AverageFrameRate, info.FrameRate);

                // 2. Audio, if the file has any. A video-only input is fine.
                // Copying the audio out still reads the whole input, so this is
                // not a "short" call; it does report a position, so it is guarded
                // like the other long ones.
                reportProgress(0, Localizer.Get("AiExtractAudio", _lang));
                bool hasAudio = await ExtractAudioAsync(inputVideo, audioFile, token).ConfigureAwait(false);

                // 3. Frames. %08d keeps the ordering correct past 99,999 frames.
                //    Decoding every frame of a long video takes as long as the
                //    upscale itself, so the bar has to move while it runs:
                //    ffmpeg's own status line already carries the position.
                reportProgress(5, Localizer.Get("AiExtractFrames", _lang));
                await RunGuardedAsync(_ffmpegPath, new[]
                {
                    "-i", inputVideo, "-y", Path.Combine(framesDir, "%08d.png")
                }, token, onPosition: position =>
                {
                    if (FfmpegProgress.PercentForPosition(position, info.Duration, 0) is { } percent)
                    {
                        reportProgress(5 + percent * 0.05, Localizer.Get("AiExtractFrames", _lang));
                    }
                }).ConfigureAwait(false);

                int frameCount = Directory.GetFiles(framesDir, "*.png").Length;
                if (frameCount == 0) throw new InvalidOperationException(Localizer.Get("AiNoFrames", _lang));

                // 4. Upscale. Real-ESRGAN gives no progress of its own, so the
                //    output folder is polled while it runs. That count is also
                //    the only sign of life it has, so it doubles as what the
                //    guard watches: frames written stand in for a position.
                using (var upscaleDone = new CancellationTokenSource())
                using (var guard = new StallGuard(
                    token,
                    (int)(UpscalerAllowance / StallGuard.CheckEvery),
                    StallGuard.CheckEvery))
                {
                    var watcher = WatchProgressAsync(
                        upscaledDir, frameCount, reportProgress, guard, upscaleDone.Token);

                    try
                    {
                        // realesrgan resolves its default "models" folder relative to the
                        // working directory, so run it where the exe (and models) live.
                        await RunOrThrowAsync(_realesrganPath, new[]
                        {
                            "-i", framesDir, "-o", upscaledDir, "-n", modelName, "-s", "4", "-f", "png"
                        }, guard.Token, Path.GetDirectoryName(_realesrganPath)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (guard.Stalled)
                    {
                        throw new InvalidOperationException(UpscalerStalledMessage(guard.Allowance));
                    }
                    finally
                    {
                        upscaleDone.Cancel();
                        await watcher.ConfigureAwait(false);
                    }
                }

                // Real-ESRGAN can exit cleanly having written fewer frames than
                // it was given. Rebuilding anyway would silently shorten the
                // video, which is the same kind of damage as using the wrong
                // frame rate, so stop instead.
                int upscaledCount = Directory.GetFiles(upscaledDir, "*.png").Length;
                if (upscaledCount != frameCount)
                {
                    throw new InvalidOperationException(Localizer.GetDynamic(
                        "AiFrameCountMismatch", _lang,
                        upscaledCount.ToString(CultureInfo.InvariantCulture),
                        frameCount.ToString(CultureInfo.InvariantCulture)));
                }

                // 5. Rebuild the video from the upscaled frames.
                reportProgress(90, Localizer.Get("AiMergeFrames", _lang));
                string tempOut = Path.Combine(workDirectory.FullName, $"upscaled_{Guid.NewGuid():N}.mp4");

                var args = new List<string> { "-framerate", frameRate, "-i", Path.Combine(upscaledDir, "%08d.png") };
                if (hasAudio) args.AddRange(new[] { "-i", audioFile, "-map", "0:v:0", "-map", "1:a:0" });
                string? scaleFilter = ScaleFilterFor(targetResolution, info.Width, info.Height);
                if (scaleFilter != null)
                {
                    args.AddRange(new[] { "-vf", scaleFilter });
                }
                if (hevc)
                {
                    args.AddRange(new[] { "-c:v", "libx265", "-preset", "medium", "-crf", "20", "-tag:v", "hvc1", "-pix_fmt", "yuv420p" });
                }
                else
                {
                    args.AddRange(new[] { "-c:v", "libx264", "-preset", "medium", "-crf", "18", "-pix_fmt", "yuv420p" });
                }
                if (hasAudio) args.AddRange(new[] { "-c:a", "copy" });
                args.AddRange(new[] { "-r", frameRate, "-y", tempOut });

                await RunGuardedAsync(_ffmpegPath, args, token, onPosition: position =>
                {
                    if (FfmpegProgress.PercentForPosition(position, info.Duration, 0) is { } percent)
                    {
                        reportProgress(90 + percent * 0.10, Localizer.Get("AiMergeFrames", _lang));
                    }
                }).ConfigureAwait(false);

                await VerifyRebuiltLengthAsync(tempOut, info.Duration, token).ConfigureAwait(false);

                File.Move(tempOut, outputVideo, overwrite: true);
                reportProgress(100, Localizer.Get("AiDone", _lang));
            }
            finally
            {
                try { workDirectory.Delete(recursive: true); } catch { }
            }
        }

        /// How far the rebuilt video may be from the source before it counts as
        /// broken. Writing frames at a constant rate cannot land on the source
        /// duration exactly, and the last frame's own length is part of the gap,
        /// so a small slack is normal; 2x is not.
        public const double LengthTolerance = 0.05;   // 5%
        public const double LengthFloor = 0.5;        // seconds

        /// Whether a rebuilt video is as long as what went in.
        public static bool LengthLooksRight(double rebuilt, double source)
        {
            if (source <= 0) return true;            // nothing to compare against
            if (rebuilt <= 0) return false;          // no video at all
            double slack = Math.Max(source * LengthTolerance, LengthFloor);
            return Math.Abs(rebuilt - source) <= slack;
        }

        /// The symptom this catches is not a crash: the video simply plays fast
        /// and ends early, with the audio running on over a black picture. That
        /// shipped unnoticed, so the length is checked before the file is kept.
        private async Task VerifyRebuiltLengthAsync(string rebuilt, double sourceDuration, CancellationToken token)
        {
            var info = await GetVideoInfoAsync(rebuilt, token).ConfigureAwait(false);
            if (LengthLooksRight(info.Duration, sourceDuration)) return;

            throw new InvalidOperationException(Localizer.GetDynamic(
                "AiLengthMismatch", _lang,
                info.Duration.ToString("F2", CultureInfo.InvariantCulture),
                sourceDuration.ToString("F2", CultureInfo.InvariantCulture)));
        }

        /// Reports how many frames Real-ESRGAN has written so far, and tells the
        /// guard about it: a frame appearing is the only sign of life it gives.
        private async Task WatchProgressAsync(
            string upscaledDir, int total, Action<double, string> reportProgress,
            StallGuard guard, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    int finished = Directory.Exists(upscaledDir)
                        ? Directory.GetFiles(upscaledDir, "*.png").Length
                        : 0;
                    guard.Advance(finished);
                    double percent = 10 + (double)finished / total * 80; // 10% to 90%
                    reportProgress(percent, Localizer.GetDynamic("AiUpscaleFrames", _lang,
                        finished.ToString(CultureInfo.InvariantCulture),
                        total.ToString(CultureInfo.InvariantCulture)));

                    // Deliberately not returning once the count is reached.
                    // Directory.GetFiles counts a file still being written, so the
                    // count fills up slightly before the work is done; stopping
                    // here would leave the guard with nothing to feed it and it
                    // would fire on a run that was simply finishing off.
                }
            }
            catch (OperationCanceledException) { /* the upscale finished */ }
        }

        private async Task<(double Duration, string FrameRate, string AverageFrameRate, int Width, int Height)> GetVideoInfoAsync(
            string file, CancellationToken token)
        {
            string ffprobePath = Path.Combine(
                Path.GetDirectoryName(_ffmpegPath) ?? "", "ffprobe.exe");
            if (!File.Exists(ffprobePath)) ffprobePath = AppPaths.ResolveTool("ffprobe");

            var result = await ProcessRunner.CaptureAsync(ffprobePath, MediaProbe.FfprobeArguments(file), token,
                timeout: ProbeLimit).ConfigureAwait(false);
            var probe = MediaProbe.Parse(result.StdOut, file);

            return (
                probe?.Duration ?? 0,
                probe?.Video?.FrameRate ?? "30",
                probe?.Video?.AverageFrameRate ?? "",
                probe?.Video?.Width ?? 0,
                probe?.Video?.Height ?? 0);
        }

        /// Copies the audio out, and re-encodes it if it cannot be copied.
        ///
        /// Copying only works for a codec an .m4a can hold. The input used to be
        /// a file this app had just written, so it was always AAC; now that the
        /// filter pass is skipped when it has nothing to do, whatever the user
        /// brought arrives here. A copy that fails used to mean "no audio", so
        /// the track was dropped without a word.
        private async Task<bool> ExtractAudioAsync(string input, string audioFile, CancellationToken token)
        {
            foreach (string[] codec in new[]
            {
                new[] { "-acodec", "copy" },
                new[] { "-c:a", "aac", "-b:a", "192k" },
            })
            {
                try
                {
                    var args = new List<string> { "-i", input, "-vn" };
                    args.AddRange(codec);
                    args.AddRange(new[] { "-y", audioFile });

                    await RunGuardedAsync(_ffmpegPath, args, token).ConfigureAwait(false);
                    if (File.Exists(audioFile) && new FileInfo(audioFile).Length > 0) return true;
                }
                catch (InvalidOperationException)
                {
                    // Try the next way; a video-only input fails both, which is fine.
                }
            }
            return false;
        }

        /// Runs a long ffmpeg, cutting it off if it stops getting anywhere.
        /// Both of the ffmpeg runs here take as long as the upscale itself on a
        /// long video, so neither can be left unwatched.
        /// Passes `-nostats -progress pipe:1` so periodic status lines go to stdout
        /// instead of filling stderr and crowding out real errors.
        private async Task RunGuardedAsync(
            string executable, IEnumerable<string> arguments, CancellationToken token,
            Action<double>? onPosition = null, string? workingDirectory = null)
        {
            using var guard = new StallGuard(token);

            // ffmpeg can report a position a shade behind the one before it near
            // the end of a run, which showed up as the bar stepping back at
            // "muxing frames and audio". Callers turn this into a percentage, so
            // it must never go backwards.
            double furthest = 0;

            void HandlePosition(double? position)
            {
                if (position is not { } seconds) return;
                guard.Advance(seconds);
                if (seconds > furthest) furthest = seconds;
                onPosition?.Invoke(furthest);
            }

            var runArgs = FfmpegProgress.WithProgressPipe(arguments);

            ProcessResult result;
            try
            {
                result = await ProcessRunner.CaptureAsync(executable, runArgs, guard.Token,
                    onStdErrLine: line => HandlePosition(FfmpegProgress.PositionSeconds(line)),
                    onStdOutLine: line => HandlePosition(FfmpegProgress.PipePositionSeconds(line)),
                    workingDirectory: workingDirectory,
                    stdOutLimit: 0).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (guard.Stalled)
            {
                throw new InvalidOperationException(StalledMessage(guard.Position));
            }

            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"{Path.GetFileName(executable)} failed with code {result.ExitCode}.\n{result.StdErr}");
            }
        }

        /// Runs a tool that reports nothing of its own. Its one caller passes a
        /// guarded token, so the run is still cut off if it stops producing
        /// frames; there is just nothing here to read for that.
        private static async Task RunOrThrowAsync(
            string executable, IEnumerable<string> arguments, CancellationToken token,
            string? workingDirectory = null, Action<string>? onStdErrLine = null)
        {
            var result = await ProcessRunner.CaptureAsync(executable, arguments, token,
                onStdErrLine: onStdErrLine, workingDirectory: workingDirectory).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"{Path.GetFileName(executable)} failed with code {result.ExitCode}.\n{result.StdErr}");
            }
        }
    }
}
