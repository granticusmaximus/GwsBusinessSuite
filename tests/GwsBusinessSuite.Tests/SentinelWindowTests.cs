using System.Reflection;
using FluentAssertions;
using GwsBusinessSuite.App;
using GwsBusinessSuite.Web.Components.Pages.BusinessSuite;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;

namespace GwsBusinessSuite.Tests;

public sealed class SentinelWindowTests
{
    [Theory]
    [InlineData("/admin", (int)SentinelWindowDestination.Workspace)]
    [InlineData("/admin/sentinel?page=123", (int)SentinelWindowDestination.Workspace)]
    [InlineData("/admin/wiki?database=123", (int)SentinelWindowDestination.Workspace)]
    [InlineData("/admin/sentinel/window?page=123", (int)SentinelWindowDestination.Allow)]
    [InlineData("/admin/sentinel/present/123", (int)SentinelWindowDestination.Allow)]
    [InlineData("/admin/login", (int)SentinelWindowDestination.Allow)]
    [InlineData("/auth/login", (int)SentinelWindowDestination.Allow)]
    [InlineData("/admin/login/mfa", (int)SentinelWindowDestination.External)]
    [InlineData("/auth/touchid/web-login", (int)SentinelWindowDestination.Allow)]
    [InlineData("/auth/passkey/login", (int)SentinelWindowDestination.Allow)]
    [InlineData("/auth/mac-approval/start", (int)SentinelWindowDestination.External)]
    [InlineData("/admin/osint", (int)SentinelWindowDestination.External)]
    [InlineData("/admin/sentinel/window-other", (int)SentinelWindowDestination.External)]
    public void Navigation_StaysInSentinel_AndAllowsSignIn(string path, int expected)
    {
        SentinelWindowNavigation.Classify(new Uri("https://example.test" + path))
            .Should().Be((SentinelWindowDestination)expected);
    }

    [Theory]
    [InlineData(null, "https://example.test/admin/sentinel/window")]
    [InlineData("?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff", "https://example.test/admin/sentinel/window?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff")]
    [InlineData("?database=6f9619ff-8b86-d011-b42d-00cf4fc964ff&row=6f9619ff-8b86-d011-b42d-00cf4fc964fe", "https://example.test/admin/sentinel/window?database=6f9619ff-8b86-d011-b42d-00cf4fc964ff&row=6f9619ff-8b86-d011-b42d-00cf4fc964fe")]
    [InlineData("?page=not-a-guid&next=https://evil.test", "https://example.test/admin/sentinel/window")]
    public void WindowUrl_KeepsOnlyThePageOrDatabaseToOpen(string? query, string expected)
    {
        SentinelWindowNavigation.WindowUrl("https://example.test/", query).Should().Be(expected);
    }

    [Fact]
    public void Scene_IsTheMainWindow_OnlyWhenNoneIsOpenAndItWasntSavedAsSentinel()
    {
        var sentinel = new Dictionary<string, string?> { [SentinelWindowNavigation.KindKey] = SentinelWindowNavigation.SentinelKind };

        SentinelWindowNavigation.IsSentinelScene(null, mainWindowOpen: false).Should().BeFalse("the first window is the app");
        SentinelWindowNavigation.IsSentinelScene(new Dictionary<string, string?>(), mainWindowOpen: false).Should().BeFalse();
        SentinelWindowNavigation.IsSentinelScene(null, mainWindowOpen: true)
            .Should().BeTrue("a second main window would share the toolbar and menu callbacks");
        SentinelWindowNavigation.IsSentinelScene(sentinel, mainWindowOpen: false)
            .Should().BeTrue("a restored Sentinel window comes back as Sentinel even if it is restored first");
    }

    [Theory]
    [InlineData("sentinel", "Sentinel", "/admin/sentinel/window")]
    [InlineData("kanban", "Kanban", "/admin/boards")]
    [InlineData("overwatch", "Overwatch", "/admin/osint")]
    [InlineData("world-news", "World News", "/admin/world-news")]
    [InlineData("threat-intel", "Threat Intelligence", "/admin/threat-intel")]
    public void WorkspaceIdentity_DrivesSceneAndStandaloneDestination(string key, string title, string path)
    {
        var kind = MacWorkspaceNavigation.FromBundleId("net.gwsapp.businesssuite.workspace." + key);
        kind.Should().NotBeNull();
        MacWorkspaceNavigation.SceneKind(new Dictionary<string, string?>
        {
            [SentinelWindowNavigation.KindKey] = key
        }, false).Should().Be(kind);
        MacWorkspaceNavigation.Title(kind!.Value).Should().Be(title);
        MacWorkspaceNavigation.StartUrl("https://example.test", kind.Value, null)
            .Should().Be("https://example.test" + path);
    }

