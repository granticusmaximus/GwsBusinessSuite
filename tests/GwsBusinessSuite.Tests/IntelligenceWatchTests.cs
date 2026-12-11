using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

// Tripwires (G4), standing questions (G3) and the night shift's morning brief (G5), 11-12-26.
public sealed class IntelligenceWatchTests : IAsyncDisposable
{
    private const string Grant = "grant";
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ManualTime _time = new(Now);
    private readonly IntelAlertNotifier _notifier = new();

    // ---- Paths ----

    [Fact]
    public void Paths_ShouldFindTheShortestChainEitherWay_WithinTheHopLimit()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var edges = IntelPaths.Adjacency([
            new IntelEdge(Guid.NewGuid(), b, "officer_of", a),
            new IntelEdge(Guid.NewGuid(), b, "director_of", c),
            new IntelEdge(Guid.NewGuid(), c, "owns", d)
        ]);

        var two = IntelPaths.Reach(edges, a, 2);
        IntelPaths.PathTo(two, c)!.Select(e => e.Relation).Should().Equal("officer_of", "director_of");
        IntelPaths.PathTo(two, d).Should().BeNull("d is three links from a");
        IntelPaths.PathTo(IntelPaths.Reach(edges, a, 3), d)!.Should().HaveCount(3);
        IntelPaths.PathTo(two, a)!.Should().BeEmpty();
        IntelPaths.Nearest(two, d, b)!.Should().ContainSingle();
    }

    // ---- Tripwires ----

    [Fact]
    public async Task Tripwire_ShouldExplainTheChain_WhenANewFactTouchesSomethingLinkedToAWatch()
    {
        var (graph, watches) = await ServicesAsync();
        var people = await graph.RecordAsync(Grant, Read("Senate LDA"),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "John Doe", IdentityKey: "lda:1"), new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd")],
            [new IntelFactInput("p", "officer_of", "o")]);
        var pushed = new List<IntelAlertView>();
        _notifier.OnAlert += (_, alert) => pushed.Add(alert);

        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Entity, people.Entities["p"], Hops: 1));
        await graph.RecordAsync(Grant, Read("Sanctions lists"),
            [new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd"), new IntelEntityInput("l", IntelEntityKinds.List, "OFAC SDN")],
            [new IntelFactInput("o", "listed_on", "l")]);

        var alert = (await watches.AlertsAsync(Grant, unreadOnly: true)).Should().ContainSingle().Subject;
        alert.Title.Should().Be("Acme Ltd listed on OFAC SDN");
        alert.Explanation.Should().Be("Watching John Doe (1 link away): John Doe officer of Acme Ltd → Acme Ltd listed on OFAC SDN");
        alert.Path.Should().HaveCount(2);
        alert.Grade.Should().Be("A2");
        alert.Source.Should().Be("Sanctions lists");
        pushed.Should().ContainSingle(a => a.Id == alert.Id);
    }

    [Fact]
    public async Task Tripwire_ShouldNotFireAgain_WhenTheSameStatementIsRecordedAgain()
    {
        var (graph, watches) = await ServicesAsync();
        var first = await RecordListingAsync(graph, Grant);
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Entity, first.Entities["o"], Hops: 0));
        await watches.MarkAllReadAsync(Grant);

        await RecordListingAsync(graph, Grant);
        await RecordListingAsync(graph, Grant);

        (await watches.AlertsAsync(Grant)).Should().ContainSingle("only the first sighting is news");
    }

    [Fact]
    public async Task Tripwire_ShouldStayInsideTheOwnersGraph()
    {
        var (graph, watches) = await ServicesAsync();
        var mine = await graph.RecordAsync(Grant, Read("GLEIF"), [new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd")], []);
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Entity, mine.Entities["o"], Hops: 2));
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Text, Text: "Acme"));

        await RecordListingAsync(graph, "someone-else");

        (await watches.AlertsAsync(Grant)).Should().BeEmpty();
        (await watches.AlertsAsync("someone-else")).Should().BeEmpty();
        var act = () => watches.AddWatchAsync("someone-else", new IntelWatchInput(IntelWatchKinds.Entity, mine.Entities["o"]));
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task TextWatch_ShouldMatchWholeWords_AndHonourTheRelationFilter()
    {
        var (graph, watches) = await ServicesAsync();
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Text, Text: "acme"));
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Text, Text: "Acme", Relation: "role"));

        await graph.RecordAsync(Grant, Read("Wikidata"),
            [new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acmeville Council"), new IntelEntityInput("q", IntelEntityKinds.Organisation, "ACME Ltd.")],
            [new IntelFactInput("o", "described_as", Value: "a town"), new IntelFactInput("q", "described_as", Value: "a company")]);

        var alert = (await watches.AlertsAsync(Grant)).Should().ContainSingle().Subject;
        alert.Title.Should().Be("ACME Ltd. described as a company");
        alert.Explanation.Should().StartWith("Mentions “acme”");
        IntelWatchService.Mentions("Acmeville", "acme").Should().BeFalse();
    }

    [Fact]
    public async Task AddingAWatch_ShouldKeepWhatTheGraphAlreadyHolds_AsReadEvidence_WithoutPushing()
    {
        var (graph, watches) = await ServicesAsync();
        var recorded = await RecordListingAsync(graph, Grant);
        var pushed = 0;
        _notifier.OnAlert += (_, _) => pushed++;

        var watch = await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Entity, recorded.Entities["l"], Hops: 1));

        watch.AlertCount.Should().Be(1);
        (await watches.AlertsAsync(Grant)).Should().ContainSingle().Which.IsRead.Should().BeTrue();
        pushed.Should().Be(0);
    }

    [Fact]
    public async Task SamePersonDecisions_ShouldCarryATripwireAcrossSources()
    {
        var (graph, watches) = await ServicesAsync();
        var wiki = await graph.RecordAsync(Grant, Read("Wikidata"), [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Roe", IdentityKey: "wikidata:Q1")], []);
        var lda = await graph.RecordAsync(Grant, Read("Senate LDA"), [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Roe", IdentityKey: "lda:9")], []);
        await graph.DecideAsync(Grant, wiki.Entities["p"], lda.Entities["p"], true, ["You confirmed"]);
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Entity, wiki.Entities["p"], Hops: 1));

        await graph.RecordAsync(Grant, Read("Senate LDA"),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Roe", IdentityKey: "lda:9"), new IntelEntityInput("o", IntelEntityKinds.Organisation, "Foreign Client SA")],
            [new IntelFactInput("p", "lobbies_for", "o")]);

        (await watches.AlertsAsync(Grant)).Should().ContainSingle().Which.Explanation.Should().Contain("Jane Roe same person as Jane Roe");
    }

    // ---- Standing questions ----

    [Fact]
    public async Task Requirement_ShouldCollectItsIndicatorsCatches_AsEvidence_AndTakeTheOwnersAssessment()
    {
        var (graph, watches) = await ServicesAsync();
        var question = await watches.AddRequirementAsync(Grant, "Is anyone preparing to target gwsapp.net?");
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Text, Text: "gwsapp.net", RequirementId: question));

        await graph.RecordAsync(Grant, Read("WhatsMyName"),
            [new IntelEntityInput("d", IntelEntityKinds.Domain, "gwsapp-net.example"), new IntelEntityInput("t", IntelEntityKinds.Domain, "gwsapp.net")],
            [new IntelFactInput("d", "looks_like", "t", Confidence: 0.5)]);
        await watches.AssessAsync(Grant, question, 0.7, "One lookalike so far", IntelRequirementStatus.Open);

        var view = (await watches.RequirementsAsync(Grant)).Should().ContainSingle().Subject;
        view.EvidenceCount.Should().Be(1);
        view.UnreadCount.Should().Be(1);
        view.Indicators.Should().ContainSingle();
        Likelihood.Describe(view.Likelihood!.Value).Should().Be("Likely (55–80%)");
        (await watches.AlertsAsync(Grant, question)).Should().ContainSingle().Which.Grade.Should().Be("D3");

        var other = () => watches.AssessAsync("someone-else", question, 0.1, null, IntelRequirementStatus.Closed);
        await other.Should().ThrowAsync<InvalidOperationException>();

        await watches.DeleteRequirementAsync(Grant, question);
        (await watches.WatchesAsync(Grant)).Should().BeEmpty();
        (await watches.AlertsAsync(Grant)).Should().BeEmpty();
    }

    [Fact]
    public async Task Requirement_ShouldWantAWholeQuestion() =>
        await ((Func<Task>)(async () => await (await ServicesAsync()).Watches.AddRequirementAsync(Grant, "acme?")))
            .Should().ThrowAsync<ArgumentException>();

    // ---- Grades ----

    [Theory]
    [InlineData("Sanctions lists", 1.0, 2, "A1")]
    [InlineData("Wikidata", 0.9, 1, "C2")]
    [InlineData("WhatsMyName", 0.5, 1, "D3")]
    [InlineData("somewhere new", 0.1, 1, "F5")]
    public void SourceGrades_ShouldUseTheAdmiraltyScale(string source, double confidence, int sources, string grade) =>
        SourceGrades.Grade(source, confidence, sources).Should().Be(grade);

    [Fact]
    public void SourceGrades_ShouldExplainAGradeInWords() =>
        SourceGrades.Explain("C2").Should().Be("fairly reliable source, probably true");

    // ---- Night shift ----

    [Fact]
    public async Task Brief_ShouldTakeTheModelsBlufAndBody_AtBackgroundPriority()
    {
        var (graph, watches) = await ServicesAsync();
        await SetUpQuestionWithEvidenceAsync(graph, watches);
        var model = new FakeModel("BLUF: Acme Ltd was sanctioned overnight.\nQ1: Is Acme a risk?\nAssessment: Likely.");
        var briefs = Briefs(watches, model);

        var brief = await briefs.WriteAsync(Grant, background: true);

        brief.Status.Should().Be("written");
        brief.Bluf.Should().Be("Acme Ltd was sanctioned overnight.");
        brief.Body.Should().StartWith("Q1: Is Acme a risk?").And.NotContain("BLUF");
        brief.AlertCount.Should().Be(1);
        model.Prompts.Should().ContainSingle().Which.Should().Contain("Q1: Is Acme a risk?").And.Contain("[A2]").And.Contain("Acme Ltd listed on OFAC SDN");
        model.Background.Should().BeTrue();
    }

    [Fact]
    public async Task Brief_ShouldBeWrittenFromTheEvidenceAlone_WhenNoModelAnswers()
    {
        var (graph, watches) = await ServicesAsync();
        await SetUpQuestionWithEvidenceAsync(graph, watches);
        var briefs = Briefs(watches, new FakeModel(fail: true));

        var brief = await briefs.WriteAsync(Grant);

        brief.Status.Should().Be("plain");
        brief.Bluf.Should().StartWith("1 new item of evidence since").And.EndWith("most on \"Is Acme a risk?\".");
        brief.Body.Should().StartWith("Written without SentinelGPT").And.Contain("Acme Ltd listed on OFAC SDN");
    }

    [Fact]
    public async Task Brief_ShouldNotWakeAModel_WhenThereIsNothingToWeigh()
    {
        var (_, watches) = await ServicesAsync();
        var model = new FakeModel("BLUF: should not be asked");

        var brief = await Briefs(watches, model).WriteAsync(Grant);

        model.Prompts.Should().BeEmpty();
        brief.Bluf.Should().StartWith("Nothing new touched your standing questions or watches");
    }

    [Fact]
    public async Task NightShift_ShouldWriteOneBriefAPersonADay_OnlyAfterSixInTheMorning()
    {
        var (graph, watches) = await ServicesAsync();
        await SetUpQuestionWithEvidenceAsync(graph, watches);
        var briefs = Briefs(watches, new FakeModel("BLUF: Quiet night."));
        var told = new List<string>();
        _notifier.OnBrief += (owner, _) => told.Add(owner);

        _time.Set(new DateTimeOffset(2026, 12, 11, 5, 30, 0, TimeSpan.Zero));
        (await briefs.RunNightShiftAsync()).Should().Be(0);

        _time.Set(new DateTimeOffset(2026, 12, 11, 6, 15, 0, TimeSpan.Zero));
        (await briefs.RunNightShiftAsync()).Should().Be(1);
        (await briefs.RunNightShiftAsync()).Should().Be(0, "today's brief is written");
        told.Should().Equal(Grant);
        (await briefs.ListAsync(Grant)).Should().ContainSingle().Which.Day.Should().Be("2026-12-11");
        (await briefs.ListAsync("someone-else")).Should().BeEmpty();
    }

    [Fact]
    public void Composer_ShouldTakeTheFirstSentence_WhenTheModelForgetsTheBlufLine()
    {
        var input = new IntelBriefInput(Now.AddDays(-1), Now, [], [], 0, 0);
        IntelBriefComposer.FromModel("Two new lookalike domains appeared. Both are parked.", input).Bluf
            .Should().Be("Two new lookalike domains appeared.");
    }

    // ---- Wiring ----

    [Fact]
    public void Alerts_ShouldReachTheBellAndWebPush_AndTheTabStaysAdminOnly()
    {
        NotificationInboxItems.AllKinds.Should().Contain("intel");
        NotificationInboxItems.KindLabel("intel").Should().Be("Intelligence");
        var page = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/ThreatIntelligence.razor")));
        page.Should().Contain("@attribute [Authorize(Policy = \"AdminOnly\")]").And.Contain("<ThreatWatchPanel />");
    }

    // ---- Helpers ----

    private async Task SetUpQuestionWithEvidenceAsync(IntelGraphService graph, IntelWatchService watches)
    {
        var org = await graph.RecordAsync(Grant, Read("GLEIF"), [new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd")], []);
        var question = await watches.AddRequirementAsync(Grant, "Is Acme a risk?");
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Entity, org.Entities["o"], Hops: 0, RequirementId: question));
        _time.Advance(TimeSpan.FromMinutes(5));
        await RecordListingAsync(graph, Grant);
    }

    private static Task<IntelRecorded> RecordListingAsync(IntelGraphService graph, string owner) =>
        graph.RecordAsync(owner, Read("Sanctions lists"),
            [new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd"), new IntelEntityInput("l", IntelEntityKinds.List, "OFAC SDN")],
            [new IntelFactInput("o", "listed_on", "l")]);

    private static IntelReadInput Read(string source) => new(source, "https://example.org/" + Uri.EscapeDataString(source), source + Guid.NewGuid(), Now);

    private async Task<(IntelGraphService Graph, IntelWatchService Watches)> ServicesAsync()
    {
        var factory = await FactoryAsync();
        var watches = new IntelWatchService(factory, _time, _notifier);
        return (new IntelGraphService(factory, _time, watches), watches);
    }

    private IntelBriefService Briefs(IntelWatchService watches, FakeModel model)
    {
        var scheduler = new OllamaWorkloadScheduler(_time);
        var services = new ServiceCollection().AddSingleton<IOllamaService>(model).BuildServiceProvider();
        return new IntelBriefService(new Factory(_connection), watches, services.GetRequiredService<IServiceScopeFactory>(), scheduler,
            Options.Create(new ContentStudioOptions()), _time, NullLogger<IntelBriefService>.Instance, _notifier);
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
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by) => _now += by;
        public void Set(DateTimeOffset at) => _now = at;
    }

    private sealed class FakeModel(string answer = "", bool fail = false) : IOllamaService
    {
        public List<string> Prompts { get; } = [];
        public bool Background { get; private set; }

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            Prompts.Add(userPrompt);
            Background = OllamaWorkloadScheduler.AmbientIsBackground;
            return fail ? throw new ServerAiUnavailableException("The morning brief", "Wait for the AI droplet.") : Task.FromResult(answer);
        }

        public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
