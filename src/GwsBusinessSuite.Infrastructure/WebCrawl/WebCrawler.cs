using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.WebCrawl;

public sealed record WorldNewsImportResult(int Scanned, int Eligible, int Added);

public sealed class WebCrawlOptions
{
    public const string SectionName = "WebCrawl";
    public bool Enabled { get; set; } = true;
    public string DatabasePath { get; set; } = "/app/data/webcrawl.db";
    // Fetches a day, spread over the day so discovery keeps going around the clock.
    public int DailyPageLimit { get; set; } = 4000;
    public int RetentionDays { get; set; } = 14;
    // The least wait between two fetches from one site (robots.txt's Crawl-delay can ask for more).
    public int MinDelaySeconds { get; set; } = 10;
    // Sites found through links and added to the crawl each day.
    public int MaxNewSitesPerDay { get; set; } = 40;
    // How far into a site from its home page, feed or sitemap.
    public int MaxDepth { get; set; } = 3;
    public int ParallelSites { get; set; } = 6;
    public int StartupDelaySeconds { get; set; } = 120;
    // Search complements feed/sitemap traversal by finding fresh publisher pages that have not
    // reached a feed yet. Results still enter the robots-aware crawler and only known news hosts
    // are accepted.
    public bool ActiveNewsDiscovery { get; set; } = true;
    // The background loop checks this often; each query keeps its own durable next-run time so
    // productive watches stay frequent while repeated zero-yield watches back off.
    public int NewsDiscoveryIntervalMinutes { get; set; } = 5;
    public int NewsDiscoveryQueriesPerCycle { get; set; } = 6;
    public int NewsDiscoveryProductiveIntervalMinutes { get; set; } = 10;
    public int NewsDiscoveryQuietMaxIntervalMinutes { get; set; } = 60;
    // Searches one Pull latest runs at most (its own queries first, 18-11-26).
    public int ManualDiscoveryQueries { get; set; } = 10;
    public string[] NewsDiscoveryQueries { get; set; } =
    [
        "breaking world news today",
        "latest Africa news today",
        "latest Asia Pacific news today",
        "latest Europe news today",
        "latest Middle East news today",
        "latest Latin America news today",
        "latest North America news today",
        "latest conflict security diplomacy news",
        "latest severe weather disaster news",
        "latest global economy markets business news",
        "latest technology cybersecurity news",
        "latest public health science news",
        "latest climate energy news",
        "latest elections government policy news",
        "latest politics parliament congress legislation news"
    ];
}

