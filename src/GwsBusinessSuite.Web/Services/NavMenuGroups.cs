namespace GwsBusinessSuite.Web.Services;

// One admin workspace: a rail button (icon + short label) that shows its pages in the sub-nav.
public sealed record NavWorkspace(string Key, string Label, string ShortLabel, string Icon, bool AdminOnly, IReadOnlyList<string> Prefixes);

// The sidebar's route-prefix-to-workspace mapping, kept out of NavMenu.razor so it is
// unit-testable without a component test harness. Since the 19-10-26 shell redesign (R1) each
// workspace is a rail button, and the current page's workspace is the one shown on load. Routes no
// workspace claims (the dashboard, Settings, Touch ID) show Home.
// 28-11-26 consolidation (Grant): six workspaces ordered by use - Home, Work, Intelligence,
// Publishing, Business, Platform. Growth & Monetization folded into Publishing. Keys are unchanged
// (app.js, the Sentinel window and saved state use them); only labels and contents moved.
public static class NavMenuGroups
{
    // admin/sentinelgpt and admin/ai-health are SentinelGPT's activity app; Home is matched first,
    // so "admin/sentinelgpt" doesn't fall to Work's "admin/sentinel".
    public static readonly IReadOnlyList<string> HomePrefixes =
        ["admin/community", "admin/mail", "admin/shared-boards", "admin/my-day", "admin/loose-ends", "admin/sentinelgpt", "admin/ai-health", "admin/rewire"];

    public static readonly IReadOnlyList<string> KnowledgePrefixes =
        ["admin/sentinel", "admin/wiki", "admin/boards", "admin/mind-maps"];

    public static readonly IReadOnlyList<string> IntelligencePrefixes =
        ["admin/news-intelligence", "admin/world-news", "admin/government-intelligence", "admin/osint", "admin/threat-intel"];

    public static readonly IReadOnlyList<string> ContentPublishingPrefixes =
        ["admin/article", "admin/form-submissions", "admin/content-studio", "admin/content-calendar", "admin/seo-audit", "admin/localization", "admin/comments", "admin/app-generation", "admin/media", "admin/pages", "admin/cms-knowledge", "admin/appearance", "admin/podcasts", "admin/live-show",
         "admin/growth", "admin/cj-ads", "admin/affiliate"];

    public static readonly IReadOnlyList<string> RelationshipPrefixes =
        ["admin/crm", "admin/deal-scoring", "admin/client-impact", "admin/billing", "admin/time", "admin/cash-flow", "admin/support", "admin/scheduling", "admin/email-campaigns", "admin/business-intelligence"];

    public static readonly IReadOnlyList<string> PlatformPrefixes =
        ["admin/automation", "admin/docker", "admin/dev-tools", "admin/logs", "admin/security-audit", "admin/privacy-operations", "admin/users"];

    public static readonly NavWorkspace Home =
        new("home", "Home", "Home", "bi-house-door-fill", false, HomePrefixes);

    public static readonly IReadOnlyList<NavWorkspace> Workspaces =
    [
        Home,
        new("knowledge", "Work", "Work", "bi-journal-bookmark-fill", true, KnowledgePrefixes),
        new("intelligence", "Intelligence", "Intel", "bi-radar", true, IntelligencePrefixes),
        new("content", "Publishing", "Publishing", "bi-pencil-square", false, ContentPublishingPrefixes),
        new("relationships", "Business", "Business", "bi-briefcase-fill", true, RelationshipPrefixes),
        new("platform", "Platform", "Platform", "bi-cpu-fill", true, PlatformPrefixes)
    ];

    // The workspace a base-relative path (e.g. "admin/crm/contacts/1?tab=x") belongs to.
    public static NavWorkspace WorkspaceFor(string relativePath)
    {
        var path = relativePath.TrimStart('/');
        return Workspaces.FirstOrDefault(workspace =>
            workspace.Prefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) ?? Home;
    }
}
