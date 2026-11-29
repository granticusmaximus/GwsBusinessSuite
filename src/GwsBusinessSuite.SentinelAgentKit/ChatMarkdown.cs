using System.Text;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.SentinelAgentKit;

// The Mac tab's answers (29-11-26 redesign): SentinelGPT writes Markdown, and a plain label showed the
// asterisks and hashes. This turns it into runs of text with a style each, which the app draws as
// spans: headings and **bold** in bold, `code` and tables in a fixed-width face, [links](…) tappable,
// "- " bullets as "•". Anything else stays as written.
public static partial class ChatMarkdown
{
    public enum Style { Plain, Bold, Code, Heading, Link }

    public sealed record Run(string Text, Style Style, string? Url = null);

    public static IReadOnlyList<Run> Parse(string? markdown)
    {
        var runs = new List<Run>();
        var lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            var last = i == lines.Length - 1;
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence || IsTableRow(trimmed))
            {
                if (!IsTableRule(trimmed)) Add(runs, line + (last ? string.Empty : "\n"), Style.Code);
                continue;
            }

            if (Heading().Match(trimmed) is { Success: true } heading)
            {
                Inline(runs, heading.Groups[1].Value, Style.Heading);
            }
            else if (Bullet().Match(line) is { Success: true } bullet)
            {
                Add(runs, bullet.Groups[1].Value + "• ", Style.Plain);
                Inline(runs, bullet.Groups[2].Value, Style.Plain);
            }
            else
            {
                Inline(runs, line, Style.Plain);
            }
            if (!last) Add(runs, "\n", Style.Plain);
        }
        return runs;
    }

    public static string PlainText(IReadOnlyList<Run> runs)
    {
        var text = new StringBuilder();
        foreach (var run in runs) text.Append(run.Text);
        return text.ToString();
    }

    // **bold**, `code` and [text](url) inside a line; the rest takes the line's own style.
    private static void Inline(List<Run> runs, string text, Style style)
    {
        var at = 0;
        foreach (Match match in InlineMark().Matches(text))
        {
            if (match.Index > at) Add(runs, text[at..match.Index], style);
            if (match.Groups["bold"].Success) Add(runs, match.Groups["bold"].Value, style == Style.Heading ? Style.Heading : Style.Bold);
            else if (match.Groups["code"].Success) Add(runs, match.Groups["code"].Value, Style.Code);
            else Add(runs, match.Groups["label"].Value, Style.Link, match.Groups["url"].Value);
            at = match.Index + match.Length;
        }
        if (at < text.Length) Add(runs, text[at..], style);
    }

    private static void Add(List<Run> runs, string text, Style style, string? url = null)
    {
        if (text.Length == 0) return;
        if (url is null && runs.Count > 0 && runs[^1] is { Url: null } previous && previous.Style == style)
            runs[^1] = previous with { Text = previous.Text + text };
        else
            runs.Add(new Run(text, style, url));
    }

    private static bool IsTableRow(string line) => line.Length > 1 && line[0] == '|' && line.TrimEnd().EndsWith('|');

    private static bool IsTableRule(string line) => IsTableRow(line) && line.All(character => character is '|' or '-' or ':' or ' ');

    [GeneratedRegex(@"^#{1,6}\s+(.+)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(\s*)[-*+]\s+(.*)$")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"\*\*(?<bold>[^*]+)\*\*|`(?<code>[^`]+)`|\[(?<label>[^\]]+)\]\((?<url>[^)\s]+)\)")]
    private static partial Regex InlineMark();
}
