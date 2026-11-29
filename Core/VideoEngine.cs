using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Mp4Merger.Core
{
    /// A merge that failed, described in terms of the user's files. `Log` holds
    /// what the "show log" affordance shows; `Diagnostics` holds just ffmpeg's
    /// own output, because that is what gets matched against for a cause and
    /// anything else in there (a file name carrying "[aac]", say) would be read
    /// as a decoder complaining.
    public class MergeFailedException : Exception
    {
        public string Log { get; }
        public string Diagnostics { get; }

        public MergeFailedException(string summary, string log, string? diagnostics = null) : base(summary)
        {
            Log = log;
            Diagnostics = diagnostics ?? log;
        }
    }

    /// ffmpeg stopped getting anywhere and was cut off. Deliberately not just a
    /// MergeFailedException: a copy merge that fails because the formats disagree
    /// is worth retrying another way, but one that hung is not. Trying the next
    /// tier would wait out the stall limit all over again, once per input, and
    /// the message naming where it stopped would be thrown away on the way.
    public sealed class FfmpegStalledException : MergeFailedException
    {
        public FfmpegStalledException(string summary, string log) : base(summary, log, "") { }
    }

    public class VideoEngine
    {
        private string? _detectedH264Encoder;
        private string? _detectedHevcEncoder;

        /// Which build of ffmpeg this run used. Read for free from the banner of
        /// the encoder-detection run, and put in every failure log: the download
        /// comes from a tag whose contents are replaced in place, so afterwards
        /// there is no way to tell which binary misbehaved (see CLAUDE.md).
        private string? _ffmpegBuild;

        /// Limits for the short runs: they report no progress, so there is
        /// nothing to watch and a plain limit is the only thing that can save
        /// them from hanging the app the way a frozen merge used to.
        /// Encoder detection runs before the window is usable, so it is the
        /// tightest; reading a file's details is generous because a file still
        /// coming down from cloud sync opens slowly.
        private static readonly TimeSpan EncoderTestLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ProbeLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan VerifyLimit = TimeSpan.FromMinutes(5);

        /// Language for user-facing messages, as AppConfig stores it.
        public string Language { get; set; } = "ja";

        /// Asks the user a yes/no question. Returning false means "stop".
        public Func<string, Task<bool>> ConfirmAsync { get; set; } = _ => Task.FromResult(false);

        private string H264Encoder => _detectedH264Encoder ?? "libx264";
        private string HevcEncoder => _detectedHevcEncoder ?? "libx265";

        /// How many files/segments to encode at once.
        ///
        /// Measured 2026-11-28 on RTX 4090 + Intel UHD 770 (6 x 40s 1080p30):
        ///   H.264: 1x nvenc 18.26s -> 2x nvenc 10.48s (1.74x); 2x nvenc + 1x qsv 10.65s (slower)
        ///   HEVC:  1x nvenc 19.02s -> 2x nvenc 14.87s (1.28x); 1x qsv alone 62.89s (3.3x slower)
        /// Two workers on the primary hardware encoder gives almost the entire gain
        /// while keeping every clip on the same encoder (consistent quality and
        /// concat-safe headers) and staying within every GPU's session limit.
        /// Software encoders (libx264/libx265) already saturate all CPU cores and
        /// AI upscaling saturates the GPU and disk on its own, so both stay serial.
        public static int EncodeConcurrencyFor(string encoder, bool aiUpscale)
        {
            if (aiUpscale) return 1;
            if (string.IsNullOrWhiteSpace(encoder)) return 1;
            if (encoder.StartsWith("lib", StringComparison.OrdinalIgnoreCase)) return 1;
            return 2;
        }

        /// Runs `work(0..count-1)` with up to `maxConcurrency` concurrent workers.
        /// When any worker fails, the remaining workers are cancelled immediately
        /// and the first non-cancellation exception is rethrown intact.
        private static async Task RunIndexedAsync(
            int count,
            int maxConcurrency,
            Func<int, CancellationToken, Task> work,
            CancellationToken token)
        {
            if (count <= 0) return;
            if (maxConcurrency <= 1 || count == 1)
            {
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    await work(i, token).ConfigureAwait(false);
                }
                return;
            }

            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            int next = -1;
            Exception? firstError = null;
            int workerCount = Math.Min(maxConcurrency, count);

            async Task WorkerAsync()
            {
                while (true)
                {
                    int index = Interlocked.Increment(ref next);
                    if (index >= count || runCts.IsCancellationRequested) return;
                    try
                    {
                        await work(index, runCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (runCts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        if (Interlocked.CompareExchange(ref firstError, ex, null) == null)
                        {
                            try { runCts.Cancel(); } catch { }
                        }
                        return;
                    }
                }
            }

            await Task.WhenAll(Enumerable.Range(0, workerCount).Select(_ => WorkerAsync())).ConfigureAwait(false);

            if (firstError != null)
            {
                ExceptionDispatchInfo.Capture(firstError).Throw();
            }
            token.ThrowIfCancellationRequested();
        }

        // MARK: - Encoder detection

        private async Task DetectGpuEncodersAsync(string ffmpegPath, CancellationToken token)
        {
            if (_detectedH264Encoder != null) return; // already detected

            // "-encoders" lists everything compiled into the build regardless of actual hardware,
            // so each candidate must be validated with a tiny test encode before being trusted.
            string output = "";
            try
            {
                var result = await ProcessRunner.CaptureAsync(ffmpegPath, new[] { "-encoders" }, token,
                        timeout: EncoderTestLimit)
                    .ConfigureAwait(false);
                output = result.StdOut;
                // The banner goes to stderr, and this run does not pass
                // -hide_banner, so the build name is already here for the taking.
                _ffmpegBuild = FfmpegVersion.BuildOf(result.StdErr);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Debug.WriteLine("GPU Encoder Detection failed: " + ex.Message);
            }

            _detectedH264Encoder = await PickWorkingEncoderAsync(ffmpegPath, output,
                new[] { "h264_nvenc", "h264_qsv", "h264_amf" }, "libx264", token).ConfigureAwait(false);
            _detectedHevcEncoder = await PickWorkingEncoderAsync(ffmpegPath, output,
                new[] { "hevc_nvenc", "hevc_qsv", "hevc_amf" }, "libx265", token).ConfigureAwait(false);
        }

        private async Task<string> PickWorkingEncoderAsync(string ffmpegPath, string encodersOutput,
            string[] candidates, string cpuFallback, CancellationToken token)
        {
            foreach (var enc in candidates)
            {
                if (!encodersOutput.Contains(enc)) continue;
                if (await TestEncoderAsync(ffmpegPath, enc, token).ConfigureAwait(false)) return enc;
            }
            return cpuFallback;
        }

        private async Task<bool> TestEncoderAsync(string ffmpegPath, string encoder, CancellationToken token)
        {
            try
            {
                var result = await ProcessRunner.CaptureAsync(ffmpegPath, new[]
                {
                    "-hide_banner", "-f", "lavfi", "-i", "nullsrc=s=256x256:r=30",
                    "-frames:v", "3", "-pix_fmt", "yuv420p", "-c:v", encoder, "-f", "null", "-"
                }, token, timeout: EncoderTestLimit).ConfigureAwait(false);
                return result.ExitCode == 0;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return false;
            }
        }

        // MARK: - Probing

        /// ffprobe every file, in order. Throws naming the first unreadable one.
        public async Task<List<MediaProbe>> ProbeAsync(IReadOnlyList<string> files, CancellationToken token)
        {
            string ffprobePath = ResolveToolPath("ffprobe");
            var probes = new List<MediaProbe>();
            foreach (string file in files)
            {
                var result = await ProcessRunner.CaptureAsync(ffprobePath, MediaProbe.FfprobeArguments(file), token,
                    timeout: ProbeLimit).ConfigureAwait(false);
                var probe = result.ExitCode == 0 ? MediaProbe.Parse(result.StdOut, file) : null;
                if (probe == null)
                {
                    throw new MergeFailedException(
                        Localizer.GetDynamic("CouldNotRead", Language, Path.GetFileName(file)),
                        result.StdErr);
                }
                probes.Add(probe);
            }
            return probes;
        }

        /// ffprobe each file, tolerating ones it cannot read: callers that only
        /// want encoding hints fall back to defaults for those. A timeout is NOT
        /// swallowed -- if ffprobe hangs on a file (e.g. wedged network share),
        /// continuing silently would stall every file in turn and hide the cause.
        private async Task<List<MediaProbe?>> ProbeEachAsync(IReadOnlyList<string> files, CancellationToken token)
        {
            var probes = new List<MediaProbe?>();
            foreach (string file in files)
            {
                try
                {
                    var one = await ProbeAsync(new[] { file }, token).ConfigureAwait(false);
                    probes.Add(one[0]);
                }
                catch (OperationCanceledException) { throw; }
                catch (ToolTimedOutException) { throw; }
                catch { probes.Add(null); }
            }
            return probes;
        }

        /// Runs the integrity checker over every input, throwing on the first
        /// damaged one. The old implementation passed `-v error` and trusted the
        /// exit status, so it reported damaged files as clean.
        public async Task<CheckResult> VerifyFileAsync(string filePath, CancellationToken token)
        {
            var checker = new VideoIntegrityChecker(
                ResolveToolPath("ffmpeg"), ResolveToolPath("ffprobe"), CheckStalledMessage);
            var targets = await checker.InspectAsync(new[] { filePath }, token).ConfigureAwait(false);
            return await checker.CheckAsync(targets[0], CheckLevel.Full, _ => { }, token).ConfigureAwait(false);
        }

        // MARK: - Merge context

        /// What one merge learned about its inputs, kept so a failure can be
        /// explained in terms of files instead of ffmpeg's log.
        private sealed class MergeContext
        {
            public DirectoryInfo WorkDirectory { get; }
            public MergeCompatibility.Report? Report { get; set; }
            private readonly List<(string Name, string Path, string Stamp)> _snapshots;

            public MergeContext(DirectoryInfo workDirectory, IReadOnlyList<string> inputs)
            {
                WorkDirectory = workDirectory;
                _snapshots = inputs.Select(p => (Path.GetFileName(p), p, Stamp(p))).ToList();
            }

            /// Inputs that another app modified or updated while we were reading
            /// them. Their content cannot be trusted.
            public List<string> ChangedInputs =>
                _snapshots.Where(s => Stamp(s.Path) != s.Stamp).Select(s => s.Name).ToList();

            private static string Stamp(string path)
            {
                try
                {
                    var info = new FileInfo(path);
                    return $"{info.Length}@{info.LastWriteTimeUtc.Ticks}";
                }
                catch { return "missing"; }
            }

            public string Temp(string name) => Path.Combine(WorkDirectory.FullName, name);
        }

        /// A merged file that did not survive inspection.
        private sealed class VerificationFailure : Exception
        {
            public MergeDiagnosis.Failure Failure { get; }
            public string FfmpegLog { get; }
            public VerificationFailure(MergeDiagnosis.Failure failure, string log)
            {
                Failure = failure;
                FfmpegLog = log;
            }
        }

        /// The user declined a step the merge cannot continue without.
        private sealed class CancelledByUserException : Exception
        {
            public CancelledByUserException(string message) : base(message) { }
        }

        // MARK: - Entry point

        public async Task ProcessFilesAsync(
            List<string> inputFiles,
            string outputFile,
            string resolution,
            bool fixJitter,
            bool stabilize,
            bool hevc,
            bool normalize,
            bool mergeOutput,
            int stabilizeSmoothing,
            Action<double, string> reportProgress,
            CancellationToken token,
            string aiMode = "None")
        {
            (resolution, aiMode) = UpscaleService.NormalizeOptions(resolution, aiMode);

            string ffmpegPath = ResolveToolPath("ffmpeg");
            await DetectGpuEncodersAsync(ffmpegPath, token).ConfigureAwait(false);

            var workDirectory = WorkDir.Create();
            var context = new MergeContext(workDirectory, inputFiles);
            try
            {
                if (!mergeOutput)
                {
                    await ProcessIndividuallyAsync(inputFiles, outputFile, resolution, aiMode, fixJitter, stabilize,
                        hevc, normalize, stabilizeSmoothing, context, reportProgress, token).ConfigureAwait(false);
                    return;
                }

                await MergeAsync(inputFiles, outputFile, resolution, aiMode, fixJitter, stabilize, hevc, normalize,
                    stabilizeSmoothing, context, reportProgress, token).ConfigureAwait(false);
            }
            catch (VerificationFailure failure)
            {
                throw new MergeFailedException(
                    ChangedInputsNote(context) + MergeDiagnosis.Explain(failure.Failure, context.Report, Language),
                    DetailedLog(failure.FfmpegLog, context.Report));
            }
            catch (CancelledByUserException ex)
            {
                throw new MergeFailedException(ex.Message, "");
            }
            catch (MergeFailedException failure) when (!failure.Log.StartsWith(BuildTag, StringComparison.Ordinal))
            {
                // Some failures are raised straight from a helper (an input that
                // cannot be read, say) and never pass through DetailedLog. Every
                // log has to name the build, because the release tag it came from
                // gets replaced in place and afterwards nothing else can tell us.
                throw new MergeFailedException(
                    failure.Message, WithBuild(failure.Log), failure.Diagnostics);
            }
            catch (ToolTimedOutException timeout)
            {
                // Otherwise this reaches the window as raw English from
                // ProcessRunner, on a screen that is otherwise in Japanese.
                throw new MergeFailedException(
                    Localizer.GetDynamic("ToolTimedOut", Language, timeout.Tool,
                        ((int)timeout.Limit.TotalSeconds).ToString(CultureInfo.InvariantCulture)),
                    WithBuild(timeout.Message));
            }
            finally
            {
                try { workDirectory.Delete(recursive: true); } catch { }
            }
        }

        /// Leads a failure message when an input changed under us, because then
        /// that — not the format — is the likely cause.
        private string ChangedInputsNote(MergeContext context)
        {
            var changed = context.ChangedInputs;
            if (changed.Count == 0) return "";
            return Localizer.GetDynamic("InputsChangedDuringMerge", Language, string.Join(", ", changed)) + "\n\n";
        }

        private const string BuildTag = "ffmpeg: ";

        /// The build to name in a log. The banner read at startup, or what the
        /// last download wrote down, or an honest admission -- never a guess.
        private string BuildForLog =>
            _ffmpegBuild ?? FfmpegVersion.Recorded() ?? "(version unknown)";

        /// Puts the build at the top of a log that does not already name it.
        private string WithBuild(string log) =>
            BuildTag + BuildForLog + "\n\n" + log;

        private string DetailedLog(string log, MergeCompatibility.Report? report)
        {
            if (report == null) return WithBuild(log);
            return WithBuild(MergeDiagnosis.Summary(report.Probes) + "\n\n" + log);
        }

        /// The output must not be one of the files being read.
        private void EnsureNotAnInput(string output, IReadOnlyList<string> inputs)
        {
            string target;
            try { target = Path.GetFullPath(output); } catch { return; }

            foreach (string input in inputs)
            {
                string full;
                try { full = Path.GetFullPath(input); } catch { continue; }
                if (string.Equals(full, target, StringComparison.OrdinalIgnoreCase))
                {
                    throw new CancelledByUserException(
                        Localizer.GetDynamic("OutputWouldOverwriteInput", Language, Path.GetFileName(output)));
                }
            }
        }

        // MARK: - Batch mode

        private async Task ProcessIndividuallyAsync(
            List<string> inputFiles, string outputFile, string resolution, string aiMode, bool fixJitter, bool stabilize,
            bool hevc, bool normalize, int stabilizeSmoothing, MergeContext context,
            Action<double, string> reportProgress, CancellationToken token)
        {
            string outputDir = Path.GetDirectoryName(outputFile) ?? Path.GetTempPath();
            var probes = await ProbeEachAsync(inputFiles, token).ConfigureAwait(false);

            string suffix = SuffixFor(resolution, aiMode, fixJitter, stabilize, hevc, normalize);
            var outputFiles = new string[inputFiles.Count];
            for (int i = 0; i < inputFiles.Count; i++)
            {
                string baseName = Path.GetFileNameWithoutExtension(inputFiles[i]);
                outputFiles[i] = Path.Combine(outputDir, $"{baseName}{suffix}.mp4");
                EnsureNotAnInput(outputFiles[i], inputFiles);
            }

            bool isAi = UpscaleService.IsAiEnabled(aiMode);

            // Processing files one by one always re-encodes -- there is no copy
            // path here the way there is for a merge -- so say so. Without this
            // line the screen went straight to "processing file 1 of 3" and never
            // told the user the run would be slow and lossy.
            bool anyFilter = fixJitter || normalize || stabilize || hevc || isAi
                             || !resolution.Equals("Original", StringComparison.Ordinal);
            reportProgress(0, Localizer.Get(
                anyFilter ? "ModeFilterReencode" : "ModeReencode", Language));

            bool duplicateOutputs = outputFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() < outputFiles.Length;
            int concurrency = duplicateOutputs
                ? 1
                : EncodeConcurrencyFor(hevc ? HevcEncoder : H264Encoder, isAi);

            if (concurrency <= 1 || inputFiles.Count <= 1)
            {
                for (int i = 0; i < inputFiles.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string file = inputFiles[i];
                    string singleOutputFile = outputFiles[i];
                    var probe = probes[i];
                    double duration = probe?.Duration ?? 0;

                    // Each file owns an equal band of the overall bar. Stabilization,
                    // when it runs, takes the first half of that band, so the steps
                    // after it start where it left off: mapping them from the band's
                    // start instead would send the bar backwards mid-file.
                    var (stabilizeBand, convertBand) =
                        ProgressBand.ForIndividualFile(i, inputFiles.Count, stabilize);

                    reportProgress(stabilizeBand.Start,
                        Localizer.GetDynamic("ProcessingFileOfN", Language, (i + 1).ToString(), inputFiles.Count.ToString()));

                    string source = file;
                    if (stabilize)
                    {
                        source = await StabilizeAsync(file, probe, duration, stabilizeSmoothing, hevc, context,
                            i + 1, inputFiles.Count,
                            (pct, msg) => reportProgress(stabilizeBand.At(pct), msg),
                            token).ConfigureAwait(false);
                        probe = (await ProbeEachAsync(new[] { source }, token).ConfigureAwait(false))[0];
                        duration = probe?.Duration ?? duration;
                    }

                    if (isAi)
                    {
                        // The filter pass is for yadif and loudnorm. With neither
                        // asked for it is a plain re-encode, and re-encoding before
                        // the upscaler only hands it a worse picture to work from:
                        // measured 2026-11-22 at VMAF 93.41 where an untouched copy
                        // scores 97.51, for no gain at all. So the upscaler gets the
                        // file as it is, and the whole band, since there is no
                        // filter pass to share it with.
                        bool needsFilterPass = fixJitter || normalize;
                        string upscaleInput = source;
                        var upscaleBand = convertBand;

                        if (needsFilterPass)
                        {
                            var (filterBand, rest) = convertBand.SplitForAiUpscale();
                            upscaleBand = rest;

                            string tempPre = context.Temp($"pretmp_{Guid.NewGuid():N}.mp4");
                            // The pre-pass is an intermediate file immediately decoded to PNG
                            // frames for Real-ESRGAN, so encoding it as HEVC only wastes time;
                            // the user's HEVC choice applies to the final upscaled output.
                            await EncodeOneAsync(source, tempPre, "Original", probe, fixJitter, hevc: false, normalize,
                                duration, null,
                                pct => reportProgress(filterBand.At(pct),
                                    Localizer.GetDynamic("ProcessingFiltersOfN", Language, (i + 1).ToString(), inputFiles.Count.ToString())),
                                token).ConfigureAwait(false);
                            upscaleInput = tempPre;
                        }

                        await RunAiUpscaleAsync(upscaleInput, singleOutputFile, resolution, aiMode, hevc,
                            (pct, step) => reportProgress(upscaleBand.At(pct),
                                Localizer.GetDynamic("ProcessingAiOfN", Language, (i + 1).ToString(), inputFiles.Count.ToString())
                                + " " + step),
                            token).ConfigureAwait(false);
                    }
                    else
                    {
                        await EncodeOneAsync(source, singleOutputFile, resolution, probe, fixJitter, hevc, normalize,
                            duration, null,
                            pct => reportProgress(convertBand.At(pct),
                                Localizer.GetDynamic("ProcessingFileOfN", Language, (i + 1).ToString(), inputFiles.Count.ToString())),
                            token).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                var parallelProgress = new ParallelProgress(probes.Select(p => p?.Duration ?? 1.0).ToList());
                var (itemStabilizeBand, itemConvertBand) = ProgressBand.ForIndividualFile(0, 1, stabilize);
                int completedCount = 0;

                string ProgressLabel()
                {
                    int shown = Math.Min(Volatile.Read(ref completedCount) + 1, inputFiles.Count);
                    return Localizer.GetDynamic("ProcessingFileOfN", Language,
                        shown.ToString(), inputFiles.Count.ToString());
                }

                reportProgress(0, ProgressLabel());

                await RunIndexedAsync(inputFiles.Count, concurrency, async (i, ct) =>
                {
                    string file = inputFiles[i];
                    string singleOutputFile = outputFiles[i];
                    var probe = probes[i];
                    double duration = probe?.Duration ?? 0;

                    string source = file;
                    if (stabilize)
                    {
                        source = await StabilizeAsync(file, probe, duration, stabilizeSmoothing, hevc, context,
                            i + 1, inputFiles.Count,
                            (pct, msg) => reportProgress(parallelProgress.Report(i, itemStabilizeBand.At(pct)), msg),
                            ct).ConfigureAwait(false);
                        probe = (await ProbeEachAsync(new[] { source }, ct).ConfigureAwait(false))[0];
                        duration = probe?.Duration ?? duration;
                    }

                    await EncodeOneAsync(source, singleOutputFile, resolution, probe, fixJitter, hevc, normalize,
                        duration, null,
                        pct => reportProgress(parallelProgress.Report(i, itemConvertBand.At(pct)), ProgressLabel()),
                        ct).ConfigureAwait(false);

                    Interlocked.Increment(ref completedCount);
                    reportProgress(parallelProgress.Report(i, 100), ProgressLabel());
                }, token).ConfigureAwait(false);
            }

            reportProgress(100, Localizer.Get("Ready", Language));
        }

        private static string SuffixFor(string resolution, string aiMode, bool fixJitter, bool stabilize, bool hevc, bool normalize)
        {
            string suffix = "";
            if (fixJitter) suffix += "_jitter";
            if (stabilize) suffix += "_stab";
            if (hevc) suffix += "_hevc";
            if (normalize) suffix += "_norm";
            suffix += resolution switch
            {
                "1080p" => "_1080",
                "4K" => "_4k",
                "4x" => "_4x",
                _ => ""
            };
            suffix += aiMode switch
            {
                "Detail" => "_ai",
                "Smooth" => "_ai_smooth",
                _ => ""
            };
            return suffix;
        }

        // MARK: - Merge mode

        private async Task MergeAsync(
            List<string> inputFiles, string outputFile, string resolution, string aiMode, bool fixJitter, bool stabilize,
            bool hevc, bool normalize, int stabilizeSmoothing, MergeContext context,
            Action<double, string> reportProgress, CancellationToken token,
            bool announceMode = true)
        {
            EnsureNotAnInput(outputFile, inputFiles);

            // AI upscaling wraps a plain merge: merge at the original size first,
            // then hand the single file to Real-ESRGAN.
            if (UpscaleService.IsAiEnabled(aiMode))
            {
                string tempMerge = context.Temp($"mergetmp_before_ai_{Guid.NewGuid():N}.mp4");
                var (plainMergeBand, aiUpscaleBand) = ProgressBand.ForAiMerge();

                // The upscaler rebuilds every frame, so the job as a whole always
                // re-encodes however the merge inside it is done. Say so here and
                // keep the inner merge quiet: it used to announce its own mode and,
                // being a plain copy merge, claimed "no re-encoding" for a run that
                // re-encodes everything (2026-11-29).
                if (announceMode)
                {
                    reportProgress(0, Localizer.Get("ModeFilterReencode", Language));
                }

                // Skip HEVC on the intermediate merge: Real-ESRGAN decodes it right
                // back to PNG frames, and the final encode below applies HEVC if asked.
                await MergeAsync(inputFiles, tempMerge, "Original", "None", fixJitter, stabilize, hevc: false, normalize,
                    stabilizeSmoothing, context,
                    (pct, msg) => reportProgress(plainMergeBand.At(pct), msg + " (AI 1/2)"), token,
                    announceMode: false)
                    .ConfigureAwait(false);

                await RunAiUpscaleAsync(tempMerge, outputFile, resolution, aiMode, hevc,
                    (pct, step) => reportProgress(aiUpscaleBand.At(pct),
                        Localizer.GetDynamic("AiUpscalingPhase", Language,
                            pct.ToString("F1", CultureInfo.InvariantCulture)) + " " + step),
                    token).ConfigureAwait(false);
                return;
            }

            int? targetHeight = resolution switch { "1080p" => 1080, "4K" => 2160, _ => null };

            var workingFiles = new List<string>(inputFiles);
            var sourceProbes = await ProbeEachAsync(workingFiles, token).ConfigureAwait(false);

            // Stabilization re-encodes every input before the merge even starts,
            // so it takes the first part of the bar and every step after it is
            // mapped into the rest. Letting both run 0-100 took the bar up to 100%
            // and then back to 0 at "inspecting files".
            //
            // `report` is what the rest of this method reports through. Rewriting
            // the `reportProgress` parameter instead works today but is a trap: a
            // lambda captures the variable, not its value, so anything built
            // before that point and called after it gets mapped twice.
            var (stabilizeBand, mergeBand) = ProgressBand.ForMerge(stabilize);
            Action<double, string> report = stabilize
                ? (pct, msg) => reportProgress(mergeBand.At(pct), msg)
                : reportProgress;

            // --- PRE-PROCESSING: Gimbal stabilization ---
            if (stabilize)
            {
                var stabilized = new string[workingFiles.Count];
                int stabConcurrency = EncodeConcurrencyFor(hevc ? HevcEncoder : H264Encoder, aiUpscale: false);
                var stabProgress = new ParallelProgress(sourceProbes.Select(p => p?.Duration ?? 1.0).ToList());

                await RunIndexedAsync(workingFiles.Count, stabConcurrency, async (i, ct) =>
                {
                    double duration = sourceProbes[i]?.Duration ?? 0;
                    string result = await StabilizeAsync(workingFiles[i], sourceProbes[i], duration,
                        stabilizeSmoothing, hevc, context, i + 1, workingFiles.Count,
                        (pct, msg) => reportProgress(stabilizeBand.At(stabProgress.Report(i, pct)), msg),
                        ct).ConfigureAwait(false);
                    stabilized[i] = result;
                    reportProgress(stabilizeBand.At(stabProgress.Report(i, 100)),
                        Localizer.GetDynamic("StabilizePass2", Language, (i + 1).ToString(), workingFiles.Count.ToString()));
                }, token).ConfigureAwait(false);

                workingFiles = stabilized.ToList();
                sourceProbes = await ProbeEachAsync(workingFiles, token).ConfigureAwait(false);
            }

            // Inspect what will actually be joined (after stabilization, if any).
            // A single file has nothing to be compatible with, but its frame rate
            // and bit rate still guide a re-encode.
            if (workingFiles.Count > 1)
            {
                report(0, Localizer.Get("InspectingFiles", Language));
                var probes = await ProbeAsync(workingFiles, token).ConfigureAwait(false);
                context.Report = MergeCompatibility.Analyze(probes);
                sourceProbes = probes.Cast<MediaProbe?>().ToList();
            }

            double totalDuration = sourceProbes.Sum(p => p?.Duration ?? 0);
            if (totalDuration <= 0) totalDuration = 1;

            bool filtersActive = normalize || fixJitter || targetHeight != null || hevc;
            bool fastMergePossible = !filtersActive;

            // This line is read as "will this be fast and lossless, or slow and
            // lossy?", so it answers for the whole run. Stabilization re-encodes
            // every clip before the merge even starts, so a run with it on is not
            // "no re-encoding" however the join itself is done.
            //
            // It used to leave stabilization out, because the copy merge then
            // wrote "Mode: fast merge" over the top of it and the two disagreed.
            // That message now names the step it is on instead of a mode, so the
            // only line claiming to be a mode is this one.
            if (announceMode)
            {
                report(0, Localizer.Get(
                    filtersActive || stabilize ? "ModeFilterReencode" : "ModeFastMerge", Language));
            }

            // --- TIER 1 & 2: copy merge, after conforming what has to be conformed ---
            if (fastMergePossible)
            {
                var failure = await CopyMergeConformingAsync(workingFiles, totalDuration, outputFile, context,
                    report, token).ConfigureAwait(false);
                if (failure == null)
                {
                    report(100, Localizer.Get("Ready", Language));
                    return;
                }

                // Re-encoding everything can take as long as the footage itself,
                // so it is never started without the user seeing why.
                string question = ChangedInputsNote(context)
                    + MergeDiagnosis.Explain(failure.Failure, context.Report, Language, includeLogHint: false)
                    + "\n\n" + Localizer.Get("FullReencodeQuestion", Language);
                if (!await ConfirmAsync(question).ConfigureAwait(false)) throw failure;

                report(0, Localizer.Get("FastMergeFailedReencoding", Language));
            }
            else
            {
                report(0, Localizer.Get("ProcessingWithReencoding", Language));
            }

            // --- TIER 3: re-encode every segment, then join ---
            await ReencodeAndConcatAsync(workingFiles, sourceProbes, outputFile, targetHeight, fixJitter,
                hevc, normalize, totalDuration, context, report, token).ConfigureAwait(false);

            report(100, Localizer.Get("Ready", Language));
        }

        // MARK: - Copy merge

        /// Conforms whatever stops a stream-copy merge, joins, and verifies.
        /// Returns null on success, or why copy merging did not work out so the
        /// caller can offer re-encoding everything; throws when the user declined.
        private async Task<VerificationFailure?> CopyMergeConformingAsync(
            List<string> workingFiles, double totalDuration, string outputFile, MergeContext context,
            Action<double, string> reportProgress, CancellationToken token)
        {
            var reencodeVideo = new HashSet<int>();

            // Codec, size or pixel format differences make a copy merge hopeless,
            // and fixing them costs a re-encode, so the user decides first.
            if (context.Report is { } report && report.VideoDifferences.Count > 0)
            {
                string details = MergeDiagnosis.Describe(report.VideoDifferences, Language);
                if (!await ConfirmAsync(details + "\n\n" + Localizer.Get("VideoMismatchQuestion", Language)).ConfigureAwait(false))
                {
                    throw new CancelledByUserException(
                        Localizer.Get("MergeCancelledFormatsDiffer", Language) + "\n" + details);
                }
                foreach (int index in report.FilesNeedingVideo) reencodeVideo.Add(index);
            }

            var conformed = new List<string>();
            bool askedAboutFrameRate = false;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                foreach (string path in conformed) TryDelete(path);

                var (inputs, conformJobs) = await ConformInputsAsync(
                    workingFiles, reencodeVideo, context, reportProgress, token).ConfigureAwait(false);
                conformed = inputs.Where((path, i) => path != workingFiles[i]).ToList();

                // The join picks up where conforming left off instead of starting
                // the bar over.
                var (_, joinBand) = ProgressBand.ForCopyMerge(conformJobs);
                void JoinProgress(double pct, string msg) => reportProgress(joinBand.At(pct), msg);

                VerificationFailure failure;
                try
                {
                    await CopyMergeAsync(inputs, totalDuration, outputFile, conformed.Count > 0, context,
                        JoinProgress, token).ConfigureAwait(false);
                    return null;
                }
                catch (VerificationFailure error)
                {
                    failure = error;
                }

                // Frame rate alone usually survives a copy merge. When it did not,
                // offer — once — to re-encode just the clips that differ.
                if (context.Report is not { } current || askedAboutFrameRate) return failure;
                var remaining = current.FilesWithOtherFrameRate.Where(i => !reencodeVideo.Contains(i)).ToList();
                if (remaining.Count == 0) return failure;
                askedAboutFrameRate = true;

                string question = MergeDiagnosis.Explain(failure.Failure, current, Language, includeLogHint: false)
                    + "\n\n" + Localizer.Get("FrameRateMismatchQuestion", Language);
                // Declining means no re-encode at all, so no Tier 3 either.
                if (!await ConfirmAsync(question).ConfigureAwait(false)) throw failure;
                foreach (int index in remaining) reencodeVideo.Add(index);
            }
        }

        /// Writes conformed copies of the inputs that cannot be joined as they are
        /// and returns the list to concatenate. Untouched inputs are passed through.
        private async Task<(List<string> Files, int Jobs)> ConformInputsAsync(
            List<string> files, HashSet<int> reencodeVideo, MergeContext context,
            Action<double, string> reportProgress, CancellationToken token)
        {
            if (context.Report is not { } report) return (new List<string>(files), 0);

            var audioJobs = new HashSet<int>(report.FilesNeedingAudio);
            var plan = report.PlanTimescale(reencodeVideo.Count > 0);

            // Video first: it is the slow part and the one the user agreed to.
            var videoOrder = Enumerable.Range(0, files.Count).Where(reencodeVideo.Contains).ToList();
            var audioOrder = Enumerable.Range(0, files.Count)
                .Where(i => audioJobs.Contains(i) && !reencodeVideo.Contains(i)).ToList();
            var remuxOrder = plan.RemuxAll
                ? Enumerable.Range(0, files.Count).Where(i => !reencodeVideo.Contains(i) && !audioJobs.Contains(i)).ToList()
                : new List<int>();

            var stages = new (List<int> Order, string Key)[]
            {
                (videoOrder, "ConformingVideo"),
                (audioOrder, "ConformingAudio"),
                (remuxOrder, "AligningTimestamps")
            };

            // Each job re-encodes one whole clip, so each gets an equal share of
            // the conform band. Reporting 0..100 of the whole bar per job sent the
            // bar back to 0 on every file after the first.
            int totalJobs = videoOrder.Count + audioOrder.Count + remuxOrder.Count;
            var (conformBand, _) = ProgressBand.ForCopyMerge(totalJobs);
            int jobIndex = 0;

            var result = new List<string>(files);
            foreach (var stage in stages)
            {
                for (int step = 0; step < stage.Order.Count; step++)
                {
                    token.ThrowIfCancellationRequested();
                    int index = stage.Order[step];
                    string message = Localizer.GetDynamic(stage.Key, Language,
                        (step + 1).ToString(), stage.Order.Count.ToString());
                    var jobBand = conformBand.ForFileWithin(jobIndex, totalJobs);
                    jobIndex++;
                    reportProgress(jobBand.At(0), message);

                    string output = context.Temp($"conformed_{index}_{Guid.NewGuid():N}.mov");
                    var args = MergeCompatibility.ConformArguments(
                        report.Probes[index], report.AudioTarget, report.VideoTarget,
                        reencodeVideo.Contains(index), audioJobs.Contains(index),
                        plan.Timescale, H264Encoder, HevcEncoder, output);

                    await RunFFmpegWithProgressAsync(args, report.Probes[index].Duration, 0, DateTime.UtcNow,
                        pct => reportProgress(jobBand.At(pct), message), token).ConfigureAwait(false);
                    result[index] = output;
                }
            }
            return (result, totalJobs);
        }

        /// Tier 1 (concat demuxer) and, failing that, Tier 2 (rewrap via MPEG-TS).
        /// Throws the failure of the last attempt.
        private async Task CopyMergeAsync(
            List<string> inputs, double totalDuration, string outputFile, bool mapMainStreamsOnly,
            MergeContext context, Action<double, string> reportProgress, CancellationToken token)
        {
            var startTime = DateTime.UtcNow;
            VerificationFailure lastFailure = new(new MergeDiagnosis.Failure.Other(), "");

            VerificationFailure AsFailure(Exception error) => error switch
            {
                VerificationFailure failure => failure,
                MergeFailedException merge => new VerificationFailure(
                    MergeDiagnosis.Classify(merge.Diagnostics, new MergeDiagnosis.Failure.Processing()), merge.Log),
                _ => new VerificationFailure(new MergeDiagnosis.Failure.Processing(), error.ToString())
            };

            // --- TIER 1: fast merge (direct copy) ---
            string concatList = context.Temp($"concat_list_{Guid.NewGuid():N}.txt");
            try
            {
                WriteConcatList(concatList, inputs);

                var args = new List<string> { "-f", "concat", "-safe", "0", "-i", concatList };
                // Keep the first file's metadata on the merged result.
                args.AddRange(new[] { "-i", inputs[0], "-map_metadata", "1" });
                // Conformed files carry only the main video and audio, so the
                // first file's extra tracks (timecode, data) cannot be relied on.
                args.AddRange(mapMainStreamsOnly
                    ? new[] { "-map", "0:v:0?", "-map", "0:a:0?" }
                    : new[] { "-map", "0" });
                args.AddRange(new[] { "-c", "copy", "-movflags", "+faststart", "-y", outputFile });

                Debug.WriteLine("Attempting Tier 1 (Direct Copy)...");
                await RunFFmpegWithProgressAsync(args, totalDuration, 0, startTime,
                    pct => reportProgress(pct, Localizer.Get("MergingDirectCopy", Language)), token).ConfigureAwait(false);

                await VerifyMergedAsync(outputFile, totalDuration, context, reportProgress, token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) { throw; }
            // Neither a hang nor a tool that ran out of time is worth retrying
            // another way: the next tier would wait the whole thing out again,
            // once per input, and then still ask about re-encoding everything.
            catch (FfmpegStalledException) { throw; }
            catch (ToolTimedOutException) { throw; }
            catch (Exception error)
            {
                Debug.WriteLine("Tier 1 failed: " + error.Message);
                lastFailure = AsFailure(error);
                TryDelete(outputFile);
            }
            finally
            {
                TryDelete(concatList);
            }

            // --- TIER 2: rewrap merge (stream copy via MPEG-TS) ---
            // Fixes container timestamp problems without the cost of encoding.
            Debug.WriteLine("Attempting Tier 2 (Rewrap via TS)...");
            reportProgress(0, Localizer.Get("FastMergeFailedRewrap", Language));

            string firstCodec = context.Report?.Probes[0].Video?.Codec
                ?? (await ProbeAsync(new[] { inputs[0] }, token).ConfigureAwait(false))[0].Video?.Codec
                ?? "";
            string? bsf = firstCodec switch
            {
                "h264" => "h264_mp4toannexb",
                "hevc" => "hevc_mp4toannexb",
                _ => null
            };

            var tsFiles = new List<string>();
            try
            {
                double accumulated = 0;
                for (int i = 0; i < inputs.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string tsPath = context.Temp($"part_{Guid.NewGuid():N}.ts");
                    tsFiles.Add(tsPath);

                    var args = new List<string> { "-i", inputs[i], "-map", "0:v:0?", "-map", "0:a:0?", "-c", "copy" };
                    if (bsf != null) args.AddRange(new[] { "-bsf:v", bsf });
                    args.AddRange(new[] { "-f", "mpegts", "-y", tsPath });

                    await RunFFmpegWithProgressAsync(args, totalDuration, accumulated, startTime,
                        pct => reportProgress(pct, Localizer.Get("FastMergeFailedRewrap", Language)), token)
                        .ConfigureAwait(false);
                    accumulated += context.Report?.Probes[i].Duration ?? 0;
                }

                var concatArgs = new List<string>
                {
                    "-i", "concat:" + string.Join("|", tsFiles),
                    "-c", "copy", "-movflags", "+faststart", "-y", outputFile
                };
                await RunFFmpegWithProgressAsync(concatArgs, 0, 0, startTime, _ => { }, token).ConfigureAwait(false);

                await VerifyMergedAsync(outputFile, totalDuration, context, reportProgress, token).ConfigureAwait(false);
                Debug.WriteLine("Tier 2 succeeded.");
            }
            catch (OperationCanceledException) { throw; }
            // Neither a hang nor a tool that ran out of time is worth retrying
            // another way: the next tier would wait the whole thing out again,
            // once per input, and then still ask about re-encoding everything.
            catch (FfmpegStalledException) { throw; }
            catch (ToolTimedOutException) { throw; }
            catch (Exception error)
            {
                Debug.WriteLine("Tier 2 failed: " + error.Message);
                TryDelete(outputFile);
                // Tier 1's diagnosis is the more telling one: Tier 2 mostly fails
                // for the same reason, just less legibly.
                throw lastFailure.Failure is MergeDiagnosis.Failure.Processing ? AsFailure(error) : lastFailure;
            }
            finally
            {
                foreach (string ts in tsFiles) TryDelete(ts);
            }
        }

        private static void WriteConcatList(string listPath, IReadOnlyList<string> inputs)
        {
            using var writer = new StreamWriter(listPath, append: false);
            foreach (string file in inputs)
            {
                // The concat demuxer takes single quotes; the only escape it
                // understands is closing and reopening the quoted run.
                writer.WriteLine($"file '{file.Replace("'", "'\\''")}'");
            }
        }

        // MARK: - Tier 3

        private async Task ReencodeAndConcatAsync(
            List<string> workingFiles, List<MediaProbe?> probes, string outputFile, int? targetHeight,
            bool fixJitter, bool hevc, bool normalize, double totalDuration, MergeContext context,
            Action<double, string> reportProgress, CancellationToken token)
        {
            var startTime = DateTime.UtcNow;
            var segments = new string[workingFiles.Count];

            // Every segment has to come out with the same audio layout and frame
            // dimensions, or the concat below hits the same header mismatch the
            // copy merge does.
            var audioTarget = context.Report?.AudioTarget;
            var videoTarget = context.Report?.VideoTarget;
            var mergeCanvas = MergeCompatibility.MergeCanvasSize(probes, videoTarget, targetHeight);
            int segmentTimescale = MergeCompatibility.ReencodeTimescale(
                probes.Where(p => p?.VideoTimeBase != null).Select(p => p!.VideoTimeBase!));

            int concurrency = EncodeConcurrencyFor(hevc ? HevcEncoder : H264Encoder, aiUpscale: false);
            var segProgress = new ParallelProgress(probes.Select(p => p?.Duration ?? 1.0).ToList());
            int completedSegments = 0;

            string SegmentLabel(int fallbackIndex)
            {
                int shown = concurrency > 1
                    ? Math.Min(Volatile.Read(ref completedSegments) + 1, workingFiles.Count)
                    : fallbackIndex + 1;
                return Localizer.GetDynamic("ProcessingSegment", Language,
                    shown.ToString(), workingFiles.Count.ToString());
            }

            await RunIndexedAsync(workingFiles.Count, concurrency, async (i, ct) =>
            {
                string segment = context.Temp($"segment_{i}_{Guid.NewGuid():N}.mov");
                segments[i] = segment;

                double duration = probes[i]?.Duration ?? 0;
                double segmentTotal = duration > 0 ? duration : 1;

                await EncodeSegmentAsync(workingFiles[i], segment, probes[i], targetHeight, fixJitter, hevc,
                    normalize, duration, audioTarget, mergeCanvas, segmentTimescale,
                    segmentTotal, 0, startTime,
                    pct => reportProgress(segProgress.Report(i, pct), SegmentLabel(i)), ct).ConfigureAwait(false);

                Interlocked.Increment(ref completedSegments);
                reportProgress(segProgress.Report(i, 100), SegmentLabel(i));
            }, token).ConfigureAwait(false);

            reportProgress(100, Localizer.Get("FinalizingMergingSegments", Language));
            string concatList = context.Temp($"tier3_concat_{Guid.NewGuid():N}.txt");
            try
            {
                WriteConcatList(concatList, segments);
                var args = new List<string>
                {
                    "-f", "concat", "-safe", "0", "-i", concatList,
                    "-c", "copy", "-movflags", "+faststart", "-y", outputFile
                };
                await RunFFmpegWithProgressAsync(args, totalDuration, totalDuration - 1, startTime, _ => { }, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                TryDelete(concatList);
            }

            // 10s tolerance: segments were re-encoded, so small timing shifts are expected.
            await VerifyOutputAsync(outputFile, totalDuration, 10.0, token).ConfigureAwait(false);
        }

        /// One re-encoded segment, keeping the source's own frame timing and a
        /// bit rate derived from the source rather than a fixed figure.
        private async Task EncodeSegmentAsync(
            string input, string output, MediaProbe? probe, int? targetHeight, bool fixJitter, bool hevc,
            bool normalize, double duration, AudioFormat? audioTarget, (int Width, int Height)? padCanvas, int timescale,
            double totalDuration, double offset, DateTime startTime,
            Action<double> reportProgress, CancellationToken token)
        {
            var args = new List<string>();

            bool padToTarget = padCanvas != null;
            bool needsCpuFilters = fixJitter || targetHeight != null || padToTarget;

            // Hardware decode only when no CPU-side pixel filter is active; yadif
            // and scale need frames in CPU memory. "auto" falls back to software.
            if (!needsCpuFilters) args.AddRange(new[] { "-hwaccel", "auto" });

            args.AddRange(new[] { "-i", input });

            // A file without audio gets silence, so every segment has an audio track.
            bool addSilence = audioTarget != null && probe != null && probe.Audio == null;
            if (addSilence && audioTarget != null)
            {
                args.AddRange(new[]
                {
                    "-f", "lavfi", "-t", duration.ToString("F3", CultureInfo.InvariantCulture),
                    "-i", $"anullsrc=r={audioTarget.SampleRate}:cl={audioTarget.ChannelLayout}",
                    "-map", "0:v:0", "-map", "1:a:0"
                });
            }

            var videoFilters = new List<string>();
            if (fixJitter) videoFilters.Add("yadif=0:-1:0");
            if (padCanvas is { } canvas)
            {
                videoFilters.Add(
                    $"scale={canvas.Width}:{canvas.Height}:force_original_aspect_ratio=decrease:flags=lanczos," +
                    $"pad={canvas.Width}:{canvas.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1");
            }
            else if (targetHeight is { } height)
            {
                videoFilters.Add($"scale=-2:{height}:flags=lanczos");
            }
            videoFilters.Add("format=yuv420p");
            args.AddRange(new[] { "-vf", string.Join(",", videoFilters) });

            var audioFilters = new List<string> { "aresample=48000" };
            if (normalize) audioFilters.Add("loudnorm=I=-16:TP=-1.5:LRA=11");
            // Last, so loudnorm's own output rate is brought back down as well.
            audioFilters.Add(audioTarget != null
                ? $"aformat=sample_rates=48000:channel_layouts={audioTarget.ChannelLayout}"
                : "aformat=sample_rates=48000");
            args.AddRange(new[] { "-af", string.Join(",", audioFilters) });

            // The source bit rate, adjusted for any change in size.
            var sourceSize = (probe?.Video?.Width ?? 0, probe?.Video?.Height ?? 0);
            (int Width, int Height) outputSize;
            if (padCanvas is { } canvasSize)
            {
                outputSize = canvasSize;
            }
            else if (targetHeight is { } h2)
            {
                outputSize = MergeCompatibility.ScaledSize(sourceSize.Item1, sourceSize.Item2, h2);
            }
            else
            {
                outputSize = sourceSize;
            }

            int bitRate = MergeCompatibility.ReencodeBitRate(probe?.VideoBitRate, sourceSize, outputSize,
                hevc ? 8_000_000 : 12_000_000);
            args.AddRange(EncoderArguments(hevc, bitRate));

            // Keep each source's own frame timing. One timescale that represents
            // all of them exactly keeps the concat demuxer from rescaling between
            // segments, which is what used to require forcing 30 fps.
            args.AddRange(new[] { "-fps_mode", "passthrough", "-video_track_timescale", timescale.ToString(CultureInfo.InvariantCulture) });
            if (duration > 0) args.AddRange(new[] { "-t", duration.ToString("F3", CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-y", output });

            await RunFFmpegWithProgressAsync(args, totalDuration, offset, startTime, reportProgress, token)
                .ConfigureAwait(false);
        }

        /// Encoder, bit rate and the rate-control settings each encoder needs.
        private List<string> EncoderArguments(bool hevc, int bitRate)
        {
            string encoder = hevc ? HevcEncoder : H264Encoder;
            var args = new List<string> { "-c:v", encoder };

            string rate = bitRate.ToString(CultureInfo.InvariantCulture);
            string maxRate = ((long)(bitRate * 1.4)).ToString(CultureInfo.InvariantCulture);
            string bufSize = ((long)(bitRate * 1.8)).ToString(CultureInfo.InvariantCulture);

            args.AddRange(new[] { "-b:v", rate, "-maxrate", maxRate, "-bufsize", bufSize });

            if (encoder.StartsWith("lib", StringComparison.Ordinal))
            {
                // At a fixed bit rate "medium" is nearly identical in quality to
                // "slow" but about twice as fast.
                args.AddRange(new[] { "-preset", "medium" });
            }
            if (hevc) args.AddRange(new[] { "-tag:v", "hvc1" });

            return args;
        }

        /// A single file encoded with the chosen filters, keeping its own frame
        /// timing and a bit rate derived from the source.
        private async Task EncodeOneAsync(
            string input, string output, string resolution, MediaProbe? probe, bool fixJitter, bool hevc,
            bool normalize, double duration, int? forcedTimescale,
            Action<double> reportProgress, CancellationToken token)
        {
            int? targetHeight = resolution switch { "1080p" => 1080, "4K" => 2160, _ => null };
            int timescale = forcedTimescale ?? MergeCompatibility.ReencodeTimescale(
                probe?.VideoTimeBase is { } tb ? new[] { tb } : Array.Empty<string>());

            await EncodeSegmentAsync(input, output, probe, targetHeight, fixJitter, hevc, normalize, duration,
                null, null, timescale, duration > 0 ? duration : 1, 0, DateTime.UtcNow, reportProgress, token)
                .ConfigureAwait(false);
        }

        // MARK: - Stabilization

        private async Task<string> StabilizeAsync(
            string input, MediaProbe? probe, double duration, int smoothing, bool hevc, MergeContext context,
            int clip, int totalClips, Action<double, string> reportProgress, CancellationToken token)
        {
            // Named, not pathed: the name goes inside a filter string, so the
            // folder is carried by ffmpeg's working directory instead. See
            // VidstabFilters for what a path in there does.
            string trfName = $"transform_{Guid.NewGuid():N}.trf";
            string trfPath = context.Temp(trfName);
            string workFolder = context.WorkDirectory.FullName;
            string output = context.Temp($"stabilized_{Guid.NewGuid():N}.mov");

            try
            {
                // Pass 1: analyse the shake.
                string detectMessage = Localizer.GetDynamic("StabilizePass1", Language, clip.ToString(), totalClips.ToString());
                await RunFFmpegWithProgressAsync(new List<string>
                {
                    "-i", input,
                    "-vf", VidstabFilters.Detect(trfName, shakiness: 5, accuracy: 15),
                    "-f", "null", "-"
                }, duration, 0, DateTime.UtcNow, pct => reportProgress(pct * 0.3, detectMessage), token,
                    workingDirectory: workFolder).ConfigureAwait(false);

                // Pass 2: apply it, at the source's own size and bit rate.
                var size = (probe?.Video?.Width ?? 0, probe?.Video?.Height ?? 0);
                int bitRate = MergeCompatibility.ReencodeBitRate(probe?.VideoBitRate, size, size, 20_000_000);
                int timescale = MergeCompatibility.ReencodeTimescale(
                    probe?.VideoTimeBase is { } tb ? new[] { tb } : Array.Empty<string>());

                var args = new List<string>
                {
                    "-i", input,
                    "-vf", VidstabFilters.Transform(trfName, smoothing)
                };
                args.AddRange(EncoderArguments(hevc, bitRate));
                args.AddRange(new[]
                {
                    "-fps_mode", "passthrough",
                    "-video_track_timescale", timescale.ToString(CultureInfo.InvariantCulture)
                });
                if (duration > 0) args.AddRange(new[] { "-t", duration.ToString("F3", CultureInfo.InvariantCulture) });
                args.AddRange(new[] { "-c:a", "copy", "-y", output });

                string applyMessage = Localizer.GetDynamic("StabilizePass2", Language, clip.ToString(), totalClips.ToString());
                await RunFFmpegWithProgressAsync(args, duration, 0, DateTime.UtcNow,
                    pct => reportProgress(30.0 + pct * 0.7, applyMessage), token,
                    workingDirectory: workFolder).ConfigureAwait(false);

                return output;
            }
            finally
            {
                TryDelete(trfPath);
            }
        }

        // MARK: - Verification

        /// Decodes the tail and compares the container duration: a header that
        /// does not match the packets after a join leaves the tail undecodable.
        private async Task VerifyOutputAsync(string path, double? expectedDuration, double tolerance, CancellationToken token)
        {
            await VerifyDecodableTailAsync(path, token).ConfigureAwait(false);

            if (expectedDuration is { } expected)
            {
                await VerifyContainerDurationAsync(path, expected, tolerance, token).ConfigureAwait(false);
            }
        }

        /// The last second has to decode. Split out so a caller that goes on to
        /// probe the whole file can run this check without the length-only
        /// ffprobe below, which asks for what the full probe already returns.
        private async Task VerifyDecodableTailAsync(string path, CancellationToken token)
        {
            string ffmpegPath = ResolveToolPath("ffmpeg");
            var tail = await ProcessRunner.CaptureAsync(ffmpegPath,
                new[] { "-v", "error", "-sseof", "-1", "-i", path, "-f", "null", "-" }, token,
                timeout: VerifyLimit).ConfigureAwait(false);

            string findings = VideoIntegrityChecker.MeaningfulDiagnostics(tail.StdErr);
            if (tail.ExitCode != 0 || findings.ToLowerInvariant().Contains("error") || findings.Contains("Invalid"))
            {
                throw new VerificationFailure(MergeDiagnosis.Classify(findings), tail.StdErr);
            }
        }

        private async Task VerifyContainerDurationAsync(
            string path, double expected, double tolerance, CancellationToken token)
        {
            string ffprobePath = ResolveToolPath("ffprobe");
            var result = await ProcessRunner.CaptureAsync(ffprobePath, new[]
            {
                "-v", "error", "-show_entries", "format=duration",
                "-of", "default=noprint_wrappers=1:nokey=1", path
            }, token, timeout: ProbeLimit).ConfigureAwait(false);

            if (double.TryParse(result.StdOut.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double actual))
            {
                CheckContainerDuration(expected, actual, tolerance);
            }
        }

        private static void CheckContainerDuration(double expected, double actual, double tolerance)
        {
            double difference = Math.Abs(actual - expected);
            if (difference > tolerance)
            {
                throw new VerificationFailure(
                    new MergeDiagnosis.Failure.VideoDuration(expected, actual),
                    $"Duration mismatch: expected {expected:F2}s, got {actual:F2}s (difference {difference:F2}s).");
            }
        }

        /// VerifyOutput plus what a copy merge specifically gets wrong: each
        /// track's own length (a time base mismatch speeds clips up while the
        /// container duration still looks right) and decoding across every join.
        private async Task VerifyMergedAsync(
            string path, double totalDuration, MergeContext context,
            Action<double, string> reportProgress, CancellationToken token)
        {
            reportProgress(100, Localizer.Get("VerifyingMergedFile", Language));
            await VerifyDecodableTailAsync(path, token).ConfigureAwait(false);

            if (context.Report is not { } report)
            {
                // Without the inputs' own lengths there is nothing to compare
                // track by track, so the container duration is all there is.
                await VerifyContainerDurationAsync(path, totalDuration, 5.0, token).ConfigureAwait(false);
                return;
            }

            // The whole-file probe already carries the container duration, so the
            // length-only ffprobe asks the same question twice: 46 ms of the
            // 1142 ms a five-file copy merge took (measured 2026-11-08).
            var output = (await ProbeAsync(new[] { path }, token).ConfigureAwait(false))[0];
            if (output.Duration > 0)
            {
                CheckContainerDuration(totalDuration, output.Duration, 5.0);
            }
            else
            {
                // MediaProbe.Duration is 0 both for a file ffprobe says is 0s long
                // and for one whose format carries no duration at all, and an
                // empty output has to fail rather than pass. Asking again for the
                // length alone tells the two apart, as the check did before — the
                // extra ffprobe only happens on output this broken.
                await VerifyContainerDurationAsync(path, totalDuration, 5.0, token).ConfigureAwait(false);
            }

            double tolerance = 0.5 + 0.1 * report.Probes.Count;

            var videoDurations = report.Probes.Where(p => p.Video != null).Select(p => p.VideoDuration).ToList();
            if (videoDurations.Count > 0 && videoDurations.All(d => d != null) && output.VideoDuration is { } actualVideo)
            {
                double expected = videoDurations.Sum(d => d ?? 0);
                if (Math.Abs(actualVideo - expected) > tolerance)
                {
                    throw new VerificationFailure(
                        new MergeDiagnosis.Failure.VideoDuration(expected, actualVideo),
                        $"Video track is {actualVideo:F2}s, inputs add up to {expected:F2}s.");
                }
            }

            if (report.AudioTarget != null && output.AudioDuration is { } actualAudio)
            {
                // Silence added to a file without audio spans its video.
                var lengths = report.Probes.Select(p => p.AudioDuration ?? p.VideoDuration).ToList();
                if (lengths.All(d => d != null))
                {
                    double expected = lengths.Sum(d => d ?? 0);
                    if (Math.Abs(actualAudio - expected) > tolerance)
                    {
                        throw new VerificationFailure(
                            new MergeDiagnosis.Failure.AudioDuration(expected, actualAudio),
                            $"Audio track is {actualAudio:F2}s, inputs add up to {expected:F2}s.");
                    }
                }
            }

            // Two seconds around each join is where mismatched streams break.
            string ffmpegPath = ResolveToolPath("ffmpeg");
            double boundary = 0;
            for (int i = 0; i < report.Probes.Count - 1; i++)
            {
                token.ThrowIfCancellationRequested();
                boundary += report.Probes[i].Duration;
                var window = await ProcessRunner.CaptureAsync(ffmpegPath, new[]
                {
                    "-v", "error",
                    "-ss", Math.Max(boundary - 1, 0).ToString("F3", CultureInfo.InvariantCulture),
                    "-t", "2", "-i", path, "-f", "null", "-"
                }, token, timeout: VerifyLimit).ConfigureAwait(false);

                string findings = VideoIntegrityChecker.MeaningfulDiagnostics(window.StdErr);
                if (window.ExitCode != 0 || findings.Length > 0)
                {
                    throw new VerificationFailure(
                        MergeDiagnosis.Classify(findings),
                        $"Decoding around {boundary:F2}s:\n{window.StdErr}");
                }
            }
        }

        // MARK: - AI upscaling (Windows only; the Mac build has no Real-ESRGAN)

        /// `reportProgress` is handed the percentage and the step the upscaler is
        /// on ("extracting frames", "upscaling frames (120/450)"). A long upscale
        /// otherwise sits on one unchanging label for hours, which is exactly what
        /// makes people think it has frozen.
        private async Task RunAiUpscaleAsync(string input, string output, string resolution, string aiMode, bool hevc,
            Action<double, string> reportProgress, CancellationToken token)
        {
            string modelName = UpscaleService.ModelForAiMode(aiMode);
            var service = new UpscaleService(
                ResolveToolPath("ffmpeg"), ResolveToolPath("realesrgan-ncnn-vulkan"), Language);
            await service.UpscaleVideoAsync(input, output, modelName, resolution,
                reportProgress, token, hevc: hevc).ConfigureAwait(false);
        }

        // MARK: - Running ffmpeg

        private async Task RunFFmpegWithProgressAsync(
            List<string> arguments, double totalDuration, double offsetDuration, DateTime startTime,
            Action<double> reportProgress, CancellationToken token, string? workingDirectory = null)
        {
            string ffmpegPath = ResolveToolPath("ffmpeg");

            // ffmpeg can stop getting anywhere while its process stays open, and
            // nothing here used to notice: the app waited on CancellationToken.None,
            // so whatever the cause the symptom was always "no response, forever"
            // with nothing in the log. The guard turns that into an error that
            // names where it stopped.
            using var guard = new StallGuard(token);

            // ffmpeg can report a position a shade behind the one before it near
            // the end of a run, which showed up as the bar stepping back 0.1%.
            // The bar never goes backwards inside one step.
            double highest = 0;

            void HandlePosition(double? position)
            {
                if (position is not { } seconds) return;
                guard.Advance(seconds);

                if (FfmpegProgress.PercentForPosition(seconds, totalDuration, offsetDuration) is { } percent)
                {
                    if (percent > highest) highest = percent;
                    reportProgress(highest);
                }
            }

            // Route periodic progress to stdout so stderr holds only diagnostics
            // and never crowds out the real failure on a multi-hour encode.
            var runArgs = FfmpegProgress.WithProgressPipe(arguments);

            ProcessResult result;
            try
            {
                result = await ProcessRunner.CaptureAsync(
                    ffmpegPath, runArgs, guard.Token,
                    onStdErrLine: line => HandlePosition(FfmpegProgress.PositionSeconds(line)),
                    onStdOutLine: line => HandlePosition(FfmpegProgress.PipePositionSeconds(line)),
                    workingDirectory: workingDirectory,
                    stdOutLimit: 0).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (guard.Stalled)
            {
                throw new FfmpegStalledException(
                    StalledMessage(guard.Position), DescribeCommand(ffmpegPath, runArgs));
            }

            if (result.ExitCode != 0)
            {
                throw new MergeFailedException(
                    Localizer.Get("FfmpegCouldNotProcess", Language),
                    // The log view shows only the last 4000 characters, so the
                    // command goes last to stay visible on a long failure.
                    result.StdErr + "\n\n" + DescribeCommand(ffmpegPath, runArgs),
                    result.StdErr);
            }
        }

        /// Why the run was cut off, naming where it stopped. Shared by every
        /// guarded run, so they all explain it the same way.
        internal string StalledMessage(double? positionSeconds)
        {
            string minutes = ((int)StallGuard.Limit.TotalMinutes).ToString(CultureInfo.InvariantCulture);

            if (positionSeconds is not { } position)
            {
                return Localizer.GetDynamic("FfmpegStalledAtStart", Language, minutes);
            }

            return Localizer.GetDynamic("FfmpegStalled", Language, StallGuard.FormatPosition(position), minutes);
        }

        /// Why a check was stopped, naming where it got to.
        internal string CheckStalledMessage(double? positionSeconds)
        {
            string minutes = ((int)StallGuard.Limit.TotalMinutes).ToString(CultureInfo.InvariantCulture);
            if (positionSeconds is not { } position)
            {
                return Localizer.GetDynamic("CheckStalledAtStart", Language, minutes);
            }
            return Localizer.GetDynamic("CheckStalled", Language,
                StallGuard.FormatPosition(position), minutes);
        }

        /// The tool and its arguments, for the log. Which build of ffmpeg ran
        /// matters too: it comes from BtbN's "latest" tag, so the exact binary
        /// that hung is not available afterwards.
        private string DescribeCommand(string ffmpegPath, IEnumerable<string> arguments) =>
            BuildTag + BuildForLog + "\n"
            + "command: " + ffmpegPath + " " + string.Join(" ",
                arguments.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private string ResolveToolPath(string toolName) => AppPaths.ResolveTool(toolName);
    }
}
