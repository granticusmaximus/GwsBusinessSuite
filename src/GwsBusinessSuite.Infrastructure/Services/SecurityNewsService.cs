using CodeHollow.FeedReader;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Key-less security news RSS (each confirmed live 04-12-26), read with the CodeHollow.FeedReader
// package the briefing and news services already use. The last week, at most 12 articles a feed,
// cached for 30 minutes. A feed that fails is skipped; the rest still show.
public sealed class SecurityNewsService(HttpClient httpClient, IMemoryCache cache, ILogger<SecurityNewsService> logger) : ISecurityNewsService
{
    private const string CacheKey = "security-news:recent";
    private const int PerFeed = 12;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    internal sealed record Feed(string Name, string Url, bool PlainIps);

    internal static readonly Feed[] Feeds =
    [
        new("SANS ISC", "https://isc.sans.edu/rssfeed_full.xml", PlainIps: true),
        new("CISA", "https://www.cisa.gov/cybersecurity-advisories/all.xml", false),
        new("BleepingComputer", "https://www.bleepingcomputer.com/feed/", false),
        new("The Record", "https://therecord.media/feed", false),
        new("Unit 42", "https://unit42.paloaltonetworks.com/feed/", false),
        new("The Hacker News", "https://feeds.feedburner.com/TheHackersNews", false),
        new("WeLiveSecurity", "https://www.welivesecurity.com/en/rss/feed/", false),
        new("Mastodon · #infosec", "https://mastodon.social/tags/infosec.rss", false),
        // 06-12-26: more key-less sources, each answering that day.
        new("UK NCSC", "https://www.ncsc.gov.uk/api/1/services/v1/report-rss-feed.xml", false),
        new("CERT-FR", "https://www.cert.ssi.gouv.fr/feed/", false),
        new("Cisco Talos", "https://blog.talosintelligence.com/rss/", false),
        new("Securelist", "https://securelist.com/feed/", false),
        new("Project Zero", "https://googleprojectzero.blogspot.com/feeds/posts/default", false),
        new("Krebs on Security", "https://krebsonsecurity.com/feed/", false),
    ];

    public async Task<IReadOnlyList<SecurityNewsItem>> RecentAsync(CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue(CacheKey, out IReadOnlyList<SecurityNewsItem>? cached) && cached is not null) return cached;
        var results = await Task.WhenAll(Feeds.Select(feed => ReadAsync(feed, cancellationToken)));
        var items = results.SelectMany(r => r).OrderByDescending(i => i.Published ?? DateTimeOffset.MinValue).ToList();
        // A short cache when every feed failed, so a blip isn't remembered for half an hour.
        cache.Set(CacheKey, (IReadOnlyList<SecurityNewsItem>)items, items.Count == 0 ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(30));
        return items;
    }

    private async Task<IReadOnlyList<SecurityNewsItem>> ReadAsync(Feed feed, CancellationToken cancellationToken)
    {
        try
        {
            return Parse(feed, await httpClient.GetStringAsync(feed.Url, cancellationToken), DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or FormatException)
        {
            logger.LogInformation(ex, "Security news feed {Feed} didn't answer", feed.Name);
            return [];
        }
    }

    // An untitled post's first 100 characters, cut at a word.
    internal static string TitleFrom(string plain)
    {
        if (plain.Length <= 100) return plain;
        var cut = plain.LastIndexOf(' ', 99);
        return plain[..(cut > 40 ? cut : 100)].TrimEnd('.', ',', ';', ':', ' ') + "…";
    }

    internal static IReadOnlyList<SecurityNewsItem> Parse(Feed feed, string xml, DateTimeOffset now)
    {
        var items = new List<SecurityNewsItem>();
        foreach (var item in FeedReader.ReadFromString(xml).Items)
        {
            if (!Uri.TryCreate(item.Link?.Trim(), UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps) continue;
            DateTimeOffset? published = item.PublishingDate is { } date ? new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc)) : null;
            if (published is { } at && now - at > MaxAge) continue;
            var body = SecurityNewsText.PlainText(string.IsNullOrWhiteSpace(item.Content) ? item.Description : item.Content);
            var summary = SecurityNewsText.Summary(SecurityNewsText.PlainText(item.Description is { Length: > 0 } d ? d : body));
            // Mastodon posts have no title (05-12-26: every one was skipped), so the post's opening words stand in.
            var title = SecurityNewsText.PlainText(item.Title);
            if (title.Length == 0) title = TitleFrom(body);
            if (title.Length == 0) continue;
            items.Add(new SecurityNewsItem(feed.Name, title, summary, link.ToString(), published,
                SecurityNewsText.Indicators(body, feed.PlainIps)));
            if (items.Count == PerFeed) break;
        }
        return items;
    }
}
