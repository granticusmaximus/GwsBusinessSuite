using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

// Batch 5 Sentinel AI & Knowledge Extensions (15-12-26):
// F-173 AI artifact builder, F-453 Artifact templates, F-454 Artifact coediting,
// F-455 Live artifacts, F-456 Remix artifacts, F-459 Ambient answers, F-463 AI mentions,
// F-467 AI view creation, F-471 AI answer rating, F-479 Find duplicate items,
// F-645 Content drift detection, F-646 Reader outdated flag, F-647 Multilingual answers.

public static class SentinelArtifactKinds
{
    public const string Html = "html";
    public const string Svg = "svg";
    public const string Chart = "chart";
    public const string Mermaid = "mermaid";
    public const string Markdown = "markdown";

    public static IReadOnlyList<string> All { get; } = [Html, Svg, Chart, Mermaid, Markdown];

    public static string Normalize(string? kind) =>
        All.FirstOrDefault(candidate => string.Equals(candidate, kind?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Html;
}

public sealed record SentinelArtifactTemplate(
    string Key,
    string Name,
    string Kind,
    string Description,
    string Content,
    string? DefaultDataJson = null);

public sealed record SentinelArtifact(
    Guid Id,
    string Title,
    string Kind,
    string Content,
    string OwnerUsername,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? RemixedFromId = null,
    string? LiveDataSourceId = null,
    string? LiveDataJson = null,
    IReadOnlyList<string>? Collaborators = null);

public sealed record SentinelArtifactPatch(
    int FromVersion,
    int ToVersion,
    string EditorUsername,
    int LinesAdded,
    int LinesRemoved,
    DateTimeOffset AppliedAt);

public static class SentinelArtifactTemplates
{
    public static IReadOnlyList<SentinelArtifactTemplate> All { get; } =
    [
        new(
            "kpi-card",
            "KPI Summary Card",
            SentinelArtifactKinds.Html,
            "Responsive metric dashboard card bound to live JSON records.",
            "<div class=\"card\"><h2 id=\"title\">Live Metrics</h2><div id=\"metrics\" class=\"grid\"></div></div>\n<script>const data = window.__SENTINEL_DATA__ || { items: [] }; document.getElementById('metrics').textContent = (data.items ? data.items.length : 0) + ' records';</script>",
            "{\"items\":[]}"),
        new(
            "project-roadmap",
            "Project Roadmap",
            SentinelArtifactKinds.Html,
            "Milestone timeline table with status badges.",
            "<section class=\"roadmap\"><h2>Project Roadmap</h2><ul id=\"milestones\"></ul></section>\n<script>const rows = (window.__SENTINEL_DATA__ && window.__SENTINEL_DATA__.rows) || []; const list = document.getElementById('milestones'); rows.forEach(r => { const li = document.createElement('li'); li.textContent = (r.title || 'Milestone') + ' — ' + (r.status || 'Planned'); list.appendChild(li); });</script>",
            "{\"rows\":[{\"title\":\"Kickoff\",\"status\":\"Done\"},{\"title\":\"Launch\",\"status\":\"In Progress\"}]}"),
        new(
            "architecture-diagram",
            "Architecture Flowchart",
            SentinelArtifactKinds.Mermaid,
            "Mermaid flowchart starter for system architecture notes.",
            "flowchart LR\n  User[User] --> Web[Sentinel Web]\n  Web --> App[Application Services]\n  App --> DB[(SQLite)]"),
        new(
            "svg-badge",
            "Status Graphic (SVG)",
            SentinelArtifactKinds.Svg,
            "Clean vector status graphic rendered without external assets.",
            "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 320 96\"><rect width=\"320\" height=\"96\" rx=\"14\" fill=\"#1e293b\"/><text x=\"24\" y=\"42\" fill=\"#e2e8f0\" font-family=\"system-ui\" font-size=\"18\" font-weight=\"600\">Sentinel Artifact</text><text x=\"24\" y=\"68\" fill=\"#94a3b8\" font-family=\"system-ui\" font-size=\"13\">Status: On Track</text></svg>"),
        new(
            "executive-brief",
            "Executive Brief",
            SentinelArtifactKinds.Markdown,
            "Structured markdown artifact ready for remixing and coediting.",
            "# Executive Brief\n\n## Summary\nKey takeaways for leadership.\n\n## Decisions Needed\n- Confirm rollout timeline\n- Assign owners")
    ];

    public static SentinelArtifactTemplate? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : All.FirstOrDefault(template => string.Equals(template.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));
}

public static class SentinelArtifacts
{
    public const string IframeSandboxPolicy = "allow-scripts";

    public static SentinelArtifact CreateFromTemplate(
        string templateKey,
        string? title,
        string ownerUsername,
        DateTimeOffset now)
    {
        var template = SentinelArtifactTemplates.Find(templateKey)
            ?? throw new KeyNotFoundException($"Unknown artifact template '{templateKey}'.");
        var owner = ownerUsername.Trim().ToLowerInvariant();
        return new SentinelArtifact(
            Guid.NewGuid(),
            string.IsNullOrWhiteSpace(title) ? template.Name : title.Trim(),
            template.Kind,
            template.Content,
            owner,
            Version: 1,
            CreatedAt: now,
            UpdatedAt: now,
            RemixedFromId: null,
            LiveDataSourceId: null,
            LiveDataJson: template.DefaultDataJson,
            Collaborators: [owner]);
    }

    // F-454: versioned coediting with line-level change accounting.
    public static (SentinelArtifact Artifact, SentinelArtifactPatch Patch) ApplyCoedit(
        SentinelArtifact artifact,
        string updatedContent,
        string editorUsername,
        DateTimeOffset now)
    {
        var editor = editorUsername.Trim().ToLowerInvariant();
        var oldLines = SplitLines(artifact.Content);
        var newLines = SplitLines(updatedContent);
        var oldSet = oldLines.GroupBy(line => line, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var newSet = newLines.GroupBy(line => line, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var added = 0;
        foreach (var (line, count) in newSet)
        {
            var prev = oldSet.GetValueOrDefault(line);
            if (count > prev) added += count - prev;
        }

        var removed = 0;
        foreach (var (line, count) in oldSet)
        {
            var next = newSet.GetValueOrDefault(line);
            if (count > next) removed += count - next;
        }

        var collaborators = (artifact.Collaborators ?? [artifact.OwnerUsername])
            .Concat([editor])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var updated = artifact with
        {
            Content = updatedContent,
            Version = artifact.Version + 1,
            UpdatedAt = now,
            Collaborators = collaborators
        };

        var patch = new SentinelArtifactPatch(artifact.Version, updated.Version, editor, added, removed, now);
        return (updated, patch);
    }

    // F-455: bind a live database or query JSON payload into an artifact.
    public static SentinelArtifact BindLiveData(
        SentinelArtifact artifact,
        string sourceId,
        string liveDataJson,
        DateTimeOffset now)
    {
        var normalizedJson = string.IsNullOrWhiteSpace(liveDataJson) ? "{}" : liveDataJson.Trim();
        using var parsed = JsonDocument.Parse(normalizedJson);
        return artifact with
        {
            LiveDataSourceId = sourceId.Trim(),
            LiveDataJson = parsed.RootElement.GetRawText(),
            Version = artifact.Version + 1,
            UpdatedAt = now
        };
    }

    // F-456: remix an existing artifact into a new copy with lineage preserved.
    public static SentinelArtifact Remix(
        SentinelArtifact source,
        string? newTitle,
        string newOwnerUsername,
        DateTimeOffset now)
    {
        var owner = newOwnerUsername.Trim().ToLowerInvariant();
        return new SentinelArtifact(
            Guid.NewGuid(),
            string.IsNullOrWhiteSpace(newTitle) ? $"{source.Title} (Remix)" : newTitle.Trim(),
            source.Kind,
            source.Content,
            owner,
            Version: 1,
            CreatedAt: now,
            UpdatedAt: now,
            RemixedFromId: source.Id,
            LiveDataSourceId: source.LiveDataSourceId,
            LiveDataJson: source.LiveDataJson,
            Collaborators: [owner]);
    }

    // F-173: strict CSP srcdoc payload safe for <iframe sandbox="allow-scripts" srcdoc="...">.
    public static string BuildSandboxedSrcDoc(SentinelArtifact artifact)
    {
        var safeTitle = WebUtility.HtmlEncode(artifact.Title);
        var dataPayload = string.IsNullOrWhiteSpace(artifact.LiveDataJson) ? "null" : artifact.LiveDataJson;
        dataPayload = dataPayload.Replace("</script>", "<\\/script>", StringComparison.OrdinalIgnoreCase);

        var bodyHtml = SentinelArtifactKinds.Normalize(artifact.Kind) switch
        {
            SentinelArtifactKinds.Markdown or SentinelArtifactKinds.Mermaid =>
                $"<pre class=\"sentinel-artifact-pre\">{WebUtility.HtmlEncode(artifact.Content)}</pre>",
            SentinelArtifactKinds.Svg => artifact.Content,
            _ => artifact.Content
        };

        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:;">
            <title>{{safeTitle}}</title>
            <style>body{margin:0;padding:16px;font-family:system-ui,-apple-system,sans-serif;background:#0f172a;color:#e2e8f0;}pre{white-space:pre-wrap;}</style>
            <script>window.__SENTINEL_DATA__ = {{dataPayload}};</script>
            </head>
            <body>
            {{bodyHtml}}
            </body>
            </html>
            """;
    }

    private static string[] SplitLines(string text) =>
        string.IsNullOrEmpty(text)
            ? []
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
}

public static class SentinelArtifactStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<SentinelArtifact> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SentinelArtifact>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Serialize(IEnumerable<SentinelArtifact> artifacts) =>
        JsonSerializer.Serialize(artifacts.ToList(), JsonOptions);

    public static IReadOnlyList<SentinelArtifact> Upsert(IEnumerable<SentinelArtifact> existing, SentinelArtifact item)
    {
        var list = existing.Where(artifact => artifact.Id != item.Id).ToList();
        list.Insert(0, item);
        return list;
    }
}

// F-459: ambient answers for unanswered questions in team channels.
public sealed record SentinelAmbientContextSnippet(Guid PageId, string Title, string Excerpt, bool IsVerified);

public static partial class SentinelAmbientAnswers
{
    public static bool ShouldAutoAnswer(
        string? message,
        bool hasHumanReply,
        DateTimeOffset postedAt,
        DateTimeOffset now,
        TimeSpan minSilence)
    {
        if (hasHumanReply || string.IsNullOrWhiteSpace(message)) return false;
        if (now - postedAt < minSilence) return false;
        var trimmed = message.Trim();
        if (trimmed.Contains('?')) return true;
        return QuestionLeadRegex().IsMatch(trimmed);
    }

    public static string BuildGroundedPrompt(
        string channelName,
        string question,
        IReadOnlyList<SentinelAmbientContextSnippet> snippets)
    {
        var ordered = snippets
            .OrderByDescending(snippet => snippet.IsVerified)
            .Take(5)
            .ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"Channel: {channelName.Trim()}");
        sb.AppendLine($"Unanswered question: {question.Trim()}");
        sb.AppendLine("Answer concisely using only the workspace sources below. Cite page titles. If the sources do not cover the answer, say so.");
        foreach (var snippet in ordered)
        {
            var badge = snippet.IsVerified ? " [Verified]" : string.Empty;
            sb.AppendLine($"- {snippet.Title}{badge}: {snippet.Excerpt.Trim()}");
        }
        return sb.ToString().TrimEnd();
    }

    [GeneratedRegex(@"^(how|what|where|when|who|why|which|can|could|does|do|is|are|should)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuestionLeadRegex();
}

// F-463: @AI / @SentinelGPT mentions in comments and chat.
public static partial class SentinelAiMentions
{
    public static bool TryExtractMention(string? message, out string prompt)
    {
        prompt = string.Empty;
        if (string.IsNullOrWhiteSpace(message)) return false;
        var match = MentionRegex().Match(message);
        if (!match.Success) return false;
        prompt = MentionRegex().Replace(message, " ").Trim();
        prompt = MultiSpaceRegex().Replace(prompt, " ");
        return true;
    }

    [GeneratedRegex(@"(?<!\w)@(ai|sentinelgpt|sentinel)\b[:,]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();
}

// F-467: natural-language AI view creation from database schema.
public sealed record SentinelAiViewProposal(
    string Name,
    string ViewType,
    WikiDatabaseViewConfig Config,
    string Summary);

public static partial class SentinelAiViewBuilder
{
    public static SentinelAiViewProposal BuildViewFromPrompt(
        string prompt,
        IReadOnlyList<WikiDatabaseProperty> properties)
    {
        var text = (prompt ?? string.Empty).Trim();
        var lower = text.ToLowerInvariant();

        var viewType = DetectViewType(lower);
        var groupBy = FindPropertyAfter(text, properties, ["grouped by", "group by", "by "]);
        var sortProp = FindPropertyAfter(text, properties, ["sorted by", "sort by", "ordered by", "order by"]);
        var sortDesc = lower.Contains("desc", StringComparison.Ordinal)
            || lower.Contains("newest", StringComparison.Ordinal)
            || lower.Contains("highest", StringComparison.Ordinal)
            || lower.Contains("latest", StringComparison.Ordinal);

        if (groupBy is null)
        {
            groupBy = viewType switch
            {
                WikiDatabaseViewTypes.Board => properties.FirstOrDefault(p => p.Type is WikiDatabasePropertyTypes.Status or WikiDatabasePropertyTypes.Select),
                WikiDatabaseViewTypes.Calendar or WikiDatabaseViewTypes.Timeline => properties.FirstOrDefault(p => p.Type == WikiDatabasePropertyTypes.Date),
                WikiDatabaseViewTypes.Workload => properties.FirstOrDefault(p => p.Type == WikiDatabasePropertyTypes.Person),
                WikiDatabaseViewTypes.Chart => properties.FirstOrDefault(p => p.Type is WikiDatabasePropertyTypes.Status or WikiDatabasePropertyTypes.Select),
                _ => null
            };
        }

        string? timelineEndId = null;
        if (viewType == WikiDatabaseViewTypes.Timeline)
        {
            var dates = properties.Where(p => p.Type == WikiDatabasePropertyTypes.Date).ToList();
            if (dates.Count >= 2)
            {
                groupBy ??= dates[0];
                timelineEndId = dates.FirstOrDefault(p => p.Id != groupBy.Id)?.Id.ToString();
            }
        }

        var filters = ExtractFilters(text, properties);
        var sorts = sortProp is not null
            ? new List<WikiDatabaseSort> { new(sortProp.Id.ToString(), sortDesc ? "desc" : "asc") }
            : new List<WikiDatabaseSort>();

        var config = new WikiDatabaseViewConfig(
            Filters: filters,
            Sorts: sorts,
            GroupByPropertyId: groupBy?.Id.ToString(),
            TimelineEndPropertyId: timelineEndId);

        var viewLabel = char.ToUpperInvariant(viewType[0]) + viewType[1..];
        var name = groupBy is not null ? $"{viewLabel} by {groupBy.Name}" : $"{viewLabel} view";
        var parts = new List<string> { viewLabel };
        if (groupBy is not null) parts.Add($"grouped by {groupBy.Name}");
        if (filters.Count > 0) parts.Add($"{filters.Count} filter(s)");
        if (sorts.Count > 0 && sortProp is not null) parts.Add($"sorted by {sortProp.Name} ({sorts[0].Direction})");

        return new SentinelAiViewProposal(name, viewType, config, string.Join(" · ", parts));
    }

    private static string DetectViewType(string lower)
    {
        if (lower.Contains("kanban", StringComparison.Ordinal) || lower.Contains("board", StringComparison.Ordinal)) return WikiDatabaseViewTypes.Board;
        if (lower.Contains("calendar", StringComparison.Ordinal)) return WikiDatabaseViewTypes.Calendar;
        if (lower.Contains("timeline", StringComparison.Ordinal) || lower.Contains("gantt", StringComparison.Ordinal)) return WikiDatabaseViewTypes.Timeline;
        if (lower.Contains("workload", StringComparison.Ordinal) || lower.Contains("capacity", StringComparison.Ordinal)) return WikiDatabaseViewTypes.Workload;
        if (lower.Contains("chart", StringComparison.Ordinal) || lower.Contains("graph", StringComparison.Ordinal)) return WikiDatabaseViewTypes.Chart;
        if (lower.Contains("gallery", StringComparison.Ordinal) || lower.Contains("cards", StringComparison.Ordinal)) return WikiDatabaseViewTypes.Gallery;
        if (lower.Contains("mind map", StringComparison.Ordinal) || lower.Contains("mindmap", StringComparison.Ordinal)) return WikiDatabaseViewTypes.MindMap;
        if (lower.Contains("list", StringComparison.Ordinal)) return WikiDatabaseViewTypes.List;
        if (lower.Contains("feed", StringComparison.Ordinal)) return WikiDatabaseViewTypes.Feed;
        return WikiDatabaseViewTypes.Table;
    }

    private static WikiDatabaseProperty? FindPropertyAfter(
        string prompt,
        IReadOnlyList<WikiDatabaseProperty> properties,
        string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            var idx = prompt.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            var tail = prompt[(idx + keyword.Length)..].Trim();
            foreach (var prop in properties.OrderByDescending(p => p.Name.Length))
            {
                if (tail.StartsWith(prop.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return prop;
                }
            }
        }
        return null;
    }

    private static List<WikiDatabaseFilter> ExtractFilters(string prompt, IReadOnlyList<WikiDatabaseProperty> properties)
    {
        var filters = new List<WikiDatabaseFilter>();
        foreach (var prop in properties.OrderByDescending(p => p.Name.Length))
        {
            var escaped = Regex.Escape(prop.Name);
            var isNotEmpty = Regex.IsMatch(prompt, $@"\b{escaped}\s+(?:is\s+)?not\s+empty\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (isNotEmpty)
            {
                filters.Add(new WikiDatabaseFilter(prop.Id.ToString(), "isNotEmpty", string.Empty));
                continue;
            }

            var isEmpty = Regex.IsMatch(prompt, $@"\b{escaped}\s+(?:is\s+)?empty\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (isEmpty)
            {
                filters.Add(new WikiDatabaseFilter(prop.Id.ToString(), "isEmpty", string.Empty));
                continue;
            }

            var match = Regex.Match(
                prompt,
                $@"\b{escaped}\s+(?:is|equals|=)\s+[""']?([A-Za-z0-9 _-]+?)[""']?(?=\s+(?:and|or|sorted|sort|grouped|group|order|ordered)\b|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success)
            {
                var value = match.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    filters.Add(new WikiDatabaseFilter(prop.Id.ToString(), "equals", value));
                }
            }
        }
        return filters;
    }
}

// F-471: thumbs up/down AI answer ratings.
public sealed record SentinelAnswerRating(
    string QuestionHash,
    string Question,
    bool Helpful,
    string? Note,
    string RatedBy,
    DateTimeOffset RatedAt);

public sealed record SentinelAnswerRatingSummary(int Helpful, int Unhelpful, double HelpfulRate);

public static class SentinelAnswerRatingStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string HashQuestion(string question)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes((question ?? string.Empty).Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public static IReadOnlyList<SentinelAnswerRating> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SentinelAnswerRating>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Serialize(IEnumerable<SentinelAnswerRating> ratings) =>
        JsonSerializer.Serialize(ratings.Take(200).ToList(), JsonOptions);

    public static IReadOnlyList<SentinelAnswerRating> Rate(
        IEnumerable<SentinelAnswerRating> existing,
        string question,
        bool helpful,
        string? note,
        string username,
        DateTimeOffset now)
    {
        var hash = HashQuestion(question);
        var normalizedUser = username.Trim().ToLowerInvariant();
        var list = existing
            .Where(item => !(string.Equals(item.QuestionHash, hash, StringComparison.Ordinal)
                && string.Equals(item.RatedBy, normalizedUser, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        list.Insert(0, new SentinelAnswerRating(
            hash,
            question.Trim(),
            helpful,
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            normalizedUser,
            now));
        return list;
    }

    public static SentinelAnswerRatingSummary Summarize(IEnumerable<SentinelAnswerRating> ratings)
    {
        var all = ratings.ToList();
        var helpful = all.Count(item => item.Helpful);
        var unhelpful = all.Count - helpful;
        var rate = all.Count == 0 ? 0d : Math.Round((double)helpful / all.Count, 4);
        return new SentinelAnswerRatingSummary(helpful, unhelpful, rate);
    }
}

// F-479: find duplicate items across pages, rows, and cards.
public sealed record SentinelDuplicateCandidate(Guid Id, string Title, string BodyText, string Kind);

public sealed record SentinelDuplicatePair(
    Guid FirstId,
    string FirstTitle,
    Guid SecondId,
    string SecondTitle,
    double Similarity,
    string Reason);

public static partial class SentinelDuplicateDetector
{
    public static IReadOnlyList<SentinelDuplicatePair> FindDuplicates(
        IReadOnlyList<SentinelDuplicateCandidate> items,
        double threshold = 0.55)
    {
        var pairs = new List<SentinelDuplicatePair>();
        var prepared = items.Select(item => new
        {
            Item = item,
            TitleNorm = Normalize(item.Title),
            TitleTokens = Tokenize(item.Title),
            BodyTokens = Tokenize($"{item.Title} {item.BodyText}")
        }).ToList();

        for (var i = 0; i < prepared.Count; i++)
        {
            for (var j = i + 1; j < prepared.Count; j++)
            {
                var a = prepared[i];
                var b = prepared[j];
                if (a.Item.Id == b.Item.Id) continue;

                double score;
                string reason;
                if (!string.IsNullOrEmpty(a.TitleNorm) && string.Equals(a.TitleNorm, b.TitleNorm, StringComparison.Ordinal))
                {
                    score = 1.0;
                    reason = "Identical title";
                }
                else
                {
                    var titleSim = Math.Max(Jaccard(a.TitleTokens, b.TitleTokens), TrigramSimilarity(a.TitleNorm, b.TitleNorm));
                    var bodySim = Jaccard(a.BodyTokens, b.BodyTokens);
                    score = Math.Round((titleSim * 0.6) + (bodySim * 0.4), 3);
                    reason = titleSim >= bodySim ? "Near-duplicate title" : "High content overlap";
                }

                if (score >= threshold)
                {
                    pairs.Add(new SentinelDuplicatePair(
                        a.Item.Id,
                        a.Item.Title,
                        b.Item.Id,
                        b.Item.Title,
                        score,
                        reason));
                }
            }
        }

        return pairs
            .OrderByDescending(pair => pair.Similarity)
            .ThenBy(pair => pair.FirstTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Normalize(string? value) =>
        NonWordRegex().Replace((value ?? string.Empty).Trim().ToLowerInvariant(), " ").Trim();

    private static HashSet<string> Tokenize(string? value) =>
        Normalize(value)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length >= 2)
            .ToHashSet(StringComparer.Ordinal);

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 && b.Count == 0) return 0d;
        var intersection = a.Count(b.Contains);
        var union = a.Count + b.Count - intersection;
        return union == 0 ? 0d : (double)intersection / union;
    }

    private static double TrigramSimilarity(string a, string b)
    {
        if (a.Length < 3 || b.Length < 3) return string.Equals(a, b, StringComparison.Ordinal) && a.Length > 0 ? 1d : 0d;
        var gramsA = Enumerable.Range(0, a.Length - 2).Select(idx => a.Substring(idx, 3)).ToHashSet(StringComparer.Ordinal);
        var gramsB = Enumerable.Range(0, b.Length - 2).Select(idx => b.Substring(idx, 3)).ToHashSet(StringComparer.Ordinal);
        return Jaccard(gramsA, gramsB);
    }

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonWordRegex();
}

// F-645: content drift detection between wiki documentation and live database records.
public sealed record SentinelDriftSourceRecord(
    Guid DatabaseId,
    string DatabaseTitle,
    Guid RowId,
    string Title,
    IReadOnlyDictionary<string, string> Fields,
    DateTimeOffset UpdatedAt);

public sealed record SentinelDriftFinding(
    Guid PageId,
    string PageTitle,
    Guid RowId,
    string FieldName,
    string PageValue,
    string LiveValue,
    string Summary);

public static class SentinelContentDrift
{
    public static IReadOnlyList<SentinelDriftFinding> Detect(
        Guid pageId,
        string pageTitle,
        string pageText,
        DateTimeOffset pageUpdatedAt,
        IReadOnlyList<SentinelDriftSourceRecord> records)
    {
        if (string.IsNullOrWhiteSpace(pageText) || records.Count == 0) return [];
        var findings = new List<SentinelDriftFinding>();

        foreach (var record in records)
        {
            if (string.IsNullOrWhiteSpace(record.Title) || record.UpdatedAt <= pageUpdatedAt) continue;
            if (!pageText.Contains(record.Title, StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var (fieldName, liveValue) in record.Fields)
            {
                if (string.IsNullOrWhiteSpace(fieldName) || string.IsNullOrWhiteSpace(liveValue)) continue;
                var pattern = $@"\b{Regex.Escape(fieldName)}\s*[:=-]\s*([^\r\n,.;]+)";
                var match = Regex.Match(pageText, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!match.Success) continue;

                var pageValue = match.Groups[1].Value.Trim();
                if (string.Equals(pageValue, liveValue.Trim(), StringComparison.OrdinalIgnoreCase)) continue;

                findings.Add(new SentinelDriftFinding(
                    pageId,
                    pageTitle,
                    record.RowId,
                    fieldName,
                    pageValue,
                    liveValue.Trim(),
                    $"\"{pageTitle}\" lists {fieldName} as \"{pageValue}\", but \"{record.Title}\" in {record.DatabaseTitle} is now \"{liveValue.Trim()}\"."));
            }
        }

        return findings;
    }
}

// F-646: reader outdated flag notifying the owner without granting edit access.
public static class SentinelOutdatedFlagRules
{
    public const string NotificationKind = "pageFlaggedOutdated";

    public static SentinelNotification? BuildNotification(
        Guid pageId,
        string pageTitle,
        string? ownerUsername,
        string? createdBy,
        string flaggedBy,
        string? reason,
        DateTimeOffset now)
    {
        var recipient = !string.IsNullOrWhiteSpace(ownerUsername)
            ? ownerUsername.Trim().ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(createdBy)
                ? createdBy.Trim().ToLowerInvariant()
                : null;
        if (recipient is null) return null;

        var reporter = flaggedBy.Trim().ToLowerInvariant();
        var detail = string.IsNullOrWhiteSpace(reason)
            ? $"{reporter} flagged \"{pageTitle}\" as potentially outdated."
            : $"{reporter} flagged \"{pageTitle}\" as outdated: {reason.Trim()}";

        return new SentinelNotification
        {
            Username = recipient,
            Kind = NotificationKind,
            WikiPageId = pageId,
            Message = detail,
            CreatedAt = now,
            CreatedBy = reporter
        };
    }
}

// F-647: multilingual answers (language detection + cross-lingual Ask planning).
public sealed record SentinelMultilingualPlan(
    string DetectedLanguage,
    bool NeedsTranslation,
    string TargetAnswerLanguage,
    string PromptInstruction);

public static class SentinelMultilingualAsk
{
    private static readonly IReadOnlyDictionary<string, string[]> Stopwords = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["es"] = ["qué", "cómo", "dónde", "cuándo", "para", "sobre", "cuál", "nuestro", "página", "proyecto"],
        ["fr"] = ["comment", "pourquoi", "quand", "avec", "pour", "dans", "quel", "quelle", "notre", "projet"],
        ["de"] = ["wie", "warum", "wann", "nicht", "und", "oder", "für", "über", "welche", "projekt"],
        ["pt"] = ["como", "onde", "quando", "para", "sobre", "qual", "nosso", "página", "projeto", "está"],
        ["it"] = ["come", "dove", "quando", "perché", "quale", "nostro", "pagina", "progetto", "con"],
        ["nl"] = ["hoe", "waar", "wanneer", "waarom", "voor", "over", "welke", "onze", "pagina"]
    };

    public static string DetectLanguage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "en";
        foreach (var ch in text)
        {
            if (ch is >= '\u3040' and <= '\u30FF') return "ja";
            if (ch is >= '\uAC00' and <= '\uD7AF') return "ko";
            if (ch is >= '\u4E00' and <= '\u9FFF') return "zh";
        }

        var words = text.ToLowerInvariant()
            .Split([' ', '\t', '\r', '\n', '?', '!', '.', ',', ':', ';', '¿', '¡'], StringSplitOptions.RemoveEmptyEntries);

        var bestLang = "en";
        var bestScore = 0;
        foreach (var (lang, markers) in Stopwords)
        {
            var score = words.Count(word => markers.Contains(word, StringComparer.Ordinal));
            if (score > bestScore)
            {
                bestScore = score;
                bestLang = lang;
            }
        }

        return bestScore >= 1 ? bestLang : "en";
    }

    public static SentinelMultilingualPlan BuildPlan(string question, string workspaceDefaultLanguage = "en")
    {
        var detected = DetectLanguage(question);
        var defaultLang = string.IsNullOrWhiteSpace(workspaceDefaultLanguage) ? "en" : workspaceDefaultLanguage.Trim().ToLowerInvariant();
        var needsTranslation = !string.Equals(detected, defaultLang, StringComparison.OrdinalIgnoreCase);
        var instruction = needsTranslation
            ? $"The user asked in language '{detected}' while workspace documents are primarily '{defaultLang}'. Ground the answer in the workspace documents and write the final answer naturally in '{detected}'."
            : $"Answer in '{defaultLang}' grounded in the workspace documents.";
        return new SentinelMultilingualPlan(detected, needsTranslation, detected, instruction);
    }
}
