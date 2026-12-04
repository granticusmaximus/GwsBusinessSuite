using FluentAssertions;
using GwsBusinessSuite.App;
using GwsBusinessSuite.Web.Services;

namespace GwsBusinessSuite.Tests;

public class PortalNavigationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/admin")]
    [InlineData("//example.com/admin")]
    [InlineData("/\\example.com/admin")]
    [InlineData("/__not-found")]
    [InlineData("/__NOT-FOUND")]
    [InlineData("/__not-found?ReturnUrl=%2Fadmin%2Fsentinel")]
    public void ResolvePostLoginPath_ShouldDefaultToDashboard_WhenReturnPathIsMissingOrUnsafe(string? returnUrl)
    {
        PortalNavigation.ResolvePostLoginPath(returnUrl).Should().Be("/admin");
    }

    [Theory]
    [InlineData("/admin")]
    [InlineData("/admin/content-studio")]
    [InlineData("/admin/article-editor?status=draft")]
    public void ResolvePostLoginPath_ShouldPreserveSafePortalReturnPath(string returnUrl)
    {
        PortalNavigation.ResolvePostLoginPath(returnUrl).Should().Be(returnUrl);
    }

    [Theory]
    [InlineData("sentinel", (int)MacWorkspaceKind.Sentinel, "/admin/sentinel/window")]
    [InlineData("kanban", (int)MacWorkspaceKind.Kanban, "/admin/boards")]
    [InlineData("overwatch", (int)MacWorkspaceKind.Overwatch, "/admin/osint")]
    [InlineData("world-news", (int)MacWorkspaceKind.WorldNews, "/admin/world-news")]
    public void StandaloneSignInFallback_GoesDirectlyToTheHomeTheMacAllows(string workspace, int kind, string home)
    {
        const string origin = "https://gws.test";
        foreach (var returnUrl in new[] { null, "", "/", "/admin", "/admin/login", "/admin/settings", "//elsewhere.test" })
        {
            var redirect = PortalNavigation.ResolvePostLoginPath(returnUrl, workspace);
            redirect.Should().Be(home);
            MacWorkspaceNavigation.ClassifyStandalone(origin, (MacWorkspaceKind)kind, new Uri(origin + redirect))
                .Should().Be(StandaloneNavigationDestination.Allow);
        }
    }

    [Theory]
    [InlineData("kanban", "/admin/shared-boards?view=mine#boards", "/admin/shared-boards?view=mine#boards")]
    [InlineData("sentinel", "/admin/wiki?page=example#editor", "/admin/sentinel/window?page=example#editor")]
    [InlineData("overwatch", "/admin/osint/directions?area=local", "/admin/osint/directions?area=local")]
    [InlineData("overwatch", "/admin/osint/%2e%2e/boards", "/admin/osint")]
    [InlineData("world-news", "/admin/boards", "/admin/world-news")]
    public void StandaloneSignIn_PreservesWorkspaceDeepLinksAndRejectsOtherWorkspaces(
        string workspace, string returnUrl, string expected)
    {
        PortalNavigation.ResolvePostLoginPath(returnUrl, workspace).Should().Be(expected);
    }
}
