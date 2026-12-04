using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;

namespace GwsBusinessSuite.Tests;

// F-433 embed view (03-12-26): every address WikiEmbedResolver frames must be allowed by the CSP
// frame-src it publishes (before this, the CSP allowed none of them and every embed was blocked).
public sealed class WikiEmbedFrameSourceTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://vimeo.com/123456")]
    [InlineData("https://open.spotify.com/track/abc123")]
    [InlineData("https://www.figma.com/file/AbC123/My-design/")]
    [InlineData("https://codepen.io/someone/pen/xyz")]
    [InlineData("https://www.loom.com/share/abc123")]
    [InlineData("https://trello.com/b/AbC123/launch-plan")]
    public void EveryResolvedEmbed_ShouldBeAllowedByTheFrameSources(string url)
    {
        WikiEmbedResolver.TryResolve(url, out var embed, out _).Should().BeTrue();
        var origin = new Uri(embed).GetLeftPart(UriPartial.Authority);
        WikiEmbedResolver.FrameSources.Split(' ').Should().Contain(origin);
    }

    [Fact]
    public void AnUnknownAddress_ShouldNotBeFramed() =>
        WikiEmbedResolver.TryResolve("https://evil.example/page", out _, out _).Should().BeFalse();
}
