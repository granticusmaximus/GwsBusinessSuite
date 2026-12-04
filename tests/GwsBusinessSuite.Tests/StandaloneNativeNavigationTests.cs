using FluentAssertions;
using GwsBusinessSuite.App;

namespace GwsBusinessSuite.Tests;

public sealed class StandaloneNativeNavigationTests
{
    private const string Origin = "https://example.test:5443";
    private const string PageId = "6f9619ff-8b86-d011-b42d-00cf4fc964ff";

    [Theory]
    [InlineData("/admin/", (int)StandaloneNavigationDestination.Home)]
    [InlineData("/", (int)StandaloneNavigationDestination.Home)]
    [InlineData("/?returnUrl=%2F", (int)StandaloneNavigationDestination.Home)]
    [InlineData("/admin/wiki?page=" + PageId, (int)StandaloneNavigationDestination.SentinelEditor)]
    [InlineData("/admin/login", (int)StandaloneNavigationDestination.Allow)]
    [InlineData("/admin/login/mfa/setup", (int)StandaloneNavigationDestination.Block)]
    [InlineData("/auth/device-login/web", (int)StandaloneNavigationDestination.Allow)]
    [InlineData("/auth/touchid/web-login", (int)StandaloneNavigationDestination.Block)]
    [InlineData("/auth/logout", (int)StandaloneNavigationDestination.Allow)]
    [InlineData("/auth/google/connect", (int)StandaloneNavigationDestination.Block)]
    [InlineData("/admin/boards", (int)StandaloneNavigationDestination.Block)]
    [InlineData("/admin/api/overwatch/incident-report?capture=" + PageId, (int)StandaloneNavigationDestination.Block)]
    [InlineData("/admin/sentinel/files/" + PageId, (int)StandaloneNavigationDestination.Allow)]
    public void Sentinel_DispatchesNativeMainFrameRequests(string path, int expected) =>
        MacWorkspaceNavigation.ClassifyStandalone(Origin, MacWorkspaceKind.Sentinel, new Uri(Origin + path))
            .Should().Be((StandaloneNavigationDestination)expected);

    [Theory]
    [InlineData("https://external.test/story", (int)StandaloneNavigationDestination.External)]
    [InlineData("https://example.test/admin/boards", (int)StandaloneNavigationDestination.External)]
    [InlineData("mailto:someone@example.test", (int)StandaloneNavigationDestination.External)]
    [InlineData("gwssuite://sentinelgpt", (int)StandaloneNavigationDestination.Block)]
    [InlineData("gws-workspace-overwatch://open", (int)StandaloneNavigationDestination.Block)]
    [InlineData("file:///tmp/document.pdf", (int)StandaloneNavigationDestination.Block)]
    public void RouteGuard_UsesTheSystemBrowserOnlyForExternalLinks(string url, int expected) =>
        MacWorkspaceNavigation.ClassifyStandalone(Origin, MacWorkspaceKind.Kanban, new Uri(url))
            .Should().Be((StandaloneNavigationDestination)expected);

    [Theory]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/sentinel/pages/" + PageId + "/export.pdf?subpages=true", true)]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/sentinel/databases/" + PageId + "/export.csv", true)]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/sentinel/window", false)]
    [InlineData((int)MacWorkspaceKind.Overwatch, "/admin/api/overwatch/incident-report?capture=" + PageId, true)]
    [InlineData((int)MacWorkspaceKind.Overwatch, "/admin/world-news/events/story/document.pdf", false)]
    [InlineData((int)MacWorkspaceKind.WorldNews, "/admin/world-news/events/story/dossier.pdf", true)]
    [InlineData((int)MacWorkspaceKind.Kanban, "/admin/shared-boards", false)]
    public void DownloadPolicy_OnlyAllowsThisAppsOwnFileEndpoints(int kindValue, string path, bool expected)
    {
        var kind = (MacWorkspaceKind)kindValue;
        MacWorkspaceNavigation.CanDownload(Origin, kind, new Uri(Origin + path)).Should().Be(expected);
        MacWorkspaceNavigation.CanDownload(Origin, kind, new Uri("https://external.test" + path)).Should().BeFalse();
    }

    [Fact]
    public void Restore_PreservesThePresentationAndSharedBoardLocations()
    {
        var presentation = Origin + "/admin/sentinel/present/" + PageId + "#slide-2";
        MacWorkspaceNavigation.StartUrl(Origin, MacWorkspaceKind.Sentinel, presentation).Should().Be(presentation);
        MacWorkspaceNavigation.StartUrl(Origin, MacWorkspaceKind.Kanban, Origin + "/admin/shared-boards")
            .Should().Be(Origin + "/admin/shared-boards");
        MacWorkspaceNavigation.StartUrl(Origin, MacWorkspaceKind.Sentinel, Origin + "/admin/sentinel/files/" + PageId)
            .Should().Be(Origin + "/admin/sentinel/window");
    }
}
