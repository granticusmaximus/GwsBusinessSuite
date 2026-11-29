using FluentAssertions;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Tests;

// The news merge (28-11-26): World News's Watched tab shows your Media Watch topics' stories, each
// joined to the World News story that holds its reports, or standing alone when World News lacks it.
public sealed class WatchedNewsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"watched-news-{Guid.NewGuid():N}.db");

    [Fact]
    public void Merge_ShouldJoinAStoryToTheWorldNewsStoryHoldingMostOfItsReports()
    {
        var story = Story(Item("https://a.example/flood", "Floods in Valencia"), Item("https://b.example/flood", "Valencia floods"),
            Item("https://c.example/flood", "Valencia flooding"));
        var eventOf = new Dictionary<string, string>
        {
            [Id("https://a.example/flood")] = "small",
            [Id("https://b.example/flood")] = "flood",
            [Id("https://c.example/flood")] = "flood"
        };

        var rows = WatchedNews.Merge([story], eventOf, Events("flood", "small"));

        rows.Should().ContainSingle().Which.Event!.Id.Should().Be("flood", "two of its three reports are in that story");
        rows[0].Key.Should().Be("flood", "the open row's address is the World News story");
        rows[0].Title.Should().Be("World story flood", "a joined row reads as the World News story");
    }

    [Fact]
    public void Merge_ShouldGiveTopicStoriesInOneWorldNewsStoryOneRow_WithEveryReport()
    {
        var early = Item("https://a.example/1", "Port strike begins", Now.AddHours(-5), topic: "Shipping");
        var later = Item("https://b.example/2", "Dockworkers walk out", Now.AddHours(-1), topic: "Labour");
        var also = Item("https://c.example/3", "Strike spreads", Now.AddHours(-2), topic: "Labour");
        var eventOf = new Dictionary<string, string>
        {
            [Id(early.Url)] = "strike",
            [Id(later.Url)] = "strike"
        };

        var rows = WatchedNews.Merge([Story(early), Story(later, also)], eventOf, Events("strike"));

        var row = rows.Should().ContainSingle().Subject;
        row.Story.Lead.Should().Be(early, "the earliest report leads");
        row.Story.OtherReports.Should().Equal(later, also);
        row.Topics.Should().BeEquivalentTo("Shipping", "Labour");
    }

    [Fact]
    public void Merge_ShouldKeepAStoryWorldNewsDoesntCarry_OnItsOwn()
    {
        var lead = Item("https://local.example/council", "Council approves budget");

        var rows = WatchedNews.Merge([Story(lead)], new Dictionary<string, string>(), Events());

        var row = rows.Should().ContainSingle().Subject;
        row.Event.Should().BeNull();
        row.Key.Should().Be(WatchedStory.KeyFor(row.Story)).And.StartWith("w");
        row.Title.Should().Be("Council approves budget");
    }

    [Fact]
    public void Merge_ShouldIgnoreAWorldNewsStoryItCantShow()
    {
        var lead = Item("https://a.example/gone", "Pruned story");
        var eventOf = new Dictionary<string, string> { [Id(lead.Url)] = "pruned" };

        WatchedNews.Merge([Story(lead)], eventOf, Events()).Should().ContainSingle().Which.Event.Should().BeNull(
            "a story World News has merged away or pruned isn't one to open");
    }

    [Fact]
    public void Merge_ShouldPutBreakingStoriesFirst_ThenTheNewest()
    {
        var old = Story(Item("https://a.example/old", "Old news", Now.AddHours(-9)));
        var fresh = Story(Item("https://a.example/fresh", "Fresh news", Now.AddMinutes(-10)));
        var breaking = Story(Item("https://a.example/breaking", "Breaking news", Now.AddHours(-3))) with { IsBreaking = true };

        WatchedNews.Merge([old, fresh, breaking], new Dictionary<string, string>(), Events())
            .Select(row => row.Story.Lead.Title).Should().Equal("Breaking news", "Fresh news", "Old news");
    }

    [Fact]
    public void ToNewsItem_ShouldGiveAWorldNewsReportMediaWatchsShape_ForTheOneReader()
    {
        var article = new WorldArticle(Id("https://news.example/a"), "https://news.example/a", "Inondations à Valence", "Le Monde",
            "French", "France", Now, "feed", Snippet: "Des pluies torrentielles")
        {
            English = new ReportTranslation(Id("https://news.example/a"), "Inondations à Valence", "Des pluies torrentielles",
                "Floods in Valencia", "Torrential rain", "Rain hit the city.")
        };

        var item = WatchedNews.ToNewsItem(article);

        item.Title.Should().Be("Floods in Valencia");
        item.Url.Should().Be(article.Url);
        item.Source.Should().Be("Le Monde");
        item.TopicName.Should().Be("World News", "a saved report says where it came from");
        item.OllamaSummary.Should().Be("Rain hit the city.");
        item.Description.Should().Be("Torrential rain");
        item.Id.Should().NotBeEmpty();

        WatchedNews.ToNewsItem(article with { English = null }).Title.Should().Be("Inondations à Valence",
            "an untranslated report keeps its own headline rather than \"translation pending\"");
    }

    [Fact]
    public void Join_ShouldFindTheWorldNewsStoryThroughTheReportsAddress()
    {
        var store = new WorldNewsStore(_dbPath);
        var held = new WorldArticle(Id("https://www.outlet.example/story?utm_source=x"), "https://www.outlet.example/story?utm_source=x",
            "Quake hits coast", "Outlet", "English", "Chile", Now.AddHours(-2), "feed");
        store.AddArticles([held]);
        store.SaveClustering(new ClusterResult([(held.Id, "quake")], [new NewsEvent
        {
            Id = "quake", Title = held.Title, TitleLanguage = "English", Sum = [1f, 0f], ArticleCount = 1,
            FirstSeen = Now.AddHours(-2), LastSeen = Now.AddHours(-1)
        }], 1));
        // Media Watch read the same report through another address: no www, no tracking.
        var watched = Story(Item("https://outlet.example/story", "Quake hits coast"));
        var alone = Story(Item("https://elsewhere.example/other", "Something else"));

        var rows = WatchedNews.Join(store, [watched, alone]);

        rows.Should().HaveCount(2);
        rows.Single(row => row.Story == watched).Event!.Id.Should().Be("quake");
        rows.Single(row => row.Story == alone).Event.Should().BeNull();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_dbPath + suffix)) File.Delete(_dbPath + suffix);
    }

    private static string Id(string url) => ArticleNormalizer.IdFor(url);

    private static NewsItemDto Item(string url, string title, DateTimeOffset? published = null, string topic = "Topic") =>
        new(Guid.NewGuid(), Guid.NewGuid(), topic, "#336699", title, url, new Uri(url).Host, published ?? Now.AddHours(-1),
            string.Empty, string.Empty, Now);

    private static NewsStory Story(NewsItemDto lead, params NewsItemDto[] others) => new(lead, others, false);

    private static Dictionary<string, EventOverview> Events(params string[] ids) =>
        ids.ToDictionary(id => id, id => new EventOverview(id, $"World story {id}", 4, 4, ["Spain"], ["English"], Now.AddHours(-6), Now.AddHours(-1),
            $"World story {id}"));
}
