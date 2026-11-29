using Mp4Merger.Core;

namespace Mp4Merger.Tests;

/// Reading the position out of ffmpeg's status line. The app drives every
/// progress bar off this, so a change here silently freezes the bar.
public class FfmpegProgressTests
{
    [Fact]
    public void ReadsThePositionOffARealStatusLine()
    {
        // Copied from this ffmpeg's actual stderr (measured 2026-11-22).
        const string line =
            "frame=  181 fps=0.0 q=-1.0 Lsize=    7958KiB time=00:00:07.46 bitrate=8733.8kbits/s speed=8.36x";

        Assert.Equal(7.46, FfmpegProgress.PositionSeconds(line)!.Value, 3);
    }

    [Theory]
    [InlineData("time=00:00:00.00", 0.0)]
    [InlineData("time=00:00:07.46", 7.46)]
    [InlineData("time=00:01:00.00", 60.0)]
    [InlineData("time=01:02:03.50", 3723.5)]
    [InlineData("time=02:04:00.00", 7440.0)]
    public void ReadsHoursMinutesAndSeconds(string line, double expected)
    {
        Assert.Equal(expected, FfmpegProgress.PositionSeconds(line)!.Value, 3);
    }

    [Fact]
    public void ReadsAnHourFieldLongerThanTwoDigits()
    {
        // A 100-hour file is absurd, but ffmpeg does not pad the hour field to
        // two digits, and the pattern used to insist on exactly two.
        Assert.Equal(360000.0, FfmpegProgress.PositionSeconds("time=100:00:00.00")!.Value, 3);
    }

    [Fact]
    public void ReadsFewerThanTwoDecimalPlaces()
    {
        Assert.Equal(7.4, FfmpegProgress.PositionSeconds("time=00:00:07.4")!.Value, 3);
        Assert.Equal(7.0, FfmpegProgress.PositionSeconds("time=00:00:07")!.Value, 3);
    }

    [Fact]
    public void TreatsTheNegativePositionBeforeTheFirstFrameAsZero()
    {
        // ffmpeg prints time=-00:00:00.50 while it is still filling the pipeline.
        // Dropping the sign would read that as half a second of real progress.
        Assert.Equal(0.0, FfmpegProgress.PositionSeconds("time=-00:00:00.50")!.Value, 3);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("frame=  181 fps=0.0 q=-1.0 size=7958KiB bitrate=8733.8kbits/s")]
    [InlineData("[h264 @ 000001] Invalid NAL unit size")]
    [InlineData("time=N/A")]
    public void ReturnsNullWhenTheLineCarriesNoPosition(string? line)
    {
        Assert.Null(FfmpegProgress.PositionSeconds(line));
    }

    [Fact]
    public void ScalesThePositionIntoAPercentage()
    {
        Assert.Equal(50.0, FfmpegProgress.Percent("time=00:00:05.00", 10, 0)!.Value, 3);
    }

    [Fact]
    public void CountsWhatEarlierFilesAlreadyFinished()
    {
        // Merging file 2 of 2: 10s done, 5s into a 20s whole.
        Assert.Equal(75.0, FfmpegProgress.Percent("time=00:00:05.00", 20, 10)!.Value, 3);
    }

    [Fact]
    public void NeverLeavesTheBarOutsideZeroToHundred()
    {
        // ffmpeg can report past the container duration on a file whose header
        // understates its length.
        Assert.Equal(100.0, FfmpegProgress.Percent("time=00:00:30.00", 10, 0)!.Value, 3);
        Assert.Equal(0.0, FfmpegProgress.Percent("time=-00:00:01.00", 10, 0)!.Value, 3);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    public void LeavesTheBarAloneWithoutALengthToScaleAgainst(double totalSeconds)
    {
        // An unreadable header gives a duration of 0; the bar should stay put
        // rather than jump to 100%.
        Assert.Null(FfmpegProgress.Percent("time=00:00:05.00", totalSeconds, 0));
    }

    [Fact]
    public void LeavesTheBarAloneWhenTheLineCarriesNoPosition()
    {
        Assert.Null(FfmpegProgress.Percent("Press [q] to stop", 10, 0));
    }

    [Theory]
    [InlineData("out_time_ms=0", 0.0)]
    [InlineData("out_time_ms=7460000", 7.46)]
    [InlineData("out_time_ms=3723500000", 3723.5)]
    [InlineData("out_time_ms=-500000", 0.0)]
    public void ReadsProgressPipeMicroseconds(string line, double expected)
    {
        Assert.Equal(expected, FfmpegProgress.PipePositionSeconds(line)!.Value, 3);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("out_time_ms=N/A")]
    [InlineData("out_time=00:00:07.460000")]
    [InlineData("progress=continue")]
    public void IgnoresNonPositionProgressPipeLines(string? line)
    {
        Assert.Null(FfmpegProgress.PipePositionSeconds(line));
    }

    [Fact]
    public void ScalesProgressPipePositionIntoPercent()
    {
        Assert.Equal(75.0, FfmpegProgress.PipePercent("out_time_ms=5000000", 20, 10)!.Value, 3);
    }

    [Fact]
    public void PrependsNostatsAndProgressPipeOnce()
    {
        var added = FfmpegProgress.WithProgressPipe(new[] { "-i", "a.mp4", "b.mp4" });
        Assert.Equal(new[] { "-nostats", "-progress", "pipe:1", "-i", "a.mp4", "b.mp4" }, added);

        var already = FfmpegProgress.WithProgressPipe(added);
        Assert.Equal(added, already);
    }

    [Fact]
    public void BoundedLogBufferKeepsEverythingWithinLimit()
    {
        var buf = new BoundedLogBuffer(200);
        buf.AppendLine("ffmpeg version test");
        buf.AppendLine("real error");

        string text = buf.ToString();
        Assert.Contains("ffmpeg version test", text);
        Assert.Contains("real error", text);
        Assert.DoesNotContain("middle omitted", text);
    }

    [Fact]
    public void BoundedLogBufferKeepsBothHeadAndTailWhenOverflowed()
    {
        var buf = new BoundedLogBuffer(400);
        buf.AppendLine("ffmpeg version N-999999");
        for (int i = 0; i < 200; i++)
        {
            buf.AppendLine($"warning line {i:D4} padding text to fill the buffer");
        }
        buf.AppendLine("FATAL: disk full at the very end");

        string text = buf.ToString();
        Assert.Contains("ffmpeg version N-999999", text);
        Assert.Contains("middle omitted", text);
        Assert.Contains("FATAL: disk full at the very end", text);
        Assert.True(text.Length <= 500, $"Expected bounded output, got {text.Length} chars");
    }
}
