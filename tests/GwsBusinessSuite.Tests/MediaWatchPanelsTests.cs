using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// The news merge phase 2 (10-12-26): Media Watch's tools are panels of World News's Watched tab,
// kept in the address, and its old page opens the Topics panel.
public sealed class MediaWatchPanelsTests
{
    private static string Web(string relative) => File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/", relative)));

    [Theory]
    [InlineData("topics", "topics")]
    [InlineData("Saved", "saved")]
    [InlineData(" trends ", "trends")]
    [InlineData("web", "web")]
    [InlineData("settings", "settings")]
    [InlineData("feed", "")]
    [InlineData(null, "")]
    public void Parse_ShouldKeepKnownPanels_AndOpenStoriesOtherwise(string? key, string expected) =>
        MediaWatchPanels.Parse(key).Should().Be(expected);

    [Fact]
    public void Url_ShouldCarryThePanel_OnlyOnTheWatchedTab()
    {
        WorldNewsBrowse.Url(new WorldNewsBrowseState(WorldNewsTab.Watched, Panel: MediaWatchPanels.Saved))
            .Should().Be("admin/world-news?view=watched&panel=saved");
        WorldNewsBrowse.Url(new WorldNewsBrowseState(WorldNewsTab.Watched)).Should().Be("admin/world-news?view=watched");
        WorldNewsBrowse.Url(new WorldNewsBrowseState(WorldNewsTab.Latest, Panel: MediaWatchPanels.Saved)).Should().NotContain("panel");
    }

    [Fact]
    public void OldMediaWatchAddress_ShouldOpenTheTopicsPanel_AndThePageIsGone()
    {
        var redirect = Web("Components/Pages/BusinessSuite/NewsIntelligenceRedirect.razor");
        redirect.Should().Contain("@page \"/admin/news-intelligence\"").And.Contain("Panel: MediaWatchPanels.Topics").And.Contain("replace: true");
        File.Exists(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/NewsIntelligence.razor"))).Should().BeFalse();
    }

    [Fact]
    public void WatchedTab_ShouldShowThePanels_AndArticlesOpenInThePagesReader()
    {
        var page = Web("Components/Pages/BusinessSuite/WorldNews.razor");
        page.Should().Contain("<MediaWatchPanel Panel=\"@_panel\"").And.Contain("MediaWatchPanels.All");
        var panel = Web("Components/MediaWatchPanel.razor");
        panel.Should().Contain("ReaderHost?.Open(item, false)").And.NotContain("<ArticleReaderModal");
        panel.Split('\n').Should().NotContain(line => line.StartsWith("@page"), "the panel is part of World News, not a page");
    }
}
