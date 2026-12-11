using System.Net;
using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

// People search unit 3 (11-12-26): searching by an identifier returns that exact record.
public sealed class PersonIdentifierTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    [Theory]
    [InlineData("Q42", "wikidata", "Q42")]
    [InlineData("wikidata: q312", "wikidata", "Q312")]
    [InlineData("5493001KJTIIGC8Y1R12", "lei", "5493001KJTIIGC8Y1R12")]
    [InlineData("lei:5493001kjtiigc8y1r12", "lei", "5493001KJTIIGC8Y1R12")]
    [InlineData("CIK 0001214156", "cik", "0001214156")]
    [InlineData("cik:1214156", "cik", "0001214156")]
    [InlineData("FARA 7810", "fara", "7810")]
    [InlineData("LDA #2", "lda", "2")]
    public void Parse_RecognisesEachIdentifier(string text, string kind, string value)
    {
        var id = PersonIdentifier.Parse(text);
        id.Should().NotBeNull();
        id!.Kind.Should().Be(kind);
        id.Value.Should().Be(value);
        id.Key.Should().Be(kind + ":" + value);
    }

    [Theory]
    [InlineData("Jane Doe")]
    [InlineData("5493001KJTIIGC8Y1R13")]
    [InlineData("Q")]
    [InlineData("Quentin")]
    [InlineData("12345")]
    public void Parse_LeavesNamesAndBadCheckDigitsAlone(string text) =>
        PersonIdentifier.Parse(text).Should().BeNull();

    [Fact]
    public void EdgarFiler_KeepsTheNameAndInsiderForms_NotTheAddresses()
    {
        const string json = """
            {"cik":"1214156","name":"COOK TIMOTHY D","addresses":{"mailing":{"street1":"ONE APPLE PARK WAY","zipCode":"95014"}},"phone":"408-996-1010",
             "filings":{"recent":{"form":["4","4","8-K","3"],"filingDate":["2026-10-02","2026-11-02","2026-09-01","2011-08-24"]}}}
            """;
        var hit = PeopleSearchService.ParseEdgarFiler(json, "0001214156").Single();
        hit.Name.Should().Be("COOK TIMOTHY D");
        hit.Detail.Should().Be("3 insider filings in the SEC's recent list");
        hit.Date.Should().Be(new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero));
        hit.ToString().Should().NotContain("APPLE PARK").And.NotContain("408-996");
    }

    [Fact]
    public async Task WikidataId_FetchesThatOnePerson_AsAPublicRole()
    {
        var factory = await FactoryAsync();
        var asked = new List<string>();
        var search = Search(factory, asked, new()
        {
            ["ids=Q312"] = """{"entities":{"Q312":{"labels":{"en":{"value":"Jane Example"}},"claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}]}}}}""",
        });

        var result = await search.SearchAsync(new PeopleSearchRequest("Q312", "Checking a board member for a report"), "grant");

        result.Records.Should().ContainSingle().Which.Should().Match<PersonRecord>(r => r.Name == "Jane Example" && r.SourceKey == "Q312");
        result.PublicRole.Should().BeTrue();
        asked.Should().NotContain(u => u.Contains("wbsearchentities"), "an identifier isn't searched as a name");
        asked.Should().NotContain(u => u.Contains("lda.gov"));
        await using var db = await factory.CreateDbContextAsync();
        (await db.IntelSearchLogs.SingleAsync()).SubjectKey.Should().Be("wikidata:Q312");
    }

    // Wikidata keeps many names only under the language-neutral "mul" label (Q42, 11-12-26).
    [Fact]
    public void Wikidata_ReadsTheLanguageNeutralLabel_WhenThereIsNoEnglishOne()
    {
        const string json = """
            {"entities":{"Q42":{"labels":{"mul":{"language":"mul","value":"Douglas Adams"}},"descriptions":{"en":{"value":"British science fiction writer"}},
              "claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}]}}}}
            """;
        PeopleSearchService.ParseWikidataPeople(json, 2026).Single().Name.Should().Be("Douglas Adams");
    }

    [Fact]
    public async Task FaraAndLdaIds_FindTheirRecord_OrSaySoWhenThereIsNone()
    {
        var factory = await FactoryAsync();
        var search = Search(factory, [], new()
        {
            ["fara.gov"] = """{"REGISTRANTS_ACTIVE":{"ROW":[{"Name":"Friess, Katherine","Registration_Number":7810,"State":"CO"},{"Name":"Other, Person","Registration_Number":7811}]}}""",
        });

        var fara = await search.SearchAsync(new PeopleSearchRequest("FARA 7810", "Checking a foreign agent for a report"), "grant");
        fara.Records.Should().ContainSingle().Which.Name.Should().Be("Friess, Katherine");

        var lda = await search.SearchAsync(new PeopleSearchRequest("LDA 99", "Checking a lobbyist for a report"), "grant");
        lda.Records.Should().BeEmpty();
        lda.Sources.Should().ContainSingle(s => s.Name == PeopleSourceNames.Lobbyists).Which.Note.Should().Contain("No Senate LDA lobbyist 99");
        lda.PublicRole.Should().BeFalse();
    }

    [Fact]
    public async Task Cik_NeedsTheSecContact_LikeTheNameSearch()
    {
        var factory = await FactoryAsync();
        var result = await Search(factory, [], []).SearchAsync(new PeopleSearchRequest("CIK 1214156", "Checking an insider for a report"), "grant");
        result.Sources.Should().ContainSingle().Which.Note.Should().Contain("SecEdgar__ContactEmail");
    }

    private static PeopleSearchService Search(IDbContextFactory<ApplicationDbContext> factory, List<string> asked, Dictionary<string, string> answers, TimeProvider? time = null) =>
        new(new HttpClient(new Routes(answers, asked)), new IntelGraphService(factory, time ?? TimeProvider.System), new NoSanctions(), new NoOrganisations(),
            new NoUsernames(), factory, new MemoryCache(new MemoryCacheOptions()), Options.Create(new SecEdgarOptions()), time ?? TimeProvider.System,
            NullLogger<PeopleSearchService>.Instance);

    private async Task<IDbContextFactory<ApplicationDbContext>> FactoryAsync()
    {
        if (_connection.State != System.Data.ConnectionState.Open) await _connection.OpenAsync();
        var factory = new Factory(_connection);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class StepTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now = _now.AddMinutes(1);
    }

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    private sealed class Routes(Dictionary<string, string> answers, List<string> asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            lock (asked) asked.Add(url);
            var body = answers.FirstOrDefault(a => url.Contains(a.Key, StringComparison.Ordinal)).Value;
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? string.Empty) });
        }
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
