using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Mp4Merger.Core
{
    /// Reads ffmpeg's reported position, either from `-progress pipe:1` on stdout
    /// (`out_time_ms=7460000`) or from the traditional stderr status line
    /// (`time=00:00:07.46`).
    ///
    /// Long runs pass `-nostats -progress pipe:1` so stderr holds only real
    /// diagnostics instead of thousands of status lines that would fill the log
    /// buffer and hide the actual failure.
    public static class FfmpegProgress
    {
        // The hour field is not fixed at two digits: a long enough file prints
        // `time=100:00:00.00`. Before the first frame ffmpeg prints a negative
        // position, so the sign is captured rather than left to be dropped.
        private static readonly Regex TimePattern =
            new(@"time=(-?)(\d+):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.Compiled);

        /// Prepends `-nostats -progress pipe:1` unless `-progress` is already set,
        /// moving periodic status lines onto stdout so stderr stays clean for errors.
        public static List<string> WithProgressPipe(IEnumerable<string> arguments)
        {
            var list = arguments as IList<string> ?? arguments.ToList();
            bool hasProgress = list.Any(a => string.Equals(a, "-progress", StringComparison.Ordinal));
            if (hasProgress) return new List<string>(list);

            var result = new List<string>(list.Count + 3) { "-nostats", "-progress", "pipe:1" };
            result.AddRange(list);
            return result;
        }

        /// Reads a position in seconds from a `-progress pipe:1` stdout line
        /// (`out_time_ms=<microseconds>`), or null when the line carries no position.
        /// Negative values count as 0.
        public static double? PipePositionSeconds(string? line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            const string prefix = "out_time_ms=";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return null;

            if (!double.TryParse(line.AsSpan(prefix.Length), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double micros))
            {
                return null;
            }
            if (double.IsNaN(micros) || double.IsInfinity(micros)) return null;

            return micros <= 0 ? 0.0 : micros / 1_000_000.0;
        }

        /// The position ffmpeg reports on a stderr status line, in seconds, or null
        /// when the line carries no position. A negative position counts as 0.
        public static double? PositionSeconds(string? line)
        {
            if (string.IsNullOrEmpty(line)) return null;

            var match = TimePattern.Match(line);
            if (!match.Success) return null;

            if (!int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hours) ||
                !int.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) ||
                !double.TryParse(match.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
            {
                return null;
            }

            if (match.Groups[1].Value == "-") return 0;

            return hours * 3600.0 + minutes * 60.0 + seconds;
        }

        /// Scales a position in seconds into a 0..100 percentage, or returns null
        /// when totalSeconds is not positive or position is null.
        public static double? PercentForPosition(double? position, double totalSeconds, double offsetSeconds)
        {
            if (totalSeconds <= 0 || position is not { } seconds) return null;
            return Math.Clamp((offsetSeconds + seconds) / totalSeconds * 100.0, 0, 100);
        }

        /// Where to put the bar, as a percentage, for a position inside a job that
        /// may be one of several: `offsetSeconds` is how much was already done and
        /// `totalSeconds` the whole job. Returns null when there is nothing to
        /// scale against, so the caller leaves the bar alone.
        public static double? Percent(string? line, double totalSeconds, double offsetSeconds) =>
            PercentForPosition(PositionSeconds(line), totalSeconds, offsetSeconds);

        /// Same as `Percent`, but reads `-progress pipe:1` stdout lines.
        public static double? PipePercent(string? line, double totalSeconds, double offsetSeconds) =>
            PercentForPosition(PipePositionSeconds(line), totalSeconds, offsetSeconds);
    }
}
