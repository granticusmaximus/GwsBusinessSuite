using System.Text.RegularExpressions;

namespace GwsBusinessSuite.WorldNewsKit;

// Asks a chat model for an answer: (system prompt, user prompt) -> text. The host decides which
// model and server, so the kit doesn't depend on the server's Ollama service.
public delegate Task<string> TextGenerator(string system, string prompt, CancellationToken ct);

public sealed record SummaryOptions
{
    // Only events at least this widely covered are summarized.
    public int MinOutlets { get; init; } = 3;
    public int PerRun { get; init; } = 3;
    public TimeSpan Window { get; init; } = TimeSpan.FromHours(24);
    // A small model on a shared CPU takes tens of seconds; 2 minutes is the app's usual ceiling.
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
    // About 2,000 tokens of Latin script; scripts like Japanese can use up to a token a character,
    // so this still fits an 8k context.
    public int MaxPromptChars { get; init; } = 6000;
}

public sealed record SummaryRunReport(int Written, IReadOnlyList<string> Notes);

// An event due a summary, with the prompt to answer, for a summarizer outside the server (the Mac
// app's local model). ArticleCount comes back with the answer so the next one is due on growth.
public sealed record SummaryJob(string EventId, string Title, int ArticleCount, string SystemPrompt, string Prompt);

