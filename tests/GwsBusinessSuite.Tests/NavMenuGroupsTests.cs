using System.Text.RegularExpressions;
using FluentAssertions;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Web.Services;

namespace GwsBusinessSuite.Tests;

// The workspace rail (shell redesign R1): which workspace each admin route shows on load.
public class NavMenuGroupsTests
{
    private static string NavMenuSource => File.ReadAllText(Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/Components/Layout/NavMenu.razor")));

    public static IEnumerable<object[]> KnownRoutesByWorkspace =>
    [
        // Content
        ["admin/article-editor", "content"],
        ["admin/content-studio", "content"],
        ["admin/content-studio/draft", "content"],
        ["admin/content-calendar", "content"],
        ["admin/seo-audit", "content"],
        ["admin/localization", "content"],
        ["admin/app-generation", "content"],
        ["admin/app-generation-queue", "content"],
        ["admin/media", "content"],
        ["admin/pages", "content"],
        ["admin/pages/all", "content"],
        ["admin/appearance/menus", "content"],
        ["admin/appearance/header-footer", "content"],
        ["admin/appearance/customize", "content"],
        ["admin/podcasts", "content"],
        ["admin/live-show", "content"],
        ["admin/live-show-recordings", "content"],
        ["admin/comments", "content"],
        ["admin/cms-knowledge", "content"],
        ["admin/form-submissions", "content"],
        ["admin/article-refresh", "content"],
        // Growth & Monetization folded into Publishing (28-11-26).
        ["admin/growth", "content"],
        ["admin/cj-ads", "content"],
        ["admin/affiliate-suggestions", "content"],
        ["admin/affiliate-analytics", "content"],

        // Business (key "relationships")
        ["admin/crm", "relationships"],
        ["admin/crm/contacts/7a1b", "relationships"],
        ["admin/deal-scoring", "relationships"],
        ["admin/billing", "relationships"],
        ["admin/time", "relationships"],
        ["admin/support", "relationships"],
        ["admin/scheduling", "relationships"],
        ["admin/email-campaigns", "relationships"],
        ["admin/email-campaigns/alerts", "relationships"],
        ["admin/client-impact", "relationships"],
        ["admin/cash-flow", "relationships"],
        ["admin/business-intelligence", "relationships"],

        // Home: the dashboard, Community, and routes no workspace claims (Settings has its own rail button).
        ["admin", "home"],
        ["admin/community", "home"],
        ["admin/mail", "home"],
        ["admin/shared-boards", "home"],
        ["admin/community/activity", "home"],
        ["admin/community/messages", "home"],
        ["admin/community/departments", "home"],
        ["admin/community/profile/jdoe", "home"],
        ["admin/settings", "home"],
        ["admin/account/touch-id", "home"],
        ["admin/mission-control", "home"],
        ["admin/my-day", "home"],
        ["admin/loose-ends", "home"],
        ["admin/sentinelgpt/activity", "home"],
        ["admin/ai-health", "home"],
        ["admin/rewire", "home"],
        ["admin/rewire/journal", "home"],

        // Work (key "knowledge") - admin/wiki has no sidebar link of its own (Wiki.razor also routes at admin/sentinel).
        ["admin/sentinel", "knowledge"],
        ["admin/sentinel/present", "knowledge"],
        ["admin/wiki", "knowledge"],
        ["admin/mind-maps", "knowledge"],

        // Intelligence
        ["admin/news-intelligence", "intelligence"],
        ["admin/government-intelligence", "intelligence"],
        ["admin/osint", "intelligence"],
        ["admin/osint/directions", "intelligence"],
        ["admin/threat-intel", "intelligence"],
        ["admin/world-news", "intelligence"],

        // Platform
        ["admin/automation", "platform"],
        ["admin/automation/credentials", "platform"],
        ["admin/automation/help", "platform"],
        ["admin/docker-health", "platform"],
        ["admin/dev-tools", "platform"],
        ["admin/security-audit", "platform"],
        ["admin/privacy-operations", "platform"],
        ["admin/logs", "platform"],
        ["admin/users", "platform"],
    ];

    [Theory]
    [MemberData(nameof(KnownRoutesByWorkspace))]
    public void WorkspaceFor_ShouldPickItsWorkspace_ForEveryKnownAdminRoute(string route, string expected) =>
        NavMenuGroups.WorkspaceFor(route).Key.Should().Be(expected);

    [Theory]
    [InlineData("ADMIN/CRM", "relationships")]
    [InlineData("admin/sentinelgpt/activity", "home")]
    [InlineData("/admin/osint?camera=12", "intelligence")]
    [InlineData("admin/not-a-page", "home")]
    [InlineData("", "home")]
    public void WorkspaceFor_ShouldIgnoreCaseAndLeadingSlash_AndFallBackToHome(string route, string expected) =>
        NavMenuGroups.WorkspaceFor(route).Key.Should().Be(expected);

    [Fact]
    public void Workspaces_ShouldHaveUniqueKeys_AndOnlyHomeAndContentOpenToEveryRole()
    {
        NavMenuGroups.Workspaces.Select(workspace => workspace.Key).Should().OnlyHaveUniqueItems();
        NavMenuGroups.Workspaces.Where(workspace => !workspace.AdminOnly).Select(workspace => workspace.Key)
            .Should().Equal("home", "content");
        NavMenuGroups.Workspaces[0].Should().BeSameAs(NavMenuGroups.Home);
    }

    // 28-11-26 (Grant): six workspaces, ordered by use; the keys app.js and saved state use are unchanged.
    [Fact]
    public void Workspaces_ShouldBeTheSixApproved_InOrderOfUse() =>
        NavMenuGroups.Workspaces.Select(workspace => (workspace.Key, workspace.Label)).Should().Equal(
            ("home", "Home"), ("knowledge", "Work"), ("intelligence", "Intelligence"),
            ("content", "Publishing"), ("relationships", "Business"), ("platform", "Platform"));

    // Every link in a workspace's sub-nav section must belong to that workspace, or opening the
    // page would show a different workspace than the one the link was clicked in.
    [Fact]
    public void NavMenu_ShouldListEachLink_InTheWorkspaceItsRouteOpens()
    {
        var source = NavMenuSource;
        var sections = Regex.Matches(source, @"<section class=""gws-workspace"" id=""gws-ws-(?<key>[a-z]+)"".*?</section>", RegexOptions.Singleline);
        sections.Select(match => match.Groups["key"].Value).Should().Equal(NavMenuGroups.Workspaces.Select(workspace => workspace.Key));

        var links = 0;
        foreach (Match section in sections)
        {
            foreach (Match href in Regex.Matches(section.Value, @"href=""(?<href>[^""]+)"""))
            {
                var route = Resolve(href.Groups["href"].Value);
                NavMenuGroups.WorkspaceFor(route).Key.Should().Be(section.Groups["key"].Value, $"'{route}' is listed there");
                links++;
            }
        }

        links.Should().BeGreaterThan(30);
    }

    // "@AdminApps.Crm.Href" or "@AdminApps.Crm.HrefFor(_audience)" -> "admin/crm" (every tab of an
    // app is in one workspace; AdminAppsTests checks that).
    private static string Resolve(string href)
    {
        var app = Regex.Match(href, @"^@AdminApps\.(?<name>\w+)\.(Href|HrefFor\(\w+\))$");
        if (!app.Success) return href;
        var field = typeof(AdminApps).GetField(app.Groups["name"].Value);
        field.Should().NotBeNull(href);
        return ((AdminApp)field!.GetValue(null)!).Href;
    }
}

// The merged admin apps: one sidebar entry each, a tab per page.
public class AdminAppsTests
{
    private static NavAudience As(string role, bool nativeApp = false, params string[] hidden) => new(role, nativeApp, hidden);

