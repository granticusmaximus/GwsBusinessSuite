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

// People search unit 1 (11-12-26): the safeguards. Depth depends on whether a public role was
// found; repeat searches of a private person and account checks need a further reason; sensitive
// Wikidata statements are never read; unkept results are removed; holdings can be exported.
public sealed class PeopleSafeguardTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ManualTime _time = new(Now);

    [Fact]
    public void SubjectKey_IgnoresOrderAccentsAndCase()
    {
        PeopleSafeguards.SubjectKey("Álvarez, José").Should().Be(PeopleSafeguards.SubjectKey("jose ALVAREZ"));
        PeopleSafeguards.SubjectKey("Jane Doe").Should().NotBe(PeopleSafeguards.SubjectKey("Jane Smith"));
    }

    [Fact]
    public void RepeatReason_IsNeededOnlyAfterTheAllowanceOfPrivateSearchesInTheWindow()
    {
        var key = PeopleSafeguards.SubjectKey("Jane Doe");
        List<PriorPeopleSearch> Prior(int count, bool? publicRole, int daysAgo) =>
            Enumerable.Range(0, count).Select(_ => new PriorPeopleSearch(key, publicRole, Now.AddDays(-daysAgo))).ToList();

        PeopleSafeguards.NeedsRepeatReason(Prior(PeopleSafeguards.RepeatAllowance - 1, false, 1), key, Now).Should().BeFalse();
        PeopleSafeguards.NeedsRepeatReason(Prior(PeopleSafeguards.RepeatAllowance, false, 1), key, Now).Should().BeTrue();
        PeopleSafeguards.NeedsRepeatReason(Prior(PeopleSafeguards.RepeatAllowance, true, 1), key, Now).Should().BeFalse("a public role was found");
        PeopleSafeguards.NeedsRepeatReason(Prior(PeopleSafeguards.RepeatAllowance, false, PeopleSafeguards.RepeatWindowDays + 1), key, Now)
            .Should().BeFalse("those searches are outside the window");
        PeopleSafeguards.NeedsRepeatReason(Prior(PeopleSafeguards.RepeatAllowance, false, 1), PeopleSafeguards.SubjectKey("John Roe"), Now)
            .Should().BeFalse("they were about someone else");
    }

    [Fact]
    public void Wikidata_SensitiveStatementsCanNeverBeRead()
    {
        PeopleSafeguards.WikidataRead.Should().NotIntersectWith(PeopleSafeguards.WikidataNeverRead.Keys);
        foreach (var property in PeopleSafeguards.WikidataNeverRead.Keys)
        {
            var read = () => PeopleSafeguards.EnsureWikidataProperty(property);
            read.Should().Throw<InvalidOperationException>().WithMessage("*sensitive*");
        }
    }

    [Fact]
    public void Wikidata_KeepsTheYearOfDeath_AndNothingSensitive()
    {
        const string json = """
            {"entities":{"Q1":{"labels":{"en":{"value":"John Roe"}},
              "claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}],
                        "P569":[{"mainsnak":{"datavalue":{"value":{"time":"+1931-05-01T00:00:00Z"}}}}],
                        "P570":[{"mainsnak":{"datavalue":{"value":{"time":"+2011-10-05T00:00:00Z"}}}}],
                        "P140":[{"mainsnak":{"datavalue":{"value":{"id":"Q9592"}}}}],
                        "P1050":[{"mainsnak":{"datavalue":{"value":{"id":"Q12136"}}}}]}}}}
            """;
        var hit = PeopleSearchService.ParseWikidataPeople(json, 2026).Single();
        hit.Died.Should().Be(2011);
        hit.BirthYear.Should().Be(1931);
        hit.ToString().Should().NotContain("Q9592").And.NotContain("Q12136");
    }

    [Fact]
    public void Retention_RemovesOnlyOldUnkeptReads()
    {
        Guid Id() => Guid.NewGuid();
        var (oldRead, keptByWatch, keptByAlert, newRead, otherSource) = (Id(), Id(), Id(), Id(), Id());
        var old = Now.AddDays(-PeopleSafeguards.RetentionDays - 20);
        var (lone, watched, shared, org) = (Id(), Id(), Id(), Id());
        var alertedFact = Id();
        var reads = new List<RetentionRead>
        {
            new(oldRead, PeopleSourceNames.Wikidata, old),
            new(keptByWatch, PeopleSourceNames.Edgar, old),
            new(keptByAlert, PeopleSourceNames.Lobbyists, old),
            new(newRead, PeopleSourceNames.Wikidata, Now.AddDays(-10)),
            new(otherSource, "Investigate", old.AddDays(-200)),
        };
        var facts = new List<RetentionFact>
        {
            new(Id(), oldRead, lone, org),
            new(Id(), oldRead, shared, null),
            new(Id(), keptByWatch, watched, null),
            new(alertedFact, keptByAlert, Id(), null),
            new(Id(), newRead, shared, null),
            new(Id(), otherSource, Id(), null),
        };

        var plan = PeopleSafeguards.PlanRetention(reads, facts, new HashSet<Guid> { watched }, new HashSet<Guid> { alertedFact },
            Now.AddDays(-PeopleSafeguards.RetentionDays));

        plan.Reads.Should().BeEquivalentTo([oldRead]);
        plan.Facts.Should().HaveCount(2);
        plan.Entities.Should().BeEquivalentTo([lone, org], "the shared person still has a newer read");
    }

    [Fact]
    public async Task PrivatePerson_UsernameCheckWaitsForAReason_ThatIsLogged()
    {
        var factory = await FactoryAsync();
        var usernames = new CountingUsernames();
        var search = Search(factory, usernames, new NoSanctions());

        var result = await search.SearchAsync(new PeopleSearchRequest("Jane Doe", "Checking a supplier contact for the bid", Username: "janedoe"), "grant");

        result.PublicRole.Should().BeFalse();
        result.AccountsNeedReason.Should().BeTrue();
        result.Accounts.Should().BeEmpty();
        usernames.Calls.Should().Be(0, "a private person's accounts aren't checked without a further reason");

        var noReason = () => search.CheckAccountsAsync("grant", result.SearchId, "janedoe", "because");
        await noReason.Should().ThrowAsync<ArgumentException>();
        var notTheirs = () => search.CheckAccountsAsync("someone-else", result.SearchId, "janedoe", "Checking whether the bidder's contact is real");
        await notTheirs.Should().ThrowAsync<InvalidOperationException>();

        var accounts = await search.CheckAccountsAsync("grant", result.SearchId, "janedoe", "Checking whether the bidder's contact is real");
        accounts.Accounts.Should().ContainSingle();
        usernames.Calls.Should().Be(1);
        var log = (await search.HistoryAsync("grant")).Single();
        log.PublicRole.Should().BeFalse();
        log.Flag.Should().Be(PeopleSafeguards.PrivateReasonFlag);
        await using var db = await factory.CreateDbContextAsync();
        (await db.IntelSearchLogs.SingleAsync()).ExtraReasons.Should().Contain("Checking whether the bidder's contact is real");
    }

    [Fact]
    public async Task PublicRole_ChecksTheUsernameStraightAway()
    {
        var factory = await FactoryAsync();
        var usernames = new CountingUsernames();
        var search = Search(factory, usernames, new ListedSanctions("JANE DOE"));

        var result = await search.SearchAsync(new PeopleSearchRequest("Jane Doe", "Screening a counterparty for sanctions", Username: "janedoe"), "grant");

        result.PublicRole.Should().BeTrue();
        result.AccountsNeedReason.Should().BeFalse();
        usernames.Calls.Should().Be(1);
    }

    [Fact]
    public async Task RepeatSearchOfAPrivatePerson_NeedsAFreshReason()
    {
        var factory = await FactoryAsync();
        await using (var db = await factory.CreateDbContextAsync())
        {
            for (var i = 0; i < StrictAllowance; i++)
                db.IntelSearchLogs.Add(new IntelSearchLog
                {
                    Kind = "people", Query = "Jane Doe", Purpose = "Earlier search", SubjectKey = PeopleSafeguards.SubjectKey("Jane Doe"),
                    PublicRole = false, CreatedBy = "grant", CreatedAt = Now.AddDays(-1)
                });
            await db.SaveChangesAsync();
        }
        var search = Search(factory, new CountingUsernames(), new NoSanctions());

        var again = () => search.SearchAsync(new PeopleSearchRequest("Doe, Jane", "Checking a supplier contact for the bid"), "grant");
        await again.Should().ThrowAsync<PeopleSearchReasonRequiredException>();
        var someoneElse = await search.SearchAsync(new PeopleSearchRequest("Jane Doe", "Checking a supplier contact for the bid"), "colleague");
        someoneElse.PublicRole.Should().BeFalse("another person's searches don't count against them");

        await search.SearchAsync(new PeopleSearchRequest("Jane Doe", "Checking a supplier contact for the bid",
            RepeatReason: "The bidder sent a new contract naming her again"), "grant");
        var latest = (await search.HistoryAsync("grant")).First();
        latest.Flag.Should().Be(PeopleSafeguards.RepeatFlag);
    }

    [Fact]
    public async Task Holdings_ExportsTheOwnersRecordsAndSearchesForAName()
    {
        var factory = await FactoryAsync();
        var search = Search(factory, new CountingUsernames(), new ListedSanctions("JANE DOE"));
        await search.SearchAsync(new PeopleSearchRequest("Jane Doe", "Screening a counterparty for sanctions"), "grant");

        var mine = await search.HoldingsAsync("grant", "Doe, Jane");
        mine.Entities.Should().Contain(e => e.Name == "JANE DOE" && e.Facts.Any(f => f.Source == PeopleSourceNames.Sanctions && f.ContentSha256.Length == 64));
        mine.Searches.Should().ContainSingle().Which.Purpose.Should().Be("Screening a counterparty for sanctions");

        var theirs = await search.HoldingsAsync("someone-else", "Jane Doe");
        theirs.Entities.Should().BeEmpty();
        theirs.Searches.Should().BeEmpty();
    }

    [Fact]
    public async Task RetentionService_RemovesOldUnwatchedSearchResults_AndKeepsWatchedOnes()
    {
        var factory = await FactoryAsync();
        var graph = new IntelGraphService(factory, _time);
        var old = Now.AddDays(-PeopleSafeguards.RetentionDays - 5);
        await graph.RecordAsync("grant", new IntelReadInput(PeopleSourceNames.Wikidata, null, "old", old),
            [new IntelEntityInput("a", IntelEntityKinds.Person, "Old Person", IdentityKey: "wikidata:Q1")], [new IntelFactInput("a", "role", Value: "Mayor")]);
        var kept = await graph.RecordAsync("grant", new IntelReadInput(PeopleSourceNames.Edgar, null, "kept", old),
            [new IntelEntityInput("b", IntelEntityKinds.Person, "Watched Person", IdentityKey: "sec-edgar:CIK 1")], [new IntelFactInput("b", "role", Value: "Director")]);
        await graph.RecordAsync("grant", new IntelReadInput(PeopleSourceNames.Wikidata, null, "new", Now),
            [new IntelEntityInput("c", IntelEntityKinds.Person, "New Person", IdentityKey: "wikidata:Q2")], [new IntelFactInput("c", "role", Value: "Senator")]);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.IntelWatches.Add(new IntelWatch { Kind = IntelWatchKinds.Entity, EntityId = kept.Entities["b"], Label = "Watched Person", CreatedBy = "grant", CreatedAt = Now });
            await db.SaveChangesAsync();
        }

        var removed = await new PeopleRetentionService(factory, _time, NullLogger<PeopleRetentionService>.Instance).RunAsync();

        removed.Should().Be(1);
        await using var check = await factory.CreateDbContextAsync();
        (await check.IntelEntities.Select(e => e.Name).ToListAsync()).Should().BeEquivalentTo(["Watched Person", "New Person"]);
        (await check.IntelReads.CountAsync()).Should().Be(2);
    }

    // Strict limits, so the mechanism is proven whatever PeopleSafeguards ships with.
    private const int StrictAllowance = 2;
    private const int StrictReason = 20;

    private PeopleSearchService Search(IDbContextFactory<ApplicationDbContext> factory, IUsernamePresenceService usernames, ISanctionsService sanctions) =>
        new(new HttpClient(new Routes(new()
            {
                ["wbsearchentities"] = """{"search":[]}""",
                ["lda.gov"] = """{"results":[]}""",
                ["fara.gov"] = """{"REGISTRANTS_ACTIVE":{"ROW":[]}}"""
            })),
            new IntelGraphService(factory, _time), sanctions, new NoOrganisations(), usernames, factory,
            new MemoryCache(new MemoryCacheOptions()), Options.Create(new SecEdgarOptions()), _time, NullLogger<PeopleSearchService>.Instance)
        {
            RepeatAllowance = StrictAllowance,
            MinimumReasonLength = StrictReason
        };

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
        public override DateTimeOffset GetUtcNow() => now;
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

    private class NoSanctions : ISanctionsService
    {
        public virtual Task<IReadOnlyList<SanctionsMatch>> SearchAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SanctionsMatch>>([]);
        public Task<IReadOnlyList<SanctionsMatch>> FindAddressAsync(string address, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SanctionsMatch>>([]);
        public Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedVesselsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, SanctionsMatch>>(new Dictionary<string, SanctionsMatch>());
        public Task<IReadOnlyDictionary<long, SanctionsMatch>> ListedVesselImosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<long, SanctionsMatch>>(new Dictionary<long, SanctionsMatch>());
        public Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedAircraftAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, SanctionsMatch>>(new Dictionary<string, SanctionsMatch>());
    }

    private sealed class ListedSanctions(string listedName) : NoSanctions
    {
        public override Task<IReadOnlyList<SanctionsMatch>> SearchAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SanctionsMatch>>([new SanctionsMatch("UK", listedName, "Individual", "Russia", "RUS0001", "https://example.org/uk", true)]);
    }

    private sealed class NoOrganisations : IOrganisationIntelService
    {
        public Task<OrganisationSearchResult> SearchAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(new OrganisationSearchResult(name, [], [], []));
    }

    private sealed class CountingUsernames : IUsernamePresenceService
    {
        public int Calls { get; private set; }

        public Task<UsernamePresence> ScanUsernameAsync(string username, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new UsernamePresence([new UsernameHit("GitHub", "https://github.com/" + username, "coding")], 1, 0));
        }
    }
}
