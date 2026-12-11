using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

// People search unit B: profiles, connections, notes and corrections, re-run and compare, the
// evidence-only question, the due-diligence report and FollowTheMoney in and out.
public sealed class PersonProfileTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    // ---- Pure logic ----

    private static ProfileFactInput Row(string source, string relation, string? value = null, string? objectName = null, Guid? subject = null,
        Guid? readId = null, DateTimeOffset? readAt = null, DateTimeOffset? from = null, DateTimeOffset? to = null, Guid? factId = null, string? objectKind = null) =>
        new(factId ?? Guid.NewGuid(), subject ?? Person, relation, value, objectName is null ? null : Guid.NewGuid(), objectName, objectKind,
            1, from, to, readAt ?? Now, readId ?? Guid.NewGuid(), source, "https://example.org/" + source.Replace(' ', '-'), new string('a', 64), readAt ?? Now);

    private static readonly Guid Person = Guid.NewGuid();
    private static readonly IReadOnlySet<Guid> People = new HashSet<Guid> { Person };

    [Fact]
    public void Facts_GradeByHowManySourcesSayIt_AndKeepOneReadOfEachClaim()
    {
        var first = Guid.NewGuid();
        var rows = new[]
        {
            Row(PeopleSourceNames.Sanctions, "listed_on", "RUSSIA-EO14024", "OFAC", readId: first, readAt: Now.AddDays(-3)),
            Row(PeopleSourceNames.Sanctions, "listed_on", "RUSSIA-EO14024", "OFAC", readAt: Now),
            Row(PeopleSourceNames.Wikidata, "held_office", objectName: "Mayor of Springfield", from: new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Row(PeopleSourceNames.UkParliament, "held_office", objectName: "Mayor of Springfield", from: new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero)),
        };
        var facts = PersonProfiles.Facts(rows, People, new HashSet<Guid>());

        facts.Should().HaveCount(3, "the same listing read twice is one finding");
        facts[0].Text.Should().Be("Listed on OFAC (RUSSIA-EO14024)");
        facts[0].Grade.Should().Be("A2");
        facts[0].ReadAt.Should().Be(Now, "the newest read is the one shown");
        facts.Where(f => f.Relation == "held_office").Should().OnlyContain(f => f.Grade[1] == '1', "two independent sources confirm it");
        facts.Single(f => f.Source == PeopleSourceNames.Wikidata).Grade.Should().Be("C1");
        facts.Select(f => f.Number).Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Facts_ADisputedFactStaysDisputedOnEveryReadOfIt()
    {
        var old = Row(PeopleSourceNames.Wikidata, "role", "Footballer", readAt: Now.AddDays(-5));
        var fresh = Row(PeopleSourceNames.Wikidata, "role", "Footballer", readAt: Now);
        var facts = PersonProfiles.Facts([old, fresh], People, new HashSet<Guid> { old.FactId });
        facts.Should().ContainSingle().Which.Disputed.Should().BeTrue();
    }

    [Fact]
    public void Conflicts_TimelineCoverageAndGaps()
    {
        IntelEntityView Identity(params (string, string)[] attributes) =>
            new(Guid.NewGuid(), IntelEntityKinds.Person, "Ann Example", null, attributes.ToDictionary(a => a.Item1, a => a.Item2));
        var identities = new[]
        {
            new ProfileIdentity(Identity(("born", "1962"), ("country", "United Kingdom")), PeopleSourceNames.Wikidata),
            new ProfileIdentity(Identity(("born", "1963"), ("country", "united kingdom")), PeopleSourceNames.Sanctions),
        };
        var conflicts = PersonProfiles.Conflicts(identities);
        conflicts.Should().ContainSingle().Which.Field.Should().Be("Birth year", "country differs only in case");

        var rows = new[]
        {
            Row(PeopleSourceNames.Wikidata, "held_office", objectName: "Mayor", from: new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero),
                to: new DateTimeOffset(2015, 1, 1, 0, 0, 0, TimeSpan.Zero)),
        };
        var facts = PersonProfiles.Facts(rows, People, new HashSet<Guid>());
        var timeline = PersonProfiles.Timeline(facts, identities, Now);
        timeline.Select(e => (e.At.Year, e.Text)).Should().Equal((1962, "Born"), (1963, "Born"), (2010, "Office: Mayor"), (2015, "Ended: Office: Mayor"));

        var coverage = PersonProfiles.Coverage(rows);
        coverage[0].Source.Should().Be(PeopleSourceNames.Wikidata);
        coverage.Should().Contain(c => c.Source == PeopleSourceNames.Sanctions && c.Facts == 0, "a source with nothing is listed too");

        var gaps = PersonProfiles.Gaps(facts, identities, conflicts, coverage);
        gaps.Should().Contain(g => g.StartsWith("Sources disagree on the birth year: 1962 (Wikidata), 1963 (Sanctions lists)"));
        gaps.Should().Contain(g => g.StartsWith("No record from: "));
        gaps.Should().Contain(g => g.Contains("graded C or lower"));
        gaps.Should().NotContain(g => g.StartsWith("No Wikidata item"));
    }

    [Fact]
    public void Changes_SayWhatTheNewestReadAddedAndDropped()
    {
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();
        var rows = new[]
        {
            Row(PeopleSourceNames.Wikidata, "role", "Mayor", readId: before, readAt: Now.AddDays(-30)),
            Row(PeopleSourceNames.Wikidata, "role", "Senator", readId: after, readAt: Now),
            Row(PeopleSourceNames.Sanctions, "listed_on", "X", "OFAC", readAt: Now),
        };
        var change = PersonProfiles.Changes(rows, People).Should().ContainSingle().Subject;
        change.Source.Should().Be(PeopleSourceNames.Wikidata);
        change.Added.Should().Equal("Senator");
        change.Gone.Should().Equal("Mayor");
    }

    [Fact]
    public void ShortestPath_FollowsLinksBothWays_ButNeverThroughAList()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), org = Guid.NewGuid(), list = Guid.NewGuid(), twin = Guid.NewGuid();
        var links = new[]
        {
            new GraphLink(a, "listed_on", list, "Sanctions lists"),
            new GraphLink(b, "listed_on", list, "Sanctions lists"),
            new GraphLink(a, PersonProfiles.SamePersonRelation, twin, "Your decision"),
            new GraphLink(twin, "employed_by", org, "Wikidata"),
            new GraphLink(b, "connected_to", org, "SEC EDGAR"),
        };
        var path = PersonProfiles.ShortestPath(links, a, b, new HashSet<Guid> { list });
        path.Should().NotBeNull();
        path!.Select(p => (p.A, p.Relation, p.B)).Should().Equal(
            (a, PersonProfiles.SamePersonRelation, twin), (twin, "employed_by", org), (org, "connected_to", b));

        PersonProfiles.ShortestPath(links.Take(2).ToList(), a, b, new HashSet<Guid> { list }).Should().BeNull("a shared list isn't a connection");
        PersonProfiles.ShortestPath(links, a, b, new HashSet<Guid> { list }, maxHops: 2).Should().BeNull();
    }

    [Fact]
    public void AskPrompt_NumbersTheEvidence_AndParseAnswer_ChecksTheCitations()
    {
        var facts = PersonProfiles.Facts([Row(PeopleSourceNames.Wikidata, "role", "Mayor")], People, new HashSet<Guid>());
        var profile = Profile(facts, notes: [new IntelNoteView(Guid.NewGuid(), Person, null, "Met at the 2024 conference", Now)]);
        var (system, user) = PersonProfiles.AskPrompt(profile, "What does this person do?");
        system.Should().Contain("ONLY the numbered evidence");
        user.Should().Contain("[1] Mayor (source: Wikidata, grade C2)").And.Contain("[2] Analyst's note: Met at the 2024 conference");

        var good = PersonProfiles.ParseAnswer("They are a mayor [1].", 2);
        good.FromEvidence.Should().BeTrue();
        good.Cited.Should().Equal(1);
        good.Note.Should().BeNull();
        var invented = PersonProfiles.ParseAnswer("They are rich [7].", 2);
        invented.FromEvidence.Should().BeFalse();
        invented.Note.Should().Contain("[7]");
        PersonProfiles.ParseAnswer("They are a mayor.", 2).Note.Should().Contain("cited no evidence");
        PersonProfiles.ParseAnswer("The evidence here doesn't answer that.", 2).Note.Should().BeNull();
    }

    [Fact]
    public void Report_EscapesEverythingAndShowsGradesGapsAndPurposes()
    {
        var facts = PersonProfiles.Facts([Row(PeopleSourceNames.Sanctions, "listed_on", "<script>x</script>", "OFAC")], People, new HashSet<Guid>());
        var profile = Profile(facts, searches: [new PeopleSearchLogView(Guid.NewGuid(), "Ann <b>", "Supplier check for the bid", 1, Now)],
            gaps: ["Birth year unknown: two people with this name can't be told apart by age."]);
        var html = DueDiligenceReport.Html(profile, "grant", Now);

        html.Should().NotContain("<script>x</script>").And.Contain("&lt;script&gt;");
        html.Should().Contain("11-12-26 12:00").And.Contain("Supplier check for the bid").And.Contain("Ann &lt;b&gt;");
        html.Should().Contain("On a sanctions list").And.Contain("A2").And.Contain("completely reliable source");
        html.Should().Contain("Birth year unknown");
        html.Should().NotContain("<script", "a report never carries script");
    }

    [Fact]
    public void FollowTheMoney_ExportsAPersonWithLinks_AndImportReadsThemBackWithoutSensitiveFields()
    {
        var rows = new[]
        {
            Row(PeopleSourceNames.Wikidata, "employed_by", objectName: "Acme Ltd", objectKind: IntelEntityKinds.Organisation),
            Row(PeopleSourceNames.Sanctions, "listed_on", "UKRAINE-EO13660", "OFAC"),
        };
        var facts = PersonProfiles.Facts(rows, People, new HashSet<Guid>());
        var lines = FollowTheMoney.Export(Profile(facts, chains: [new OwnershipChain(["Acme Ltd", "Acme Holdings"])]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();

        lines.Select(l => l["schema"]!.GetValue<string>()).Should().Contain(["Person", "Organization", "Employment", "Sanction", "Ownership"]);
        var person = lines.First(l => l["schema"]!.GetValue<string>() == "Person");
        person["properties"]!["name"]![0]!.GetValue<string>().Should().Be("Ann Example");
        person["properties"]!["birthDate"]![0]!.GetValue<string>().Should().Be("1962");

        var file = """
            {"id":"p1","schema":"Person","properties":{"name":["Ivan Petrov"],"birthDate":["1970-05-01"],"religion":["x"],"phone":["+1 555"],"address":["1 Main St"],"nationality":["ru"]}}
            {"id":"p2","schema":"Person","properties":{"name":["Young Person"],"birthDate":["2015-01-01"]}}
            {"id":"c1","schema":"Company","properties":{"name":["Northwind LLC"]}}
            {"id":"l1","schema":"Directorship","properties":{"director":["p1"],"organization":["c1"],"startDate":["2019"]}}
            {"id":"l2","schema":"Family","properties":{"person":["p1"],"relative":["p2"]}}
            {"id":"s1","schema":"Sanction","properties":{"entity":["p1"],"authority":["EU"],"program":["RUS"]}}
            not json
            {"id":"x1","schema":"Vessel","properties":{"name":["Ocean"]}}
            """;
        var batch = FollowTheMoney.Parse(file, 2026);
        batch.Entities.Select(e => e.Name).Should().BeEquivalentTo(["Ivan Petrov", "Northwind LLC", "EU"]);
        var ivan = batch.Entities.Single(e => e.Name == "Ivan Petrov");
        ivan.Attributes.Should().BeEquivalentTo(new Dictionary<string, string> { ["born"] = "1970", ["country"] = "RU" });
        ivan.IdentityKey.Should().Be("ftm:p1", "an import never merges with other records by name alone");
        batch.Facts.Select(f => f.Relation).Should().BeEquivalentTo(["director_of", "listed_on"], "the link to an under-18 is dropped with them");
        batch.Skipped.Should().Be(3, "the bad line, the vessel and the link to the under-18");
        batch.Notes.Should().Contain(n => n.Contains("address") && n.Contains("phone") && n.Contains("religion"));
        batch.Notes.Should().Contain("1 under-18s left out.");

        FluentActions.Invoking(() => FollowTheMoney.Parse(new string('x', FollowTheMoney.MaxImportBytes + 1), 2026)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void SourceGrades_GradeTheNewSources()
    {
        SourceGrades.Reliability(PeopleSourceNames.FbiWanted).Should().Be('A');
        SourceGrades.Reliability(PeopleSourceNames.UkParliament).Should().Be('A');
        SourceGrades.Reliability(PeopleSourceNames.UsCongress).Should().Be('B');
        SourceGrades.Reliability(PeopleSourceNames.OffshoreLeaks).Should().Be('B');
        SourceGrades.Reliability(PeopleSourceNames.OpenAlex).Should().Be('B');
        SourceGrades.Reliability(FollowTheMoney.ImportSource).Should().Be('F');
        SourceGrades.Reliability("Sanctions lists").Should().Be('A', "existing grades are unchanged");
    }

    private static PersonProfile Profile(IReadOnlyList<ProfileFact> facts, IReadOnlyList<IntelNoteView>? notes = null,
        IReadOnlyList<PeopleSearchLogView>? searches = null, IReadOnlyList<string>? gaps = null, IReadOnlyList<OwnershipChain>? chains = null)
    {
        var person = new IntelEntityView(Person, IntelEntityKinds.Person, "Ann Example", null, new Dictionary<string, string> { ["born"] = "1962" });
        return new PersonProfile(person, [person], facts, [], [], [], gaps ?? [], [], chains ?? [], notes ?? [], [], searches ?? [], Now);
    }

    // ---- The service on a real graph ----

    [Fact]
    public async Task Profile_MergesRecordsJudgedTheSame_IsOwnerOnly_AndCarriesCorrections()
    {
        var factory = await FactoryAsync();
        var graph = new IntelGraphService(factory, new FixedTime(Now));
        var wiki = await graph.RecordAsync("ann", new IntelReadInput(PeopleSourceNames.Wikidata, "https://www.wikidata.org/wiki/Q1", "w", Now),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Ann Example", "Q1", new Dictionary<string, string> { ["born"] = "1962" }, "wikidata:Q1"),
             new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd")],
            [new IntelFactInput("p", "employed_by", "o"), new IntelFactInput("p", "role", Value: "Engineer")]);
        var sanctions = await graph.RecordAsync("ann", new IntelReadInput(PeopleSourceNames.Sanctions, null, "s", Now),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Ann Example", "OFAC-1", new Dictionary<string, string> { ["born"] = "1963" }, "sanctions:OFAC-1"),
             new IntelEntityInput("l", IntelEntityKinds.List, "OFAC")],
            [new IntelFactInput("p", "listed_on", "l", "SDN")]);
        var colleague = await graph.RecordAsync("ann", new IntelReadInput("SEC EDGAR", null, "e", Now),
            [new IntelEntityInput("b", IntelEntityKinds.Person, "Bob Other", null, null, "sec:bob"), new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd")],
            [new IntelFactInput("b", "connected_to", "o", "Director")]);
        await graph.RecordAsync("ann", new IntelReadInput("GLEIF", null, "g", Now),
            [new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd"), new IntelEntityInput("h", IntelEntityKinds.Organisation, "Acme Holdings")],
            [new IntelFactInput("o", "owned_by", "h")]);
        await graph.DecideAsync("ann", wiki.Entities["p"], sanctions.Entities["p"], true, ["same birth decade"]);

        var service = Service(factory, graph, "They work at Acme [2].");
        var profile = await service.ProfileAsync("ann", wiki.Entities["p"]);
        profile.Should().NotBeNull();
        profile!.SamePerson.Should().HaveCount(2);
        profile.Sanctioned.Should().BeTrue();
        profile.Facts.Select(f => f.Text).Should().Contain(["Listed on OFAC (SDN)", "Worked for Acme Ltd", "Engineer"]);
        profile.Conflicts.Should().ContainSingle().Which.Field.Should().Be("Birth year");
        profile.Pivots.Should().ContainSingle().Which.Other.Name.Should().Be("Bob Other");
        profile.Chains.Should().ContainSingle().Which.Names.Should().Equal("Acme Ltd", "Acme Holdings");
        (await service.ProfileAsync("someone-else", wiki.Entities["p"])).Should().BeNull("a graph is its owner's alone");

        var path = await service.PathAsync("ann", sanctions.Entities["p"], colleague.Entities["b"]);
        path!.Steps.Select(s => s.Relation).Should().Equal(PersonProfiles.SamePersonRelation, "employed_by", "connected_to");
        (await service.PathAsync("someone-else", sanctions.Entities["p"], colleague.Entities["b"])).Should().BeNull();

        var engineer = profile.Facts.Single(f => f.Text == "Engineer");
        await service.AddNoteAsync("ann", wiki.Entities["p"], "Retired in 2020", engineer.FactId);
        await service.AddNoteAsync("ann", wiki.Entities["p"], "Met at the conference");
        await FluentActions.Awaiting(() => service.AddNoteAsync("someone-else", wiki.Entities["p"], "x")).Should().ThrowAsync<InvalidOperationException>();
        profile = (await service.ProfileAsync("ann", wiki.Entities["p"]))!;
        profile.Facts.Single(f => f.Text == "Engineer").Disputed.Should().BeTrue();
        profile.Notes.Should().HaveCount(2);

        var answer = await service.AskAsync("ann", wiki.Entities["p"], "Where do they work?");
        answer.FromEvidence.Should().BeTrue();
        answer.Cited.Should().Equal(2);

        var report = await service.ReportAsync("ann", wiki.Entities["p"]);
        report.Should().Contain("Retired in 2020").And.Contain("Acme Holdings").And.Contain("Ann Example");
    }

    [Fact]
    public async Task Import_RecordsTheFileAsOneRead_InTheImportersGraphOnly()
    {
        var factory = await FactoryAsync();
        var graph = new IntelGraphService(factory, new FixedTime(Now));
        var service = Service(factory, graph, "");
        var result = await service.ImportFollowTheMoneyAsync("ann", """
            {"id":"p1","schema":"Person","properties":{"name":["Ivan Petrov"]}}
            {"id":"c1","schema":"Company","properties":{"name":["Northwind LLC"]}}
            {"id":"l1","schema":"Ownership","properties":{"owner":["p1"],"asset":["c1"]}}
            """);
        result.Entities.Should().Be(2);
        result.Links.Should().Be(1);

        await using var db = await factory.CreateDbContextAsync();
        (await db.IntelReads.CountAsync(r => r.CreatedBy == "ann" && r.Source == FollowTheMoney.ImportSource)).Should().Be(1);
        (await db.IntelEntities.CountAsync(e => e.CreatedBy != "ann")).Should().Be(0);
        (await db.IntelFacts.SingleAsync()).Relation.Should().Be("owned_by");
    }

    [Fact]
    public async Task Ask_SaysSoWhenNoModelIsReachable()
    {
        var factory = await FactoryAsync();
        var graph = new IntelGraphService(factory, new FixedTime(Now));
        var read = await graph.RecordAsync("ann", new IntelReadInput(PeopleSourceNames.Wikidata, null, "w", Now),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Ann Example")], [new IntelFactInput("p", "role", Value: "Engineer")]);
        var service = Service(factory, graph, null);
        var answer = await service.AskAsync("ann", read.Entities["p"], "What do they do?");
        answer.FromEvidence.Should().BeFalse();
        answer.Note.Should().Contain("No AI model is reachable");
        await FluentActions.Awaiting(() => service.AskAsync("ann", read.Entities["p"], new string('x', 501))).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Retention_KeepsAnOldRecordThatCarriesYourNote()
    {
        var factory = await FactoryAsync();
        var graph = new IntelGraphService(factory, new FixedTime(Now));
        var old = Now.AddDays(-PeopleSafeguards.RetentionDays - 5);
        var noted = await graph.RecordAsync("ann", new IntelReadInput(PeopleSourceNames.Wikidata, null, "a", old),
            [new IntelEntityInput("a", IntelEntityKinds.Person, "Noted Person", IdentityKey: "wikidata:Q1")], [new IntelFactInput("a", "role", Value: "Mayor")]);
        await graph.RecordAsync("ann", new IntelReadInput(PeopleSourceNames.Wikidata, null, "b", old),
            [new IntelEntityInput("b", IntelEntityKinds.Person, "Forgotten Person", IdentityKey: "wikidata:Q2")], [new IntelFactInput("b", "role", Value: "Senator")]);
        await Service(factory, graph, null).AddNoteAsync("ann", noted.Entities["a"], "Keep this one");

        (await new PeopleRetentionService(factory, new FixedTime(Now), NullLogger<PeopleRetentionService>.Instance).RunAsync()).Should().Be(1);

        await using var db = await factory.CreateDbContextAsync();
        (await db.IntelEntities.Select(e => e.Name).ToListAsync()).Should().Equal("Noted Person");
    }

    private PersonProfileService Service(IDbContextFactory<ApplicationDbContext> factory, IIntelGraphService graph, string? modelAnswer)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOllamaService>(new Model(modelAnswer));
        return new PersonProfileService(factory, graph, new NoPeople(), services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ContentStudioOptions { Model = "test" }), new FixedTime(Now), NullLogger<PersonProfileService>.Instance);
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

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoPeople : IPeopleSearchService
    {
        public Task<PeopleSearchResult> SearchAsync(PeopleSearchRequest request, string owner, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PeopleSearchLogView>> HistoryAsync(string owner, int limit = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PeopleAccountsResult> CheckAccountsAsync(string owner, Guid searchId, string username, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PeopleHoldings> HoldingsAsync(string owner, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> RecentPurposesAsync(string owner, int limit = 6, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // null = no model reachable.
    private sealed class Model(string? answer) : IOllamaService
    {
        public Task<OllamaChatResponse> ChatAsync(string model, IReadOnlyList<OllamaChatMessage> messages, IReadOnlyList<OllamaToolDefinition>? tools = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
            answer is null ? throw new ServerAiUnavailableException("Profiles", "try later") : Task.FromResult(answer);

        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
