using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.OllamaKit;

// What someone pastes into SentinelGPT (12-12-26, Grant): a message is shown back formatted, never as
// source. Markdown is already the chat's own format; HTML (a copied page's source, an email body) is
// turned into the same Markdown here, so the Mac tab and the web panel each have one thing to draw.
// Only structure and text survive: scripts, styles and comments go, and everything that's left is
// still escaped again by whichever renderer draws it.
public static partial class PastedText
{
    // Markdown out. Text that isn't HTML comes back exactly as it was.
    public static string ToMarkdown(string? text)
    {
        var value = (text ?? string.Empty).Replace("\r\n", "\n");
        return LooksLikeHtml(value) ? FromHtml(value) : value;
    }

    // Two of the common tags, or one that's closed (a lone "<b>" in prose about HTML stays prose).
    public static bool LooksLikeHtml(string text)
    {
        var opens = KnownTag().Matches(text).Count;
        return opens >= 2 || (opens == 1 && ClosingTag().IsMatch(text));
    }

    private static string FromHtml(string html)
    {
        var text = Dropped().Replace(html, string.Empty);
        var kept = new List<string>();

        // <pre> first, so the code inside keeps its spacing and nothing below rewrites it.
        text = Pre().Replace(text, match =>
        {
            kept.Add("```\n" + WebUtility.HtmlDecode(AnyTag().Replace(match.Groups[1].Value, string.Empty)).Trim('\n') + "\n```");
            return $"\n\n\u0001{kept.Count - 1}\u0001\n\n";
        });
        text = ListItemEnd().Replace(text, string.Empty);
        text = Table().Replace(text, match => "\n\n" + TableMarkdown(match.Groups[1].Value) + "\n\n");
        text = OrderedList().Replace(text, match =>
        {
            var number = 0;
            return "\n" + ListItem().Replace(match.Groups[1].Value, _ => $"\n{++number}. ") + "\n";
        });
        text = ListItem().Replace(text, "\n- ");
        text = Heading().Replace(text, match =>
            $"\n\n{new string('#', match.Groups[1].Value[0] - '0')} {Inline(match.Groups[2].Value).Trim()}\n\n");
        text = Blockquote().Replace(text, match =>
            "\n\n" + string.Join('\n', Inline(match.Groups[1].Value).Trim().Split('\n').Select(line => "> " + line.Trim())) + "\n\n");
        text = Inline(text);
        text = Break().Replace(text, "\n");
        text = Rule().Replace(text, "\n\n---\n\n");
        text = BlockTag().Replace(text, "\n\n");
        text = AnyTag().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text).Replace(' ', ' ');
        text = string.Join('\n', text.Split('\n').Select(line => line.TrimEnd()));
        text = BlankRuns().Replace(text, "\n\n").Trim();
        return Kept().Replace(text, match => kept[int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]);
    }

    private static string Inline(string html)
    {
        var text = Strong().Replace(html, match => Wrap(match.Groups[2].Value, "**"));
        text = Emphasis().Replace(text, match => Wrap(match.Groups[2].Value, "*"));
        text = Struck().Replace(text, match => Wrap(match.Groups[2].Value, "~~"));
        text = Code().Replace(text, match => "`" + match.Groups[1].Value + "`");
        text = Image().Replace(text, match => match.Groups[1].Value);
        return Anchor().Replace(text, match =>
        {
            var url = WebUtility.HtmlDecode(match.Groups[1].Value);
            var label = AnyTag().Replace(match.Groups[2].Value, string.Empty).Trim();
            if (label.Length == 0) return string.Empty;
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                ? $"[{label}]({url})" : label;
        });
    }

    // A mark only around words: "<b> </b>" would otherwise leave "** **" behind.
    private static string Wrap(string inner, string mark) =>
        inner.Trim().Length == 0 ? inner : $"{mark}{inner.Trim()}{mark}";

    private static string TableMarkdown(string table)
    {
        var rows = Row().Matches(table)
            .Select(row => Cell().Matches(row.Groups[1].Value)
                .Select(cell => WebUtility.HtmlDecode(AnyTag().Replace(Inline(cell.Groups[1].Value), " ")).Replace('|', '/').Trim())
                .Select(cell => Spaces().Replace(cell, " "))
                .ToList())
            .Where(cells => cells.Count > 0)
            .ToList();
        if (rows.Count == 0) return string.Empty;
        var lines = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            lines.Append("| ").AppendJoin(" | ", rows[i]).Append(" |\n");
            if (i == 0) lines.Append('|').AppendJoin('|', rows[0].Select(_ => " --- ")).Append("|\n");
        }
        return lines.ToString().TrimEnd();
    }

    [GeneratedRegex(@"<(?:p|br|div|span|b|strong|i|em|u|s|del|strike|h[1-6]|ul|ol|li|a|code|pre|blockquote|table|thead|tbody|tr|td|th|hr|img|section|article)\b[^>]*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex KnownTag();

    [GeneratedRegex(@"</(?:p|div|span|b|strong|i|em|u|s|del|strike|h[1-6]|ul|ol|li|a|code|pre|blockquote|table|tr|td|th|section|article)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ClosingTag();

    [GeneratedRegex(@"<!--.*?-->|<(script|style|head|template|noscript)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Dropped();

    [GeneratedRegex(@"<pre\b[^>]*>(.*?)</pre\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Pre();

    [GeneratedRegex(@"<table\b[^>]*>(.*?)</table\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Table();

    [GeneratedRegex(@"<tr\b[^>]*>(.*?)</tr\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Row();

    [GeneratedRegex(@"<t[hd]\b[^>]*>(.*?)</t[hd]\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Cell();

    [GeneratedRegex(@"<ol\b[^>]*>(.*?)</ol\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OrderedList();

    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItem();

    [GeneratedRegex(@"</li\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItemEnd();

    [GeneratedRegex(@"<h([1-6])\b[^>]*>(.*?)</h\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"<blockquote\b[^>]*>(.*?)</blockquote\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Blockquote();

    [GeneratedRegex(@"<(strong|b)\b[^>]*>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Strong();

    [GeneratedRegex(@"<(em|i)\b[^>]*>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"<(s|del|strike)\b[^>]*>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Struck();

    [GeneratedRegex(@"<code\b[^>]*>(.*?)</code\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Code();

    [GeneratedRegex(@"<img\b[^>]*?\balt\s*=\s*[""']([^""']*)[""'][^>]*>|<img\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Image();

    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*[""']([^""']*)[""'][^>]*>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex Break();

    [GeneratedRegex(@"<hr\b[^>]*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex Rule();

    [GeneratedRegex(@"</?(?:p|div|section|article|header|footer|main|ul|ol|li|thead|tbody|tfoot|dl|dt|dd|figure|figcaption)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTag();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankRuns();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex("\u0001(\\d+)\u0001")]
    private static partial Regex Kept();
}
