using System.Reflection;
using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// People search unit C: list screening with a review queue and export, adverse news, the ongoing
// watch on a person, and names from case evidence files.
public sealed class PeopleScreeningTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private const string Purpose = "Supplier onboarding checks for the water contract";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    // ---- Parsing a list ----

    [Fact]
    public void Parse_ReadsNameBirthYearAndCountry_AndIgnoresOtherColumns()
    {
        var parsed = Screening.Parse("Name,Email,Birth year,Country\r\n\"Doe, Jane\",jane@example.org,1970,UK\nJohn Smith,,15-03-1980,\n", 2026);

        parsed.Rows.Should().HaveCount(2);
        parsed.Rows[0].Should().Be(new ScreeningRowInput(2, "Doe, Jane", 1970, "UK"));
        parsed.Rows[1].Should().Be(new ScreeningRowInput(3, "John Smith", 1980, null), "a full date is cut to its year");
        parsed.Problems.Should().BeEmpty();
    }

    [Fact]
    public void Parse_JoinsFirstAndLastNames_ReadsAHeaderlessList_AndSkipsMinors()
    {
        Screening.Parse("first name;last name;born\nJane;Doe;2015\nJohn;Smith;\n", 2026).Should()
            .Match<ScreeningParse>(p => p.Rows.Count == 1 && p.Rows[0].Name == "John Smith" && p.Problems.Any(x => x.Contains("under 18")));

        var headerless = Screening.Parse("Jane Doe\nJohn Smith\n", 2026);
        headerless.Rows.Select(r => r.Name).Should().Equal("Jane Doe", "John Smith");
        headerless.Rows[0].Row.Should().Be(1);
    }

    [Fact]
    public void Parse_CapsTheRows_RefusesLargeFiles_AndReportsBadYears()
    {
        var many = "name\n" + string.Join("\n", Enumerable.Range(0, Screening.MaxRows + 5).Select(i => $"Person Number{i}"));
        var capped = Screening.Parse(many, 2026);
        capped.Rows.Should().HaveCount(Screening.MaxRows);
        capped.Problems.Should().Contain(p => p.Contains("Only the first"));

        Screening.Parse(new string('a', Screening.MaxBytes + 1), 2026).Rows.Should().BeEmpty();
        Screening.Parse("name,born\nJane Doe,soon\n", 2026).Problems.Should().ContainSingle(p => p.Contains("isn't a birth year"));
        Screening.Parse("", 2026).Problems.Should().ContainSingle();
    }

    // ---- Scoring, the queue and export ----

    [Fact]
    public void Keep_SendsCloseNamesAndAdverseNewsToReview_AndLowersMismatchedYears()
    {
        var row = new ScreeningRowInput(2, "Jane Doe", 1970, "United Kingdom");
        Screening.Score(row, "Jane Doe", 1970, null).Should().Be(1);
        Screening.Score(row, "Jane Doe", 1990, null).Should().BeLessThan(Screening.ReviewFloor, "a birth year 20 years apart");
        Screening.Score(row, "Jane Doe", null, "Brazil").Should().BeLessThan(1);

        var kept = Screening.Keep(row,
        [
            new ScreeningHit(ScreeningKinds.News, AdverseNews.WorldNews, "Jane Doe charged", null, "https://news.example/1", 0),
            new ScreeningHit(ScreeningKinds.Sanctions, PeopleSourceNames.Sanctions, "Jane Doe", null, "https://list.example/1", 1),
            new ScreeningHit(ScreeningKinds.Sanctions, PeopleSourceNames.Sanctions, "Jane Doe", null, "https://list.example/1", 0.95),
            new ScreeningHit(ScreeningKinds.Official, PeopleSourceNames.UkParliament, "Joan Dough", null, "https://members.example/2", 0.5)
        ]);
        kept.Select(h => h.Kind).Should().Equal(ScreeningKinds.Sanctions, ScreeningKinds.News);
        Screening.StatusFor(kept).Should().Be(ScreeningStatus.Review);
        Screening.StatusFor([]).Should().Be(ScreeningStatus.Clear);
    }

    [Fact]
    public void Export_QuotesCells_AndDefusesSpreadsheetFormulas()
    {
        var csv = Screening.Export(
        [
            new ScreeningRowView(Guid.NewGuid(), 3, "=HYPERLINK(\"x\")", null, null, ScreeningStatus.Clear, [], null, null, null),
            new ScreeningRowView(Guid.NewGuid(), 2, "Doe, Jane", 1970, "UK", ScreeningStatus.Match,
                [new ScreeningHit(ScreeningKinds.Sanctions, "Sanctions lists", "DOE Jane", null, "https://list.example/1", 1)],
                "Same passport", "grant", Now)
        ]);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lines[0].Should().StartWith("Row,Name,Birth year");
        lines[1].Should().StartWith("2,\"Doe, Jane\",1970,UK,Match,Sanctions: DOE Jane (Sanctions lists) https://list.example/1,Same passport,grant,11-12-26 ");
        lines[2].Should().StartWith("3,\"'=HYPERLINK(\"\"x\"\")\"", "a formula is never run by the spreadsheet");
    }

    // ---- Adverse news ----

    [Fact]
    public void AdverseNews_NeedsTheFullNameAndAnAdverseWord()
    {
        AdverseNews.Names("Jane Doe", "Businesswoman Jane Doe was charged").Should().BeTrue();
        AdverseNews.Names("Jane Doe", "Doe Jane, director, said").Should().BeTrue("either order");
        AdverseNews.Names("José Álvarez", "Jose Alvarez arrested").Should().BeTrue("accents folded");
        AdverseNews.Names("Jane Doe", "Janet Doering wins").Should().BeFalse();
        AdverseNews.Names("Madonna", "Madonna arrested").Should().BeFalse("one word is too thin to match on");

        AdverseNews.Flags("Director indicted over money laundering").Should().Equal("indicted", "money laundering", "laundering");
        AdverseNews.Mention("Jane Doe", "Jane Doe opens a bakery", null, "https://news.example/a", "Daily", Now, AdverseNews.WorldNews).Should().BeNull();
        AdverseNews.Mention("Jane Doe", "Jane Doe charged", null, "javascript:alert(1)", "Daily", Now, AdverseNews.WorldNews).Should().BeNull();
        var mention = AdverseNews.Mention("Jane Doe", "Jane Doe charged with fraud", null, "https://news.example/a", "Daily", Now, AdverseNews.MediaWatch);
        mention!.Terms.Should().Equal("charged", "fraud");

        AdverseNews.Merge([mention, mention with { At = Now.AddDays(-1) }, mention with { Url = "https://news.example/b", At = Now.AddDays(1) }])
            .Select(m => m.Url).Should().Equal("https://news.example/b", "https://news.example/a");
    }

    // ---- Names from evidence ----

    [Fact]
    public void EvidenceNames_FindsPeople_AndLeavesOutDatesPlacesAndOrganisations()
    {
        const string text = """
            Yesterday Jane Doe met Mr. John Smith at Acme Holdings on Main Street in New York.
            On Monday, March 3, Jean-Luc van der Berg emailed Jane Doe. yesterday was quiet.
            The United Nations said J. K. nothing.
            """;
        var names = EvidenceNames.Extract(text);

        names.Select(n => n.Name).Should().Contain(["Jane Doe", "John Smith", "Jean-Luc van der Berg"]);
        names.First().Should().Be(new EvidenceName("Jane Doe", 2));
        names.Select(n => n.Name).Should().NotContain(n => n.Contains("Acme") || n.Contains("Street") || n.Contains("York")
            || n.Contains("Monday") || n.Contains("March") || n.Contains("United") || n.StartsWith("Yesterday"));
    }

    [Fact]
    public async Task EvidenceNamesService_ReadsOnlyTheOwnersFile()
    {
        var cases = DispatchProxy.Create<IThreatCaseService, EvidenceCases>();
        ((EvidenceCases)(object)cases).Files["grant"] = new EvidenceFile("memo.txt", "application/octet-stream",
            new MemoryStream(Encoding.UTF8.GetBytes("Notes from the call with Jane Doe and Peter Parker.")));
        var service = new EvidenceNamesService(cases);

        var found = await service.NamesAsync("grant", Guid.NewGuid(), Guid.NewGuid());
        found!.Names.Select(n => n.Name).Should().Equal("Jane Doe", "Peter Parker");
        (await service.NamesAsync("someone-else", Guid.NewGuid(), Guid.NewGuid())).Should().BeNull();

        ((EvidenceCases)(object)cases).Files["grant"] = new EvidenceFile("tool.exe", "application/octet-stream", new MemoryStream([0, 1, 2]));
        (await service.NamesAsync("grant", Guid.NewGuid(), Guid.NewGuid()))!.Problem.Should().NotBeNullOrEmpty();
    }

    // ---- The screening service ----

    [Fact]
    public async Task Screening_QueuesPossibleMatches_DecidesThem_AndIsOwnerOnly()
    {
        var factory = await FactoryAsync();
        var service = new PeopleScreeningService(factory, new Lists(), new News(), new FixedTime(Now), NullLogger<PeopleScreeningService>.Instance);
        var progress = new List<ScreeningProgress>();

        var batch = await service.ScreenAsync("grant", "suppliers.csv", "name,born\nJane Doe,1970\nPlain Person,\nJohn Smith,\n", Purpose,
            new SyncProgress(progress.Add));

        batch.Rows.Should().Be(3);
        batch.ToReview.Should().Be(2);
        progress.Should().HaveCount(3);
        var rows = await service.RowsAsync("grant", batch.Id);
        rows.Single(r => r.Name == "Jane Doe").Hits.Select(h => h.Kind).Should().Equal(ScreeningKinds.Sanctions, ScreeningKinds.News);
        rows.Single(r => r.Name == "John Smith").Hits.Should().ContainSingle(h => h.Kind == ScreeningKinds.News);
        rows.Single(r => r.Name == "Plain Person").Status.Should().Be(ScreeningStatus.Clear);

        var decided = await service.DecideAsync("grant", rows.Single(r => r.Name == "Jane Doe").Id, ScreeningStatus.Match, "Same date of birth");
        decided.ReviewedBy.Should().Be("grant");
        (await service.BatchesAsync("grant")).Single().Matches.Should().Be(1);
        (await service.ExportAsync("grant", batch.Id)).Should().Contain("Same date of birth");

        (await service.BatchesAsync("someone-else")).Should().BeEmpty();
        await FluentActions.Invoking(() => service.RowsAsync("someone-else", batch.Id)).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Invoking(() => service.DecideAsync("someone-else", decided.Id, ScreeningStatus.NotMatch, null)).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Invoking(() => service.DecideAsync("grant", rows.Single(r => r.Name == "Plain Person").Id, ScreeningStatus.Match, null))
            .Should().ThrowAsync<InvalidOperationException>("a clear row has nothing to decide");

        await using (var db = await factory.CreateDbContextAsync())
            (await db.IntelSearchLogs.SingleAsync()).Should().Match<IntelSearchLog>(l => l.Kind == "screening" && l.Purpose == Purpose);

        await service.DeleteAsync("grant", batch.Id);
        (await service.BatchesAsync("grant")).Should().BeEmpty();
    }

    [Fact]
    public async Task Screening_NeedsAPurpose_AndAStoppedRunKeepsNoBatch()
    {
        var factory = await FactoryAsync();
        var service = new PeopleScreeningService(factory, new Lists(), new News(), new FixedTime(Now), NullLogger<PeopleScreeningService>.Instance);
        await FluentActions.Invoking(() => service.ScreenAsync("grant", "a.csv", "Jane Doe", "short")).Should().ThrowAsync<ArgumentException>();

        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await FluentActions.Invoking(() => service.ScreenAsync("grant", "a.csv", "Jane Doe\nJohn Smith", Purpose, null, stop.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        (await service.BatchesAsync("grant")).Should().BeEmpty();
    }

    [Fact]
    public async Task Screening_SaysWhichSourcesDidNotAnswer()
    {
        var factory = await FactoryAsync();
        var service = new PeopleScreeningService(factory, new Lists(down: PeopleSourceNames.FbiWanted), new News(), new FixedTime(Now), NullLogger<PeopleScreeningService>.Instance);
        var batch = await service.ScreenAsync("grant", "a.csv", "Jane Doe", Purpose);
        batch.Notes.Should().Contain(PeopleSourceNames.FbiWanted);
    }

    [Fact]
    public async Task Retention_RemovesScreeningsOlderThanTheRetentionPeriod()
    {
        var factory = await FactoryAsync();
        var old = new PeopleScreeningService(factory, new Lists(), new News(), new FixedTime(Now.AddDays(-PeopleSafeguards.RetentionDays - 1)), NullLogger<PeopleScreeningService>.Instance);
        var recent = new PeopleScreeningService(factory, new Lists(), new News(), new FixedTime(Now), NullLogger<PeopleScreeningService>.Instance);
        await old.ScreenAsync("grant", "old.csv", "Jane Doe", Purpose);
        await recent.ScreenAsync("grant", "new.csv", "Jane Doe", Purpose);

        await new PeopleRetentionService(factory, new FixedTime(Now), NullLogger<PeopleRetentionService>.Instance).RunAsync();

        (await recent.BatchesAsync("grant")).Select(b => b.FileName).Should().Equal("new.csv");
        await using var db = await factory.CreateDbContextAsync();
        (await db.IntelScreeningRows.CountAsync()).Should().Be(1);
    }

    [Fact]
    public void CsvOfNames_ReadsBackAsTheSameNames()
    {
        Screening.Parse(Screening.CsvOfNames(["Jane Doe", "Doe, John", "=Evil Name"]), 2026).Rows.Select(r => r.Name)
            .Should().Equal("Jane Doe", "Doe, John", "'=Evil Name");
    }

    // ---- The ongoing watch ----

    [Fact]
    public void PersonWatch_IsDueWeekly_AndKeepsNewsAsAFact()
    {
        PersonWatch.IsDue(Now, null, Now).Should().BeTrue("the first re-check runs at once");
        PersonWatch.IsDue(Now.AddDays(-10), Now.AddDays(-3), Now).Should().BeFalse();
        PersonWatch.IsDue(Now.AddDays(-10), Now.AddDays(-7), Now).Should().BeTrue();
        PersonWatch.NewsFact(new NewsMention("Jane Doe charged", "https://news.example/a", "Daily", Now, AdverseNews.WorldNews, ["charged"]))
            .Should().Be("Jane Doe charged (Daily, 11-12-26): charged https://news.example/a");
    }

    [Fact]
    public async Task PersonWatch_AlertsOnNewAdverseNews_OnceEach_AndOnlyForTheOwner()
    {
        var factory = await FactoryAsync();
        var watches = new IntelWatchService(factory, new FixedTime(Now));
        var graph = new IntelGraphService(factory, new FixedTime(Now), watches);
        var recorded = await graph.RecordAsync("grant", new IntelReadInput(PeopleSourceNames.Wikidata, "https://www.wikidata.org/wiki/Q1", "{}", Now),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Doe", "Q1", IdentityKey: "wikidata:q1")],
            [new IntelFactInput("p", "described as", Value: "businesswoman")]);
        var person = recorded.Entities["p"];
        var news = new News();
        var reruns = new Reruns();
        var services = new ServiceCollection().AddSingleton<IPersonProfileService>(reruns).BuildServiceProvider();
        var service = new PersonWatchService(factory, watches, graph, news, services.GetRequiredService<IServiceScopeFactory>(), new FixedTime(Now),
            NullLogger<PersonWatchService>.Instance);

        await FluentActions.Invoking(() => service.StartAsync("grant", person, "no")).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Invoking(() => service.StartAsync("someone-else", person, Purpose)).Should().ThrowAsync<InvalidOperationException>();
        var watch = await service.StartAsync("grant", person, Purpose);
        watch.Purpose.Should().Be(Purpose);
        (await service.StartAsync("grant", person, Purpose)).WatchId.Should().Be(watch.WatchId, "one watch per person");

        (await service.RecheckDueAsync()).Should().Be(1);
        reruns.Purposes.Should().ContainSingle().Which.Should().Contain(Purpose);
        var alerts = await watches.AlertsAsync("grant", unreadOnly: true);
        alerts.Should().ContainSingle(a => a.Title.Contains("mentioned in news") || a.Title.Contains("charged"));
        (await service.GetAsync("grant", person))!.LastCheckedAt.Should().Be(Now);

        await service.RecheckAsync("grant", person);
        (await watches.AlertsAsync("grant", unreadOnly: true)).Should().HaveCount(1, "the same report never alerts twice");
        (await service.RecheckDueAsync()).Should().Be(0, "not due again for a week");
        (await service.GetAsync("someone-else", person)).Should().BeNull();

        await service.StopAsync("grant", person);
        (await service.GetAsync("grant", person)).Should().BeNull();
    }

    // ---- Fixtures ----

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

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class SyncProgress(Action<ScreeningProgress> report) : IProgress<ScreeningProgress>
    {
        private readonly Lock _gate = new();
        public void Report(ScreeningProgress value) { lock (_gate) report(value); }
    }

    // Jane Doe is on a list; everyone else is clear.
    private sealed class Lists(string? down = null) : IPeopleListSources
    {
        public Task<ScreeningSourcesResult> ScreenAsync(ScreeningRowInput row, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<ScreeningHit> hits = row.Name == "Jane Doe"
                ? [new ScreeningHit(ScreeningKinds.Sanctions, PeopleSourceNames.Sanctions, "DOE, Jane", "Sanctioned (TEST)", "https://list.example/jane", Screening.Score(row, "DOE, Jane", null, null))]
                : [];
            return Task.FromResult(new ScreeningSourcesResult(hits, down is null ? [] : [down]));
        }
    }

    // John Smith and Jane Doe each have one adverse report.
    private sealed class News : IAdverseNewsSearch
    {
        public Task<IReadOnlyList<NewsMention>> SearchAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NewsMention>>(name switch
            {
                "John Smith" => [new NewsMention("John Smith charged", "https://news.example/john", "Daily", Now, AdverseNews.WorldNews, ["charged"])],
                "Jane Doe" => [new NewsMention("Jane Doe fined", "https://news.example/jane", "Daily", Now, AdverseNews.MediaWatch, ["fined"])],
                _ => []
            });
    }

    private sealed class Reruns : IPersonProfileService
    {
        public List<string> Purposes { get; } = [];

        public Task<PeopleSearchResult> RerunAsync(string owner, Guid entityId, string purpose, CancellationToken cancellationToken = default)
        {
            Purposes.Add(purpose);
            return Task.FromResult(new PeopleSearchResult(Guid.NewGuid(), [], [], [], [], null));
        }

        public Task<PersonProfile?> ProfileAsync(string owner, Guid entityId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IntelPath?> PathAsync(string owner, Guid from, Guid to, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IntelNoteView> AddNoteAsync(string owner, Guid entityId, string text, Guid? factId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteNoteAsync(string owner, Guid noteId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ProfileAnswer> AskAsync(string owner, Guid entityId, string question, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> ReportAsync(string owner, Guid entityId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> ExportFollowTheMoneyAsync(string owner, Guid entityId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FtmImportResult> ImportFollowTheMoneyAsync(string owner, string jsonLines, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // Only OpenEvidenceAsync is answered: the file for that owner, or nothing.
    public class EvidenceCases : DispatchProxy
    {
        public Dictionary<string, EvidenceFile> Files { get; } = new(StringComparer.Ordinal);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IThreatCaseService.OpenEvidenceAsync)) throw new NotSupportedException();
            var owner = (string)args![2]!;
            return Task.FromResult(Files.TryGetValue(owner, out var file) ? file : null);
        }
    }
}
