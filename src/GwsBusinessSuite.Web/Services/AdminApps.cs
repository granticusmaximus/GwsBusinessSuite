using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Web.Services;

// Who may see a tab: the page's own policy (Program.cs), so the tab and the page agree.
public enum AdminTabAccess
{
    Everyone,     // PortalAccess
    Content,      // ContentAccess: Admin, Author, Contributor
    Contributor,  // ContributorAccess: Admin, Contributor
    Intelligence, // IntelligenceAccess: Admin, Intelligence
    Admin         // AdminOnly
}

// One page of a merged app. Feature: the Settings > Navigation switch that hides it (AdminFeatures).
// NativeAppOnly: the Mac app's own pages (Content Studio). Exact: the tab claims only its own address,
// not the pages under it (Home's Overview is "admin", the parent of every admin page).
public sealed record AdminAppTab(string Href, string Label, string Description, string Icon,
    AdminTabAccess Access = AdminTabAccess.Everyone, string? Feature = null, bool NativeAppOnly = false, bool Exact = false);

// Who's looking: their role, whether this is the Mac app, and the features Settings hides.
public sealed record NavAudience(string Role, bool NativeApp, IReadOnlyCollection<string> HiddenFeatures)
{
    public bool Sees(AdminAppTab tab) =>
        tab.Access switch
        {
            AdminTabAccess.Admin => Role == AppRoles.Admin,
            AdminTabAccess.Intelligence => Role is AppRoles.Admin or AppRoles.Intelligence,
            AdminTabAccess.Contributor => Role is AppRoles.Admin or AppRoles.Contributor,
            AdminTabAccess.Content => Role is AppRoles.Admin or AppRoles.Author or AppRoles.Contributor,
            _ => AppRoles.Portal.Contains(Role)
        }
        && (!tab.NativeAppOnly || NativeApp)
        && (tab.Feature is null || !HiddenFeatures.Contains(tab.Feature, StringComparer.OrdinalIgnoreCase));
}

// Small admin apps whose pages share one sidebar entry and a tab strip (AppTabs) instead of a
// sidebar entry each. Every page keeps its own address, so bookmarks and links still work, and
// each tab stays findable in ⌘K through NavMenu's hidden command entries.
public sealed record AdminApp(string Label, string Description, string Icon, IReadOnlyList<AdminAppTab> Tabs)
{
    public string Href => Tabs[0].Href;

    public IEnumerable<AdminAppTab> TabsFor(NavAudience audience) => Tabs.Where(audience.Sees);

    // The sidebar entry opens the first tab this person can see; null when they can see none.
    public string? HrefFor(NavAudience audience) => TabsFor(audience).FirstOrDefault()?.Href;

    // Whether a base-relative path (e.g. "admin/community/messages?x=1") is one of this app's pages,
    // or a page under one (a contact under Clients) - what makes its sidebar entry current.
    public bool Contains(string relativePath)
    {
        var path = Normalize(relativePath);
        return Tabs.Any(tab => path == tab.Href || (!tab.Exact && path.StartsWith(tab.Href + "/", StringComparison.Ordinal)));
    }

    // Whether the path is exactly one of the tabs: the pages that show the tab strip.
    public bool IsTabPage(string relativePath) => Tabs.Any(tab => Normalize(relativePath) == tab.Href);

    private static string Normalize(string relativePath)
    {
        var end = relativePath.IndexOfAny(['?', '#']);
        return (end < 0 ? relativePath : relativePath[..end]).Trim('/').ToLowerInvariant();
    }
}

// The 28-11-26 consolidation (Grant approved all of .claude/plans/nav-consolidation-proposal-2026-11-28.md):
// pages that answer the same question share one sidebar entry.
public static class AdminApps
{
    // Home: "what needs me today" in one place.
    public static readonly AdminApp Home = new("Home", "Your work at a glance", "bi-grid-1x2-fill",
    [
        new("admin", "Overview", "Your work at a glance", "bi-grid-1x2-fill", Exact: true),
        new("admin/my-day", "My day", "Your cards on every board", "bi-sun-fill", AdminTabAccess.Admin),
        new("admin/loose-ends", "Loose ends", "Follow-ups, invoices, tickets and deals that slipped", "bi-hourglass-split", AdminTabAccess.Admin)
    ]);

