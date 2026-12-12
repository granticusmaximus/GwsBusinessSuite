using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.SentinelAgentKit;

// The Mac tab's messages (29-11-26 redesign; both sides since 12-12-26): SentinelGPT writes Markdown,
// people paste Markdown or HTML, and a plain label showed the asterisks, hashes and tags. This turns
// any of it into runs of text with a style each, which the app draws as spans, so no message is ever
// shown as source:
//   headings, **bold**, *italic*, ***both***, ~~struck~~, `code`, [links](…), <https://…> and bare
//   URLs; fenced code; tables as aligned columns under a rule; "- " and "* " bullets as "•", task
//   boxes as ☐/☑, numbered lists as written; "> " quotes; --- as a line; \* escapes. Pasted HTML goes
//   through PastedText first.
public static partial class ChatMarkdown
{
    public enum Style { Plain, Bold, Italic, BoldItalic, Strike, Code, Heading, Link, Quote, Muted }

    public sealed record Run(string Text, Style Style, string? Url = null);

    private const string RuleLine = "────────────────────";

    public static IReadOnlyList<Run> Parse(string? text)
    {
        var runs = new List<Run>();
        var lines = PastedText.ToMarkdown(text).Split('\n');
        var fence = (string?)null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            var last = i == lines.Length - 1;

            if (Fence().Match(trimmed) is { Success: true } marker && (fence is null || trimmed.StartsWith(fence, StringComparison.Ordinal)))
            {
                fence = fence is null ? marker.Groups[1].Value : null;
                continue;
            }
            if (fence is not null)
            {
                Add(runs, line + (last ? string.Empty : "\n"), Style.Code);
                continue;
            }

            if (TableStarts(lines, i))
            {
                var end = i;
                while (end < lines.Length && lines[end].Contains('|') && lines[end].Trim().Length > 0) end++;
                Table(runs, lines[i..end]);
                i = end - 1;
                if (end < lines.Length) Add(runs, "\n", Style.Plain);
                continue;
            }

            if (i + 1 < lines.Length && trimmed.Length > 0 && SetextRule().IsMatch(lines[i + 1].Trim()))
            {
                Inline(runs, trimmed, Style.Heading);
                i++;
            }
            else if (Heading().Match(trimmed) is { Success: true } heading)
            {
                Inline(runs, heading.Groups[1].Value.TrimEnd('#', ' '), Style.Heading);
            }
            else if (HorizontalRule().IsMatch(trimmed))
            {
                Add(runs, RuleLine, Style.Muted);
            }
            else if (Quote().Match(line) is { Success: true } quote)
            {
                Add(runs, "▎ ", Style.Muted);
                Inline(runs, quote.Groups[1].Value, Style.Quote);
            }
            else if (Task().Match(line) is { Success: true } task)
            {
                var done = task.Groups[2].Value is "x" or "X";
                Add(runs, Indent(task.Groups[1].Value) + (done ? "☑ " : "☐ "), Style.Plain);
                Inline(runs, task.Groups[3].Value, done ? Style.Strike : Style.Plain);
            }
            else if (Bullet().Match(line) is { Success: true } bullet)
            {
                Add(runs, Indent(bullet.Groups[1].Value) + "• ", Style.Plain);
                Inline(runs, bullet.Groups[2].Value, Style.Plain);
            }
            else if (Numbered().Match(line) is { Success: true } numbered)
            {
                Add(runs, Indent(numbered.Groups[1].Value) + numbered.Groups[2].Value + ". ", Style.Plain);
                Inline(runs, numbered.Groups[3].Value, Style.Plain);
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

    // A table: a row of cells over a |---| rule. Drawn as columns padded to line up in the fixed
    // face, a rule under the header and no pipes, with the cells' own marks taken off.
    private static bool TableStarts(string[] lines, int i) =>
        i + 1 < lines.Length && lines[i].Contains('|') && TableRule().IsMatch(lines[i + 1].Trim());

    private static void Table(List<Run> runs, string[] rows)
    {
        var cells = rows.Where(row => !TableRule().IsMatch(row.Trim()))
            .Select(row => SplitRow(row).Select(cell => PlainText(InlineRuns(cell))).ToList())
            .ToList();
        var columns = cells.Max(row => row.Count);
        var widths = Enumerable.Range(0, columns).Select(c => cells.Max(row => c < row.Count ? row[c].Length : 0)).ToList();
        string Line(List<string> row) => string.Join("  ", Enumerable.Range(0, columns)
            .Select(c => (c < row.Count ? row[c] : string.Empty).PadRight(widths[c]))).TrimEnd();

        var table = new StringBuilder(Line(cells[0])).Append('\n')
            .Append(string.Join("  ", widths.Select(width => new string('─', Math.Max(width, 1)))));
        foreach (var row in cells.Skip(1)) table.Append('\n').Append(Line(row));
        Add(runs, table.ToString(), Style.Code);
    }

    private static IEnumerable<string> SplitRow(string row)
    {
        var trimmed = row.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal)) trimmed = trimmed[..^1];
        return CellSplit().Split(trimmed).Select(cell => cell.Replace("\\|", "|").Trim());
    }