// Media Watch's web crawler (see IWebCrawlService). Polite by design: it reads each site's
// robots.txt and keeps to it, waits between fetches from one site, names itself in its
// User-Agent, keeps to a daily allowance, and only fetches public addresses on the web ports
// (AutomationDestinationValidator checks every connection, redirects included).
public sealed class WebCrawler(
    IHttpClientFactory httpClientFactory,
    IServiceScopeFactory scopeFactory,
    IOptions<WebCrawlOptions> options,
    TimeProvider time,
    ILogger<WebCrawler> logger,
    IOllamaWebSearchService? webSearch = null) : IWebCrawlService
{
    public const string HttpClientName = "webcrawl";
    public const string ProductToken = "GwsBusinessSuite-MediaWatch";
    public const string UserAgent = "Mozilla/5.0 (compatible; GwsBusinessSuite-MediaWatch/1.0; +https://www.gwsapp.net)";
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MinTextLength = 300;
    private const int FeedEverySeconds = 2 * 3600;
    private const int SitemapEverySeconds = 6 * 3600;
    private const int HomeEverySeconds = 6 * 3600;
    private const int FoundHomeEverySeconds = 7 * 86400;
    private static readonly TimeSpan RobotsFor = TimeSpan.FromDays(1);
    // Social networks, link shorteners, app stores and sign-in pages: no articles, and most refuse crawlers.
    private static readonly string[] SkippedHosts =
    [
        "facebook.com", "twitter.com", "x.com", "instagram.com", "linkedin.com", "youtube.com", "youtu.be", "tiktok.com",
        "pinterest.com", "t.co", "bit.ly", "apps.apple.com", "play.google.com", "accounts.google.com", "google.com",
        "whatsapp.com", "wa.me", "t.me", "telegram.me", "reddit.com", "threads.net", "bsky.app", "mastodon.social", "amazon.com"
    ];

    private readonly Lazy<WebCrawlStore> _store = new(() => new WebCrawlStore(options.Value.DatabasePath));
    private WebCrawlStore Store => _store.Value;

    public async Task<KeptPage?> GetKeptPageAsync(string url, CancellationToken ct = default)
    {
        if (!File.Exists(options.Value.DatabasePath)) return null;
        var page = await Store.GetPageAsync(url);
        return page is { } p && !string.IsNullOrWhiteSpace(p.Body) ? new KeptPage(url, p.Title, p.Body, p.Published) : null;
    }
    private long NowMs => time.GetUtcNow().ToUnixTimeMilliseconds();
    private DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
    private int MinDelayMs => Math.Max(1, options.Value.MinDelaySeconds) * 1000;
    private int _newsDiscoveryQuery;
    private const string DiscoveryAttemptMark = "news-discovery-attempt";
    private const string DiscoverySearchCounter = "news-discovery-searches";
    private const string DiscoveryReturnedCounter = "news-discovery-returned";
    private const string DiscoveryEligibleCounter = "news-discovery-eligible";
    private const string DiscoveryResultCounter = "news-discovery-results";
    private const string DiscoveryFailureCounter = "news-discovery-failures";

    // Where crawling starts: every feed Media Watch and World News already read (topics' trusted
    // feeds, the curated tech blogs, World News's outlets) and those sites' home pages.
    public async Task SeedAsync(CancellationToken ct = default)
    {
        var feeds = OutletFeeds.Outlets.Select(o => o.Url).Concat(CuratedTechBlogFeeds.Feeds.Select(f => f.Url)).ToList();
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var trusted = await db.WatchedTopics.AsNoTracking().Select(t => t.TrustedFeedUrls).ToListAsync(ct);
            feeds.AddRange(trusted.SelectMany(t => t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        }
        var entries = new List<(string, string, bool, int, int, int)>();
        foreach (var feed in feeds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (WebPageReader.Normalize(feed, new Uri("https://localhost/")) is not { } url || url.IsLoopback) continue;
            await Store.EnsureSiteAsync(url.Host, Home(url), NowMs, MinDelayMs);
            entries.Add((url.AbsoluteUri, url.Host, true, FeedEverySeconds, 0, 9));
            entries.Add((Home(url), url.Host, true, HomeEverySeconds, 0, 7));
        }
        await Store.EnqueueAsync(entries, NowMs);
    }

    // One round: up to ParallelSites sites side by side, each fetching its next address. Paced so
    // the day's allowance is spread across the day. Returns how many addresses were taken.
    public async Task<int> CrawlOnceAsync(CancellationToken ct = default)
    {
        var settings = options.Value;
        var now = time.GetUtcNow();
        var allowance = Math.Min(settings.DailyPageLimit, 100 + (long)(settings.DailyPageLimit * now.TimeOfDay.TotalSeconds / 86400));
        var fetchedToday = await Store.GetCounterAsync(Today, "fetches");
        if (fetchedToday >= allowance) return 0;
        var batch = await Store.TakeNextAsync(NowMs, (int)Math.Min(settings.ParallelSites, allowance - fetchedToday));
        await Task.WhenAll(batch.Select(entry => FetchEntryAsync(entry, ct)));
        return batch.Count;
    }

    // Active discovery searches for current reporting and prioritizes exact article URLs. It is
    // intentionally not a general web importer: an answer is admitted only when its host belongs
    // to one of World News's configured publishers. Fetching still happens through CrawlOnceAsync,
    // so robots.txt, crawl delay, public-address validation and the daily allowance all apply.
    public async Task<int> DiscoverWorldNewsAsync(CancellationToken ct = default)
    {
        if (!options.Value.ActiveNewsDiscovery || webSearch?.IsConfigured != true) return 0;

        var configuredQueries = options.Value.NewsDiscoveryQueries
            .Select(query => query.Trim())
            .Where(query => query.Length is >= 2 and <= 500)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (configuredQueries.Length == 0) return 0;

        var publisherHosts = PublisherHosts();
        var queryCount = Math.Clamp(options.Value.NewsDiscoveryQueriesPerCycle, 1, configuredQueries.Length);
        var start = Interlocked.Add(ref _newsDiscoveryQuery, queryCount) - queryCount;
        var dueQueries = new List<(string Query, long NextAt)>();
        for (var offset = 0; offset < configuredQueries.Length; offset++)
        {
            var query = configuredQueries[(start + offset) % configuredQueries.Length];
            dueQueries.Add((query, await Store.GetMarkAsync(DiscoveryMark(query, "next")) ?? 0));
        }

        var selected = dueQueries.Where(item => item.NextAt <= NowMs).OrderBy(item => item.NextAt)
            .ThenBy(item => item.Query, StringComparer.Ordinal).Take(queryCount).Select(item => item.Query).ToList();
        var newUrls = 0;
        foreach (var query in selected)
        {
            ct.ThrowIfCancellationRequested();
            var queued = await SearchAndQueueAsync(query, publisherHosts, ct);
            if (queued is null)
            {
                await Store.SetMarkAsync(DiscoveryMark(query, "next"), NowMs + 5 * 60_000);
                continue;
            }
            newUrls += queued.Value;
            var emptyMark = DiscoveryMark(query, "empty");
            var emptyRuns = queued == 0 ? (await Store.GetMarkAsync(emptyMark) ?? 0) + 1 : 0;
            await Store.SetMarkAsync(emptyMark, emptyRuns);
            var minutes = queued > 0
                ? Math.Max(1, options.Value.NewsDiscoveryProductiveIntervalMinutes)
                : Math.Min(Math.Max(1, options.Value.NewsDiscoveryQuietMaxIntervalMinutes),
                    Math.Max(1, options.Value.NewsDiscoveryProductiveIntervalMinutes) * (1L << (int)Math.Min(3, emptyRuns)));
            await Store.SetMarkAsync(DiscoveryMark(query, "next"), NowMs + minutes * 60_000);
        }
        await Store.SetMarkAsync(DiscoveryAttemptMark, NowMs);
        return newUrls;
    }

    // A person's Pull latest (18-11-26): searches now for their extra queries first, then the
    // configured ones, whatever each query's next-run time, up to ManualDiscoveryQueries. The pages
    // found are queued at the top priority and fetched by the crawl loop under every usual rule
    // (robots.txt, crawl delay, the daily allowance). Returns the searches run and pages queued.
    // includeConfigured false searches only the extra queries (one story's own pull).
    public async Task<(int Searches, int Queued)> DiscoverNowAsync(IReadOnlyList<string> extraQueries, bool includeConfigured = true,
        CancellationToken ct = default)
    {
        if (!options.Value.ActiveNewsDiscovery || webSearch?.IsConfigured != true) return (0, 0);
        var queries = extraQueries.Concat(includeConfigured ? options.Value.NewsDiscoveryQueries : [])
            .Select(query => query.Trim())
            .Where(query => query.Length is >= 2 and <= 500)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, options.Value.ManualDiscoveryQueries))
            .ToList();
        var publisherHosts = PublisherHosts();
        var searches = 0;
        var queued = 0;
        foreach (var query in queries)
        {
            ct.ThrowIfCancellationRequested();
            searches++;
            queued += await SearchAndQueueAsync(query, publisherHosts, ct) ?? 0;
        }
        await Store.SetMarkAsync(DiscoveryAttemptMark, NowMs);
        return (searches, queued);
    }

    private static HashSet<string> PublisherHosts() => OutletFeeds.Outlets
        .Select(outlet => outlet.Url)
        .Concat(CuratedTechBlogFeeds.Feeds.Select(f => f.Url))
        .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? NormalizeHost(uri.Host) : null)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);

    // One search: its answers from known publishers are queued. Null when the search failed.
    private async Task<int?> SearchAndQueueAsync(string query, HashSet<string> publisherHosts, CancellationToken ct)
    {
        try
        {
            var results = await webSearch!.SearchRecentAsync(query, maxResults: 10, ct);
            await Store.AddToCounterAsync(Today, DiscoverySearchCounter, 1);
            await Store.AddToCounterAsync(Today, DiscoveryReturnedCounter, results.Count);
            var entries = new List<(string, string, bool, int, int, int)>();
            foreach (var result in results)
            {
                if (WebPageReader.Normalize(result.Url, new Uri("https://localhost/")) is not { } url || url.IsLoopback || IsSkipped(url.Host)) continue;
                var host = NormalizeHost(url.Host);
                if (!publisherHosts.Any(publisher => host == publisher || host.EndsWith("." + publisher, StringComparison.Ordinal)
                        || publisher.EndsWith("." + host, StringComparison.Ordinal))) continue;
                await Store.EnsureSiteAsync(url.Host, Home(url), NowMs, MinDelayMs);
                entries.Add((url.AbsoluteUri, url.Host, false, 0, 1, 10));
            }
            var eligible = entries.DistinctBy(entry => entry.Item1, StringComparer.OrdinalIgnoreCase).ToList();
            await Store.AddToCounterAsync(Today, DiscoveryEligibleCounter, eligible.Count);
            var queued = await Store.EnqueueAsync(eligible, NowMs);
            await Store.AddToCounterAsync(Today, DiscoveryResultCounter, queued);
            return queued;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Web crawl active news search failed for {Query}", query);
            await Store.AddToCounterAsync(Today, DiscoveryFailureCounter, 1);
            return null;
        }
    }

    private static string DiscoveryMark(string query, string suffix) =>
        $"news-discovery-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(query)))[..16]}-{suffix}";

    private async Task FetchEntryAsync(FrontierEntry entry, CancellationToken ct)
    {
        try
        {
            var url = new Uri(entry.Url);
            if (url.Port is not (80 or 443))
            {
                await Store.MarkFetchedAsync(entry.Url, entry.Host, 0, NowMs, NowMs, "Only the standard web ports are crawled.");
                return;
            }
            var (robots, delayMs, robotsError) = await GetRobotsAsync(url, ct);
            if (robots is null)
            {
                await Store.DeferSiteAsync(entry.Host, NowMs + 3_600_000, robotsError ?? "robots.txt couldn't be read");
                return;
            }
            if (!robots.IsAllowed(url.PathAndQuery))
            {
                await Store.MarkFetchedAsync(entry.Url, entry.Host, 0, NowMs, NowMs + delayMs, null);
                return;
            }
            await Store.AddToCounterAsync(Today, "fetches", 1);
            var fetched = await FetchAsync(url, ct);
            await Store.MarkFetchedAsync(entry.Url, entry.Host, fetched.Status, NowMs, NowMs + delayMs, fetched.Error);
            if (fetched.Body is null) return;
            if (fetched.IsXml) await HandleXmlAsync(fetched.Body, fetched.FinalUrl);
            else await HandleHtmlAsync(fetched.Body, fetched.FinalUrl, entry);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Web crawl: {Url} failed", entry.Url);
            await Store.MarkFetchedAsync(entry.Url, entry.Host, 0, NowMs, NowMs + MinDelayMs, Truncate(ex.Message, 300));
        }
    }

    // A site's robots.txt, read again once a day. Missing (4xx) means everything may be crawled;
    // unreachable (5xx, no answer) means nothing may, for now (RFC 9309). Its sitemaps are queued.
    private async Task<(RobotsTxt? Robots, int DelayMs, string? Error)> GetRobotsAsync(Uri url, CancellationToken ct)
    {
        var (stored, fetchedMs, storedDelay) = await Store.GetRobotsAsync(url.Host);
        if (stored is not null && fetchedMs is { } at && NowMs - at < RobotsFor.TotalMilliseconds)
            return (RobotsTxt.Parse(stored, ProductToken), Math.Max(storedDelay, MinDelayMs), null);

        var answer = await FetchAsync(new Uri($"{url.Scheme}://{url.Authority}/robots.txt"), ct, robots: true);
        string text;
        if (answer.Status is >= 200 and < 300 && answer.Body is not null) text = answer.Body;
        else if (answer.Status is >= 400 and < 500) text = string.Empty;
        else return (null, 0, answer.Error ?? "robots.txt couldn't be read");

        var robots = RobotsTxt.Parse(text, ProductToken);
        var delayMs = (int)Math.Clamp((robots.CrawlDelaySeconds ?? 0) * 1000, MinDelayMs, 60_000);
        await Store.SaveRobotsAsync(url.Host, text, NowMs, delayMs);
        await Store.EnqueueAsync(robots.Sitemaps.Take(5)
            .Select(s => WebPageReader.Normalize(s, url)).Where(s => s is not null && s.Host == url.Host)
            .Select(s => (s!.AbsoluteUri, url.Host, true, SitemapEverySeconds, 0, 8)), NowMs);
        return (robots, delayMs, null);
    }

    private sealed record Fetched(int Status, string? Body, bool IsXml, Uri FinalUrl, string? Error);

    private async Task<Fetched> FetchAsync(Uri url, CancellationToken ct, bool robots = false)
    {
        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", robots
                ? "text/plain,*/*;q=0.5"
                : "text/html,application/xhtml+xml,application/xml;q=0.9,application/rss+xml;q=0.9,application/atom+xml;q=0.9,*/*;q=0.5");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var finalUrl = response.RequestMessage?.RequestUri ?? url;
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode) return new Fetched(status, null, false, finalUrl, $"HTTP {status}");
            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;
            var isXml = type.Contains("xml", StringComparison.Ordinal);
            var isHtml = type.Contains("html", StringComparison.Ordinal);
            if (!robots && !isXml && !isHtml) return new Fetched(status, null, false, finalUrl, null);
            if (response.Content.Headers.ContentLength > MaxBytes) return new Fetched(status, null, false, finalUrl, "Too large to read");
            await response.Content.LoadIntoBufferAsync(MaxBytes);
            var body = await response.Content.ReadAsStringAsync(ct);
            // Some feeds and sitemaps are served as text/html or text/plain.
            if (!isXml && body.TrimStart().StartsWith("<?xml", StringComparison.Ordinal)) isXml = true;
            return new Fetched(status, body, isXml && !robots, finalUrl, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            return new Fetched(0, null, false, url, Truncate(ex.Message, 300));
        }
    }

    // A feed or sitemap: its newest pages (only the last three days' when it dates them) and up to
    // three of the newest further sitemaps. Its pages can be on other sites (a feed host's articles).
    private async Task HandleXmlAsync(string xml, Uri url)
    {
        var list = WebPageReader.ReadXml(xml, url);
        var cutoff = time.GetUtcNow().AddDays(-3);
        var entries = new List<(string, string, bool, int, int, int)>();
        foreach (var (page, _) in list.Pages.Where(p => p.Date is null || p.Date >= cutoff).Take(150))
        {
            if (IsSkipped(page.Host)) continue;
            await Store.EnsureSiteAsync(page.Host, Home(page), NowMs, MinDelayMs);
            entries.Add((page.AbsoluteUri, page.Host, false, 0, 1, 8));
        }
        entries.AddRange(list.Sitemaps.Where(s => s.Url.Host == url.Host).Take(3)
            .Select(s => (s.Url.AbsoluteUri, s.Url.Host, true, SitemapEverySeconds, 0, 8)));
        await Store.EnqueueAsync(entries, NowMs);
    }

    // A page: its same-site links go deeper (up to MaxDepth); other sites are only noted as new
    // sites to look at (their home page, a few a day). Kept and indexed unless it's a hub (home
    // page) or asks not to be (noindex), or has too little text to be an article.
    private async Task HandleHtmlAsync(string html, Uri url, FrontierEntry entry)
    {
        var page = WebPageReader.ReadHtml(html, url);
        var entries = new List<(string, string, bool, int, int, int)>();
        if (entry.Depth < options.Value.MaxDepth)
        {
            var priority = entry.Hub ? 6 : Math.Max(1, 5 - entry.Depth);
            entries.AddRange(page.Links.Where(l => l.Host == url.Host).Select(l => (l.AbsoluteUri, l.Host, false, 0, entry.Depth + 1, priority)));
        }
        var newSitesLeft = options.Value.MaxNewSitesPerDay - await Store.GetCounterAsync(Today, "newsites");
        foreach (var link in page.Links.Where(l => l.Host != url.Host && !IsSkipped(l.Host)).DistinctBy(l => l.Host))
        {
            if (newSitesLeft <= 0) break;
            var host = link.Host;
            if (await Store.SiteKnownAsync(host)) continue;
            var home = Home(link);
            await Store.EnsureSiteAsync(host, home, NowMs, MinDelayMs);
            entries.Add((home, host, true, FoundHomeEverySeconds, 0, 2));
            await Store.AddToCounterAsync(Today, "newsites", 1);
            newSitesLeft--;
        }
        await Store.EnqueueAsync(entries, NowMs);

        if (entry.Hub || page.NoIndex || page.Title is null || page.Text.Length < MinTextLength) return;
        var keep = page.Canonical is { } canonical && canonical.Host == url.Host ? canonical : url;
        if (await Store.AddPageAsync(keep.AbsoluteUri, url.Host, page.Title, page.PublishedAt, time.GetUtcNow().ToUnixTimeSeconds(), page.Text))
            await Store.AddToCounterAsync(Today, "pages", 1);
    }

    // Each active topic's keywords against the pages kept since its last look; a hit goes into the
    // topic's Media Watch feed (source "Web · host"), once per address. A topic's first look only
    // goes back two days.
    public async Task<int> MatchTopicsAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var topics = await db.WatchedTopics.Where(t => t.IsActive).ToListAsync(ct);
        var maxId = await Store.MaxPageIdAsync();
        var now = time.GetUtcNow();
        var added = 0;
        foreach (var topic in topics)
        {
            var mark = $"topic:{topic.Id:N}";
            var after = await Store.GetMarkAsync(mark);
            var query = WebSearchQuery.FromKeywords(topic.Keywords);
            if (query is null)
            {
                await Store.SetMarkAsync(mark, maxId);
                continue;
            }
            const int limit = 200;
            var hits = (await Store.SearchAsync(query, limit, after ?? 0, after is null ? now.AddDays(-2).ToUnixTimeSeconds() : 0, oldestFirst: true))
                .Where(h => h.Id <= maxId).ToList();
            var urls = hits.Select(h => h.Url).ToList();
            var known = (await db.NewsItems.Where(n => n.TopicId == topic.Id && urls.Contains(n.Url)).Select(n => n.Url).ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var hit in hits.Where(h => !known.Contains(h.Url)).Take(50))
            {
                var published = hit.PublishedUnix is { } p ? DateTimeOffset.FromUnixTimeSeconds(p) : (DateTimeOffset?)null;
                db.NewsItems.Add(new NewsItem
                {
                    TopicId = topic.Id,
                    Title = Truncate(hit.Title, 500),
                    Url = hit.Url,
                    Source = Truncate($"Web · {hit.Host}", 200),
                    PublishedAt = published,
                    PublishedAtUnixSeconds = published?.ToUnixTimeSeconds(),
                    Description = Truncate(hit.Snippet, 1000),
                    FetchedAt = now,
                    FetchedAtUnixSeconds = now.ToUnixTimeSeconds()
                });
                added++;
            }
            await Store.SetMarkAsync(mark, hits.Count < limit ? maxId : hits[^1].Id);
        }
        if (added > 0)
        {
            await db.SaveChangesAsync(ct);
            await Store.AddToCounterAsync(Today, "matches", added);
        }
        return added;
    }

    public async Task<WorldNewsImportResult> ImportWorldNewsPagesAsync(WorldNewsStore target, int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var after = target.IngestionCursor("webcrawl");
        var through = await Store.MaxPageIdAsync();
        if (through < after) after = 0;
        var pages = await Store.ReadPagesAfterAsync(after, through, limit);
        if (pages.Count == 0) return new WorldNewsImportResult(0, 0, 0);

        var articles = pages.Select(ToWorldArticle).Where(article => article is not null).Select(article => article!).ToList();
        var added = target.AddArticles(articles);
        target.SetIngestionCursor("webcrawl", pages[^1].Id);
        return new WorldNewsImportResult(pages.Count, articles.Count, added);
    }

    internal static WorldArticle? ToWorldArticle(StoredPage page)
    {
        if (IsSkipped(page.Host)) return null;
        var title = ArticleNormalizer.CleanTitle(page.Title);
        if (title.Length < 15) return null;
        // "Published" after the page was fetched is a fixture or event date, not a report (19-11-26:
        // sports listings dated weeks ahead stayed on Today until then).
        if (page.PublishedUnix is { } stated
            && stated > page.FetchedUnix + (long)WorldNewsStore.FutureTolerance.TotalSeconds) return null;

        var outlets = OutletFeeds.Outlets
            .Where(outlet => Uri.TryCreate(outlet.Url, UriKind.Absolute, out var feed) && SameHost(feed.Host, page.Host))
            .DistinctBy(outlet => (outlet.Name, outlet.Language, outlet.Country))
            .ToArray();

        var hostInfo = OutletNames.ClassifyHost(page.Host);
        var detectedLanguage = OutletNames.DetectLanguage(title);

        string outletName, language, country;
        if (outlets.Length > 0)
        {
            var names = outlets.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var languages = outlets.Select(o => o.Language).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var countries = outlets.Select(o => o.Country).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            outletName = names.Length == 1 ? names[0] : hostInfo.CanonicalName ?? page.Host;
            language = languages.Length == 1 ? languages[0] : detectedLanguage ?? hostInfo.Language ?? "Unknown";
            country = countries.Length == 1 ? countries[0] : hostInfo.Country ?? "Unknown";
        }
        else if (CuratedTechBlogFeeds.Feeds.FirstOrDefault(f => Uri.TryCreate(f.Url, UriKind.Absolute, out var feed) && SameHost(feed.Host, page.Host)) is { Name: { Length: > 0 } techName })
        {
            outletName = techName;
            language = detectedLanguage ?? "English";
            country = "United States";
        }
        else
        {
            outletName = hostInfo.CanonicalName ?? page.Host;
            language = detectedLanguage ?? hostInfo.Language ?? "Unknown";
            country = hostInfo.Country ?? "Unknown";
        }

        var url = ArticleNormalizer.CanonicalUrl(page.Url);
        var seenAt = page.PublishedUnix is { } published
            ? DateTimeOffset.FromUnixTimeSeconds(published)
            : DateTimeOffset.FromUnixTimeSeconds(page.FetchedUnix);
        return new WorldArticle(ArticleNormalizer.IdFor(url), url, title, outletName, language, country, seenAt, "webcrawl");
    }

    private static bool SameHost(string left, string right)
    {
        var feedHost = NormalizeHost(left);
        var pageHost = NormalizeHost(right);
        return feedHost == pageHost || feedHost.EndsWith("." + pageHost, StringComparison.Ordinal)
            || pageHost.EndsWith("." + feedHost, StringComparison.Ordinal);
    }

    private static string NormalizeHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        return normalized.StartsWith("www.", StringComparison.Ordinal) ? normalized[4..] : normalized;
    }

    public Task<int> PruneAsync()
    {
        var now = time.GetUtcNow();
        return Store.PruneAsync(now.AddDays(-Math.Max(1, options.Value.RetentionDays)).ToUnixTimeSeconds(), now.AddDays(-30).ToUnixTimeMilliseconds());
    }

    public async Task<IReadOnlyList<WebSearchHit>> SearchAsync(string query, int limit = 50, CancellationToken ct = default)
    {
        var fts = WebSearchQuery.FromSearch(query) ?? throw new WebCrawlException("Type what to look for.");
        var hits = await Store.SearchAsync(fts, Math.Clamp(limit, 1, 100));
        return hits.Select(h => new WebSearchHit(h.Url, h.Host, h.Title, h.Snippet,
            h.PublishedUnix is { } p ? DateTimeOffset.FromUnixTimeSeconds(p) : null, DateTimeOffset.FromUnixTimeSeconds(h.FetchedUnix))).ToList();
    }

    public async Task<WebCrawlStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var (pages, sites, queued, lastFetchMs) = await Store.GetStatsAsync();
        return new WebCrawlStatus(options.Value.Enabled, pages, sites, (int)await Store.GetCounterAsync(Today, "fetches"),
            options.Value.DailyPageLimit, queued, lastFetchMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null,
            (int)await Store.GetCounterAsync(Today, "matches"), options.Value.RetentionDays,
            options.Value.ActiveNewsDiscovery && webSearch?.IsConfigured == true,
            await Store.GetMarkAsync(DiscoveryAttemptMark) is { } discoveryMs ? DateTimeOffset.FromUnixTimeMilliseconds(discoveryMs) : null,
            (int)await Store.GetCounterAsync(Today, DiscoverySearchCounter),
            (int)await Store.GetCounterAsync(Today, DiscoveryReturnedCounter),
            (int)await Store.GetCounterAsync(Today, DiscoveryEligibleCounter),
            (int)await Store.GetCounterAsync(Today, DiscoveryResultCounter),
            (int)await Store.GetCounterAsync(Today, DiscoveryFailureCounter));
    }

    public async Task<IReadOnlyList<WebCrawlSite>> ListSitesAsync(int limit = 100, CancellationToken ct = default) =>
        (await Store.ListSitesAsync(Math.Clamp(limit, 1, 500))).Select(ToSite).ToList();

    public async Task<WebCrawlSite> AddSiteAsync(string url, CancellationToken ct = default)
    {
        var text = (url ?? string.Empty).Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (WebPageReader.Normalize(text, new Uri("https://localhost/")) is not { } parsed || !parsed.Host.Contains('.') || parsed.IsLoopback)
            throw new WebCrawlException("Enter a site's address, e.g. example.com.");
        var home = Home(parsed);
        await Store.EnsureSiteAsync(parsed.Host, home, NowMs, MinDelayMs, byHand: true);
        await Store.EnqueueAsync([(home, parsed.Host, true, HomeEverySeconds, 0, 9)], NowMs);
        if (parsed.AbsoluteUri != home) await Store.EnqueueAsync([(parsed.AbsoluteUri, parsed.Host, true, HomeEverySeconds, 0, 9)], NowMs);
        return new WebCrawlSite(parsed.Host, home, true, 0, null, null);
    }

    public Task RemoveSiteAsync(string host, CancellationToken ct = default) => Store.RemoveSiteAsync((host ?? string.Empty).Trim().ToLowerInvariant());

    private static WebCrawlSite ToSite(StoredSite site) => new(site.Host, site.Home, site.ByHand, site.Pages,
        site.LastFetchUnix is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null, site.LastError);

    private static string Home(Uri url) => $"{url.Scheme}://{url.Authority}/";

    private static bool IsSkipped(string host) =>
        SkippedHosts.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal));

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