    [Theory]
    [InlineData("admin/app-generation-queue", "Pages")]
    [InlineData("admin/deal-scoring?x=1", "Clients")]
    [InlineData("admin/crm/contacts/7a1b", "Clients")]
    [InlineData("admin/community/profile/jdoe", "Community")]
    [InlineData("Admin/Appearance/Menus/", "Site design")]
    [InlineData("admin/affiliate-analytics#top", "Affiliate")]
    [InlineData("admin", "Home")]
    [InlineData("admin/loose-ends", "Home")]
    [InlineData("admin/ai-health", "SentinelGPT activity")]
    [InlineData("admin/government-intelligence", "News")]
    [InlineData("admin/world-news/briefing", "News")]
    [InlineData("admin/content-studio", "Posts")]
    [InlineData("admin/form-submissions", "Inbox")]
    [InlineData("admin/cash-flow", "Money")]
    [InlineData("admin/docker-health", "Health")]
    [InlineData("admin/users", "Trust & access")]
    public void Contains_ShouldClaimEveryTabsPage_ForExactlyOneApp(string path, string expected) =>
        AdminApps.All.Where(app => app.Contains(path)).Select(app => app.Label).Should().Equal(expected);

    [Theory]
    [InlineData("admin/crm-import")]
    [InlineData("admin/app-generation-queue-old")]
    [InlineData("admin/settings")]
    [InlineData("admin/sentinel")]
    public void Contains_ShouldNotClaimLookalikePaths_OrHomesChildren(string path) =>
        AdminApps.All.Should().NotContain(app => app.Contains(path));