    private static string Indent(string leading) => new(' ', leading.Replace("\t", "    ").Length / 2 * 2);

    private static List<Run> InlineRuns(string text)
    {
        var runs = new List<Run>();
        Inline(runs, text, Style.Plain);
        return runs;
    }

    // Marks inside a line; the rest takes the line's own style. A mark inside a mark keeps both
    // (bold inside a quote stays a quote; italic inside bold is bold italic).
    private static void Inline(List<Run> runs, string text, Style style)
    {
        var at = 0;
        foreach (Match match in InlineMark().Matches(text))
        {
            if (match.Index > at) Add(runs, text[at..match.Index], style);
            var groups = match.Groups;
            if (groups["esc"].Success) Add(runs, groups["esc"].Value, style);
            else if (groups["code"].Success) Add(runs, groups["code"].Value.Trim(), Style.Code);
            else if (groups["label"].Success) Add(runs, groups["label"].Value.Length > 0 ? groups["label"].Value : groups["url"].Value, Style.Link, groups["url"].Value);
            else if (groups["auto"].Success) Add(runs, groups["auto"].Value, Style.Link, groups["auto"].Value);
            else if (groups["bare"].Success) Add(runs, groups["bare"].Value, Style.Link, groups["bare"].Value);
            else if (groups["both"].Success) Inline(runs, groups["both"].Value, Combine(style, Style.BoldItalic));
            else if (groups["bold"].Success) Inline(runs, groups["bold"].Value, Combine(style, Style.Bold));
            else if (groups["bold2"].Success) Inline(runs, groups["bold2"].Value, Combine(style, Style.Bold));
            else if (groups["strike"].Success) Inline(runs, groups["strike"].Value, Combine(style, Style.Strike));
            else if (groups["ital"].Success) Inline(runs, groups["ital"].Value, Combine(style, Style.Italic));
            else Inline(runs, groups["ital2"].Value, Combine(style, Style.Italic));
            at = match.Index + match.Length;
        }
        if (at < text.Length) Add(runs, text[at..], style);
    }

    private static Style Combine(Style outer, Style mark) => outer switch
    {
        Style.Heading or Style.Quote or Style.Code or Style.Link => outer,
        Style.Bold when mark is Style.Italic => Style.BoldItalic,
        Style.Italic when mark is Style.Bold => Style.BoldItalic,
        Style.BoldItalic => Style.BoldItalic,
        _ => mark
    };

    private static void Add(List<Run> runs, string text, Style style, string? url = null)
    {
        if (text.Length == 0) return;
        if (url is null && runs.Count > 0 && runs[^1] is { Url: null } previous && previous.Style == style)
            runs[^1] = previous with { Text = previous.Text + text };
        else
            runs.Add(new Run(text, style, url));
    }

    [GeneratedRegex(@"^(`{3,}|~{3,})")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?$")]
    private static partial Regex TableRule();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex CellSplit();

    [GeneratedRegex(@"^#{1,6}\s+(.+)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^={3,}$")]
    private static partial Regex SetextRule();

    [GeneratedRegex(@"^(?:(?:\*\s*){3,}|(?:-\s*){3,}|(?:_\s*){3,})$")]
    private static partial Regex HorizontalRule();

    [GeneratedRegex(@"^\s*>+\s?(.*)$")]
    private static partial Regex Quote();

    [GeneratedRegex(@"^(\s*)[-*+]\s+\[([ xX])\]\s+(.*)$")]
    private static partial Regex Task();

    [GeneratedRegex(@"^(\s*)[-*+]\s+(.*)$")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"^(\s*)(\d{1,9})[.)]\s+(.*)$")]
    private static partial Regex Numbered();

    [GeneratedRegex(
        @"\\(?<esc>[\\`*_{}\[\]()#+\-.!~|>])" +
        @"|(?<tick>`+)(?<code>.+?)\k<tick>" +
        @"|!?\[(?<label>[^\]]*)\]\((?<url>[^)\s]+)(?:\s+""[^""]*"")?\)" +
        @"|<(?<auto>(?:https?://|mailto:)[^>\s]+)>" +
        @"|(?<bare>https?://[^\s<>()\]]*[^\s<>()\].,;:!?'""])" +
        @"|\*\*\*(?<both>[^*\n]+?)\*\*\*" +
        @"|\*\*(?<bold>[^\n]+?)\*\*" +
        @"|(?<![\w_])__(?<bold2>[^_\n]+?)__(?![\w_])" +
        @"|~~(?<strike>[^~\n]+?)~~" +
        @"|(?<![*\w])\*(?![\s*])(?<ital>[^*\n]+?)(?<![\s*])\*(?![*\w])" +
        @"|(?<![\w_])_(?![\s_])(?<ital2>[^_\n]+?)(?<![\s_])_(?![\w_])")]
    private static partial Regex InlineMark();
}