    public static readonly AdminApp SentinelGpt = new("SentinelGPT activity", "Its changes, memories, commands and health", "bi-clock-history",
    [
        new("admin/sentinelgpt/activity", "What it did", "Its changes, Undo and memories", "bi-clock-history", AdminTabAccess.Content),
        new("admin/sentinelgpt/commands", "Commands", "The / commands, and your own", "bi-terminal", AdminTabAccess.Content),
        new("admin/sentinelgpt/commitments", "Commitments", "What you promised, and were promised", "bi-check2-square", AdminTabAccess.Content),
        new("admin/ai-health", "AI health", "The Mac and the AI droplet: up, busy, recent jobs", "bi-heart-pulse", AdminTabAccess.Admin)
    ]);

    public static readonly AdminApp Community = new("Community", "Team directory and messages", "bi-people-fill",
    [
        new("admin/community", "Directory", "Find teammates and departments", "bi-people-fill"),
        new("admin/community/activity", "Activity", "Recent team activity", "bi-activity"),
        new("admin/community/messages", "Messages", "Direct messages with teammates", "bi-chat-left-text"),
        new("admin/community/departments", "Departments", "Teams and department leads", "bi-diagram-3", AdminTabAccess.Admin)
    ]);

    public static readonly AdminApp News = new("News", "World coverage, watched topics and civic", "bi-newspaper",
    [
        new("admin/world-news/briefing", "Briefing", "A concise view of world news, watched topics and civic changes", "bi-layout-text-window", AdminTabAccess.Admin),
        new("admin/world-news", "World", "Every story, every language, grouped", "bi-globe-europe-africa", AdminTabAccess.Intelligence),
        new("admin/government-intelligence", "Civic", "Local meetings, Georgia and Congress", "bi-building", AdminTabAccess.Admin)
    ]);

    public static readonly AdminApp Posts = new("Posts", "Write, generate, schedule and refresh", "bi-pencil-square",
    [
        new("admin/article-editor", "All posts", "Write and publish", "bi-pencil-square", AdminTabAccess.Content),
        new("admin/content-studio", "AI studio", "Mac-local article generation", "bi-magic", AdminTabAccess.Content, NativeAppOnly: true),
        new("admin/content-calendar", "Calendar", "Everything scheduled to go out", "bi-calendar3", AdminTabAccess.Admin),
        new("admin/article-refresh", "Refresh", "Articles losing readers or out of date", "bi-arrow-repeat", AdminTabAccess.Admin)
    ]);

    public static readonly AdminApp Inbox = new("Inbox", "Comments and form submissions", "bi-inbox",
    [
        new("admin/comments", "Comments", "Moderate visitor replies", "bi-chat-left-text", AdminTabAccess.Content, Feature: "comments"),
        new("admin/form-submissions", "Form submissions", "Visitor submissions across every page", "bi-inbox", AdminTabAccess.Contributor)
    ]);

    // SentinelGPT Builder drafts pages, so it's a tab of Pages.
    public static readonly AdminApp Pages = new("Pages", "Build pages, or draft them with SentinelGPT", "bi-layout-three-columns",
    [
        new("admin/pages", "Pages", "Build and organize pages", "bi-layout-three-columns", AdminTabAccess.Contributor),
        new("admin/app-generation", "SentinelGPT Builder", "Draft new site pages", "bi-stars", AdminTabAccess.Content, Feature: "app-generation"),
        new("admin/app-generation-queue", "Approval queue", "Review generated plans", "bi-inbox-fill", AdminTabAccess.Admin, Feature: "app-generation")
    ]);

    public static readonly AdminApp SiteDesign = new("Site design", "Menus, header & footer, appearance", "bi-palette",
    [
        new("admin/appearance/menus", "Menus", "Header and footer navigation", "bi-list", AdminTabAccess.Contributor),
        new("admin/appearance/header-footer", "Header & footer", "Design the site-wide header and footer", "bi-layout-text-window", AdminTabAccess.Contributor),
        new("admin/appearance/customize", "Appearance", "Brand, fonts and CSS", "bi-palette", AdminTabAccess.Contributor)
    ]);