// Runs the crawler: seeds every 6 hours, a round every second or so (pacing and each site's wait
// decide what is actually fetched), topic matching every 5 minutes, pruning once a day.
// WebCrawl:Enabled turns it off (off in Development).
public sealed class WebCrawlBackgroundService(WebCrawler crawler, IOptions<WebCrawlOptions> options, TimeProvider time,
    ILogger<WebCrawlBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, options.Value.StartupDelaySeconds)), time, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        var lastSeed = DateTimeOffset.MinValue;
        var lastNewsDiscovery = DateTimeOffset.MinValue;
        var lastMatch = DateTimeOffset.MinValue;
        var lastPrune = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = time.GetUtcNow();
                if (now - lastSeed > TimeSpan.FromHours(6))
                {
                    await crawler.SeedAsync(stoppingToken);
                    lastSeed = now;
                }
                if (now - lastNewsDiscovery >= TimeSpan.FromMinutes(Math.Max(1, options.Value.NewsDiscoveryIntervalMinutes)))
                {
                    var discovered = await crawler.DiscoverWorldNewsAsync(stoppingToken);
                    if (discovered > 0) logger.LogInformation("Web crawl actively discovered {Count} current World News pages", discovered);
                    lastNewsDiscovery = now;
                }
                var taken = await crawler.CrawlOnceAsync(stoppingToken);
                if (now - lastMatch > TimeSpan.FromMinutes(5))
                {
                    var matched = await crawler.MatchTopicsAsync(stoppingToken);
                    if (matched > 0) logger.LogInformation("Web crawl added {Count} topic matches to Media Watch", matched);
                    lastMatch = now;
                }
                if (now - lastPrune > TimeSpan.FromDays(1))
                {
                    await crawler.PruneAsync();
                    lastPrune = now;
                }
                await Task.Delay(TimeSpan.FromSeconds(taken > 0 ? 1 : 5), time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Web crawl round failed");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
