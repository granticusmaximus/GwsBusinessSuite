using FluentAssertions;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Tests;

// World News search: merging meaning and words, CVEs, cyber queries, and the store's word matches.
public sealed class WorldNewsFinderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("wn-find-").FullName;

    [Fact]
    public void WiderTerms_ShouldKeepAQuestionsKeyWords_AndDropOperators()
    {
        WorldNewsFinder.WiderTerms("what is happening with the steel tariffs this week?").Should().Be("steel tariffs");
        WorldNewsFinder.WiderTerms("drone strikes country:Ukraine days:7").Should().Be("drone strikes");
    }

    [Theory]
    [InlineData("steel tariffs", "Trump raises tariff on imported steel", true)]
    [InlineData("steel tariffs", "THE ADAM AND EVE STORY", false)]
    [InlineData("steel tariffs", "Steel prices soar", false)]
    [InlineData("hack", "Hospital systems hacked overnight", true)]
    [InlineData("CVE-2026-1234", "Patch for cve-2026-1234 released", true)]
    [InlineData("port strike Savannah Georgia", "Dockworkers strike at the Savannah port", true)]
    [InlineData("port strike Savannah Georgia", "Georgia lawmakers meet", false)]
    public void Mentions_ShouldKeepOnlyResultsThatNameTheSearch(string terms, string title, bool expected) =>
        WorldNewsFinder.Mentions(terms, title, null).Should().Be(expected);

    [Fact]
    public void Mentions_ShouldMatchAtWordStarts_NotInsideOtherWords() =>
        WorldNewsFinder.Mentions("war", "Coach wins award").Should().BeFalse();

    [Fact]
    public void Merge_ShouldRankBySimilarity_LiftedByMatchingReports_ThenWordOnlyStories()
    {
        var merged = WorldNewsFinder.Merge(
            [("close", 0.80), ("near", 0.70), ("loose", 0.50)],
            [("near", 30), ("words-only", 12), ("loose", 1)]);

        Assert.Equal(["near", "close", "loose", "words-only"], merged.Select(m => m.EventId));
        Assert.Equal(30, merged[0].Reports);
        Assert.Null(merged[^1].Similarity);
    }

    [Fact]
    public void Cves_ShouldFindEachCveOnce_InOrder()
    {
        Assert.Equal(["CVE-2025-0282", "CVE-2026-12345"],
            WorldNewsFinder.Cves(["Ivanti flaw cve-2025-0282 exploited", null, "Patch CVE-2026-12345 and CVE-2025-0282 now"]));
    }

    [Theory]
    [InlineData("hacked", "hacked*")]
    [InlineData("ransomware at a hospital", "ransomware* at a hospital*")]
    [InlineData("Ivanti cve-2025-0282", "Ivanti* \"CVE-2025-0282\"")]
    [InlineData("\"port strike\" OR walkout", "\"port strike\" OR walkout")]
    public void WordQuery_ShouldMatchLongerFormsAndKeepCvesWhole(string query, string expected) =>
        Assert.Equal(expected, WorldNewsFinder.WordQuery(query));

    [Fact]
    public void EventsMatchingText_ShouldFindHackersForHack_AndACveById()
    {
        var store = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var now = DateTimeOffset.UtcNow;
        WorldArticle A(string id, string title) => new(id, $"https://x.example/{id}", title, "Outlet " + id, "English", "United States", now, "test");
        store.AddArticles([A("1", "Hackers release party emails"), A("2", "Ivanti flaw CVE-2025-0282 exploited in the wild")]);
        store.EnsureFullTextIndex();
        Assign("e-hack", "1");
        Assign("e-cve", "2");

        Assert.Equal("e-hack", Assert.Single(store.EventsMatchingText(WorldNewsFinder.WordQuery("hack"), now.AddDays(-1), 10)).EventId);
        Assert.Equal("e-cve", Assert.Single(store.EventsMatchingText(WorldNewsFinder.WordQuery("CVE-2025-0282"), now.AddDays(-1), 10)).EventId);
    }

    [Theory]
    [InlineData("ransomware at a hospital", "ransomware hospital")]
    [InlineData("\"port strike\" OR walkout", "(\"port strike\" OR walkout)")]
    [InlineData("Ivanti cve-2025-0282", "Ivanti \"CVE-2025-0282\"")]
    [InlineData("a an to", null)]
    [InlineData("OR hack OR", "hack")]
    public void GdeltQuery_ShouldDropShortWordsAndBracketOrs(string query, string? expected) =>
        Assert.Equal(expected, WorldNewsFinder.GdeltQuery(query));

    [Theory]
    [InlineData("ransomware hospital", true)]
    [InlineData("data breach at airline", true)]
    [InlineData("CVE-2026-1234", true)]
    [InlineData("port strike", false)]
    [InlineData("election results", false)]
    public void IsCyberQuery_ShouldSpotCyberWords(string query, bool expected) =>
        Assert.Equal(expected, WorldNewsFinder.IsCyberQuery(query));

    [Fact]
    public void CyberStatusOf_ShouldGiveCyberStoriesAStatus_ClassifiedOrPlainFromTheHeadline()
    {
        Assert.Equal(CyberStatus.Claimed, WorldNewsFinder.CyberStatusOf(SituationKinds.Cyber, ["Gang claims attack on city council, threatens to leak data"]));
        Assert.Equal(CyberStatus.Reported, WorldNewsFinder.CyberStatusOf(null, ["Germany news: Hackers release AfD party emails"]));
        Assert.Null(WorldNewsFinder.CyberStatusOf("disaster", ["Gang claims attack"]));
        Assert.Null(WorldNewsFinder.CyberStatusOf(null, ["Houthis claim attacks on Saudi oil pipeline"]));
    }

    [Theory]
    [InlineData("Ransomware gang hits hospital chain", true)]
    [InlineData("Cyberattack disrupts airport check-in", true)]
    [InlineData("Patch now: CVE-2026-1234 under attack", true)]
    [InlineData("Phone outage hits millions", false)]
    [InlineData("Stock market rally continues", false)]
    public void IsCyberHeadline_ShouldBeStricterThanAQuery(string headline, bool expected) =>
        Assert.Equal(expected, WorldNewsFinder.IsCyberHeadline(headline));

    [Fact]
    public void IsStrong_ShouldNeedAWordMatchOrACloseMeaning()
    {
        var e = new EventOverview("e", "t", 1, 1, [], [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.True(new FoundStory(e, 0.66, 0, null, null, []).IsStrong);
        Assert.True(new FoundStory(e, null, 2, null, null, []).IsStrong);
        Assert.False(new FoundStory(e, 0.48, 0, null, null, []).IsStrong);
    }

    [Fact]
    public void EventsMatchingText_ShouldGroupMatchingReportsByStory()
    {
        var store = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var now = DateTimeOffset.UtcNow;
        WorldArticle A(string id, string title) => new(id, $"https://x.example/{id}", title, "Outlet " + id, "English", "United States", now, "test");
        store.AddArticles([A("1", "Ransomware hits regional hospital chain"), A("2", "Hospital ransomware attack disrupts surgeries"), A("3", "Port strike enters third day")]);
        store.EnsureFullTextIndex();
        Assign("e-ransom", "1", "2");
        Assign("e-port", "3");

        var hits = store.EventsMatchingText("ransomware hospital", now.AddDays(-1), 10);

        var hit = Assert.Single(hits);
        Assert.Equal(("e-ransom", 2), hit);
        Assert.DoesNotContain(store.EventsMatchingText("\"unclosed", now.AddDays(-1), 10), h => h.EventId == "e-port");
    }

    [Fact]
    public void ParsePrompt_ShouldExtractOperatorsAndStripQuestionStopWords()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var parsed = WorldNewsFinder.ParsePrompt(
            "What happened with ransomware at hospitals in country:US lang:English outlet:Reuters kind:cyber days:3",
            now);

        Assert.True(parsed.IsPrompt);
        Assert.Equal("US", parsed.Country);
        Assert.Equal("English", parsed.Language);
        Assert.Equal("Reuters", parsed.Outlet);
        Assert.Equal("cyber", parsed.Kind);
        Assert.Equal(3, parsed.Days);
        Assert.Equal("ransomware hospitals", parsed.SearchTerms);

        var after = WorldNewsFinder.ParsePrompt("after:2026-12-03 ceasefire", now);
        Assert.False(after.IsPrompt);
        Assert.Equal(7, after.Days);
        Assert.Equal("ceasefire", after.SearchTerms);
    }

    [Fact]
    public void EventsMatchingText_ShouldSearchArticleExcerpts_AndFilterBySource()
    {
        var store = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var now = DateTimeOffset.UtcNow;
        store.AddArticles([
            new("1", "https://x.example/1", "Grid disruption reported", "Reuters", "English", "United States", now, "test"),
            new("2", "https://x.example/2", "Grid disruption reported", "Le Monde", "French", "France", now, "test")
        ]);
        store.SaveArticleText("1", "Investigators linked the substation blackout to LockBit ransomware.", null, now);
        store.SaveArticleText("2", "Substation blackout attributed to LockBit operators.", null, now);
        store.EnsureFullTextIndex();
        Assign("e-us", "1");
        Assign("e-fr", "2");

        var allHits = store.EventsMatchingText(WorldNewsFinder.WordQuery("LockBit"), now.AddDays(-1), 10);
        Assert.Equal(2, allHits.Count);

        var usOnly = store.EventsMatchingText(WorldNewsFinder.WordQuery("LockBit"), now.AddDays(-1), 10, country: "United States", language: "English", outlet: "Reuters");
        Assert.Equal("e-us", Assert.Single(usOnly).EventId);
    }

    [Fact]
    public void ReleaseStaleVectors_ShouldPreserveVectorsWithin30Days()
    {
        var store = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var now = DateTimeOffset.UtcNow;
        var twentyDaysAgo = now.AddDays(-20);
        store.AddArticles([new("1", "https://x.example/1", "Port strike update", "Reuters", "English", "United States", twentyDaysAgo, "test")]);
        store.SaveEmbeddings([("1", [1f, 0f, 0f])]);
        var ev = new NewsEvent
        {
            Id = "e-20d",
            Title = "Port strike update",
            TitleLanguage = "English",
            Sum = [1f, 0f, 0f],
            ArticleCount = 1,
            FirstSeen = twentyDaysAgo,
            LastSeen = twentyDaysAgo
        };
        store.SaveClustering(new ClusterResult([("1", "e-20d")], [ev], 1));

        store.ReleaseStaleVectors(now);

        Assert.NotNull(store.EventVector("e-20d"));
    }

    [Fact]
    public void SituationsMatchingText_ShouldFindDevelopingStoriesByReportText()
    {
        var store = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var now = DateTimeOffset.UtcNow;
        store.AddArticles([
            new("1", "https://x.example/1", "Senate committee debates tariff bill", "Reuters", "English", "United States", now, "test"),
            new("2", "https://x.example/2", "Lawmakers vote on customs duties", "AP", "English", "United States", now, "test")
        ]);
        store.SaveArticleText("1", "Bipartisan lawmakers advanced the tariff legislation out of committee.", null, now);
        store.EnsureFullTextIndex();
        Assign("e-1", "1");
        Assign("e-2", "2");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_folder, "worldnews.db")}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO situations (id, vector_sum, last_seen, kind) VALUES ('sit-1', X'', $now, 'politics');
                INSERT INTO events (id, title, title_language, vector_sum, first_seen, last_seen, article_count, situation_id)
                VALUES ('e-1', 'Senate committee debates tariff bill', 'English', X'', $now, $now, 1, 'sit-1'),
                       ('e-2', 'Lawmakers vote on customs duties', 'English', X'', $now, $now, 1, 'sit-1');
                """;
            cmd.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }

        var hits = store.SituationsMatchingText(WorldNewsFinder.WordQuery("bipartisan legislation"), now.AddDays(-1), 10);
        var hit = Assert.Single(hits);
        Assert.Equal("sit-1", hit.SituationId);
    }

    [Fact]
    public void WorldNewsConnector_ShouldGroupStoriesAndReportsBySituationAndSharedTopics()
    {
        var now = DateTimeOffset.UtcNow;
        var ev1 = new EventOverview("e1", "Senate passes semiconductor subsidy bill", 4, 5, ["United States"], ["English"], now.AddHours(-3), now);
        var ev2 = new EventOverview("e2", "House schedules vote on semiconductor subsidy", 3, 4, ["United States"], ["English"], now.AddHours(-2), now);
        var ev3 = new EventOverview("e3", "Parliament debates agricultural water quotas", 2, 2, ["Spain"], ["English"], now.AddHours(-1), now);

        var stories = new List<FoundStory>
        {
            new(ev1, 0.82, 2, SituationKinds.Politics, null, [], "sit-chip", "US Semiconductor Legislation"),
            new(ev2, 0.76, 1, SituationKinds.Politics, null, [], "sit-chip", "US Semiconductor Legislation"),
            new(ev3, 0.68, 1, SituationKinds.Politics, null, [])
        };

        var worldwide = new List<WorldwideReport>
        {
            new(new WorldArticle("w1", "https://gdelt.example/1", "Semiconductor subsidy advances in Congress", "Politico", "English", "United States", now, "gdelt"), "e1")
        };

        var threads = WorldNewsConnector.Connect("subsidy", stories, worldwide);
        var thread = Assert.Single(threads);
        Assert.Equal("US Semiconductor Legislation", thread.Title);
        Assert.Equal(2, thread.Stories.Count);
        Assert.Single(thread.Worldwide);
        Assert.Equal(3, thread.TotalItems);
    }

    [Fact]
    public void SavedDocuments_ShouldPersistSearchAndUpdateSynopsisOffline()
    {
        var store = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var now = DateTimeOffset.UtcNow;
        var doc = new SavedDocument(
            "doc-epstein-01",
            "https://court.example/releases/unsealed-filing.pdf",
            "Unsealed Court Filing Exhibit A",
            "court.example",
            "pdf",
            "Full unredacted text of the released exhibit naming deposition dates and flight logs.",
            "Initial SentinelGPT synopsis of the released filing.",
            "sentinelgpt",
            now,
            84,
            12);

        store.SaveDocument(doc);

        var fetched = store.GetSavedDocument("doc-epstein-01");
        Assert.NotNull(fetched);
        Assert.Equal("Unsealed Court Filing Exhibit A", fetched.Title);
        Assert.Equal(12, fetched.PageCount);
        Assert.Contains("deposition dates", fetched.FullText);

        var byUrl = store.GetSavedDocumentByUrl("https://court.example/releases/unsealed-filing.pdf");
        Assert.NotNull(byUrl);
        Assert.Equal("doc-epstein-01", byUrl.Id);

        Assert.Contains("https://court.example/releases/unsealed-filing.pdf", store.SavedDocumentUrls());

        var matches = store.ListSavedDocuments("deposition");
        var summary = Assert.Single(matches);
        Assert.Equal("doc-epstein-01", summary.Id);

        store.UpdateDocumentSynopsis("doc-epstein-01", "Updated offline synopsis.", "sentinelgpt-v2");
        var updated = store.GetSavedDocument("doc-epstein-01");
        Assert.Equal("Updated offline synopsis.", updated?.Synopsis);
        Assert.Equal("sentinelgpt-v2", updated?.SynopsisModel);

        Assert.True(store.DeleteSavedDocument("doc-epstein-01"));
        Assert.Null(store.GetSavedDocument("doc-epstein-01"));
    }

    [Fact]
    public void SaveAnalysis_ShouldPersistAndReadNotSaying()
    {
        var store = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var now = DateTimeOffset.UtcNow;
        var analysis = new EventAnalysis(
            "evt-not-saying",
            "Claim text",
            "Summary text",
            [new AgreedFact("Fact A", ["Reuters", "AP"])],
            [new OutletDifference("Reuters", "Adds context")],
            "sentinelgpt",
            2,
            2,
            now,
            null,
            ["Missing primary court appendix", "No response from defense counsel"]);

        var saved = store.SaveAnalysis(analysis);
        Assert.NotNull(saved.NotSaying);
        Assert.Equal(2, saved.NotSaying.Count);
        Assert.Equal("Missing primary court appendix", saved.NotSaying[0]);
    }

    private void Assign(string eventId, params string[] articleIds)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_folder, "worldnews.db")}");
        connection.Open();
        foreach (var id in articleIds)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE articles SET event_id = $e WHERE id = $id";
            command.Parameters.AddWithValue("$e", eventId);
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }
}