    public static readonly AdminApp Affiliate = new("Affiliate", "CJ campaigns, placements and earnings", "bi-tags-fill",
    [
        new("admin/cj-ads", "CJ Ads", "Affiliate campaigns", "bi-tags-fill", AdminTabAccess.Admin),
        new("admin/affiliate-suggestions", "Suggestions", "SentinelGPT-matched placements", "bi-link-45deg", AdminTabAccess.Admin),
        new("admin/affiliate-analytics", "Analytics", "Clicks and commission", "bi-graph-up-arrow", AdminTabAccess.Admin)
    ]);

    public static readonly AdminApp Crm = new("Clients", "Contacts, deals, scores and client impact", "bi-people-fill",
    [
        new("admin/crm", "Contacts & deals", "Contacts and activity", "bi-people-fill", AdminTabAccess.Admin, Feature: "crm"),
        new("admin/deal-scoring", "Deal scoring", "Win-likelihood by deal", "bi-graph-up-arrow", AdminTabAccess.Admin, Feature: "crm"),
        new("admin/client-impact", "Client impact", "Hazards, weather and news near your clients", "bi-geo-alt", AdminTabAccess.Admin, Feature: "crm")
    ]);

    public static readonly AdminApp Money = new("Money", "Invoices, time and cash flow", "bi-cash-coin",
    [
        new("admin/billing", "Billing", "Draft and send invoices", "bi-receipt", AdminTabAccess.Admin, Feature: "billing"),
        new("admin/time", "Time", "Timers and billable hours", "bi-stopwatch", AdminTabAccess.Admin, Feature: "billing"),
        new("admin/cash-flow", "Cash flow", "Money expected over the next 13 weeks", "bi-graph-up", AdminTabAccess.Admin, Feature: "billing")
    ]);

    public static readonly AdminApp Health = new("Health", "Logs and containers", "bi-heart-pulse",
    [
        new("admin/logs", "Logs", "Errors grouped by cause, with traces", "bi-journal-code", AdminTabAccess.Admin),
        new("admin/docker-health", "Containers", "Containers and deployment", "bi-box-seam", AdminTabAccess.Admin)
    ]);

    public static readonly AdminApp TrustAccess = new("Trust & access", "Users, security evidence and privacy", "bi-shield-lock",
    [
        new("admin/users", "Users", "Accounts and roles", "bi-person-gear", AdminTabAccess.Admin),
        new("admin/security-audit", "Security audit", "Authentication and access evidence", "bi-shield-check", AdminTabAccess.Admin),
        new("admin/privacy-operations", "Privacy", "Requests, retention and incidents", "bi-person-lock", AdminTabAccess.Admin)
    ]);

    // Project Rewire (14-12-26): personal development, private to each person, for every staff role.
    public static readonly AdminApp Rewire = new("Project Rewire", "Personal development: notice, interrupt, redirect", "bi-arrow-repeat",
    [
        new("admin/rewire", "Overview", "Today, your program and quick actions", "bi-arrow-repeat"),
        new("admin/rewire/check-in", "Check-in", "Morning, midday and evening", "bi-sunrise"),
        new("admin/rewire/journal", "Journal", "Record and interrupt loops", "bi-journal-text"),
        new("admin/rewire/coach", "Coach", "Cognitive coaching", "bi-chat-heart"),
        new("admin/rewire/program", "Program", "Your training program", "bi-calendar-check"),
        new("admin/rewire/exercises", "Exercises", "The exercise library", "bi-list-check"),
        new("admin/rewire/loops", "Loops", "The patterns you're working on", "bi-arrow-repeat"),
        new("admin/rewire/goals", "Goals", "Goals, habits and if-then plans", "bi-flag"),
        new("admin/rewire/analytics", "Analytics", "Calculated from your records", "bi-graph-up"),
        new("admin/rewire/reviews", "Reviews", "Weekly reviews", "bi-calendar-week"),
        new("admin/rewire/settings", "Settings", "Reminders, AI and your data", "bi-gear")
    ]);

    public static readonly IReadOnlyList<AdminApp> All =
        [Home, SentinelGpt, Community, News, Posts, Inbox, Pages, SiteDesign, Affiliate, Crm, Money, Health, TrustAccess, Rewire];

    // The app whose tab strip a page shows: only a tab's own page, not the pages under it.
    public static AdminApp? ForTabPage(string relativePath) => All.FirstOrDefault(app => app.IsTabPage(relativePath));
}
