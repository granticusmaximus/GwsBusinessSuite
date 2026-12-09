using System.Text.RegularExpressions;

namespace GwsBusinessSuite.WorldNewsKit;

public sealed record ConnectedWebItem(string Title, string Url, string Host, string Snippet);

public sealed record ConnectedArchiveItem(string Title, string Url, string Host, DateTimeOffset SeenAt, string Snippet);

public sealed record ConnectedThread(
    string Title,
    string Reason,
    IReadOnlyList<string> SharedTerms,
    IReadOnlyList<FoundStory> Stories,
    IReadOnlyList<WorldwideReport> Worldwide,
    IReadOnlyList<ConnectedWebItem> Web,
    IReadOnlyList<ConnectedArchiveItem> Archive,
    int TotalItems,
    DateTimeOffset LatestAt);

// Connects matched World News stories, GDELT worldwide reports, Web results, and Media Watch
// archive hits into unified threads based on developing-story links, shared CVEs, and
// non-query topical overlap.
public static partial class WorldNewsConnector
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "that", "this", "these", "those", "are", "was", "were",
        "has", "have", "had", "been", "being", "can", "could", "would", "should", "will", "what",
        "who", "whom", "whose", "why", "when", "where", "which", "how", "about", "around", "into",
        "over", "under", "between", "through", "during", "after", "before", "amid", "against",
        "news", "latest", "report", "reports", "reported", "says", "said", "according", "update",
        "story", "today", "week", "month", "year", "new", "more", "most", "some", "many", "all",
        "its", "their", "they", "them", "his", "her", "she", "you", "your", "our", "out", "off",
        "not", "but", "yet", "also", "still", "just", "only", "very", "such", "than", "then",
        "there", "here", "one", "two", "three", "first", "last", "next", "other"
    };

    private sealed class Node
    {
        public FoundStory? Story { get; init; }
        public WorldwideReport? Worldwide { get; init; }
        public ConnectedWebItem? Web { get; init; }
        public ConnectedArchiveItem? Archive { get; init; }
        public required string Title { get; init; }
        public required DateTimeOffset SeenAt { get; init; }
        public string? SituationId { get; init; }
        public string? SituationTitle { get; init; }
        public string? LinkedEventId { get; init; }
        public required HashSet<string> Tokens { get; init; }
        public required HashSet<string> Cves { get; init; }
        public string? Country { get; init; }
    }

    public static IReadOnlyList<ConnectedThread> Connect(
        string? query,
        IReadOnlyList<FoundStory> stories,
        IReadOnlyList<WorldwideReport>? worldwide = null,
        IReadOnlyList<ConnectedWebItem>? web = null,
        IReadOnlyList<ConnectedArchiveItem>? archive = null,
        int maxThreads = 8)
    {
        var queryTokens = Tokenize(WorldNewsFinder.ParsePrompt(query).SearchTerms);
        var nodes = new List<Node>();

        foreach (var story in stories.Take(25))
        {
            var title = story.Event.Headline ?? story.Event.Title;
            nodes.Add(new Node
            {
                Story = story,
                Title = title,
                SeenAt = story.Event.LastSeen,
                SituationId = story.SituationId,
                SituationTitle = story.SituationTitle,
                LinkedEventId = story.Event.Id,
                Tokens = MeaningfulTokens(title, queryTokens),
                Cves = story.Cves.ToHashSet(StringComparer.OrdinalIgnoreCase),
                Country = story.Event.Countries.FirstOrDefault()
            });
        }

        foreach (var item in (worldwide ?? []).Where(w => w.Report.IsReadable).Take(25))
        {
            var title = item.Report.DisplayTitle;
            nodes.Add(new Node
            {
                Worldwide = item,
                Title = title,
                SeenAt = item.Report.SeenAt,
                LinkedEventId = item.EventId,
                Tokens = MeaningfulTokens($"{title} {item.Report.Snippet}", queryTokens),
                Cves = WorldNewsFinder.Cves([title, item.Report.Snippet]).ToHashSet(StringComparer.OrdinalIgnoreCase),
                Country = string.IsNullOrWhiteSpace(item.Report.Country) ? null : item.Report.Country
            });
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var item in (web ?? []).Take(15))
        {
            nodes.Add(new Node
            {
                Web = item,
                Title = item.Title,
                SeenAt = now,
                Tokens = MeaningfulTokens($"{item.Title} {item.Snippet}", queryTokens),
                Cves = WorldNewsFinder.Cves([item.Title, item.Snippet]).ToHashSet(StringComparer.OrdinalIgnoreCase)
            });
        }

        foreach (var item in (archive ?? []).Take(15))
        {
            nodes.Add(new Node
            {
                Archive = item,
                Title = item.Title,
                SeenAt = item.SeenAt,
                Tokens = MeaningfulTokens($"{item.Title} {item.Snippet}", queryTokens),
                Cves = WorldNewsFinder.Cves([item.Title, item.Snippet]).ToHashSet(StringComparer.OrdinalIgnoreCase)
            });
        }

        if (nodes.Count < 2) return [];

        // Union-Find to group connected nodes.
        var parent = Enumerable.Range(0, nodes.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            for (var j = i + 1; j < nodes.Count; j++)
            {
                var a = nodes[i];
                var b = nodes[j];

                if (a.SituationId is not null && a.SituationId == b.SituationId)
                {
                    Union(i, j);
                    continue;
                }
                if (a.LinkedEventId is not null && a.LinkedEventId == b.LinkedEventId)
                {
                    Union(i, j);
                    continue;
                }
                if (a.Cves.Count > 0 && a.Cves.Overlaps(b.Cves))
                {
                    Union(i, j);
                    continue;
                }

                var shared = a.Tokens.Count(b.Tokens.Contains);
                if (shared < 2) continue;
                var union = a.Tokens.Count + b.Tokens.Count - shared;
                var jaccard = union > 0 ? (double)shared / union : 0;
                if (shared >= 3 || jaccard >= 0.22)
                    Union(i, j);
            }
        }

        var groups = Enumerable.Range(0, nodes.Count)
            .GroupBy(Find)
            .Select(g => g.Select(idx => nodes[idx]).ToList())
            .Where(g => g.Count >= 2)
            .ToList();

        var threads = new List<ConnectedThread>();
        foreach (var group in groups)
        {
            var groupStories = group.Select(n => n.Story).OfType<FoundStory>().DistinctBy(s => s.Event.Id).ToList();
            var groupWorldwide = group.Select(n => n.Worldwide).OfType<WorldwideReport>().DistinctBy(w => w.Report.Id).ToList();
            var groupWeb = group.Select(n => n.Web).OfType<ConnectedWebItem>().DistinctBy(w => w.Url, StringComparer.OrdinalIgnoreCase).ToList();
            var groupArchive = group.Select(n => n.Archive).OfType<ConnectedArchiveItem>().DistinctBy(a => a.Url, StringComparer.OrdinalIgnoreCase).ToList();

            var total = groupStories.Count + groupWorldwide.Count + groupWeb.Count + groupArchive.Count;
            if (total < 2) continue;

            var situation = group.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n.SituationId));
            var sharedCves = group.SelectMany(n => n.Cves)
                .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() >= 2)
                .Select(g => g.Key)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sharedTerms = group.SelectMany(n => n.Tokens)
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() >= 2)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key.Length)
                .Select(g => g.Key)
                .Take(4)
                .ToList();

            var reason = situation?.SituationId is not null && groupStories.Count(s => s.SituationId == situation.SituationId) >= 2
                ? $"Developing story · {groupStories.Count} linked events"
                : sharedCves.Count > 0
                    ? $"Linked by {string.Join(", ", sharedCves.Take(2))}"
                    : sharedTerms.Count > 0
                        ? $"Shared focus: {string.Join(", ", sharedTerms.Take(3))}"
                        : "Cross-source coverage";

            var title = situation?.SituationTitle
                ?? groupStories.OrderByDescending(s => s.Event.OutletCount).Select(s => s.Event.Headline ?? s.Event.Title).FirstOrDefault()
                ?? group.OrderByDescending(n => n.SeenAt).Select(n => n.Title).First();

            var latest = group.Max(n => n.SeenAt);
            threads.Add(new ConnectedThread(title, reason, sharedTerms, groupStories, groupWorldwide, groupWeb, groupArchive, total, latest));
        }

        return threads
            .OrderByDescending(t => t.TotalItems + t.Stories.Sum(s => s.Event.OutletCount))
            .ThenByDescending(t => t.LatestAt)
            .Take(Math.Max(1, maxThreads))
            .ToList();
    }

    private static HashSet<string> Tokenize(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (Match match in Word().Matches(text))
        {
            var token = match.Value.ToLowerInvariant();
            if (token.Length >= 3 && !StopWords.Contains(token)) set.Add(token);
        }
        return set;
    }

    private static HashSet<string> MeaningfulTokens(string? text, HashSet<string> queryTokens)
    {
        var tokens = Tokenize(text);
        tokens.ExceptWith(queryTokens);
        return tokens;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]{3,}")]
    private static partial Regex Word();
}
