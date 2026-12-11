using System.Net.Http.Json;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodeHollow.FeedReader;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartReader;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class NewsIntelligenceService(
    IAppDbContextFactory dbContextFactory,
    IOllamaService ollama,
    IOptions<ContentStudioOptions> studioOptions,
    HttpClient http,
    IMemoryCache cache,
    NewsRefreshState refreshState,
    ILogger<NewsIntelligenceService> logger,
    GwsBusinessSuite.Application.Automation.IAutomationTriggerService? automationTriggers = null,
    OllamaWorkloadScheduler? workloads = null) : INewsIntelligenceService
{
    // Google News RSS is used exclusively because:
    // 1. It works reliably from cloud / datacenter IPs (unlike outlet-specific feeds).
    // 2. It supports keyword search natively, so one request covers all sources.
    // 3. It aggregates hundreds of outlets simultaneously.
    private const string GoogleNewsTopUrl =
        "https://news.google.com/rss?hl=en-US&gl=US&ceid=US:en";

    // Curated, individually verified live (real 200 + parseable RSS/XML, not a bot-challenge
    // page) as reliable public feeds from major wire-adjacent outlets, spanning US network/cable
    // news, UK, and international coverage - feeds the "Top News" pool alongside Google News so
    // the default view isn't solely dependent on Google's aggregation. AP News and Reuters were
    // tried first and dropped: AP's public feed now sits behind a Cloudflare bot challenge, and
    // Reuters killed its public RSS feeds entirely (both confirmed 403/404 live, not assumed).
    // CNN's feed only answers over plain HTTP (its HTTPS endpoint fails the TLS handshake) -
    // safe here since this is a server-side backend fetch, not a browser page load.
    private const string DefaultTopNewsTrustedFeeds = """
        https://feeds.bbci.co.uk/news/rss.xml
        https://feeds.npr.org/1001/rss.xml
        https://www.theguardian.com/world/rss
        https://rss.nytimes.com/services/xml/rss/nyt/HomePage.xml
        https://www.pbs.org/newshour/feeds/rss/headlines
        https://www.aljazeera.com/xml/rss/all.xml
        http://rss.cnn.com/rss/cnn_topstories.rss
        https://abcnews.go.com/abcnews/topstories
        https://www.cbsnews.com/latest/rss/main
        """;

    private const int MaxItemsPerTopic = 30;
    private const int MaxTopNewsItems = 25;
    // IOllamaService's HttpClient carries a 2-hour outer timeout by design (see
    // ContentStudioService's per-call CancellationTokenSource pattern) - this call is also
    // reachable directly from RefreshAllAsync/RefreshTopicAsync/RefreshTopNewsAsync button
    // clicks on NewsIntelligence.razor, not just the background refresh timers, so without
    // its own bound a wedged Ollama could hold the single global OllamaWorkloadScheduler
    // lease for up to 2 hours from a live page click - freezing every AI feature app-wide.
    private static readonly TimeSpan BatchSummarizeTimeout = TimeSpan.FromSeconds(60);
    // Deliberately shorter than the shared HttpClient's default 15s timeout - up to
    // MaxItemsPerTopic (30) of these run in parallel per topic, so one slow/hostile site
    // shouldn't be able to dominate the batch. A missed/short extraction just means that one
    // article's summary falls back to its RSS snippet, not a failed refresh.
    private static readonly TimeSpan ArticleExtractionTimeout = TimeSpan.FromSeconds(8);
    private const int MinExtractedArticleLength = 200;
    // A topic keeps at most this many articles however long the retention is.
    private const int MaxStoredPerTopic = 200;
    // Earlier articles still missing an AI take that ride along with each refresh's batch.
    private const int MaxSummaryRetriesPerRefresh = 10;
    private const int TrendHistoryDays = 60;
    private const int MaxConcurrentRefreshes = 3;
    private static readonly SemaphoreSlim WriteLock = new(1, 1);
    private static readonly Meter Meter = new("GwsBusinessSuite.NewsIntelligence", "1.0");
    private static readonly Histogram<double> RefreshDuration = Meter.CreateHistogram<double>(
        "gws.news.refresh.duration", "s", "News refresh stage duration");

    private string OllamaModel => studioOptions.Value.Model;

    // ── CRUD ─────────────────────────────────────────────────

    // How long fetched articles stay (Media Watch settings; 24 hours until changed).
    private static async Task<int> RetentionHoursAsync(IAppDbContext db, CancellationToken ct) =>
        await db.NewsWatchSettings.AsNoTracking().OrderBy(oneRow => oneRow.Id).Select(x => (int?)x.RetentionHours).FirstOrDefaultAsync(ct) ?? NewsRetention.DefaultHours;

    public async Task<IReadOnlyList<WatchedTopicSummary>> ListTopicsAsync(CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);

        var topics = await db.WatchedTopics
            .AsNoTracking()
            .OrderBy(t => t.Name)
            .ToListAsync(ct);

        var cutoffUnixSeconds = DateTimeOffset.UtcNow.AddHours(-await RetentionHoursAsync(db, ct)).ToUnixTimeSeconds();
        var topicIds = topics.Select(t => t.Id).ToList();

        var recentCounts = await db.NewsItems
            .AsNoTracking()
            .Where(n => n.TopicId != null
                && topicIds.Contains(n.TopicId!.Value)
                && n.FetchedAtUnixSeconds >= cutoffUnixSeconds)
            .GroupBy(n => n.TopicId!.Value)
            .Select(group => new { TopicId = group.Key, Count = group.Count() })
            .ToListAsync(ct);

        var countMap = recentCounts.ToDictionary(x => x.TopicId, x => x.Count);

        return topics.Select(t => new WatchedTopicSummary(
            t.Id, t.Name, t.Keywords, t.ColorHex, t.IsActive, t.LastFetchedAt,
            countMap.GetValueOrDefault(t.Id, 0), t.TopicType, t.TrustedFeedUrls, t.LastRefreshIssue, t.WatchBluesky)).ToList();
    }

    public async Task<WatchedTopicSummary> AddTechReadingPackAsync(CancellationToken ct = default)
    {
        WatchedTopic? existing;
        await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
        {
            existing = (await db.WatchedTopics.AsNoTracking().ToListAsync(ct))
                .FirstOrDefault(t => string.Equals(t.Name, TechReadingPack.TopicName, StringComparison.OrdinalIgnoreCase));
        }
        if (existing is null)
            return await CreateTopicAsync(TechReadingPack.TopicName, TechReadingPack.Keywords, TechReadingPack.ColorHex,
                WatchedTopicTypes.Technical, TechReadingPack.MergeFeeds(null), ct);
        return await UpdateTopicAsync(existing.Id, existing.Name,
            string.IsNullOrWhiteSpace(existing.Keywords) ? TechReadingPack.Keywords : existing.Keywords,
            existing.ColorHex, true, WatchedTopicTypes.Technical, TechReadingPack.MergeFeeds(existing.TrustedFeedUrls), ct);
    }

    // The release radar (20-11-26): a feeds-only topic of the GitHub release feeds of what GWS is
    // built on. Again tops up an existing one.
    public async Task<WatchedTopicSummary> AddReleaseRadarAsync(CancellationToken ct = default)
    {
        WatchedTopic? existing;
        await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
        {
            existing = (await db.WatchedTopics.AsNoTracking().ToListAsync(ct))
                .FirstOrDefault(t => string.Equals(t.Name, ReleaseRadar.TopicName, StringComparison.OrdinalIgnoreCase));
        }
        if (existing is null)
            return await CreateTopicAsync(ReleaseRadar.TopicName, ReleaseRadar.Keywords, ReleaseRadar.ColorHex,
                WatchedTopicTypes.Feeds, ReleaseRadar.MergeFeeds(null), ct);
        return await UpdateTopicAsync(existing.Id, existing.Name, string.IsNullOrWhiteSpace(existing.Keywords) ? ReleaseRadar.Keywords : existing.Keywords,
            existing.ColorHex, true, WatchedTopicTypes.Feeds, ReleaseRadar.MergeFeeds(existing.TrustedFeedUrls), ct);
    }

    public async Task<WatchedTopicSummary> CreateTopicAsync(string name, string keywords, string colorHex, string topicType, string trustedFeedUrls, CancellationToken ct = default)
    {
        await WriteLock.WaitAsync(ct);
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct);
            var topic = new WatchedTopic
            {
                Name = name.Trim(),
                Keywords = keywords.Trim(),
                ColorHex = colorHex,
                IsActive = true,
                TopicType = NormalizeTopicType(topicType),
                TrustedFeedUrls = trustedFeedUrls.Trim()
            };
            db.WatchedTopics.Add(topic);
            await db.SaveChangesAsync(ct);
            return new WatchedTopicSummary(topic.Id, topic.Name, topic.Keywords, topic.ColorHex, topic.IsActive, null, 0, topic.TopicType, topic.TrustedFeedUrls);
        }
        finally
        {
            WriteLock.Release();
        }
    }

    public async Task<WatchedTopicSummary> UpdateTopicAsync(Guid id, string name, string keywords, string colorHex, bool isActive, string topicType, string trustedFeedUrls, CancellationToken ct = default)
    {
        await WriteLock.WaitAsync(ct);
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct);
            var topic = await db.WatchedTopics.FindAsync([id], ct)
                ?? throw new InvalidOperationException($"Topic {id} not found");

            topic.Name = name.Trim();
            topic.Keywords = keywords.Trim();
            topic.ColorHex = colorHex;
            topic.IsActive = isActive;
            topic.TopicType = NormalizeTopicType(topicType);
            topic.TrustedFeedUrls = trustedFeedUrls.Trim();
            topic.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return new WatchedTopicSummary(topic.Id, topic.Name, topic.Keywords, topic.ColorHex, topic.IsActive, topic.LastFetchedAt, 0, topic.TopicType, topic.TrustedFeedUrls);
        }
        finally
        {
            WriteLock.Release();
        }
    }

    private static string NormalizeTopicType(string topicType) =>
        WatchedTopicTypes.All.Contains(topicType) ? topicType : WatchedTopicTypes.General;

    public async Task DeleteTopicAsync(Guid id, CancellationToken ct = default)
    {
        await WriteLock.WaitAsync(ct);
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct);
            await using var transaction = await db.BeginTransactionAsync(ct);
            var topic = await db.WatchedTopics.FindAsync([id], ct);
            if (topic is null) return;

            await db.NewsItems.Where(n => n.TopicId == id).ExecuteDeleteAsync(ct);
            await db.BlueskyPosts.Where(p => p.TopicId == id).ExecuteDeleteAsync(ct);
            db.WatchedTopics.Remove(topic);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        finally
        {
            WriteLock.Release();
        }
    }

    // ── Feed read ─────────────────────────────────────────────

    public async Task<NewsFeedResult> GetFeedAsync(Guid? topicId, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);

        var cutoffUnixSeconds = DateTimeOffset.UtcNow.AddHours(-await RetentionHoursAsync(db, ct)).ToUnixTimeSeconds();
        var topicMap = await db.WatchedTopics.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);

        IQueryable<NewsItem> query = db.NewsItems.AsNoTracking();
        if (topicId.HasValue)
            query = query.Where(n => n.TopicId == topicId.Value);

        var items = await query
            .Where(n => n.FetchedAtUnixSeconds >= cutoffUnixSeconds)
            .OrderByDescending(n => n.PublishedAtUnixSeconds ?? n.FetchedAtUnixSeconds)
            .Take(topicId.HasValue ? MaxStoredPerTopic : 300)
            .ToListAsync(ct);

        var dtos = items.Select(n =>
        {
            var topic = n.TopicId is { } id && topicMap.TryGetValue(id, out var match) ? match : null;
            var topicName = topic?.Name ?? "Top News";
            var topicColor = topic?.ColorHex ?? "#64748b";
            return new NewsItemDto(n.Id, n.TopicId, topicName, topicColor, n.Title, n.Url,
                n.Source, n.PublishedAt, n.Description, n.OllamaSummary, n.FetchedAt, n.ImageUrl, n.CommunityScore, n.ReadingMinutes, n.Author);
        }).ToList();

        var lastRefresh = items.Count > 0 ? (DateTimeOffset?)items.Max(n => n.FetchedAt) : null;
        return new NewsFeedResult(dtos, lastRefresh, await MeaningsAsync(dtos, ct));
    }

    // Headlines by meaning (20-11-26), with the embedding model World News groups with. Each
    // headline is embedded once and kept two days; a slow or absent model never holds up the page,
    // since grouping falls back to shared words.
    private const string MeaningModel = "embeddinggemma";
    private const int MaxMeaningsPerLoad = 48; // a few dozen per load, so the cache fills within the wait
    private static readonly TimeSpan MeaningWait = TimeSpan.FromSeconds(4);

    private async Task<IReadOnlyDictionary<Guid, float[]>?> MeaningsAsync(IReadOnlyList<NewsItemDto> items, CancellationToken ct)
    {
        var meanings = new Dictionary<Guid, float[]>();
        var missing = new List<NewsItemDto>();
        foreach (var item in items)
        {
            if (cache.TryGetValue("news-meaning:" + NewsStoryClusterer.UrlHash(item.Url), out float[]? vector) && vector is not null) meanings[item.Id] = vector;
            else if (missing.Count < MaxMeaningsPerLoad) missing.Add(item);
        }
        if (missing.Count > 0 && !cache.TryGetValue("news-meaning:unavailable", out _))
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(MeaningWait);
                var vectors = await ollama.EmbedAsync(MeaningModel, missing.Select(m => m.Title).ToList(), wait.Token);
                for (var i = 0; i < missing.Count && i < vectors.Count; i++)
                {
                    if (vectors[i] is not { Length: > 0 } vector) continue;
                    cache.Set("news-meaning:" + NewsStoryClusterer.UrlHash(missing[i].Url), vector, TimeSpan.FromDays(2));
                    meanings[missing[i].Id] = vector;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Don't ask again for a few minutes; words still group the feed.
                cache.Set("news-meaning:unavailable", true, TimeSpan.FromMinutes(5));
                logger.LogDebug(ex, "Media Watch: headlines not embedded this time; grouping by words");
            }
        }
        return meanings.Count == 0 ? null : meanings;
    }

    // ── Refresh ───────────────────────────────────────────────

    public async Task RefreshTopicAsync(Guid topicId, CancellationToken ct = default)
    {
        var workItem = await LoadTopicWorkItemAsync(topicId, ct);
        if (workItem is null) return;

        refreshState.Begin(1);
        try
        {
            await RefreshWorkItemAsync(workItem, ct);
        }
        finally
        {
            refreshState.Finish();
        }
    }

    public async Task RefreshTopNewsAsync(CancellationToken ct = default)
    {
        refreshState.Begin(1);
        try
        {
            await RefreshWorkItemAsync(RefreshWorkItem.TopNews, ct);
        }
        finally
        {
            refreshState.Finish();
        }
    }

    public async Task RefreshAllAsync(CancellationToken ct = default)
    {
        var workItems = new List<RefreshWorkItem> { RefreshWorkItem.TopNews };
        await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
        {
            workItems.AddRange(await db.WatchedTopics
                .AsNoTracking()
                .Where(t => t.IsActive)
                .OrderBy(t => t.Name)
                .Select(t => new RefreshWorkItem(t.Id, t.Name, t.Keywords, t.TopicType, MaxItemsPerTopic, t.TrustedFeedUrls))
                .ToListAsync(ct));
        }

        refreshState.Begin(workItems.Count);
        var totalTimer = Stopwatch.StartNew();
        try
        {
            await Parallel.ForEachAsync(
                workItems,
                new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentRefreshes, CancellationToken = ct },
                async (workItem, token) => await RefreshWorkItemAsync(workItem, token));

            await WriteLock.WaitAsync(ct);
            try
            {
                await using var pruneDb = await dbContextFactory.CreateDbContextAsync(ct);
                var cutoffUnixSeconds = DateTimeOffset.UtcNow.AddHours(-await RetentionHoursAsync(pruneDb, ct)).ToUnixTimeSeconds();
                var pruned = await pruneDb.NewsItems
                    .Where(n => n.FetchedAtUnixSeconds < cutoffUnixSeconds)
                    .ExecuteDeleteAsync(ct);
                if (pruned > 0)
                    logger.LogInformation("Pruned {Count} expired news items", pruned);
                var trendCutoff = DateTimeOffset.UtcNow.AddDays(-TrendHistoryDays).ToString("yyyy-MM-dd");
                await pruneDb.NewsTrendDays.Where(d => string.Compare(d.Day, trendCutoff) < 0).ExecuteDeleteAsync(ct);
            }
            finally
            {
                WriteLock.Release();
            }
        }
        finally
        {
            totalTimer.Stop();
            RefreshDuration.Record(totalTimer.Elapsed.TotalSeconds,
                new KeyValuePair<string, object?>("stage", "all"));
            logger.LogInformation(
                "News refresh completed in {DurationMs} ms for {WorkItemCount} work items",
                totalTimer.ElapsedMilliseconds, workItems.Count);
            refreshState.Finish();
        }
    }

    public NewsRefreshStatus GetRefreshStatus() => refreshState.Snapshot;

    private async Task<RefreshWorkItem?> LoadTopicWorkItemAsync(Guid topicId, CancellationToken ct)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        return await db.WatchedTopics
            .AsNoTracking()
            .Where(t => t.Id == topicId && t.IsActive)
            .Select(t => new RefreshWorkItem(t.Id, t.Name, t.Keywords, t.TopicType, MaxItemsPerTopic, t.TrustedFeedUrls))
            .FirstOrDefaultAsync(ct);
    }

    private async Task RefreshWorkItemAsync(RefreshWorkItem workItem, CancellationToken ct)
    {
        var timings = new List<NewsRefreshTiming>();
        refreshState.StartItem(workItem.Name);
        try
        {
            var prepared = await PrepareWorkItemAsync(workItem, timings, ct);
            await CommitPreparedAsync(prepared, timings, ct);
            refreshState.CompleteItem(workItem.Name, timings);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to refresh {WorkItem}", workItem.Name);
            refreshState.FailItem(workItem.Name, ex, timings);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            await TryRecordIssueAsync(workItem.TopicId, $"The last refresh failed: {ex.Message}", ct);
        }
    }

    private async Task TryRecordIssueAsync(Guid? topicId, string issue, CancellationToken ct)
    {
        if (topicId is null) return;
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct);
            var topic = await db.WatchedTopics.FindAsync([topicId.Value], ct);
            if (topic is null) return;
            topic.LastRefreshIssue = Truncate(issue, 500);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't record the refresh issue for topic {TopicId}", topicId);
        }
    }

    private async Task<PreparedRefresh> PrepareWorkItemAsync(
        RefreshWorkItem workItem,
        List<NewsRefreshTiming> timings,
        CancellationToken ct)
    {
        var keywords = workItem.TopicId is null
            ? null
            : workItem.Keywords
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(k => k.Length > 0)
                .ToArray();

        if (workItem.TopicId is not null && keywords is { Length: 0 })
            throw new InvalidOperationException($"Topic '{workItem.Name}' has no keywords.");

        var trustedFeedUrls = workItem.TrustedFeedUrls
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(u => u.Length > 0)
            .ToArray();

        var articles = workItem.TopicType switch
        {
            WatchedTopicTypes.Technical => await FetchTechnicalArticlesAsync(keywords!, trustedFeedUrls, workItem.Name, timings, ct),
            // Only its own feeds, newest first, with no search to add noise (20-11-26).
            WatchedTopicTypes.Feeds => (await MeasureStageAsync(workItem.Name, "Trusted feeds", 0, () => FetchTrustedFeedsAsync(trustedFeedUrls, ct), timings))
                .OrderByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue).ToList(),
            _ => await FetchArticlesAsync(keywords, trustedFeedUrls, workItem.Name, timings, ct),
        };

        // Articles already stored for this topic keep their row and AI take - only new ones are
        // read and summarized, so a refresh costs Ollama time only for what's actually new.
        HashSet<string> known;
        List<(Guid Id, RawArticle Article)> retries;
        await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
        {
            known = (await db.NewsItems.AsNoTracking()
                    .Where(n => n.TopicId == workItem.TopicId)
                    .Select(n => n.Url)
                    .ToListAsync(ct))
                .Select(NewsStoryClusterer.UrlHash)
                .ToHashSet();

            // Stored articles whose AI take was skipped (Ollama down, slow or erroring at the
            // time) get another try with this batch - otherwise a brief outage would leave them
            // on the outlet's own description for good, since only new articles are summarized.
            retries = (await db.NewsItems.AsNoTracking()
                    .Where(n => n.TopicId == workItem.TopicId && n.OllamaSummary == string.Empty)
                    .Select(n => new { n.Id, n.Title, n.Url, n.Source, n.PublishedAt, n.Description, n.FetchedAtUnixSeconds })
                    .ToListAsync(ct))
                .OrderByDescending(n => n.FetchedAtUnixSeconds)
                .Take(MaxSummaryRetriesPerRefresh)
                .Select(n => (n.Id, new RawArticle(n.Title, n.Url, n.Source, n.PublishedAt, n.Description)))
                .ToList();
        }
        var selected = articles
            .Where(a => !known.Contains(NewsStoryClusterer.UrlHash(a.Url)))
            .Take(workItem.MaxItems)
            .ToList();
        var toSummarize = selected.Concat(retries.Select(r => r.Article)).ToList();

        // Real article text (when it can be fetched) makes for a genuinely grounded summary
        // instead of one built from a 200-character aggregator snippet - see
        // ExtractArticleTextAsync. Per-article failures/timeouts fall back to null, which
        // BatchSummarizeAsync treats the same as "no full text available" today.
        var pages = await MeasureStageAsync(
            workItem.Name, "Article extraction", toSummarize.Count,
            () => Task.WhenAll(toSummarize.Select(a => ExtractArticlePageAsync(a.Url, ct))),
            timings);

        // One article, one link (20-11-26): the outlet's canonical address replaces a redirect or a
        // tracking-tagged link, and an article already held under that address is dropped.
        var seen = new HashSet<string>(known);
        var keep = new List<int>();
        for (var i = 0; i < selected.Count; i++)
        {
            var url = ArticleLinks.Preferred(selected[i].Url, pages[i].Canonical);
            if (url != selected[i].Url) selected[i] = selected[i] with { Url = url };
            if (seen.Add(NewsStoryClusterer.UrlHash(url))) keep.Add(i);
        }
        var fullTexts = keep.Select(i => pages[i].Text).Concat(pages.Skip(selected.Count).Select(p => p.Text)).ToArray();
        selected = keep.Select(i => selected[i]).ToList();
        toSummarize = selected.Concat(retries.Select(r => r.Article)).ToList();

        var summarized = await MeasureStageAsync(
            workItem.Name, "Ollama summary", toSummarize.Count,
            () => BatchSummarizeAsync(toSummarize, fullTexts, ct), timings);

        // A busy or absent model isn't a fault: the cards say "AI take pending" and the background
        // fill writes them (20-11-26). Only a real error (model missing, out of memory) is shown.
        var issue = summarized.Failure is { } failure && !summarized.Busy
            ? $"AI takes were skipped for {toSummarize.Count} article{(toSummarize.Count == 1 ? "" : "s")} ({failure}); they show the outlet's own description instead and will be retried on the next refresh, or sooner in the background."
            : null;
        var retriedTakes = retries
            .Select((retry, i) => (retry.Id, Summary: summarized.Summaries.ElementAtOrDefault(selected.Count + i) ?? string.Empty))
            .Where(take => !string.IsNullOrWhiteSpace(take.Summary))
            .ToList();
        var minutes = fullTexts.Take(selected.Count).Select(text => string.IsNullOrWhiteSpace(text) ? (int?)null : TechReadingRank.MinutesFor(text)).ToList();
        if (workItem.TopicType == WatchedTopicTypes.Technical)
            selected = await MeasureStageAsync(workItem.Name, "Community scores", selected.Count, () => AddCommunityScoresAsync(selected, ct), timings);
        return new PreparedRefresh(workItem, selected, summarized.Summaries.Take(selected.Count).ToList(), retriedTakes, issue, minutes);
    }

    private async Task CommitPreparedAsync(
        PreparedRefresh prepared,
        List<NewsRefreshTiming> timings,
        CancellationToken ct)
    {
        await WriteLock.WaitAsync(ct);
        var timer = Stopwatch.StartNew();
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct);
            await using var transaction = await db.BeginTransactionAsync(ct);

            var fetchedAt = DateTimeOffset.UtcNow;

            for (var i = 0; i < prepared.Articles.Count; i++)
            {
                var article = prepared.Articles[i];
                db.NewsItems.Add(new NewsItem
                {
                    TopicId = prepared.WorkItem.TopicId,
                    Title = Truncate(article.Title, 500),
                    Url = article.Url,
                    Source = Truncate(article.Source, 200),
                    PublishedAt = article.PublishedAt,
                    PublishedAtUnixSeconds = article.PublishedAt?.ToUnixTimeSeconds(),
                    Description = Truncate(article.Description, 1000),
                    OllamaSummary = prepared.Summaries.ElementAtOrDefault(i) ?? string.Empty,
                    ImageUrl = string.IsNullOrWhiteSpace(article.ImageUrl) ? null : Truncate(article.ImageUrl, 1000),
                    CommunityScore = article.Score,
                    ReadingMinutes = prepared.Minutes?.ElementAtOrDefault(i),
                    Author = article.Author is { Length: > 0 } author ? Truncate(author, 200) : null,
                    FetchedAt = fetchedAt,
                    FetchedAtUnixSeconds = fetchedAt.ToUnixTimeSeconds()
                });
            }

            foreach (var (id, summary) in prepared.RetriedTakes)
            {
                var stored = await db.NewsItems.FindAsync([id], ct);
                if (stored is not null && string.IsNullOrEmpty(stored.OllamaSummary)) stored.OllamaSummary = summary;
            }

            if (prepared.WorkItem.TopicId is { } topicId)
            {
                var topic = await db.WatchedTopics.FindAsync([topicId], ct);
                if (topic is not null)
                {
                    topic.LastFetchedAt = fetchedAt;
                    topic.UpdatedAt = fetchedAt;
                    topic.LastRefreshIssue = prepared.Issue;
                }
            }

            if (prepared.Articles.Count > 0) await RecordTrendAsync(db, prepared, fetchedAt, ct);
            await db.SaveChangesAsync(ct);

            // Keep the newest MaxStoredPerTopic per topic; retention pruning handles age.
            var overflow = (await db.NewsItems.AsNoTracking()
                    .Where(n => n.TopicId == prepared.WorkItem.TopicId)
                    .Select(n => new { n.Id, n.FetchedAtUnixSeconds, n.PublishedAtUnixSeconds })
                    .ToListAsync(ct))
                .OrderByDescending(n => n.PublishedAtUnixSeconds ?? n.FetchedAtUnixSeconds)
                .Skip(MaxStoredPerTopic)
                .Select(n => n.Id)
                .ToList();
            if (overflow.Count > 0) await db.NewsItems.Where(n => overflow.Contains(n.Id)).ExecuteDeleteAsync(ct);

            await transaction.CommitAsync(ct);
        }
        finally
        {
            timer.Stop();
            WriteLock.Release();
            RecordTiming(prepared.WorkItem.Name, "SQLite commit", timer.Elapsed, prepared.Articles.Count, timings);
        }

        await FireNewArticlesTriggerAsync(prepared, ct);
    }

    private static async Task RecordTrendAsync(IAppDbContext db, PreparedRefresh prepared, DateTimeOffset fetchedAt, CancellationToken ct)
    {
        var key = prepared.WorkItem.TopicId?.ToString() ?? "top";
        var day = fetchedAt.UtcDateTime.ToString("yyyy-MM-dd");
        var row = await db.NewsTrendDays.FirstOrDefaultAsync(d => d.TopicKey == key && d.Day == day, ct);
        if (row is null)
        {
            row = new NewsTrendDay { TopicKey = key, Day = day, CreatedAt = fetchedAt };
            db.NewsTrendDays.Add(row);
        }

        var existing = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(row.TermCountsJson) ?? [];
        var merged = NewsTrendTerms.Merge(new Dictionary<string, int>(existing, StringComparer.OrdinalIgnoreCase),
            NewsTrendTerms.Count(prepared.Articles.Select(a => a.Title)));
        row.ArticleCount += prepared.Articles.Count;
        row.TermCountsJson = System.Text.Json.JsonSerializer.Serialize(merged);
        row.UpdatedAt = fetchedAt;
    }

    // One workflow run per refresh that brought new articles, carrying all of them - not one run
    // per article, which would flood a workflow after a quiet night.
    private async Task FireNewArticlesTriggerAsync(PreparedRefresh prepared, CancellationToken ct)
    {
        if (automationTriggers is null || prepared.Articles.Count == 0) return;
        try
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                topicId = prepared.WorkItem.TopicId,
                topicName = prepared.WorkItem.Name,
                articleCount = prepared.Articles.Count,
                articles = prepared.Articles.Select((a, i) => new
                {
                    title = a.Title,
                    url = a.Url,
                    source = a.Source,
                    publishedAt = a.PublishedAt,
                    summary = prepared.Summaries.ElementAtOrDefault(i) ?? string.Empty,
                    description = Truncate(a.Description, 500)
                })
            });
            await automationTriggers.TriggerNewsArticlesFoundAsync(prepared.WorkItem.Name, payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "News-articles automation trigger failed for {WorkItem}", prepared.WorkItem.Name);
        }
    }

    // ── Combined sources ─────────────────────────────────────

    /// <summary>
    /// Fetches and merges articles from every source (Google News RSS + dev.to).
    /// When <paramref name="keywords"/> is null, returns each source's general/top feed.
    /// When keywords are provided, runs one search per keyword per source and merges everything.
    /// </summary>
    private async Task<List<RawArticle>> FetchArticlesAsync(
        string[]? keywords,
        string[] trustedFeedUrls,
        string workItem,
        List<NewsRefreshTiming> timings,
        CancellationToken ct)
    {
        var googleTask = MeasureStageAsync(
            workItem, "Google News", 0, () => FetchGoogleNewsAsync(keywords, ct), timings);
        var devToTask = MeasureStageAsync(
            workItem, "dev.to", 0, () => FetchDevToAsync(keywords, ct), timings);
        var trustedFeedsTask = MeasureStageAsync(
            workItem, "Trusted feeds", 0, () => FetchTrustedFeedsAsync(trustedFeedUrls, ct), timings);
        await Task.WhenAll(googleTask, devToTask, trustedFeedsTask);

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<RawArticle>();

        foreach (var article in googleTask.Result.Concat(devToTask.Result).Concat(trustedFeedsTask.Result))
        {
            if (seenUrls.Add(article.Url))
                merged.Add(article);
        }

        return merged
            .OrderByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Fetches every user-configured trusted RSS feed URL for a topic, in full - unlike the
    /// keyword-driven sources, these are returned unfiltered (same precedent as Google News'
    /// "no keywords -> return the whole top feed" case) since the user picked the feed
    /// specifically, not a search term.
    /// </summary>
    private async Task<List<RawArticle>> FetchTrustedFeedsAsync(string[] feedUrls, CancellationToken ct)
    {
        if (feedUrls.Length == 0) return [];

        var tasks = feedUrls.Select(url => FetchFeedAsync(url, ct)).ToArray();
        var allResults = await Task.WhenAll(tasks);

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<RawArticle>();

        foreach (var batch in allResults)
        {
            foreach (var article in batch)
            {
                if (seenUrls.Add(article.Url))
                    merged.Add(article);
            }
        }

        return merged;
    }

    /// <summary>
    /// Technical-topic pipeline: Hacker News + dev.to, deliberately excluding Google News.
    /// Keyword search on Google News is mostly noise for narrow programming terms (e.g.
    /// "Blazor", "C#" mostly return unrelated articles that happen to contain the word),
    /// so technical topics get sources that actually carry developer discussion instead.
    /// Only ever called from RefreshTopicAsync, which already guarantees a non-empty
    /// keyword array (there's no "Technical Top News" concept, unlike the General path) -
    /// so unlike FetchArticlesAsync/FetchDevToAsync, keywords here is never null.
    /// </summary>
    private async Task<List<RawArticle>> FetchTechnicalArticlesAsync(
        string[] keywords,
        string[] trustedFeedUrls,
        string workItem,
        List<NewsRefreshTiming> timings,
        CancellationToken ct)
    {
        var hackerNewsTask = MeasureStageAsync(
            workItem, "Hacker News", 0, () => FetchHackerNewsAsync(keywords, ct), timings);
        var devToTask = MeasureStageAsync(
            workItem, "dev.to", 0, () => FetchDevToAsync(keywords, ct), timings);
        var techBlogsTask = MeasureStageAsync(
            workItem, "Curated blogs", 0, () => FetchCuratedTechBlogsAsync(ct), timings);
        var trustedFeedsTask = MeasureStageAsync(
            workItem, "Trusted feeds", 0, () => FetchTrustedFeedsAsync(trustedFeedUrls, ct), timings);
        var lobstersTask = MeasureStageAsync(
            workItem, "Lobsters", 0, () => FetchLobstersAsync(ct), timings);
        await Task.WhenAll(hackerNewsTask, devToTask, techBlogsTask, trustedFeedsTask, lobstersTask);

        // Curated blogs have no keyword-search API (unlike HN Algolia / dev.to tags), so
        // match the topic's keywords via case-insensitive substring search against each
        // already-fetched item's title/description instead.
        var matchedTechBlogs = techBlogsTask.Result
            .Where(a => keywords.Any(k =>
                a.Title.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                a.Description.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // Lobsters (20-11-26): its hottest stories carry a community score. Keyword matches join the
        // topic, and any story already here from another source takes its score.
        var lobsterScores = lobstersTask.Result.GroupBy(a => NewsStoryClusterer.UrlHash(a.Url)).ToDictionary(g => g.Key, g => g.Max(a => a.Score));
        var matchedLobsters = lobstersTask.Result
            .Where(a => keywords.Any(k => a.Title.Contains(k, StringComparison.OrdinalIgnoreCase) || a.Description.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<RawArticle>();

        foreach (var article in hackerNewsTask.Result.Concat(devToTask.Result).Concat(matchedTechBlogs).Concat(trustedFeedsTask.Result).Concat(matchedLobsters))
        {
            if (!seenUrls.Add(article.Url)) continue;
            merged.Add(article.Score is null && lobsterScores.TryGetValue(NewsStoryClusterer.UrlHash(article.Url), out var score) && score is not null
                ? article with { Score = score }
                : article);
        }

        return merged
            .OrderByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    // ── Google News RSS ───────────────────────────────────────

    /// <summary>
    /// Fetches articles from Google News RSS.
    /// When <paramref name="keywords"/> is null, returns the top general news feed.
    /// When keywords are provided, runs one search per keyword and merges results.
    /// </summary>
    private async Task<List<RawArticle>> FetchGoogleNewsAsync(string[]? keywords, CancellationToken ct)
    {
        var urls = keywords is null or { Length: 0 }
            ? [GoogleNewsTopUrl]
            : keywords.Select(BuildGoogleSearchUrl).ToArray();

        // Fetch all URLs in parallel (one request per keyword).
        var tasks = urls.Select(url => FetchFeedAsync(url, ct)).ToArray();
        var allResults = await Task.WhenAll(tasks);

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged   = new List<RawArticle>();

        foreach (var batch in allResults)
        {
            foreach (var article in batch)
            {
                if (seenUrls.Add(article.Url))
                    merged.Add(article);
            }
        }

        return merged
            .OrderByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<List<RawArticle>> FetchFeedAsync(string url, CancellationToken ct)
    {
        try
        {
            var content = await http.GetStringAsync(url, ct);
            var feed    = FeedReader.ReadFromString(content);

            return feed.Items
                .Where(item => !string.IsNullOrWhiteSpace(item.Link))
                .Select(item => new RawArticle(
                    item.Title ?? string.Empty,
                    item.Link!,
                    ExtractGoogleNewsSource(item) ?? feed.Title ?? ExtractDomain(url),
                    item.PublishingDate,
                    StripHtml(item.Description ?? string.Empty),
                    Author: NewsAuthors.Clean(item.Author)))
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch feed: {Url}", url);
            return [];
        }
    }

    /// <summary>
    /// Google News RSS encodes the originating publisher in the &lt;source&gt; element.
    /// Fall back to the item title suffix " - Source Name" pattern if needed.
    /// </summary>
    private static string? ExtractGoogleNewsSource(FeedItem item)
    {
        // FeedReader exposes the raw XML element; Google News puts the outlet in
        // the <source> child element of each <item>.
        if (item.SpecificItem is CodeHollow.FeedReader.Feeds.Rss20FeedItem rss)
        {
            var source = rss.Element?.Element("source")?.Value;
            if (!string.IsNullOrWhiteSpace(source)) return source.Trim();
        }

        // Fallback: Google News often appends " - Publisher Name" to the title.
        var title = item.Title ?? string.Empty;
        var dashIdx = title.LastIndexOf(" - ", StringComparison.Ordinal);
        return dashIdx > 0 ? title[(dashIdx + 3)..].Trim() : null;
    }

    private static string BuildGoogleSearchUrl(string keyword) =>
        $"https://news.google.com/rss/search?q={Uri.EscapeDataString(keyword)}&hl=en-US&gl=US&ceid=US:en";

    // ── Hacker News (technical topics only) ──────────────────
    // Algolia's HN Search API - no auth, no documented rate limit, already proven reliable
    // from this app's droplet (TrendResearchService uses the same endpoint for Content
    // Studio's trend research). Far more relevant than Google News keyword search for
    // narrow programming terms, since it searches real developer discussion instead of
    // general news copy that happens to contain the word. No general/front-page fallback
    // here (unlike Google News' top-headlines feed) - there's no "Technical Top News"
    // concept, only per-topic keyword search, so this always takes a non-empty keyword array.
    private async Task<List<RawArticle>> FetchHackerNewsAsync(string[] keywords, CancellationToken ct)
    {
        var urls = keywords.Select(BuildHackerNewsSearchUrl).ToArray();
        var tasks = urls.Select(url => FetchHackerNewsFeedAsync(url, ct)).ToArray();
        var allResults = await Task.WhenAll(tasks);

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<RawArticle>();

        foreach (var batch in allResults)
        {
            foreach (var article in batch)
            {
                if (seenUrls.Add(article.Url))
                    merged.Add(article);
            }
        }

        return merged;
    }

    private async Task<List<RawArticle>> FetchHackerNewsFeedAsync(string url, CancellationToken ct)
    {
        try
        {
            var payload = await http.GetFromJsonAsync<HackerNewsResponse>(url, ct);
            if (payload?.Hits is null) return [];

            return payload.Hits
                .Where(hit => !string.IsNullOrWhiteSpace(hit.Title))
                .Select(hit => new RawArticle(
                    hit.Title ?? string.Empty,
                    string.IsNullOrWhiteSpace(hit.Url) ? $"https://news.ycombinator.com/item?id={hit.ObjectId}" : hit.Url!,
                    "Hacker News",
                    DateTimeOffset.TryParse(hit.CreatedAt, out var created) ? created : null,
                    string.Empty,
                    Score: hit.Points))
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch Hacker News feed: {Url}", url);
            return [];
        }
    }

    private static string BuildHackerNewsSearchUrl(string keyword)
    {
        var twoWeeksAgo = DateTimeOffset.UtcNow.AddDays(-14).ToUnixTimeSeconds();
        return "https://hn.algolia.com/api/v1/search"
            + $"?tags=story&query={Uri.EscapeDataString(keyword)}"
            + $"&numericFilters={Uri.EscapeDataString($"created_at_i>{twoWeeksAgo}")}"
            + "&hitsPerPage=20";
    }

    private sealed record HackerNewsResponse(HackerNewsHit[]? Hits);

    private sealed record HackerNewsHit(
        string? Title,
        string? Url,
        [property: System.Text.Json.Serialization.JsonPropertyName("objectID")] string? ObjectId,
        [property: System.Text.Json.Serialization.JsonPropertyName("created_at")] string? CreatedAt,
        [property: System.Text.Json.Serialization.JsonPropertyName("points")] int? Points = null);

    // ── Lobsters and Hacker News points (20-11-26) ────────────
    private const string LobstersCacheKey = "news-intel:lobsters-hottest";
    public const int MaxScoreLookupsPerRefresh = 12;

    private async Task<List<RawArticle>> FetchLobstersAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(LobstersCacheKey, out List<RawArticle>? cached) && cached is not null) return cached;
        try
        {
            var stories = await http.GetFromJsonAsync<LobstersStory[]>("https://lobste.rs/hottest.json", ct) ?? [];
            var articles = stories
                .Where(story => !string.IsNullOrWhiteSpace(story.Title))
                .Select(story => new RawArticle(
                    story.Title!,
                    string.IsNullOrWhiteSpace(story.Url) ? story.CommentsUrl ?? $"https://lobste.rs/s/{story.ShortId}" : story.Url!,
                    "Lobsters",
                    DateTimeOffset.TryParse(story.CreatedAt, out var created) ? created : null,
                    string.Join(", ", story.Tags ?? []),
                    Score: story.Score))
                .ToList();
            cache.Set(LobstersCacheKey, articles, TechBlogCacheDuration);
            return articles;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Lobsters wasn't reachable");
            return [];
        }
    }

    private sealed record LobstersStory(
        [property: System.Text.Json.Serialization.JsonPropertyName("short_id")] string? ShortId,
        [property: System.Text.Json.Serialization.JsonPropertyName("title")] string? Title,
        [property: System.Text.Json.Serialization.JsonPropertyName("url")] string? Url,
        [property: System.Text.Json.Serialization.JsonPropertyName("comments_url")] string? CommentsUrl,
        [property: System.Text.Json.Serialization.JsonPropertyName("created_at")] string? CreatedAt,
        [property: System.Text.Json.Serialization.JsonPropertyName("score")] int? Score,
        [property: System.Text.Json.Serialization.JsonPropertyName("tags")] string[]? Tags);

    // A new article from a blog or feed may be on Hacker News too: its points are looked up by URL
    // (one Algolia search each, at most MaxScoreLookupsPerRefresh a refresh, remembered for 6 hours).
    private async Task<List<RawArticle>> AddCommunityScoresAsync(List<RawArticle> articles, CancellationToken ct)
    {
        var result = new List<RawArticle>(articles.Count);
        var lookups = 0;
        foreach (var article in articles)
        {
            if (article.Score is not null || lookups >= MaxScoreLookupsPerRefresh || article.Url.Contains("news.ycombinator.com", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(article);
                continue;
            }
            var key = "news-intel:hn-points:" + NewsStoryClusterer.UrlHash(article.Url);
            if (!cache.TryGetValue(key, out int? points))
            {
                lookups++;
                try
                {
                    var url = "https://hn.algolia.com/api/v1/search?tags=story&restrictSearchableAttributes=url&hitsPerPage=3&query=" + Uri.EscapeDataString(article.Url);
                    var payload = await http.GetFromJsonAsync<HackerNewsResponse>(url, ct);
                    points = payload?.Hits?.Where(hit => string.Equals(hit.Url?.TrimEnd('/'), article.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                        .Max(hit => hit.Points);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Hacker News points lookup skipped for {Url}", article.Url);
                    points = null;
                }
                cache.Set(key, points, TimeSpan.FromHours(6));
            }
            result.Add(points is null ? article : article with { Score = points });
        }
        return result;
    }

    // ── Curated engineering blogs (Technical topics only) ─────
    // These feeds have no search API, so the whole set is fetched in full and then
    // keyword-matched per topic. Fetched at most once per cache window regardless of how
    // many Technical topics are refreshed in one pass (RefreshAllAsync's topic loop is
    // sequential, so the first Technical topic populates the cache and every subsequent
    // one - including any per-topic "Refresh now" click within the TTL - reuses it,
    // avoiding redundant fetches of the same ~13 feeds).
    private const string TechBlogCacheKey = "news-intel:curated-tech-blogs";
    private static readonly TimeSpan TechBlogCacheDuration = TimeSpan.FromMinutes(15);

    private async Task<List<RawArticle>> FetchCuratedTechBlogsAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(TechBlogCacheKey, out List<RawArticle>? cached) && cached is not null)
            return cached;

        var tasks = CuratedTechBlogFeeds.Feeds
            .Select(f => FetchTechBlogFeedAsync(f.Name, f.Url, ct))
            .ToArray();
        var merged = (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();

        cache.Set(TechBlogCacheKey, merged, TechBlogCacheDuration);
        return merged;
    }

    private async Task<List<RawArticle>> FetchTechBlogFeedAsync(string name, string url, CancellationToken ct)
    {
        try
        {
            var content = await http.GetStringAsync(url, ct);
            var feed = FeedReader.ReadFromString(content);

            return feed.Items
                .Where(item => !string.IsNullOrWhiteSpace(item.Link))
                .Select(item => new RawArticle(
                    item.Title ?? string.Empty,
                    item.Link!,
                    name,
                    item.PublishingDate,
                    StripHtml(item.Description ?? string.Empty),
                    Author: NewsAuthors.Clean(item.Author)))
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch curated tech blog feed {Name} ({Url})", name, url);
            return [];
        }
    }

    // ── dev.to ────────────────────────────────────────────────
    // dev.to's public API needs no auth for reading, and unlike Google News RSS it
    // reliably returns a real cover image per article - the source this app's image
    // display actually depends on. Tags are dev.to's only filter axis, so a free-text
    // topic keyword is normalized (lowercased, spaces stripped) and tried as a tag;
    // keywords that aren't real dev.to tags just contribute zero extra articles rather
    // than erroring, same graceful-degradation the Google News per-keyword fetch uses.

    private const string DevToTopUrl = "https://dev.to/api/articles?per_page=25";
    private const int DevToPerKeywordCount = 15;

    private async Task<List<RawArticle>> FetchDevToAsync(string[]? keywords, CancellationToken ct)
    {
        var urls = keywords is null or { Length: 0 }
            ? [DevToTopUrl]
            : keywords.Select(BuildDevToTagUrl).ToArray();

        var tasks = urls.Select(url => FetchDevToFeedAsync(url, ct)).ToArray();
        var allResults = await Task.WhenAll(tasks);

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<RawArticle>();
        foreach (var batch in allResults)
        {
            foreach (var article in batch)
            {
                if (seenUrls.Add(article.Url))
                    merged.Add(article);
            }
        }

        return merged;
    }

    private async Task<List<RawArticle>> FetchDevToFeedAsync(string url, CancellationToken ct)
    {
        try
        {
            var articles = await http.GetFromJsonAsync<List<DevToArticleJson>>(url, ct);
            if (articles is null) return [];

            return articles
                .Where(a => !string.IsNullOrWhiteSpace(a.Url))
                .Select(a => new RawArticle(
                    a.Title ?? string.Empty,
                    a.Url!,
                    "dev.to",
                    a.PublishedAt,
                    StripHtml(a.Description ?? string.Empty),
                    a.CoverImage))
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch dev.to feed: {Url}", url);
            return [];
        }
    }

    private static string BuildDevToTagUrl(string keyword)
    {
        var tag = DevToTagNormalizer.Normalize(keyword);
        return $"https://dev.to/api/articles?tag={Uri.EscapeDataString(tag)}&per_page={DevToPerKeywordCount}";
    }

    private sealed record DevToArticleJson(
        [property: System.Text.Json.Serialization.JsonPropertyName("title")] string? Title,
        [property: System.Text.Json.Serialization.JsonPropertyName("url")] string? Url,
        [property: System.Text.Json.Serialization.JsonPropertyName("description")] string? Description,
        [property: System.Text.Json.Serialization.JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        [property: System.Text.Json.Serialization.JsonPropertyName("cover_image")] string? CoverImage);

    // ── Ollama summarisation ──────────────────────────────────

    /// <summary>
    /// Fetches an article's own page (via this service's own HttpClient, same as every other
    /// source in this file - keeps the custom User-Agent and, in tests, the RecordingHandler
    /// fixture in control of what's "on the network") and runs the HTML through SmartReader (a
    /// C# port of Mozilla's Readability algorithm - the same one behind Firefox's Reader Mode)
    /// to pull out the real article text, instead of relying solely on a truncated RSS
    /// description. Parsing itself is synchronous/CPU-only once the HTML is in hand, so only the
    /// fetch needs the timeout. Returns null on any failure, timeout, or too-short result -
    /// BatchSummarizeAsync treats that exactly like "no full text available" and falls back to
    /// the RSS snippet for that one article, so a paywalled or slow site never breaks the batch.
    /// </summary>
    private sealed record ArticlePage(string? Text, string? Canonical);

    private async Task<ArticlePage> ExtractArticlePageAsync(string url, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ArticleExtractionTimeout);
            var html = await http.GetStringAsync(url, timeoutCts.Token);
            var canonical = ArticleLinks.Canonical(url, html);

            // The static Reader.ParseArticle(url, html) overload does not behave as documented
            // for pre-fetched HTML (verified directly - it returns an empty, unreadable Article
            // for genuinely well-formed article markup); the instance constructor + GetArticle()
            // is the form that actually works, confirmed against real sample HTML before relying
            // on it here.
            var article = new Reader(url, html).GetArticle();
            var text = article?.IsReadable == true ? article.TextContent?.Trim() : null;
            return new(string.IsNullOrWhiteSpace(text) || text.Length < MinExtractedArticleLength ? null : text, canonical);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Article extraction skipped for {Url}", url);
            return new(null, null);
        }
    }

    // ── AI takes in the background (20-11-26) ─────────────────
    // Articles saved without a take (the model was busy or away) get one here, a few at a time
    // with a longer wait than a refresh allows, instead of waiting for the next hourly refresh.
    public const int MaxTakesPerFill = 10;
    private static readonly TimeSpan FillTakesTimeout = TimeSpan.FromMinutes(3);

    public async Task<int> FillMissingTakesAsync(CancellationToken ct = default)
    {
        List<NewsItem> pending;
        await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-await RetentionHoursAsync(db, ct)).ToUnixTimeSeconds();
            pending = (await db.NewsItems.AsNoTracking()
                    .Where(n => n.OllamaSummary == string.Empty && n.FetchedAtUnixSeconds >= cutoff)
                    .ToListAsync(ct))
                .OrderByDescending(n => n.FetchedAtUnixSeconds)
                .Take(MaxTakesPerFill)
                .ToList();
        }
        if (pending.Count == 0) return 0;

        var articles = pending.Select(n => new RawArticle(n.Title, n.Url, n.Source, n.PublishedAt, n.Description)).ToList();
        var result = await BatchSummarizeAsync(articles, new string?[articles.Count], ct, FillTakesTimeout);
        var written = 0;
        await WriteLock.WaitAsync(ct);
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct);
            for (var i = 0; i < pending.Count; i++)
            {
                var take = result.Summaries.ElementAtOrDefault(i);
                if (string.IsNullOrWhiteSpace(take)) continue;
                var stored = await db.NewsItems.FindAsync([pending[i].Id], ct);
                if (stored is null || !string.IsNullOrEmpty(stored.OllamaSummary)) continue;
                stored.OllamaSummary = take;
                written++;
            }
            if (written > 0)
            {
                // A topic whose takes are now written loses its warning.
                var topicIds = pending.Where(p => p.TopicId is not null).Select(p => p.TopicId!.Value).Distinct().ToList();
                foreach (var topic in await db.WatchedTopics.Where(t => topicIds.Contains(t.Id) && t.LastRefreshIssue != null).ToListAsync(ct))
                    if (topic.LastRefreshIssue!.StartsWith("AI takes were skipped", StringComparison.Ordinal)) topic.LastRefreshIssue = null;
            }
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            WriteLock.Release();
        }
        return written;
    }

    private async Task<SummarizeResult> BatchSummarizeAsync(List<RawArticle> articles, string?[] fullTexts, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (articles.Count == 0) return new([], null);
        try
        {
            var input = articles
                .Select((a, i) => $"{i + 1}. {a.Title}: {(string.IsNullOrWhiteSpace(fullTexts.ElementAtOrDefault(i)) ? Truncate(a.Description, 200) : Truncate(fullTexts[i]!, 1500))}")
                .ToList();

            const string system =
                "You are a news curator. For each numbered article, respond with one sharp, opinionated " +
                "sentence under 20 words that captures what matters. Respond only with a numbered list " +
                "matching the input order. No intro, no closing remarks.";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? BatchSummarizeTimeout);
            using var background = workloads?.UseBackgroundPriority();
            // Public headlines: with server AI off they may be written on an Admin's Mac.
            using var sharedWork = MacRelayScope.ForSharedWork();
            var raw = await ollama.GenerateAsync(OllamaModel, system, string.Join("\n", input), timeoutCts.Token);
            var parsed = ParseNumberedList(raw, articles.Count);
            return new(parsed, parsed.All(string.IsNullOrWhiteSpace) ? $"{OllamaModel} returned no usable takes" : null);
        }
        catch (ServerAiUnavailableException ex)
        {
            // No model here and no Admin Mac online - expected, so not a warning (~200 a day after 31-10-26).
            logger.LogDebug("Hot takes wait for an Admin's Mac app; {Count} articles saved without them", articles.Count);
            return new(Enumerable.Repeat(string.Empty, articles.Count).ToList(), ex.Message, Busy: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The model was busy past the wait: the background fill tries again.
            logger.LogInformation("Hot takes waited past the timeout for {Model}; {Count} left for the background fill", OllamaModel, articles.Count);
            return new(Enumerable.Repeat(string.Empty, articles.Count).ToList(), $"{OllamaModel} didn't answer in time", Busy: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Ollama summarisation skipped for {Model} — articles saved without hot takes", OllamaModel);
            return new(Enumerable.Repeat(string.Empty, articles.Count).ToList(), DescribeSummaryFailure(ex, ct));
        }
    }

    // The reason shown on the topic. "Unavailable" alone hid which of several different problems
    // it was (Ollama down, the model missing, out of memory), so name the actual one.
    private string DescribeSummaryFailure(Exception ex, CancellationToken ct) => ex switch
    {
        OperationCanceledException when !ct.IsCancellationRequested =>
            $"{OllamaModel} didn't answer within {BatchSummarizeTimeout.TotalSeconds:0} seconds",
        HttpRequestException { StatusCode: not null } http => Truncate(http.Message, 300),
        HttpRequestException http => Truncate($"the server's Ollama couldn't be reached ({http.Message})", 300),
        _ => Truncate($"{OllamaModel} failed: {ex.Message}", 300)
    };

    private sealed record SummarizeResult(List<string> Summaries, string? Failure, bool Busy = false);

    private static List<string> ParseNumberedList(string raw, int expectedCount)
    {
        var lines   = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var results = new List<string>(expectedCount);
        foreach (var line in lines)
        {
            var trimmed  = line.TrimStart();
            var dotIdx   = trimmed.IndexOf('.');
            var parenIdx = trimmed.IndexOf(')');
            var sepIdx   = dotIdx >= 0 && (parenIdx < 0 || dotIdx < parenIdx) ? dotIdx : parenIdx;
            if (sepIdx > 0 && int.TryParse(trimmed[..sepIdx], out _))
                results.Add(trimmed[(sepIdx + 1)..].Trim());
        }
        while (results.Count < expectedCount) results.Add(string.Empty);
        return results;
    }

    // ── Helpers ───────────────────────────────────────────────

    private async Task<T> MeasureStageAsync<T>(
        string workItem,
        string stage,
        int fallbackItemCount,
        Func<Task<T>> action,
        List<NewsRefreshTiming> timings)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            var result = await action();
            var itemCount = result is System.Collections.ICollection collection
                ? collection.Count
                : fallbackItemCount;
            timer.Stop();
            RecordTiming(workItem, stage, timer.Elapsed, itemCount, timings);
            return result;
        }
        catch
        {
            timer.Stop();
            RecordTiming(workItem, stage, timer.Elapsed, fallbackItemCount, timings);
            throw;
        }
    }

    private void RecordTiming(
        string workItem,
        string stage,
        TimeSpan elapsed,
        int itemCount,
        List<NewsRefreshTiming> timings)
    {
        var timing = new NewsRefreshTiming(workItem, stage, (long)elapsed.TotalMilliseconds, itemCount);
        lock (timings) timings.Add(timing);
        RefreshDuration.Record(elapsed.TotalSeconds,
            new KeyValuePair<string, object?>("work_item", workItem),
            new KeyValuePair<string, object?>("stage", stage));
        logger.LogInformation(
            "News refresh {WorkItem} stage {Stage} completed in {DurationMs} ms with {ItemCount} items",
            workItem, stage, timing.DurationMilliseconds, itemCount);
    }

    private static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        return System.Text.RegularExpressions.Regex.Replace(html, "<[^>]*>", " ")
            .Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
            .Replace("&nbsp;", " ").Replace("&#39;", "'").Replace("&quot;", "\"")
            .Replace("  ", " ").Trim();
    }

    private static string ExtractDomain(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.Host.Replace("www.", string.Empty);
        return url;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max];

    private sealed record RawArticle(
        string Title,
        string Url,
        string Source,
        DateTimeOffset? PublishedAt,
        string Description,
        string? ImageUrl = null,
        int? Score = null,
        string? Author = null);

    private sealed record RefreshWorkItem(
        Guid? TopicId,
        string Name,
        string Keywords,
        string TopicType,
        int MaxItems,
        string TrustedFeedUrls)
    {
        public static RefreshWorkItem TopNews { get; } = new(
            null, "Top News", string.Empty, WatchedTopicTypes.General, MaxTopNewsItems, DefaultTopNewsTrustedFeeds);
    }

    private sealed record PreparedRefresh(
        RefreshWorkItem WorkItem,
        List<RawArticle> Articles,
        List<string> Summaries,
        List<(Guid Id, string Summary)> RetriedTakes,
        string? Issue,
        List<int?>? Minutes = null);
}
