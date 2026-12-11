using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.WorldNewsKit;

// One report from one outlet. Language and Country are English names ("Turkish", "Turkey").
// GroupHint ties together reports a feed already says are the same story (a Google News item
// and the related coverage listed under it), so they land in one event. Snippet is the outlet's
// own short description from its feed (Google News reports have none).
public sealed record WorldArticle(
    string Id,
    string Url,
    string Title,
    string Outlet,
    string Language,
    string Country,
    DateTimeOffset SeenAt,
    string Feed,
    string? GroupHint = null,
    string? Snippet = null)
{
    public ReportTranslation? English { get; init; }
    // When the report was fetched, set only when its own feed gave a publication date (SeenAt), so
    // FetchedAt - SeenAt is how late the source was seen after publishing (19-11-26).
    public DateTimeOffset? FetchedAt { get; init; }
    // Until its English arrives a report shows its own headline, marked by NeedsEnglish (10-12-26, Grant:
    // never "English translation pending"); opening its story translates it (TranslateStoryNowAsync).
    public string DisplayTitle => English?.Headline ?? Title;
    public bool NeedsEnglish => English is null && !HeadlineTranslator.IsEnglish(Language);
    // English to read (05-12-26, Grant reads English only): an English report, or one with an English
    // headline. Anything else stays off the page until it's translated.
    public bool IsReadable => English is not null || HeadlineTranslator.IsEnglish(Language);
    public string? DisplayDescription => English?.Description ??
        (HeadlineTranslator.IsEnglish(Language) ? Snippet : null);
}

public static partial class ArticleNormalizer
{
    private static readonly string[] TrackingPrefixes = ["utm_", "fbclid", "gclid", "ocid", "cmpid", "ref"];

    // One id per story URL, whichever feed it came through: lower-case host without "www.",
    // no fragment, no tracking parameters, no trailing slash.
    public static string CanonicalUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return url.Trim();
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        var query = string.Join('&', uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => !TrackingPrefixes.Any(prefix => pair.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))));
        var path = uri.AbsolutePath.Length > 1 ? uri.AbsolutePath.TrimEnd('/') : string.Empty;
        return $"{uri.Scheme}://{host}{path}{(query.Length > 0 ? "?" + query : string.Empty)}";
    }

    public static string IdFor(string url) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalUrl(url))))[..32];

    // Feed titles arrive HTML-encoded and GDELT spaces out punctuation ("Flut : Zahl", "sel , o").
    public static string CleanTitle(string title)
    {
        var text = WebUtility.HtmlDecode(title ?? string.Empty);
        text = SpacedPunctuation().Replace(text, "$1");
        return Whitespace().Replace(text, " ").Trim();
    }

    // A feed's description as plain text: tags and entities gone, cut at a word near maxLength.
    // Empty when nothing is left or it only repeats the headline.
    public static string? CleanSnippet(string? html, string title, int maxLength = 500)
    {
        var text = CleanTitle(Tags().Replace(WebUtility.HtmlDecode(html ?? string.Empty), " "));
        if (text.Length == 0 || string.Equals(text, title, StringComparison.OrdinalIgnoreCase)) return null;
        if (text.Length <= maxLength) return text;
        var cut = text.LastIndexOf(' ', maxLength);
        return text[..(cut > maxLength / 2 ? cut : maxLength)].TrimEnd(',', ';', ':', ' ') + "…";
    }

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+([,:;.!?])(?=\s|$)")]
    private static partial Regex SpacedPunctuation();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
