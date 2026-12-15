namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Search, backlink filtering, scoped/descendant search, and query/collection templates for Sentinel:
/// - F-568 Query templates
/// - F-569 Collection templates
/// - F-588 Backlink filters
/// - F-593 Suggested queries
/// - F-606 Scoped node search
/// - F-607 Descendant search
/// - F-608 Search node template
/// </summary>
public sealed record SentinelQueryTemplate(
    string Key,
    string Name,
    string Kind,
    string Query,
    string Description);

public sealed record SentinelScopedSearchPage(
    Guid Id,
    Guid? ParentPageId,
    string Title,
    string ContentText,
    string? WorkspaceName = null);

public static class SentinelQueryTemplates
{
    public const string QueryKind = "query";
    public const string CollectionKind = "collection";

    // F-568 / F-569 / F-608: reusable search & collection starter templates.
    public static readonly IReadOnlyList<SentinelQueryTemplate> All =
    [
        new("open-todos", "Open action items", QueryKind, "to-do", "Find pages containing open tasks or action items"),
        new("needs-review", "Needs review", QueryKind, "review", "Locate drafts and notes marked for review"),
        new("decisions", "Decisions log", QueryKind, "decision", "Gather decisions recorded across meeting notes"),
        new("risks-blockers", "Risks & blockers", QueryKind, "risk", "Surface open risks, blockers, and dependencies"),
        new("reading-collection", "Reading list collection", CollectionKind, "collection:reading", "Curated manual collection of reference pages and links"),
        new("sprint-collection", "Active sprint collection", CollectionKind, "collection:sprint", "Curated manual collection of this sprint's deliverables")
    ];

    public static SentinelQueryTemplate? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : All.FirstOrDefault(t => string.Equals(t.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    // F-608: creates a reusable Search node block (optionally scoped to a parent page subtree).
    public static WikiBlock CreateSearchBlock(string query, Guid? scopePageId = null, string? templateKey = null)
    {
        var props = new Dictionary<string, string>
        {
            ["query"] = (query ?? string.Empty).Trim()
        };
        if (scopePageId is { } id && id != Guid.Empty)
        {
            props["scopePageId"] = id.ToString();
        }
        if (!string.IsNullOrWhiteSpace(templateKey))
        {
            props["templateKey"] = templateKey.Trim();
        }
        return new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Search, 0, [], props);
    }

    // F-593: context-aware suggested queries derived from the current page title, headings, and tree.
    public static IReadOnlyList<string> SuggestQueries(
        string? pageTitle,
        IReadOnlyList<string>? headings = null,
        bool hasSubPages = false)
    {
        var suggestions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string value)
        {
            var clean = value.Trim();
            if (clean.Length >= 2 && seen.Add(clean)) suggestions.Add(clean);
        }

        if (!string.IsNullOrWhiteSpace(pageTitle))
        {
            Add(pageTitle);
            if (hasSubPages) Add($"in:{pageTitle}");
        }

        foreach (var heading in (headings ?? []).Take(3))
        {
            if (!string.IsNullOrWhiteSpace(heading)) Add(heading);
        }

        Add("action items");
        Add("decisions");
        return suggestions.Take(6).ToList();
    }
}

// F-588 backlink filters (15-12-26): narrows a page's backlinks list by text match.
public static class SentinelBacklinkFilter
{
    public static IReadOnlyList<SentinelBacklink> Apply(
        IReadOnlyList<SentinelBacklink> backlinks,
        string? filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText)) return backlinks;
        var terms = filterText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0) return backlinks;

        return backlinks.Where(item =>
            terms.All(term =>
                item.SourcePageTitle.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.Preview.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }
}

// F-606 scoped node search & F-607 descendant search (15-12-26): resolves a page's full
// cycle-safe descendant set and searches strictly inside that scope.
public static class SentinelScopedSearch
{
    public static HashSet<Guid> DescendantIds(
        Guid rootPageId,
        IReadOnlyList<SentinelScopedSearchPage> pages,
        bool includeRoot = true)
    {
        var childrenByParent = pages
            .Where(p => p.ParentPageId.HasValue)
            .GroupBy(p => p.ParentPageId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        var visited = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        if (includeRoot) visited.Add(rootPageId);
        queue.Enqueue(rootPageId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out var children)) continue;
            foreach (var childId in children)
            {
                if (visited.Add(childId))
                {
                    queue.Enqueue(childId);
                }
            }
        }

        if (!includeRoot) visited.Remove(rootPageId);
        return visited;
    }

    public static IReadOnlyList<SentinelScopedSearchPage> SearchWithinSubtree(
        Guid rootPageId,
        IReadOnlyList<SentinelScopedSearchPage> pages,
        string? query,
        bool includeRoot = true)
    {
        var scope = DescendantIds(rootPageId, pages, includeRoot);
        var scopedPages = pages.Where(p => scope.Contains(p.Id)).ToList();
        if (string.IsNullOrWhiteSpace(query)) return scopedPages;

        var terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return scopedPages
            .Where(page => terms.All(term =>
                page.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                || page.ContentText.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(page => page.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
            .ThenBy(page => page.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
