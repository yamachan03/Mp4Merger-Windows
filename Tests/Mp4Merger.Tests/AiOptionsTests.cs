using Mp4Merger.Core;

namespace Mp4Merger.Tests;

/// Resolution and AI mode normalization, migration from legacy combined values,
/// and scale filter selection for Real-ESRGAN rebuilds.
public class AiOptionsTests
{
    [Theory]
    [InlineData("AI_1x", "None", "Original", "Detail")]
    [InlineData("AI_4x", "None", "4x", "Detail")]
    [InlineData("AI_Anime", "None", "4x", "Smooth")]
    [InlineData("1080p", "Detail", "1080p", "Detail")]
    [InlineData("4K", "Smooth", "4K", "Smooth")]
    [InlineData("Original", "Detail", "Original", "Detail")]
    [InlineData("4x", "None", "Original", "None")]
    [InlineData("1080p", "None", "1080p", "None")]
    [InlineData(null, null, "Original", "None")]
    public void NormalizesAndMigratesResolutionAndAiMode(
        string? rawRes, string? rawAi, string expectedRes, string expectedAi)
    {
        var (res, ai) = UpscaleService.NormalizeOptions(rawRes, rawAi);
        Assert.Equal(expectedRes, res);
        Assert.Equal(expectedAi, ai);
    }

    [Theory]
    [InlineData("1080p", 1280, 720, "scale=-2:1080:flags=lanczos")]
    [InlineData("4K", 1920, 1080, "scale=-2:2160:flags=lanczos")]
    [InlineData("4x", 1280, 720, null)]
    [InlineData("Original", 1280, 720, "scale=1280:720:flags=lanczos")]
    [InlineData("Original", 0, 0, null)]
    public void BuildsExpectedScaleFilterAfter4xAiUpscale(
        string resolution, int srcWidth, int srcHeight, string? expected)
    {
        Assert.Equal(expected, UpscaleService.ScaleFilterFor(resolution, srcWidth, srcHeight));
    }

    [Fact]
    public void SelectsModelFromAiMode()
    {
        Assert.Equal("realesrgan-x4plus", UpscaleService.ModelForAiMode("Detail"));
        Assert.Equal("realesrgan-x4plus-anime", UpscaleService.ModelForAiMode("Smooth"));
        Assert.True(UpscaleService.IsAiEnabled("Detail"));
        Assert.True(UpscaleService.IsAiEnabled("Smooth"));
        Assert.False(UpscaleService.IsAiEnabled("None"));
    }

    // --- which frame rate rebuilds the video ---------------------------------

    // The bug: `r_frame_rate` is the lowest rate that can express every
    // timestamp, so on interlaced or telecined footage it is the FIELD rate --
    // twice the pictures there really are. Extraction writes one PNG per
    // picture, so rebuilding at the field rate played the video at exactly 2x:
    // it ended halfway through and the rest was black with the audio still
    // running (a camcorder .mpg: 59.94 against 29.97; found 2026-12-13).
    [Fact]
    public void TheRealPictureRateRebuildsNotTheFieldRate()
    {
        Assert.Equal("30000/1001", UpscaleService.RebuildFrameRate("30000/1001", "60000/1001"));
    }

    // Some streams report avg_frame_rate as 0/0, and then r_frame_rate is all
    // there is.
    [Theory]
    [InlineData("0/0")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("N/A")]
    public void WithNoAverageItFallsBackToTheBaseRate(string? average)
    {
        Assert.Equal("25", UpscaleService.RebuildFrameRate(average, "25"));
    }

    [Fact]
    public void WithNothingUsableItPicksThirty()
    {
        Assert.Equal("30", UpscaleService.RebuildFrameRate(null, null));
        Assert.Equal("30", UpscaleService.RebuildFrameRate("0/0", "N/A"));
    }

    [Theory]
    [InlineData("30000/1001", 29.97)]
    [InlineData("60000/1001", 59.94)]
    [InlineData("25/1", 25.0)]
    [InlineData("30", 30.0)]
    public void RatesAreReadAsFractionsOrPlainNumbers(string rate, double expected)
    {
        Assert.Equal(expected, UpscaleService.ParseFrameRate(rate), 2);
    }

    [Theory]
    [InlineData("0/0")]
    [InlineData("0/1")]
    [InlineData("1/0")]
    [InlineData("-30/1")]
    [InlineData("N/A")]
    [InlineData("")]
    [InlineData(null)]
    public void NonsenseRatesReadAsZero(string? rate)
    {
        Assert.Equal(0, UpscaleService.ParseFrameRate(rate));
    }

    // --- is the rebuilt video as long as what went in? ----------------------

    [Fact]
    public void ARebuiltVideoTheSameLengthPasses()
    {
        // Measured on the real pipeline after the fix: 10.077s out of 10.195s in.
        Assert.True(UpscaleService.LengthLooksRight(10.077, 10.195));
    }

    // What the bug produced: half the length, audio running on over black.
    [Fact]
    public void HalfLengthIsCaught()
    {
        Assert.False(UpscaleService.LengthLooksRight(5.04, 10.195));
        Assert.False(UpscaleService.LengthLooksRight(3720, 7440));
    }

    [Fact]
    public void NoVideoAtAllIsCaught()
        => Assert.False(UpscaleService.LengthLooksRight(0, 10.0));

    // Nothing to compare against must not fail a good run.
    [Fact]
    public void AnUnknownSourceLengthIsLetThrough()
        => Assert.True(UpscaleService.LengthLooksRight(10.0, 0));

    // A short clip needs the floor: 5% of 2 seconds is only 0.1s, which one
    // frame of slack can exceed on its own.
    [Fact]
    public void ShortClipsGetAFloorOfSlack()
    {
        Assert.True(UpscaleService.LengthLooksRight(2.3, 2.0));
        Assert.False(UpscaleService.LengthLooksRight(1.0, 2.0));
    }
}
