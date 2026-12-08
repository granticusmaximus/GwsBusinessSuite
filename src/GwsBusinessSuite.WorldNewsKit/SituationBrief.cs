using System.Text;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.WorldNewsKit;

public sealed record SituationBrief(
    string SituationId,
    string Text,
    string Model,
    int EventCount,
    DateTimeOffset CreatedAt);

public static partial class SituationBriefPrompt
{
    public const int MaxEventsInPrompt = 24;

    public const string SystemPrompt = """
        You are SentinelGPT, writing an evolution brief for a developing news story followed over multiple days.
        You get the situation's title and its events in chronological order, with coverage counts and summaries where available.
        Write 3 to 5 plain, factual sentences covering:
        1. How the story started and how it evolved from the earliest event to the latest.
        2. Any key shifts in claims, casualty/financial figures, or confirmed vs. disputed details over time.
        3. How different countries, regions, or sides of the political spectrum frame the developments.
        Use only the supplied events and summaries. Stay strictly neutral, no headings, no bullet lists, no markdown.
        """;

    public static string BuildPrompt(SituationOverview situation, IReadOnlyList<EventOverview> events,
        IReadOnlyDictionary<string, string?> summaries, Func<DateTimeOffset, string> formatTime)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Developing story: {situation.Title}");
        sb.AppendLine($"Span: {formatTime(situation.FirstSeen)} to {formatTime(situation.LastSeen)} · {situation.EventCount} events · {situation.OutletCount} outlets · {string.Join(", ", situation.Countries.Take(10))}");
        sb.AppendLine();
        sb.AppendLine("Chronological events:");
        foreach (var e in events.OrderBy(x => x.FirstSeen).Take(MaxEventsInPrompt))
        {
            var title = e.Headline ?? e.Title;
            sb.Append($"- {formatTime(e.FirstSeen)} ({e.OutletCount} outlets, {string.Join(", ", e.Countries.Take(4))}): {title}");
            if (summaries.TryGetValue(e.Id, out var summary) && !string.IsNullOrWhiteSpace(summary))
            {
                var clipped = summary.Length <= 260 ? summary : summary[..260].TrimEnd() + "…";
                sb.Append(" | ").Append(clipped);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static string Clean(string raw) =>
        Think().Replace(raw ?? string.Empty, string.Empty).Replace("**", string.Empty).Trim();

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Think();
}