    // The tab strip shows on a tab's own page only; a page under one (a contact) keeps its own header.
    [Theory]
    [InlineData("admin/crm", "Clients")]
    [InlineData("/admin/logs?level=error", "Health")]
    [InlineData("admin", "Home")]
    [InlineData("admin/crm/contacts/7a1b", null)]
    [InlineData("admin/world-news/brief", null)]
    [InlineData("admin/world-news/briefing", "News")]
    public void ForTabPage_ShouldMatchOnlyATabsOwnPage(string path, string? expected) =>
        AdminApps.ForTabPage(path)?.Label.Should().Be(expected);

    [Fact]
    public void Tabs_ShouldFollowRoleMacAppAndHiddenFeatures()
    {
        AdminApps.News.HrefFor(As(AppRoles.Admin)).Should().Be("admin/world-news/briefing");
        AdminApps.Community.TabsFor(As(AppRoles.Author)).Select(tab => tab.Label).Should().Equal("Directory", "Activity", "Messages");
        AdminApps.Community.TabsFor(As(AppRoles.Admin)).Should().HaveCount(4);
        AdminApps.Pages.TabsFor(As(AppRoles.Author)).Select(tab => tab.Href).Should().Equal("admin/app-generation");
        AdminApps.Pages.HrefFor(As(AppRoles.Author)).Should().Be("admin/app-generation", "an author can't open Pages itself");
        AdminApps.Posts.TabsFor(As(AppRoles.Admin)).Select(tab => tab.Label).Should().Equal("All posts", "Calendar", "Refresh");
        AdminApps.Posts.TabsFor(As(AppRoles.Admin, nativeApp: true)).Select(tab => tab.Label).Should().Contain("AI studio");
        AdminApps.Inbox.TabsFor(As(AppRoles.Contributor, false, "comments")).Select(tab => tab.Label).Should().Equal("Form submissions");
        AdminApps.Money.HrefFor(As(AppRoles.Admin, false, "billing")).Should().BeNull("the whole app is hidden in Settings");
        AdminApps.Home.TabsFor(As(AppRoles.Contributor)).Select(tab => tab.Label).Should().Equal("Overview");
        AdminApps.All.SelectMany(app => app.Tabs).Select(tab => tab.Href).Should().OnlyHaveUniqueItems();
    }

    // Every app's tabs open in one workspace, so its sidebar entry has one home.
    [Fact]
    public void EachApp_ShouldLiveInOneWorkspace() =>
        AdminApps.All.Should().OnlyContain(app => app.Tabs.Select(tab => NavMenuGroups.WorkspaceFor(tab.Href).Key).Distinct().Count() == 1);

    // A tab must never offer a page that refuses the person: its access is the page's own policy.
    [Fact]
    public void EachTab_ShouldMatchItsPagesAuthorizePolicy()
    {
        var pages = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/Components"));
        var policies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(pages, "*.razor", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var policy = Regex.Match(text, @"\[Authorize\(Policy = ""(?<policy>\w+)""\)\]").Groups["policy"].Value;
            foreach (Match route in Regex.Matches(text, @"@page ""/(?<route>admin[^""{]*)"""))
                policies[route.Groups["route"].Value.TrimEnd('/')] = policy;
        }
        foreach (var tab in AdminApps.All.SelectMany(app => app.Tabs))
        {
            policies.Should().ContainKey(tab.Href, $"{tab.Label} is a page");
            if (policies[tab.Href] == "IntelligenceAccess")
            {
                tab.Access.Should().BeOneOf([AdminTabAccess.Intelligence, AdminTabAccess.Admin], $"{tab.Href} is IntelligenceAccess");
                continue;
            }
            var expected = policies[tab.Href] switch
            {
                "AdminOnly" => AdminTabAccess.Admin,
                "ContributorAccess" => AdminTabAccess.Contributor,
                "ContentAccess" or "NativeContentStudioAccess" => AdminTabAccess.Content,
                _ => AdminTabAccess.Everyone
            };
            // A tab may be stricter than its page (Civic is open to every role but sits in the admins'
            // Intelligence workspace), never looser.
            var valid = Enumerable.Range((int)expected, (int)AdminTabAccess.Admin - (int)expected + 1)
                .Cast<AdminTabAccess>()
                .Where(access => access != AdminTabAccess.Intelligence);
            tab.Access.Should().BeOneOf(valid, $"{tab.Href} is {policies[tab.Href]}");
            if (policies[tab.Href] == "NativeContentStudioAccess") tab.NativeAppOnly.Should().BeTrue(tab.Href);
        }
    }

    [Fact]
    public void IntelligenceRole_ShouldOnlySeeWorldNewsTab()
    {
        var audience = As(AppRoles.Intelligence);
        AdminApps.News.HrefFor(audience).Should().Be("admin/world-news");
        AdminApps.News.TabsFor(audience).Select(tab => tab.Label).Should().Equal("World");
        AdminApps.All.Where(app => app != AdminApps.News)
            .SelectMany(app => app.TabsFor(audience))
            .Should().BeEmpty();
    }
}
