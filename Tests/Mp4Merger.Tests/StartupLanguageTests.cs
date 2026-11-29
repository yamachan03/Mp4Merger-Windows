using Mp4Merger.Core;

namespace Mp4Merger.Tests;

/// Which language the very first window opens in.
///
/// `WelcomeWindow` is the one screen with no stored setting to go by, so it
/// follows Windows' own display language. It used to always start in Japanese,
/// which left an English speaker a window written entirely in Japanese with
/// nothing but the word "English" in a combo box to go by (2026-11-29).
public class StartupLanguageTests
{
    [Theory]
    [InlineData("ja")]
    [InlineData("JA")]
    public void AJapaneseDesktopOpensInJapanese(string culture)
        => Assert.Equal("ja", Localizer.LanguageForCulture(culture));

    // Only two languages exist, so everything else gets English rather than
    // falling back to Japanese.
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("zh")]
    [InlineData("")]
    [InlineData(null)]
    public void EverythingElseOpensInEnglish(string? culture)
        => Assert.Equal("en", Localizer.LanguageForCulture(culture));

    // Whatever it picks has to be a language the dictionaries actually have.
    [Fact]
    public void ThePickedLanguageHasRealText()
    {
        foreach (string culture in new[] { "ja", "en", "de" })
        {
            string lang = Localizer.LanguageForCulture(culture);
            Assert.NotEqual("AppTitle", Localizer.Get("AppTitle", lang));
            Assert.NotEqual("MergeFiles", Localizer.Get("MergeFiles", lang));
        }
    }

    [Theory]
    [InlineData("ja", "ja", "ja")]
    [InlineData("ja", "en", "ja")]
    [InlineData("en", "ja", "ja")]
    [InlineData("de", "JA", "ja")]
    [InlineData("en", "en", "en")]
    [InlineData("de", "de", "en")]
    [InlineData(null, "ja", "ja")]
    [InlineData(null, null, "en")]
    public void PicksJapaneseIfEitherDisplayOrFormatIsJapanese(
        string? uiCulture, string? formatCulture, string expected)
        => Assert.Equal(expected, Localizer.LanguageForEnvironment(uiCulture, formatCulture));
}
