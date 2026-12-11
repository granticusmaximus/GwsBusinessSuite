using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

// SentinelGPT playbooks (11-12-26, intelligence unit 21).
public sealed class ThreatPlaybookTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private ApplicationDbContext _db = null!;
    private ThreatCaseService _cases = null!;
    private readonly string _evidence = Path.Combine(Path.GetTempPath(), "gws-playbook-" + Guid.NewGuid().ToString("N"));

    private static readonly OrganisationSearchResult Acme = new("Acme Holdings Ltd",
        [new LegalEntity("5493001KJTIIGC8Y1R12", "ACME HOLDINGS LIMITED", "GB", "ACTIVE", "London", "GB", "ACME GROUP PLC", null)],
        [new SanctionsMatch("UK sanctions list", "ACME HOLDINGS LTD", "Entity", "Russia", null, "https://www.gov.uk/sanctions", true)],
        []);

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _cases = new ThreatCaseService(_db, null!, new HttpClient(), Options.Create(new ThreatIntelOptions { EvidencePath = _evidence }),
            TimeProvider.System, NullLogger<ThreatCaseService>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
        if (Directory.Exists(_evidence)) Directory.Delete(_evidence, recursive: true);
    }

    [Theory]
    [InlineData("example.com", PlaybookKinds.Indicator)]
    [InlineData("8.8.8.8", PlaybookKinds.Indicator)]
    [InlineData("CVE-2026-1111", PlaybookKinds.Indicator)]
    [InlineData("Acme Holdings Ltd", PlaybookKinds.Company)]
    [InlineData("Palo Alto Networks, Inc.", PlaybookKinds.Company)]
    [InlineData("Jane Smith", PlaybookKinds.Person)]
    public void Resolve_WorksOutWhatToRun(string target, string expected) =>
        PlaybookKinds.Resolve(target, PlaybookKinds.Auto).Should().Be(expected);

    [Fact]
    public void ModelBrief_KeepsOnlyLinesCitingSourcesItWasGiven()
    {
        var sources = new[] { new PlaybookSource("GLEIF", "https://search.gleif.org/"), new PlaybookSource("UK sanctions list", "https://www.gov.uk/sanctions") };
        var answer = """
            BLUF: Acme Holdings is almost certainly the sanctioned UK entity [1, 2].
            - It is registered in London [1].
            - It also runs a casino in Macau.
            - Its owner is a known oligarch [7].
            * The UK list names it under the Russia regime [2].
            """;

        var (bluf, body) = PlaybookBrief.FromModel(answer, sources)!.Value;

        bluf.Should().Be("Acme Holdings is almost certainly the sanctioned UK entity [1, 2].");
        body.Should().Contain("- It is registered in London [1].").And.Contain("- The UK list names it under the Russia regime [2].");
        body.Should().NotContain("casino", "it cites nothing").And.NotContain("oligarch", "it cites a source it wasn't given");
        body.Should().Contain("1. [GLEIF](https://search.gleif.org/)");
        PlaybookBrief.FromModel("Nothing useful here.", sources).Should().BeNull();
    }

    [Fact]
    public async Task Company_OpensACaseWithASourcedBrief()
    {
        var model = new Model("BLUF: Acme Holdings is on the UK sanctions list [2].\n- Registered in London with LEI 5493001KJTIIGC8Y1R12 [1].");
        var service = Service(model);

        var result = await service.RunAsync(new PlaybookRequest("Acme Holdings Ltd"), "grant");

        result.Kind.Should().Be(PlaybookKinds.Company);
        result.WrittenByModel.Should().BeTrue();
        result.SourceCount.Should().Be(2);
        result.Bluf.Should().Contain("UK sanctions list");
        model.Prompts.Single().Should().Contain("[1] GLEIF").And.Contain("[2] UK sanctions list");
        var detail = await _cases.GetAsync(result.CaseId, "grant");
        detail!.Case.Title.Should().Be("Investigation: Acme Holdings Ltd");
        detail.Entries.Should().ContainSingle(e => e.Title == "Playbook brief: Acme Holdings Ltd" && e.Body!.Contains("**Sources**"));
        (await _cases.GetAsync(result.CaseId, "someone-else")).Should().BeNull("the case is the person's own");
    }

    [Fact]
    public async Task WithoutAModel_TheBriefIsWrittenFromTheFindings()
    {
        var result = await Service(new Model(fail: true)).RunAsync(new PlaybookRequest("Acme Holdings Ltd"), "grant");

        result.WrittenByModel.Should().BeFalse();
        var brief = (await _cases.GetAsync(result.CaseId, "grant"))!.Entries.Single(e => e.Title.StartsWith("Playbook brief"));
        brief.Body.Should().Contain("ACME HOLDINGS LIMITED is registered with LEI 5493001KJTIIGC8Y1R12 in London, GB, status ACTIVE, owned by ACME GROUP PLC. [1]");
        brief.Body.Should().Contain("UK sanctions list names ACME HOLDINGS LTD (Russia). [2]");
    }

    [Fact]
    public async Task Person_NeedsAReasonAndOthersCasesAreRefused()
    {
        var service = Service(new Model());
        var noReason = () => service.RunAsync(new PlaybookRequest("Jane Smith"), "grant");
        await noReason.Should().ThrowAsync<ArgumentException>().WithMessage("*reason*");

        var theirs = await _cases.CreateAsync("Theirs", null, "someone-else");
        var intoTheirs = () => service.RunAsync(new PlaybookRequest("Acme Holdings Ltd", CaseId: theirs.Id), "grant");
        await intoTheirs.Should().ThrowAsync<ArgumentException>().WithMessage("*isn't one of yours*");
    }

    // People search unit 1 (11-12-26): a person the safeguards hold back opens no case.
    [Fact]
    public async Task Person_HeldBackBySafeguards_OpensNoCase()
    {
        var service = Service(new Model(), peopleNeedReason: true);
        var run = () => service.RunAsync(new PlaybookRequest("Jane Smith", Purpose: "Checking a supplier contact for the bid"), "grant");
        await run.Should().ThrowAsync<ArgumentException>().WithMessage("*People tab*");
        (await _cases.ListAsync("grant")).Should().BeEmpty();
    }

    [Fact]
    public void Investigation_FactsCiteTheSavedLookupAndEachFeed()
    {
        var indicator = ThreatIndicatorClassifier.Classify("evil.example");
        var snapshot = new ThreatInvestigationSnapshot(null, null, null,
            [new IndicatorMatch("URLhaus", "evil.example", "Malware distribution", null, "https://urlhaus.abuse.ch/host/evil.example/")]);
        var (facts, sources) = PlaybookBrief.FromInvestigation(indicator, snapshot, "/admin/threat-intel?investigation=1");

        sources.Select(s => s.Name).Should().Equal("GWS lookups for evil.example", "URLhaus");
        facts[0].Should().Be(new PlaybookFact("In threat feeds: URLhaus.", 1));
        facts[1].Statement.Should().Be("evil.example is listed on URLhaus: Malware distribution");
        facts[1].Source.Should().Be(2);
    }

    private ThreatPlaybookService Service(Model model, bool peopleNeedReason = false) => new(new NoInvestigator(), null!, _cases, new NoPeople(peopleNeedReason), new Organisations(), model,
        Options.Create(new ContentStudioOptions()), NullLogger<ThreatPlaybookService>.Instance);

    private sealed class Organisations : IOrganisationIntelService
    {
        public Task<OrganisationSearchResult> SearchAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(Acme);
    }

    private sealed class NoPeople(bool needsReason = false) : IPeopleSearchService
    {
        public Task<PeopleSearchResult> SearchAsync(PeopleSearchRequest request, string owner, CancellationToken cancellationToken = default) =>
            needsReason ? throw new PeopleSearchReasonRequiredException("You've searched this name 2 times and found no public role.") : throw new NotSupportedException();
        public Task<IReadOnlyList<PeopleSearchLogView>> HistoryAsync(string owner, int limit = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PeopleAccountsResult> CheckAccountsAsync(string owner, Guid searchId, string username, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PeopleHoldings> HoldingsAsync(string owner, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> RecentPurposesAsync(string owner, int limit = 5, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class NoInvestigator : IThreatInvestigator
    {
        public Task<ThreatInvestigationSnapshot> RunAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Model(string answer = "", bool fail = false) : IOllamaService
    {
        public List<string> Prompts { get; } = [];

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            Prompts.Add(userPrompt);
            return fail ? throw new ServerAiUnavailableException("Playbooks", "Wait.") : Task.FromResult(answer);
        }

        public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
