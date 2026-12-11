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

// People search unit 2 (11-12-26): names in other scripts, nicknames and spellings, the variants
// offered to search as well, and the purposes remembered for one-click reuse.
public sealed class NameVariantsTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    [Theory]
    [InlineData("Βασίλης Παπαδόπουλος", "vasilis papadopoulos")]
    [InlineData("محمد علي", "muhammad ali")]
    [InlineData("عبدالله الأسد", "abdullah al assad")]
    [InlineData("김정은", "kim jeongeun")]
    [InlineData("やまだ たろう", "yamada tarou")]
    [InlineData("しゃちょう きょうこ", "shachou kyouko")]
    [InlineData("ヤマダ", "yamada")]
    [InlineData("Владимир Путин", "vladimir putin")]
    public void Normalize_WritesOtherScriptsInLatinLetters(string name, string expected) =>
        NameMatcher.Normalize(name).Should().Be(expected);

    [Fact]
    public void Hebrew_BecomesLatinLetters()
    {
        NameMatcher.Normalize("בנימין נתניהו").Should().MatchRegex("^[a-z ]+$");
    }

    [Theory]
    [InlineData("Bill Gates", "William Gates", "Bill is a form of William")]
    [InlineData("Mohammed Salah", "Muhammad Salah", "Mohammed is a form of Muhammad")]
    [InlineData("Jim Smith", "James Smith", "Jim is a form of James")]
    [InlineData("محمد صلاح", "Mohamed Salah", "Muhammad is a form of Mohamed")]
    public void Compare_CountsNicknamesAndSpellings_WithAReason(string a, string b, string reason)
    {
        var compared = NameMatcher.Compare(a, b);
        compared.Score.Should().BeGreaterThanOrEqualTo(0.85);
        compared.Reasons.Should().Contain(reason);
    }

    [Fact]
    public void Compare_StillTellsDifferentNamesApart()
    {
        NameMatcher.Compare("Bill Gates", "Robert Gates").Score.Should().Be(0);
        NameVariants.SameName("bill", "bill").Should().BeFalse("the same word isn't another form");
    }

    [Fact]
    public void Variants_OfferLatinLettersFamilyNameFirstAndCommonForms()
    {
        NameVariants.Variants("Bill Gates").Select(v => v.Text).Should().Contain(["William Gates", "Will Gates"]).And.NotContain("Bill Gates");
        NameVariants.Variants("Bill Gates").Should().OnlyHaveUniqueItems();
        var russian = NameVariants.Variants("Владимир Путин");
        russian.Should().Contain(v => v.Text == "Vladimir Putin" && v.Why == "In Latin letters");
        NameVariants.Variants("Xy").Should().BeEmpty();
    }

    [Theory]
    [InlineData("Владимир", "ru")]
    [InlineData("محمد", "ar")]
    [InlineData("김정은", "ko")]
    [InlineData("习近平", "zh")]
    [InlineData("Jane Doe", null)]
    public void ScriptLanguage_PicksTheLanguageToSearchIn(string name, string? language) =>
        NameVariants.ScriptLanguage(name).Should().Be(language);

    [Fact]
    public void Queries_KeepTheTypedNameFirst_DropRepeats_AndCapTheExtras()
    {
        var queries = PeopleSearchService.Queries("Bill Gates", ["William Gates", "Gates, Bill", "Will Gates", "Billy Gates", "Willy Gates"]);
        queries[0].Should().Be("Bill Gates");
        queries.Should().HaveCount(NameVariants.MaxExtraVariants + 1);
        queries.Should().NotContain("Gates, Bill", "it's the same name in another order");
        PeopleSearchService.Queries("Владимир Путин", ["Vladimir Putin"]).Should().Equal("Владимир Путин", "Vladimir Putin");
    }

    [Fact]
    public async Task Search_AsksEverySourceUnderTheChosenForms_AndInTheNamesOwnScript()
    {
        var factory = await FactoryAsync();
        var asked = new List<string>();
        var search = Search(factory, asked, new()
        {
            ["search=William Gates"] = """{"search":[{"id":"Q5284"}]}""",
            ["ids=Q5284"] = """{"entities":{"Q5284":{"labels":{"en":{"value":"Bill Gates"}},"claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}]}}}}""",
            ["wbsearchentities"] = """{"search":[]}""",
            ["lda.gov"] = """{"results":[]}""",
            ["fara.gov"] = """{"REGISTRANTS_ACTIVE":{"ROW":[]}}"""
        });

        var result = await search.SearchAsync(new PeopleSearchRequest("Bill Gates", "Checking a board member for a report", AlsoAs: ["William Gates"]), "grant");

        result.Records.Should().ContainSingle(r => r.Source == PeopleSourceNames.Wikidata && r.Name == "Bill Gates");
        result.Sources.Should().ContainSingle(s => s.Name == PeopleSourceNames.Wikidata).Which.Found.Should().Be(1);
        asked.Should().Contain(u => u.Contains("search=William Gates")).And.Contain(u => u.Contains("search=Bill Gates"));
        (await search.HistoryAsync("grant")).Single().Query.Should().Contain("also as: William Gates");

        await search.SearchAsync(new PeopleSearchRequest("Владимир Путин", "Checking a board member for a report"), "grant");
        asked.Should().Contain(u => u.Contains("language=ru") && u.Contains("search=Владимир Путин"));
    }

    [Fact]
    public async Task RecentPurposes_AreTheOwnersOwn_NewestFirst_WithoutRepeats()
    {
        var factory = await FactoryAsync();
        var time = new StepTime();
        var search = Search(factory, [], new() { ["wbsearchentities"] = """{"search":[]}""", ["lda.gov"] = """{"results":[]}""", ["fara.gov"] = """{"REGISTRANTS_ACTIVE":{"ROW":[]}}""" }, time);
        await search.SearchAsync(new PeopleSearchRequest("Jane Doe", "Screening a supplier for the bid"), "grant");
        await search.SearchAsync(new PeopleSearchRequest("John Roe", "Checking a board member for a report"), "grant");
        await search.SearchAsync(new PeopleSearchRequest("Jane Roe", "screening a supplier for the bid"), "grant");
        await search.SearchAsync(new PeopleSearchRequest("Jane Doe", "Someone else's purpose here"), "colleague");

        (await search.RecentPurposesAsync("grant")).Should().Equal("screening a supplier for the bid", "Checking a board member for a report");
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