    [Fact]
    public void WorkspaceRestoration_RejectsUntrustedOrLoginLocations()
    {
        const string origin = "https://example.test";
        const string fallback = "https://example.test/admin/boards";
        foreach (var location in new[] {
            "https://evil.test/admin/boards", "https://example.test.evil.test/admin/boards",
            "https://example.test/admin/login?ReturnUrl=/admin/boards",
            "https://example.test/auth/mac-approval/secret", "http://example.test/admin/boards"
        })
        {
            MacWorkspaceNavigation.StartUrl(origin, MacWorkspaceKind.Kanban, location).Should().Be(fallback);
            MacWorkspaceNavigation.SafeLocation(origin, MacWorkspaceKind.Kanban, location).Should().BeNull();
        }

        MacWorkspaceNavigation.StartUrl(origin, MacWorkspaceKind.Kanban, "https://example.test/admin/boards/123?view=mine")
            .Should().Be("https://example.test/admin/boards/123?view=mine");
        MacWorkspaceNavigation.StartUrl(origin, MacWorkspaceKind.Sentinel,
                "https://example.test/admin/sentinel/window?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff&next=https://evil.test")
            .Should().Be("https://example.test/admin/sentinel/window?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff");
    }

    [Fact]
    public void WorkspaceIdentity_UnknownValuesCannotSelectAStandaloneOrRestoredWorkspace()
    {
        MacWorkspaceNavigation.FromBundleId("net.gwsapp.businesssuite").Should().BeNull();
        MacWorkspaceNavigation.FromBundleId("net.gwsapp.businesssuite.workspace.other").Should().BeNull();
        MacWorkspaceNavigation.SceneKind(new Dictionary<string, string?>
        {
            [SentinelWindowNavigation.KindKey] = "unknown"
        }, false).Should().BeNull();
        MacWorkspaceNavigation.SceneKind(null, true).Should().Be(MacWorkspaceKind.Sentinel);
    }

    [Theory]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/sentinel/window", true)]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/sentinel/present/6f9619ff-8b86-d011-b42d-00cf4fc964ff", true)]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/boards", false)]
    [InlineData((int)MacWorkspaceKind.Kanban, "/admin/boards/123", true)]
    [InlineData((int)MacWorkspaceKind.Kanban, "/admin/boards-other", false)]
    [InlineData((int)MacWorkspaceKind.Kanban, "/admin/world-news", false)]
    [InlineData((int)MacWorkspaceKind.Overwatch, "/admin/osint/camera-sources", true)]
    [InlineData((int)MacWorkspaceKind.Overwatch, "/admin/world-news", false)]
    [InlineData((int)MacWorkspaceKind.WorldNews, "/admin/world-news/search", true)]
    [InlineData((int)MacWorkspaceKind.WorldNews, "/admin/osint", false)]
    public void StandaloneWorkspace_AllowsOnlyItsOwnRoutes(int kindValue, string path, bool allowed)
    {
        var kind = (MacWorkspaceKind)kindValue;
        MacWorkspaceNavigation.IsWorkspacePath(kind, path).Should().Be(allowed);
        MacWorkspaceNavigation.SafeLocation("https://example.test", kind, "https://example.test" + path)
            .Should().Match(value => allowed || value == null);
    }

    [Fact]
    public void StandaloneWorkspace_RestorationCannotChangeItsKind()
    {
        var saved = new Dictionary<string, string?> { [SentinelWindowNavigation.KindKey] = "world-news" };
        MacWorkspaceNavigation.EffectiveSceneKind(MacWorkspaceKind.Kanban, saved, true)
            .Should().Be(MacWorkspaceKind.Kanban);
        MacWorkspaceNavigation.EffectiveSceneKind(null, saved, false)
            .Should().Be(MacWorkspaceKind.WorldNews);
    }

    [Theory]
    [InlineData("https://example.test/admin", "https://example.test/admin/boards", true)]
    [InlineData("https://example.test/admin/", "https://example.test/admin", false)]
    [InlineData("https://example.test/admin/boards", "https://example.test/admin/boards", false)]
    [InlineData("https://evil.test/admin", "https://example.test/admin/boards", false)]
    public void TouchIdReturn_OnlyRedirectsTheSameOriginDashboard(string location, string destination, bool expected)
    {
        MacWorkspaceNavigation.ShouldReturnAfterSignIn("https://example.test", new Uri(location), new Uri(destination))
            .Should().Be(expected);
    }

    [Fact]
    public void WindowRoute_UsesTheExistingAuthorizedSentinelEditor()
    {
        typeof(Wiki).GetCustomAttributes<RouteAttribute>()
            .Select(attribute => attribute.Template)
            .Should().Contain("/admin/sentinel/window");
        typeof(Wiki).GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be("ContentAccess");
    }
}
