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
}
