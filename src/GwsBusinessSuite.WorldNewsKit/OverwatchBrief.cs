namespace GwsBusinessSuite.WorldNewsKit;

// An Overwatch item (a conflict event, a hazard, a warning) opened in World News (19-11-26, Grant:
// "what the report is, the executive summary, the actual report details and then what others are
// reporting"). The report comes from the Overwatch window; the coverage from World News search.
public sealed record OverwatchReport(
    string Kind,
    string KindLabel,
    string Title,
    string Detail,
    string? Severity,
    string? AsOf,
    string? SourceUrl,
    string Query,
    int Days);

// A World News story found for the report, with its latest summary when one has been written, how its
// coverage compares (the summary's comparison points), and a few of its reports from different outlets
// (29-11-26, Grant: more on what the other articles are saying).
public sealed record BriefCoverage(FoundStory Story, string? Summary, IReadOnlyList<string>? Comparison = null,
    IReadOnlyList<WorldArticle>? Reports = null);

public static class OverwatchBrief
{
    public const int MaxStoriesInPrompt = 5;
    // Reports per story in the prompt, each from a different outlet, and in the page's own list.
    public const int ReportsPerStory = 4;
    public const int VoicesShown = 6;
    private const int MaxDetail = 2_000;
    private const int MaxSummary = 600;
    private const int MaxReportText = 240;
    private const int MaxPrompt = 12_000;

    // Two paragraphs since 29-11-26 (Grant wanted more on what the other articles say): the report,
    // then what the coverage says, outlet by outlet.
    public const string SystemPrompt =
        "You write an executive summary for an analyst. You get one report from a monitoring feed (a conflict " +
        "event, a natural hazard or a warning) and the news stories found about it, each with some of its " +
        "reports. Write two short paragraphs of plain sentences. First paragraph, 2 to 4 sentences: what " +
        "happened, where and when, and how serious it is, from the report. Second paragraph, 4 to 7 sentences: " +
        "what the news coverage says across the political and regional spectrum. Name the outlets and countries " +
        "reporting it, what they agree on, how different sides or outlets frame the causes, responsibility, or " +
        "implications, which figures or claims differ between them, and anything the coverage adds that the " +
        "report doesn't. Stay neutral without taking a side. Only describe stories that are clearly about the " +
        "same event; if none is, say the news coverage doesn't confirm it yet. Use only what you are given. " +
        "No headings, no lists, no markdown.";

    public static string Prompt(OverwatchReport report, IReadOnlyList<BriefCoverage> coverage)
    {
        var lines = new List<string>
        {
            $"REPORT ({report.KindLabel}{(string.IsNullOrWhiteSpace(report.Severity) ? "" : $", severity {report.Severity}")}" +
                $"{(string.IsNullOrWhiteSpace(report.AsOf) ? "" : $", as of {report.AsOf}")}): {report.Title}",
            Limit(report.Detail, MaxDetail),
            "",
            coverage.Count == 0 ? $"NEWS COVERAGE: no World News story found in the last {report.Days} days." : "NEWS COVERAGE:",
        };
        foreach (var (item, i) in coverage.Take(MaxStoriesInPrompt).Select((c, i) => (c, i + 1)))
        {
            var e = item.Story.Event;
            lines.Add($"{i}. {e.Headline ?? e.Title} ({e.OutletCount} outlets, {string.Join(", ", e.Countries.Take(4))}; " +
                      $"{(item.Story.IsStrong ? "close match" : "loose match")})");
            if (!string.IsNullOrWhiteSpace(item.Summary)) lines.Add("   Summary: " + Limit(item.Summary!, MaxSummary));
            foreach (var point in (item.Comparison ?? []).Take(4)) lines.Add("   How the coverage compares: " + Limit(point, MaxReportText));
            foreach (var voice in Voices(item.Reports ?? [], ReportsPerStory)) lines.Add("   - " + Voice(voice));
        }
        var prompt = string.Join('\n', lines);
        return prompt.Length <= MaxPrompt ? prompt : prompt[..MaxPrompt];
    }

    // One report in the prompt: "BBC (United Kingdom): headline - its English summary or description".
    public static string Voice(WorldArticle report)
    {
        var said = report.English?.Summary ?? report.DisplayDescription;
        var text = string.IsNullOrWhiteSpace(said) ? report.DisplayTitle : $"{report.DisplayTitle} - {said}";
        return $"{report.Outlet} ({report.Country}): {Limit(text, MaxReportText)}";
    }

    // Up to max reports, one per outlet, newest first, taking each country in turn so one country's
    // press doesn't fill the list. Reports still waiting for their English are left out.
    public static IReadOnlyList<WorldArticle> Voices(IReadOnlyList<WorldArticle> reports, int max)
    {
        var byCountry = reports
            .Where(r => !string.Equals(r.DisplayTitle, "English translation pending", StringComparison.Ordinal))
            .OrderByDescending(r => r.SeenAt)
            .DistinctBy(r => r.Outlet, StringComparer.OrdinalIgnoreCase)
            .GroupBy(r => r.Country, StringComparer.OrdinalIgnoreCase)
            .Select(g => new Queue<WorldArticle>(g))
            .ToList();
        var chosen = new List<WorldArticle>();
        while (chosen.Count < max && byCountry.Any(q => q.Count > 0))
        {
            foreach (var queue in byCountry.Where(q => q.Count > 0))
            {
                chosen.Add(queue.Dequeue());
                if (chosen.Count == max) break;
            }
        }
        return chosen;
    }

    // What the page lists under the summary: the close matches' reports first, one per outlet.
    public static IReadOnlyList<WorldArticle> PageVoices(IReadOnlyList<BriefCoverage> coverage, int max = VoicesShown) =>
        coverage.OrderByDescending(c => c.Story.IsStrong)
            .SelectMany(c => Voices(c.Reports ?? [], ReportsPerStory))
            .DistinctBy(r => r.Outlet, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();

    // How far back World News is searched: UCDP runs a month behind, GDELT's reports are from the
    // last day, everything else a week.
    public static int DaysFor(string? kind) => kind switch
    {
        "conflict-confirmed" => 30,
        "conflict" => 3,
        _ => 7,
    };

    // The search words: the window's own (a conflict's sides and place), else its title without the
    // "reported -" and punctuation.
    public static string QueryFor(string title, string? newsQuery) =>
        !string.IsNullOrWhiteSpace(newsQuery) ? newsQuery.Trim()
            : System.Text.RegularExpressions.Regex.Replace(title.Replace(" reported - ", " ", StringComparison.Ordinal), @"[\s\-:()]+", " ").Trim();

    // Only a web link is shown as the official source; anything else (javascript:, data:) isn't.
    public static string? SafeLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri.AbsoluteUri : null;

    // Strong matches first, then a few loose ones, as the page lists them.
    public static IReadOnlyList<FoundStory> Order(IReadOnlyList<FoundStory> stories, int strong = 8, int loose = 4) =>
        stories.Where(s => s.IsStrong).Take(strong).Concat(stories.Where(s => !s.IsStrong).Take(loose)).ToList();

    private static string Limit(string text, int max)
    {
        var flat = text.Trim();
        return flat.Length <= max ? flat : flat[..(max - 1)].TrimEnd() + "…";
    }
}
