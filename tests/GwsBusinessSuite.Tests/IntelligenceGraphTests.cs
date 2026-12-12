using System.Net;
using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

// The knowledge graph (G1), entity resolution (G2) and the people search on them (P), 10-12-26.
public sealed class IntelligenceGraphTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ManualTime _time = new(Now);

    // ---- Names ----

    [Theory]
    [InlineData("Cook, Timothy D.", "timothy d cook")]
    [InlineData("Dr. José Álvarez Jr.", "jose alvarez")]
    [InlineData("Тимоти Кук", "timoti kuk")]
    [InlineData("  Straße   Müller ", "strasse muller")]
    public void Normalize_ShouldFoldNamesToPlainComparableWords(string name, string expected) =>
        NameMatcher.Normalize(name).Should().Be(expected);

    [Fact]
    public void Compare_ShouldMatchInitialsShortFormsAndWordOrder_WithReasons()
    {
        var initial = NameMatcher.Compare("J. Smith", "John Smith");
        initial.Score.Should().BeGreaterThan(0.8);
        initial.Reasons.Should().Contain(r => r.Contains("Initial J fits John"));

        var shortForm = NameMatcher.Compare("Tim Cook", "Timothy Cook");
        shortForm.Reasons.Should().Contain(r => r.Contains("Tim could be short for Timothy"));

        var order = NameMatcher.Compare("COOK TIMOTHY D", "Timothy D. Cook");
        order.Score.Should().Be(1);
        order.Reasons.Should().Contain("Names in a different order");

        NameMatcher.Compare("Jon Smith", "John Smith").Reasons.Should().Contain(r => r.Contains("spelled differently"));
    }

    [Theory]
    [InlineData("John Smith", "Jane Doe")]
    [InlineData("J. S.", "John Smith")]
    [InlineData("Maria Garcia", "Mario Gomez")]
    public void Compare_ShouldNotMatchDifferentNames_OrInitialsAlone(string a, string b) =>
        NameMatcher.Compare(a, b).Score.Should().Be(0);

    [Fact]
    public void JaroWinkler_ShouldGiveTheTextbookValue() =>
        Math.Round(NameMatcher.JaroWinkler("martha", "marhta"), 3).Should().Be(0.961);

    // ---- Resolution ----

    [Fact]
    public void Resolver_ShouldRaiseOnSharedFacts_CapOnConflicts_AndHonourDecisions()
    {
        var a = new ResolverRecord(Guid.NewGuid(), IntelEntityKinds.Person, "Timothy Cook", "Wikidata", "Q265852", 1960, "United States", ["Apple Inc."]);
        var b = new ResolverRecord(Guid.NewGuid(), IntelEntityKinds.Person, "COOK TIMOTHY", "SEC EDGAR", "CIK 1", 1960, null, ["Apple Inc"]);
        var c = new ResolverRecord(Guid.NewGuid(), IntelEntityKinds.Person, "Timothy Cook", "Senate LDA", "lda:9", 1985);

        var candidates = EntityResolver.Candidates([a, b, c]);
        var ab = candidates.Single(x => x.EntityA == EntityResolver.Pair(a.EntityId, b.EntityId).Item1 && x.EntityB == EntityResolver.Pair(a.EntityId, b.EntityId).Item2);
        ab.Confidence.Should().BeGreaterThan(0.9);
        ab.Reasons.Should().Contain(r => r.StartsWith("Both connected to")).And.Contain("Both born around 1960");
        candidates.Should().NotContain(x => x.EntityA == EntityResolver.Pair(a.EntityId, c.EntityId).Item1 && x.EntityB == EntityResolver.Pair(a.EntityId, c.EntityId).Item2,
            "born 25 years apart caps the score below a candidate");

        var decided = new Dictionary<(Guid, Guid), bool> { [EntityResolver.Pair(a.EntityId, b.EntityId)] = false };
        EntityResolver.Candidates([a, b], decided).Should().BeEmpty("a person said they're different");
        decided[EntityResolver.Pair(a.EntityId, b.EntityId)] = true;
        EntityResolver.Candidates([a, b], decided).Single().Confirmed.Should().BeTrue();
    }

    [Fact]
    public void ConfirmedGroups_ShouldJoinChainsOfDecisions()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var groups = EntityResolver.ConfirmedGroups([(a, b), (b, c)]);
        groups.Should().ContainSingle().Which.Should().BeEquivalentTo(new[] { a, b, c });
        groups.Single().Should().NotContain(d);
    }

    [Theory]
    [InlineData(0.03, "Almost no chance")]
    [InlineData(0.30, "Unlikely")]
    [InlineData(0.50, "Roughly even chance")]
    [InlineData(0.70, "Likely")]
    [InlineData(0.99, "Almost certain")]
    public void Likelihood_ShouldUseTheIcd203Words(double p, string words) =>
        Likelihood.Words(p).Should().Be(words);

    // ---- Graph ----

    [Fact]
    public async Task Graph_ShouldKeepEachOwnersGraphPrivate_HashEachRead_AndAnswerAsOfAMoment()
    {
        var graph = new IntelGraphService(await FactoryAsync(), _time);
        var first = await graph.RecordAsync("grant", new IntelReadInput("Test", "https://example.org/a", "body one", Now),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Doe", IdentityKey: "test:1"), new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd")],
            [new IntelFactInput("p", "connected_to", "o", "Director")]);
        first.ContentSha256.Should().Be(IntelGraphService.Sha256("body one")).And.HaveLength(64);

        _time.Advance(TimeSpan.FromDays(1));
        await graph.RecordAsync("grant", new IntelReadInput("Test", null, "body two", _time.GetUtcNow()),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Doe", IdentityKey: "test:1")],
            [new IntelFactInput("p", "role", Value: "Chair", ValidTo: Now.AddHours(1))]);

        var today = await graph.NeighbourhoodAsync("grant", first.Entities["p"]);
        today!.Facts.Should().HaveCount(2);
        today.Facts.Single(f => f.Relation == "role").ValidAtMoment.Should().BeFalse("it stopped being true before now");
        today.Neighbours.Single().Name.Should().Be("Acme Ltd");
        today.Facts.Single(f => f.Relation == "connected_to").ContentSha256.Should().Be(first.ContentSha256);

        var yesterday = await graph.NeighbourhoodAsync("grant", first.Entities["p"], Now);
        yesterday!.Facts.Should().ContainSingle("the second fact was learned a day later");

        (await graph.NeighbourhoodAsync("someone-else", first.Entities["p"])).Should().BeNull("graphs are private to their owner");
    }

    [Fact]
    public async Task Graph_ShouldKeepSameNamedPeopleApart_UntilSomeoneDecides()
    {
        var graph = new IntelGraphService(await FactoryAsync(), _time);
        var one = await graph.RecordAsync("grant", new IntelReadInput("A", null, "a", Now), [new IntelEntityInput("p", IntelEntityKinds.Person, "John Smith", IdentityKey: "a:1")], []);
        var two = await graph.RecordAsync("grant", new IntelReadInput("B", null, "b", Now), [new IntelEntityInput("p", IntelEntityKinds.Person, "John Smith", IdentityKey: "b:7")], []);
        one.Entities["p"].Should().NotBe(two.Entities["p"]);

        await graph.DecideAsync("grant", two.Entities["p"], one.Entities["p"], true, ["Same employer"]);
        var decisions = await graph.DecisionsAsync("grant", [one.Entities["p"]]);
        decisions[EntityResolver.Pair(one.Entities["p"], two.Entities["p"])].Should().BeTrue();

        var act = () => graph.DecideAsync("intruder", one.Entities["p"], two.Entities["p"], false, []);
        await act.Should().ThrowAsync<InvalidOperationException>("only the owner can decide about their records");
    }

    // ---- Sources ----

    [Fact]
    public void Wikidata_ShouldKeepHumansOnly_WithBirthYear_AndLeaveOutMinors()
    {
        const string json = """
            {"entities":{
              "Q1":{"labels":{"en":{"value":"Jane Doe"}},"descriptions":{"en":{"value":"American engineer"}},
                    "claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}],
                              "P569":[{"mainsnak":{"datavalue":{"value":{"time":"+1970-03-01T00:00:00Z"}}}}],
                              "P27":[{"mainsnak":{"datavalue":{"value":{"id":"Q30"}}}}]}},
              "Q2":{"labels":{"en":{"value":"Jane Doe (film)"}},"claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q11424"}}}}]}},
              "Q3":{"labels":{"en":{"value":"Jane Doe"}},"claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}],
                    "P569":[{"mainsnak":{"datavalue":{"value":{"time":"+2015-01-01T00:00:00Z"}}}}]}}}}
            """;
        var people = PeopleSearchService.ParseWikidataPeople(json, 2026);
        people.Should().ContainSingle();
        people[0].Should().Match<PeopleSearchService.Hit>(h => h.BirthYear == 1970 && h.Country == "Q30" && h.SourceKey == "Q1" && h.Detail == "American engineer");
    }

    [Fact]
    public void Edgar_ShouldGroupFilingsByInsider_WithTheirCompanies()
    {
        const string json = """
            {"hits":{"hits":[
              {"_source":{"file_date":"2026-11-02","display_names":["COOK TIMOTHY D  (CIK 0001214156)","Apple Inc.  (AAPL)  (CIK 0000320193)"]}},
              {"_source":{"file_date":"2026-12-01","display_names":["COOK TIMOTHY D  (CIK 0001214156)","Nike, Inc.  (NKE)  (CIK 0000320187)"]}},
              {"_source":{"file_date":"2026-12-01","display_names":["LEVINSON ARTHUR D  (CIK 0001214128)","Apple Inc.  (AAPL)  (CIK 0000320193)"]}}]}}
            """;
        var hits = PeopleSearchService.ParseEdgarInsiders(json, "Timothy Cook");
        hits.Should().ContainSingle();
        hits[0].Name.Should().Be("COOK TIMOTHY D");
        hits[0].Detail.Should().Contain("Apple Inc.").And.Contain("Nike, Inc.");
        hits[0].Date.Should().Be(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void LobbyistsAndForeignAgents_ShouldNeverKeepAddressesOrContacts()
    {
        const string lda = """
            {"results":[{"id":2,"first_name":"TOBIN","middle_name":"L","last_name":"SMITH",
              "registrant":{"name":"MASSACHUSETTS INSTITUTE OF TECHNOLOGY","address_1":"77 MASSACHUSETTS AVENUE","contact_telephone":"555-0100","country_display":"United States of America"}}]}
            """;
        var lobbyist = PeopleSearchService.ParseLobbyists(lda).Single();
        lobbyist.Name.Should().Be("Tobin L Smith");
        lobbyist.Organisation.Should().Be("Massachusetts Institute Of Technology");
        lobbyist.ToString().Should().NotContain("77 MASS").And.NotContain("555-0100");

        const string fara = """
            {"REGISTRANTS_ACTIVE":{"ROW":[{"Zip":81657,"Address_1":"2121 N. Frontage Rd.","State":"CO","Registration_Date":"12/07/2026","City":"Vail","Registration_Number":7810,"Name":"Friess, Katherine"}]}}
            """;
        var agent = PeopleSearchService.ParseForeignAgents(fara, "Katherine Friess").Single();
        agent.Detail.Should().Be("Registration 7810, CO");
        agent.ToString().Should().NotContain("Frontage").And.NotContain("81657");
    }

    // ---- People search ----

    [Fact]
    public async Task PeopleSearch_ShouldNeedAPurpose_LogEverySearch_AndOfferCrossSourceMatches()
    {
        var factory = await FactoryAsync();
        var graph = new IntelGraphService(factory, _time);
        var http = new HttpClient(new Routes(new()
        {
            ["wbsearchentities"] = """{"search":[{"id":"Q1"}]}""",
            ["props=labels|descriptions|claims"] = """{"entities":{"Q1":{"labels":{"en":{"value":"Timothy D. Cook"}},"claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}],"P569":[{"mainsnak":{"datavalue":{"value":{"time":"+1960-11-01T00:00:00Z"}}}}]}}}}""",
            ["efts.sec.gov"] = """{"hits":{"hits":[{"_source":{"file_date":"2026-11-02","display_names":["COOK TIMOTHY D  (CIK 0001214156)","Apple Inc.  (AAPL)  (CIK 0000320193)"]}}]}}""",
            ["lda.gov"] = """{"results":[]}""",
            ["fara.gov"] = """{"REGISTRANTS_ACTIVE":{"ROW":[]}}"""
        }));
        var search = new PeopleSearchService(http, graph, new NoSanctions(), new NoOrganisations(), new NoUsernames(), factory,
            new MemoryCache(new MemoryCacheOptions()), Options.Create(new SecEdgarOptions { ContactEmail = "ops@example.org" }), _time,
            NullLogger<PeopleSearchService>.Instance);

        var noPurpose = () => search.SearchAsync(new PeopleSearchRequest("Timothy Cook", "because"), "grant");
        await noPurpose.Should().ThrowAsync<ArgumentException>();

        var result = await search.SearchAsync(new PeopleSearchRequest("Timothy Cook", "Checking a board member for a report"), "grant");

        result.Records.Select(r => r.Source).Should().BeEquivalentTo(["Wikidata", "SEC EDGAR"]);
        result.Records.Should().OnlyContain(r => r.ContentSha256.Length == 64);
        result.Candidates.Should().ContainSingle().Which.Reasons.Should().Contain("Names in a different order");
        result.Sources.Should().Contain(s => s.Name == "Sanctions lists" && s.Found == 0);

        var log = await search.HistoryAsync("grant");
        log.Should().ContainSingle();
        log[0].Purpose.Should().Be("Checking a board member for a report");
        log[0].ResultCount.Should().Be(2);
        (await search.HistoryAsync("someone-else")).Should().BeEmpty();
    }

    [Fact]
    public async Task PeopleSearch_ShouldNotWaitOnASourceThatNeverAnswers()
    {
        var factory = await FactoryAsync();
        var http = new HttpClient(new Routes(new() { ["wbsearchentities"] = """{"search":[]}""" }));
        var search = new PeopleSearchService(http, new IntelGraphService(factory, _time), new SilentSanctions(), new NoOrganisations(),
            new NoUsernames(), factory, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new SecEdgarOptions { ContactEmail = "ops@example.org" }), _time, NullLogger<PeopleSearchService>.Instance)
        {
            SourceBudget = TimeSpan.FromMilliseconds(200)
        };

        var result = await search.SearchAsync(new PeopleSearchRequest("Timothy Cook", "Checking a board member for a report"), "grant")
            .WaitAsync(TimeSpan.FromSeconds(30));

        result.Sources.Should().Contain(s => s.Name == "Sanctions lists" && s.Note == "Sanctions lists took too long to answer just now.");
        (await search.ScreenAsync(new ScreeningRowInput(1, "Timothy Cook", null, null)).WaitAsync(TimeSpan.FromSeconds(30)))
            .Unavailable.Should().Contain("Sanctions lists");
    }

    [Fact]
    public void PeopleSearchPage_ShouldStayAdminOnly()
    {
        var page = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/ThreatIntelligence.razor")));
        page.Should().Contain("@attribute [Authorize(Policy = \"AdminOnly\")]").And.Contain("<ThreatPeoplePanel />");
    }

    private async Task<IDbContextFactory<ApplicationDbContext>> FactoryAsync()
    {
        if (_connection.State != System.Data.ConnectionState.Open) await _connection.OpenAsync();
        var factory = new Factory(_connection);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Routes(Dictionary<string, string> answers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            var body = answers.FirstOrDefault(a => url.Contains(a.Key, StringComparison.Ordinal)).Value;
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? string.Empty) });
        }
    }

    // Answers nothing, ever: the search has to give up on it by itself.
    private sealed class SilentSanctions : ISanctionsService
    {
        private readonly NoSanctions _rest = new();
        public Task<IReadOnlyList<SanctionsMatch>> SearchAsync(string name, CancellationToken cancellationToken = default) =>
            new TaskCompletionSource<IReadOnlyList<SanctionsMatch>>().Task;
        public Task<IReadOnlyList<SanctionsMatch>> FindAddressAsync(string address, CancellationToken cancellationToken = default) => _rest.FindAddressAsync(address, cancellationToken);
        public Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedVesselsAsync(CancellationToken cancellationToken = default) => _rest.ListedVesselsAsync(cancellationToken);
        public Task<IReadOnlyDictionary<long, SanctionsMatch>> ListedVesselImosAsync(CancellationToken cancellationToken = default) => _rest.ListedVesselImosAsync(cancellationToken);
        public Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedAircraftAsync(CancellationToken cancellationToken = default) => _rest.ListedAircraftAsync(cancellationToken);
    }

    private sealed class NoSanctions : ISanctionsService
    {
        public Task<IReadOnlyList<SanctionsMatch>> SearchAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SanctionsMatch>>([]);
        public Task<IReadOnlyList<SanctionsMatch>> FindAddressAsync(string address, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SanctionsMatch>>([]);
        public Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedVesselsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, SanctionsMatch>>(new Dictionary<string, SanctionsMatch>());
        public Task<IReadOnlyDictionary<long, SanctionsMatch>> ListedVesselImosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<long, SanctionsMatch>>(new Dictionary<long, SanctionsMatch>());
        public Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedAircraftAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, SanctionsMatch>>(new Dictionary<string, SanctionsMatch>());
    }

    private sealed class NoOrganisations : IOrganisationIntelService
    {
        public Task<OrganisationSearchResult> SearchAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(new OrganisationSearchResult(name, [], [], []));
    }

    private sealed class NoUsernames : IUsernamePresenceService
    {
        public Task<UsernamePresence> ScanUsernameAsync(string username, CancellationToken cancellationToken = default) => Task.FromResult(new UsernamePresence([], 0, 0));
    }
}
