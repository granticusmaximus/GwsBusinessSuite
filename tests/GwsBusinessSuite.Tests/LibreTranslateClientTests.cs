using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// The World News machine translator (05-12-26, LibreTranslate on the AI droplet).
public sealed class LibreTranslateClientTests
{
    [Theory]
    [InlineData(null, null, "http://10.0.0.9:11434", "http://10.0.0.9:5000/")]
    [InlineData(null, "http://translator:5000", "http://10.0.0.9:11434", "http://translator:5000/")]
    [InlineData("off", null, "http://10.0.0.9:11434", null)]
    [InlineData(null, null, "http://localhost:11434", null)]
    [InlineData(null, null, "http://127.0.0.1:11434", null)]
    public void TheAddress_IsTheAiDropletsHostOnPort5000_UnlessSetOrOff(string? mode, string? url, string ollama, string? expected) =>
        LibreTranslateClient.ResolveBaseUrl(mode, url, ollama)?.AbsoluteUri.Should().Be(expected);

    [Fact]
    public void LocalSetups_HaveNoTranslator() =>
        LibreTranslateClient.ResolveBaseUrl(null, null, "http://localhost:11434").Should().BeNull();

    [Theory]
    [InlineData("Spanish", "es")]
    [InlineData("chinese", "zh")]
    [InlineData("Norwegian", "nb")]
    [InlineData("Klingon", null)]
    public void LanguageNames_MapToCodes_WithoutDependingOnTheCulture(string name, string? code) =>
        LibreTranslateClient.CodeFor(name).Should().Be(code);

    [Fact]
    public void Answers_AreRead()
    {
        LibreTranslateClient.ParseLanguageCodes("""[{"code":"en"},{"code":"zh-Hans"},{"code":"es"}]""")
            .Should().Contain(["en", "zh", "zh-Hans", "es"], "newer versions name Chinese zh-Hans");
        LibreTranslateClient.ParseTranslations("""{"translatedText":["Hello world","Floods"]}""").Should().Equal("Hello world", "Floods");
        LibreTranslateClient.ParseTranslations("""{"translatedText":"Hello"}""").Should().Equal("Hello");
    }
}