// Writes an English headline and summary for the busiest events, from their reports' headlines
// and outlets' descriptions (never fetched article text). An event is summarized again only once
// it has grown (see WorldNewsStore.EventsDueSummary), and every version is kept. Since 06-11-26 the
// answer also compares the coverage (what each outlet or country puts first, where they disagree),
// for the top of the event's document.
public sealed partial class EventSummarizer(WorldNewsStore store, TextGenerator generate, string model, TimeProvider time,
    Func<DateTimeOffset, string> formatTime, SummaryOptions options)
{
    public const string SystemPrompt = """
        You summarize news coverage of one event from the reports listed. The reports come from outlets in many countries, languages, and political viewpoints.
        Rules:
        - State only facts and viewpoints the headlines and descriptions give. If a detail (a number, a date, a name, who did what) isn't there, leave it out.
        - Don't guess anyone's role, team or side. Fewer facts are better than a wrong one.
        - Stay neutral and include differing perspectives (supporters, critics, government, opposition, domestic and international outlets) when present in the reports, without taking a side.
        - Write in English, in your own words, without copying sentences.
        Answer in exactly this form:
        HEADLINE: one plain English headline, at most 12 words
        SUMMARY: 3 to 5 short sentences on what happened, where, who is involved, and the wider context or competing viewpoints across the outlets.
        COMPARISON: 2 to 6 lines, each starting with "- ". Each line is one point about how the coverage compares, naming together the outlets that share it (never one line per outlet): how different outlets, countries, or political perspectives frame the story, what each puts first or leaves out, any number or claim they disagree on (name the outlets on each side), and anything only some of them report. If they all tell the same story, write one line saying so.
        """;

    // The events due a summary now, oldest growth first, for another machine to write.
    public IReadOnlyList<SummaryJob> Jobs(int limit) =>
        store.EventsDueSummary(time.GetUtcNow() - options.Window, options.MinOutlets, limit)
            .Select(e => new SummaryJob(e.Id, e.Title, e.ArticleCount, SystemPrompt,
                EventDocument.ToPrompt(e, store.ArticlesForEvent(e.Id), formatTime, options.MaxPromptChars)))
            .ToList();

    // Saves another machine's answer for a job. Returns what went wrong, or null once saved.
    public string? Save(string eventId, string answer, string writtenBy, int articleCount)
    {
        if (store.Event(eventId) is null) return "That event isn't there any more.";
        if (Parse(answer) is not { } parsed) return "That answer has no usable summary.";
        store.SaveSummary(eventId, parsed.Headline, parsed.Text, writtenBy, articleCount, time.GetUtcNow(), ParseComparison(answer));
        return null;
    }

    public async Task<SummaryRunReport> RunAsync(CancellationToken ct)
    {
        var notes = new List<string>();
        var written = 0;
        if (options.PerRun <= 0) return new SummaryRunReport(0, notes);

        foreach (var e in store.EventsDueSummary(time.GetUtcNow() - options.Window, options.MinOutlets, options.PerRun))
        {
            var prompt = EventDocument.ToPrompt(e, store.ArticlesForEvent(e.Id), formatTime, options.MaxPromptChars);
            string raw;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(options.Timeout);
                try
                {
                    raw = await generate(SystemPrompt, prompt, timeout.Token);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // The model is down or too slow: the rest would fail the same way, so wait for the next read.
                    notes.Add(ex is OperationCanceledException
                        ? $"{model} didn't write a summary within {options.Timeout.TotalSeconds:0} seconds"
                        : $"{model} couldn't write a summary: {ex.Message}");
                    break;
                }
            }

            if (Parse(raw) is not { } parsed)
            {
                notes.Add($"{model} gave no usable summary for \"{e.Title}\"");
                continue;
            }
            store.SaveSummary(e.Id, parsed.Headline, parsed.Text, model, e.ArticleCount, time.GetUtcNow(), ParseComparison(raw));
            written++;
        }
        return new SummaryRunReport(written, notes);
    }

    // "HEADLINE: …" and "SUMMARY: …", tolerating markdown bold, a reasoning model's <think> block
    // and a missing headline. Null when there's no real summary.
    public static (string? Headline, string Text)? Parse(string raw)
    {
        var text = Think().Replace(raw ?? string.Empty, string.Empty).Replace("**", string.Empty).Trim();
        var headline = Field(text, Headline());
        var summaryAt = SummaryLabel().Match(text);
        var comparisonAt = ComparisonLabel().Match(text);
        var start = summaryAt.Success ? summaryAt.Index + summaryAt.Length : 0;
        var end = comparisonAt.Success && comparisonAt.Index >= start ? comparisonAt.Index : text.Length;
        var summary = text[start..end];
        summary = Whitespace().Replace(HeadlineLine().Replace(summary, string.Empty), " ").Trim();
        if (summary.Length < 40) return null;
        return (headline is { Length: > 0 and <= 160 } ? headline.Trim('"', '“', '”', ' ') : null, summary);
    }

    // The COMPARISON lines, without their bullets: up to MaxComparisonLines, each a real sentence.
    // None when the model left it out (an answer from before 06-11-26 has none either).
    public const int MaxComparisonLines = 6;

    public static IReadOnlyList<string> ParseComparison(string raw)
    {
        var text = Think().Replace(raw ?? string.Empty, string.Empty).Replace("**", string.Empty);
        var at = ComparisonLabel().Match(text);
        if (!at.Success) return [];
        var rest = text[(at.Index + at.Length)..];
        if (OtherLabel().Match(rest) is { Success: true } next) rest = rest[..next.Index];
        return rest.Split('\n')
            .Select(line => Whitespace().Replace(Bullet().Replace(line.Trim(), string.Empty), " ").Trim())
            .Where(line => line.Length >= 12)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxComparisonLines)
            .ToList();
    }

    private static string? Field(string text, Regex pattern) =>
        pattern.Match(text) is { Success: true } match ? match.Groups[1].Value.Trim() : null;

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Think();

    [GeneratedRegex(@"^\s*#*\s*HEADLINE\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex Headline();

    [GeneratedRegex(@"^\s*#*\s*HEADLINE\s*:.*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex HeadlineLine();

    [GeneratedRegex(@"^\s*#*\s*SUMMARY\s*:", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SummaryLabel();

    [GeneratedRegex(@"^\s*#*\s*COMPARISON\s*:", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ComparisonLabel();

    [GeneratedRegex(@"^\s*#*\s*(HEADLINE|SUMMARY)\s*:", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex OtherLabel();

    [GeneratedRegex(@"^([-*•–]|\d+[.)])\s*")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
