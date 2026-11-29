using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// One row of World News's Watched tab (28-11-26, Grant approved one news page: item 15 of
// .claude/plans/nav-consolidation-proposal-2026-11-28.md). Story is a watched topic's story (Media
// Watch's grouping of its reports); Event is the World News story holding its reports, when World News
// carries it, so the row shows World News's coverage and opens its detail. Without one it stands alone.
public sealed record WatchedStory(NewsStory Story, EventOverview? Event)
{
    public IReadOnlyList<NewsItemDto> Reports => [Story.Lead, .. Story.OtherReports];

    // What the address holds for the open row: the World News story's id, or "w" and the lead's hash.
    public string Key => Event?.Id ?? KeyFor(Story);

    public string Title => Event?.Headline ?? Event?.Title ?? Story.Lead.Title;

    public DateTimeOffset LatestAt
    {
        get
        {
            var latest = Reports.Max(WatchedNews.SeenAt);
            return Event is { } e && e.LastSeen > latest ? e.LastSeen : latest;
        }
    }

    public IReadOnlyList<string> Topics => Reports.Select(report => report.TopicName)
        .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string KeyFor(NewsStory story) => "w" + NewsStoryClusterer.UrlHash(story.Lead.Url);
}

public static class WatchedNews
{
    // World News's report ids for every report in these stories (ArticleNormalizer.IdFor, the id
    // World News gives a report's address).
    public static IReadOnlyList<string> ArticleIds(IEnumerable<NewsStory> stories) =>
        stories.SelectMany(story => story.OtherReports.Prepend(story.Lead))
            .Select(report => ArticleNormalizer.IdFor(report.Url)).Distinct(StringComparer.Ordinal).ToList();

    // Every chosen topic's stories. Each topic is read on its own (Media Watch's per-topic cap), so the
    // general pool can't crowd them out, then grouped as Media Watch groups them.
    public static async Task<IReadOnlyList<NewsStory>> StoriesAsync(INewsIntelligenceService intel,
        IEnumerable<WatchedTopicSummary> topics, DateTimeOffset now, CancellationToken ct = default)
    {
        var feeds = await Task.WhenAll(topics.Select(topic => intel.GetFeedAsync(topic.Id, ct)));
        var items = feeds.SelectMany(feed => feed.Items).DistinctBy(item => NewsStoryClusterer.UrlHash(item.Url)).ToList();
        var meanings = new Dictionary<Guid, float[]>();
        foreach (var feed in feeds)
        {
            foreach (var (id, vector) in feed.Meanings ?? new Dictionary<Guid, float[]>()) meanings.TryAdd(id, vector);
        }
        return NewsStoryClusterer.Cluster(items, now, meanings.Count == 0 ? null : meanings);
    }

    // The stories joined to World News: which of their reports it holds, and in which of its stories.
    public static IReadOnlyList<WatchedStory> Join(WorldNewsStore store, IReadOnlyList<NewsStory> stories)
    {
        var eventOfArticle = new Dictionary<string, string>(StringComparer.Ordinal);
        // EventsForArticles reads up to 500 ids at a time.
        foreach (var chunk in ArticleIds(stories).Chunk(500))
        {
            foreach (var (article, eventId) in store.EventsForArticles(chunk)) eventOfArticle[article] = eventId;
        }
        var events = new Dictionary<string, EventOverview>(StringComparer.Ordinal);
        foreach (var eventId in eventOfArticle.Values.Distinct(StringComparer.Ordinal))
        {
            if (store.Event(eventId) is { } found) events[eventId] = found;
        }
        return Merge(stories, eventOfArticle, events);
    }

    // eventOfArticle: the World News story holding each report it carries (WorldNewsStore.EventsForArticles);
    // events: those stories. A topic story joins the World News story holding most of its reports, and
    // topic stories in one World News story share its row. Breaking stories first, then the newest.
    public static IReadOnlyList<WatchedStory> Merge(IReadOnlyList<NewsStory> stories,
        IReadOnlyDictionary<string, string> eventOfArticle, IReadOnlyDictionary<string, EventOverview> events)
    {
        var joined = new Dictionary<string, List<NewsStory>>(StringComparer.Ordinal);
        var rows = new List<WatchedStory>();
        foreach (var story in stories)
        {
            var eventId = story.OtherReports.Prepend(story.Lead)
                .Select(report => eventOfArticle.GetValueOrDefault(ArticleNormalizer.IdFor(report.Url)))
                .OfType<string>()
                .Where(events.ContainsKey)
                .GroupBy(id => id, StringComparer.Ordinal)
                .OrderByDescending(group => group.Count())
                .Select(group => group.Key)
                .FirstOrDefault();
            if (eventId is null)
            {
                rows.Add(new WatchedStory(story, null));
                continue;
            }
            if (!joined.TryGetValue(eventId, out var list)) joined[eventId] = list = [];
            list.Add(story);
        }
        rows.AddRange(joined.Select(pair => new WatchedStory(Combine(pair.Value), events[pair.Key])));
        return rows.OrderByDescending(row => row.Story.IsBreaking).ThenByDescending(row => row.LatestAt).ToList();
    }

    // Topic stories in one World News story: the earliest lead leads, every other report follows, newest first.
    private static NewsStory Combine(List<NewsStory> stories)
    {
        if (stories.Count == 1) return stories[0];
        var lead = stories.Select(story => story.Lead).OrderBy(SeenAt).First();
        var leadHash = NewsStoryClusterer.UrlHash(lead.Url);
        var others = stories.SelectMany(story => story.OtherReports.Prepend(story.Lead))
            .Where(report => NewsStoryClusterer.UrlHash(report.Url) != leadHash)
            .DistinctBy(report => NewsStoryClusterer.UrlHash(report.Url))
            .OrderByDescending(SeenAt)
            .ToList();
        return new NewsStory(lead, others, stories.Any(story => story.IsBreaking));
    }

    public static DateTimeOffset SeenAt(NewsItemDto report) => report.PublishedAt ?? report.FetchedAt;

    // A World News report in Media Watch's shape, so the one reader (NewsReader) can save it for later,
    // clip it to Sentinel and follow its writer. An untranslated headline keeps its own words.
    public static NewsItemDto ToNewsItem(WorldArticle article) =>
        new(Guid.TryParseExact(article.Id, "N", out var id) ? id : Guid.Empty, null, "World News", string.Empty,
            article.English?.Headline ?? article.Title, article.Url, article.Outlet, article.SeenAt,
            article.DisplayDescription ?? string.Empty, article.English?.Summary ?? string.Empty, article.FetchedAt ?? article.SeenAt);
}
