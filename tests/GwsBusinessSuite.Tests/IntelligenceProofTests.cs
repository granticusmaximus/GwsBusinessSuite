using System.Text.Json;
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

// The proof log and time travel (G7) and the forecast ledger (G6), 11-12-26.
public sealed class IntelligenceProofTests : IAsyncDisposable
{
    private const string Grant = "grant";
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ManualTime _time = new(Now);

    // ---- Proof log ----

    [Fact]
    public async Task Ledger_ShouldChainEachEntryToTheOneBefore_AndVerify()
    {
        var ledger = await LedgerAsync();
        var first = await ledger.AppendAsync(Grant, IntelLedgerKinds.Search, "People search: Jane Roe", "{\"q\":1}");
        _time.Advance(TimeSpan.FromSeconds(1));
        var second = await ledger.AppendAsync(Grant, IntelLedgerKinds.Read, "Read Wikidata", "raw bytes");

        first.Seq.Should().Be(1);
        first.PreviousHash.Should().Be(IntelLedgerChain.Genesis);
        second.PreviousHash.Should().Be(first.Hash);
        second.PayloadSha256.Should().Be(IntelLedgerChain.Sha256("raw bytes"));
        var check = await ledger.VerifyAsync(Grant);
        check.Intact.Should().BeTrue();
        check.Entries.Should().Be(2);
        check.LastHash.Should().Be(second.Hash);
        (await ledger.AppendAsync("someone-else", IntelLedgerKinds.Search, "theirs", "x")).Seq.Should().Be(1, "each person has their own chain");
    }

    // 12-12-26 (Grant): individual entries can be deleted. The entry goes; a receipt keeps the chain whole.
    [Fact]
    public async Task Ledger_ShouldDeleteAnEntry_LeaveAReceipt_AndStillVerify()
    {
        var ledger = await LedgerAsync();
        for (var i = 1; i <= 4; i++) await ledger.AppendAsync(Grant, IntelLedgerKinds.Search, $"People search {i}", $"payload {i}");
        var second = (await ledger.ListAsync(Grant)).Single(e => e.Seq == 2);

        (await ledger.DeleteAsync(Grant, 2)).Should().BeTrue();

        var entries = await ledger.ListAsync(Grant);
        entries.Should().NotContain(e => e.Summary == "People search 2");
        var receipt = entries.First();
        (receipt.Seq, receipt.Kind, receipt.Summary).Should().Be((5L, IntelLedgerKinds.Deletion, "Deleted entry #2 (search)"));
        receipt.SubjectRef.Should().Be(IntelLedgerChain.DeletionRef(2, second.Hash));
        var check = await ledger.VerifyAsync(Grant);
        (check.Intact, check.Entries, check.Deleted).Should().Be((true, 4, 1));

        // The newest entry too, and then entries carry on numbering after the receipts.
        (await ledger.DeleteAsync(Grant, 5)).Should().BeFalse("a receipt can't be deleted");
        (await ledger.DeleteAsync(Grant, 4)).Should().BeTrue();
        (await ledger.DeleteAsync(Grant, 4)).Should().BeFalse("it's already gone");
        (await ledger.DeleteAsync("someone-else", 1)).Should().BeFalse("only the owner's own entries");
        (await ledger.AppendAsync(Grant, IntelLedgerKinds.Read, "Read after", "x")).Seq.Should().Be(7);
        (await ledger.VerifyAsync(Grant)).Should().Match<IntelLedgerVerification>(c => c.Intact && c.Deleted == 2 && c.Entries == 5);
        JsonDocument.Parse(await ledger.ExportAsync(Grant)).RootElement.GetProperty("deleted").GetInt32().Should().Be(2);

        // A row removed any other way, with no receipt, still breaks the chain.
        await using (var db = new Factory(_connection).CreateDbContext())
        {
            db.IntelLedgerEntries.Remove(await db.IntelLedgerEntries.SingleAsync(e => e.CreatedBy == Grant && e.Seq == 3));
            await db.SaveChangesAsync();
        }
        var broken = await ledger.VerifyAsync(Grant);
        (broken.Intact, broken.BrokenAt).Should().Be((false, 5L));
    }

    [Fact]
    public async Task Ledger_ShouldShowAChangedEntry_AndAMissingOne()
    {
        var ledger = await LedgerAsync();
        for (var i = 1; i <= 4; i++) await ledger.AppendAsync(Grant, IntelLedgerKinds.Assessment, $"Assessment {i}", $"payload {i}");

        await using (var db = new Factory(_connection).CreateDbContext())
        {
            var third = await db.IntelLedgerEntries.SingleAsync(e => e.CreatedBy == Grant && e.Seq == 3);
            third.Summary = "Assessment 3 (quietly edited)";
            await db.SaveChangesAsync();
        }
        var changed = await ledger.VerifyAsync(Grant);
        changed.Intact.Should().BeFalse();
        changed.BrokenAt.Should().Be(3);
        changed.Problem.Should().Contain("changed after it was written");

        await using (var db = new Factory(_connection).CreateDbContext())
        {
            db.IntelLedgerEntries.Remove(await db.IntelLedgerEntries.SingleAsync(e => e.CreatedBy == Grant && e.Seq == 2));
            await db.SaveChangesAsync();
        }
        (await ledger.VerifyAsync(Grant)).Problem.Should().Be("Entry 2 is missing (found 3 next).");
    }

    [Fact]
    public async Task Ledger_ShouldNotPassForSomeoneElsesChain()
    {
        var ledger = await LedgerAsync();
        await ledger.AppendAsync(Grant, IntelLedgerKinds.Search, "mine", "x");
        var entries = (await ledger.ListAsync(Grant)).Reverse().ToList();

        IntelLedgerChain.Verify(Grant, entries).Intact.Should().BeTrue();
        IntelLedgerChain.Verify("someone-else", entries).Intact.Should().BeFalse();
    }

    [Fact]
    public async Task Ledger_ShouldKeepOneUnbrokenChain_UnderParallelAppends()
    {
        var ledger = await LedgerAsync();
        await Task.WhenAll(Enumerable.Range(1, 20).Select(i => ledger.AppendAsync(Grant, IntelLedgerKinds.Alert, $"Alert {i}", $"{i}")));

        var check = await ledger.VerifyAsync(Grant);
        check.Intact.Should().BeTrue();
        check.Entries.Should().Be(20);
    }

    [Fact]
    public async Task Export_ShouldCarryWhatAnyoneNeedsToCheckItAgain()
    {
        var ledger = await LedgerAsync();
        await ledger.AppendAsync(Grant, IntelLedgerKinds.Brief, "Morning brief", "body", "brief-1");

        using var doc = JsonDocument.Parse(await ledger.ExportAsync(Grant));
        doc.RootElement.GetProperty("intact").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("howToCheck").GetString().Should().Contain("64 zeros");
        var e = doc.RootElement.GetProperty("entries")[0];
        // Recomputed from the exported fields alone, by the published rule.
        IntelLedgerChain.Sha256(string.Join('\n', Grant, e.GetProperty("seq").GetInt64(), e.GetProperty("kind").GetString(),
                e.GetProperty("atUnixMs").GetInt64(), e.GetProperty("subjectRef").GetString(), e.GetProperty("summary").GetString(),
                e.GetProperty("payloadSha256").GetString(), e.GetProperty("previousHash").GetString()))
            .Should().Be(e.GetProperty("hash").GetString());
    }

    [Fact]
    public async Task IntelligenceWork_ShouldAllGoInTheProofLog()
    {
        var factory = await FactoryAsync();
        var ledger = new IntelLedgerService(factory, _time);
        var watches = new IntelWatchService(factory, _time, null, ledger);
        var graph = new IntelGraphService(factory, _time, watches, null, ledger);
        var read = new IntelReadInput("Wikidata", "https://www.wikidata.org/", "the exact answer", Now);

        var a = await graph.RecordAsync(Grant, read, [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Roe", IdentityKey: "wikidata:Q1")], []);
        var b = await graph.RecordAsync(Grant, read with { Content = "another answer" },
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Roe", IdentityKey: "lda:9")], []);
        await graph.DecideAsync(Grant, a.Entities["p"], b.Entities["p"], true, ["Same birth year"]);
        var question = await watches.AddRequirementAsync(Grant, "Is Jane Roe lobbying for a foreign client?");
        await watches.AddWatchAsync(Grant, new IntelWatchInput(IntelWatchKinds.Entity, a.Entities["p"], RequirementId: question));
        await watches.AssessAsync(Grant, question, 0.3, null, IntelRequirementStatus.Open);

        var entries = (await ledger.ListAsync(Grant)).Reverse().ToList();
        entries.Select(e => e.Kind).Should().Equal("read", "read", "decision", "question", "watch", "assessment");
        entries[0].PayloadSha256.Should().Be(a.ContentSha256, "the read's entry vouches for exactly the bytes read");
        entries[2].Summary.Should().Be("Same person: Jane Roe and Jane Roe");
        entries[5].Summary.Should().Contain("Unlikely (20–45%)");
        (await ledger.VerifyAsync(Grant)).Intact.Should().BeTrue();
    }

    // ---- Forecasts ----

    [Fact]
    public async Task Forecasts_ShouldBeScored_WhenTheQuestionIsSettled()
    {
        var (watches, forecasts, model, ledger) = await ForecastServicesAsync("Probability: 30%\nWhy: Few signs so far.");
        var question = await watches.AddRequirementAsync(Grant, "Will Acme win the water contract?");
        var by = new DateOnly(2027, 1, 31);

        await forecasts.AddAsync(Grant, question, 0.7, by, "The council likes them");
        var (asked, note) = await forecasts.AskModelAsync(Grant, question, by);

        note.Should().BeNull();
        asked!.Probability.Should().Be(0.3);
        asked.Rationale.Should().Be("Few signs so far.");
        model.Prompts.Should().ContainSingle().Which.Should().NotContain("70").And.Contain("Will Acme win the water contract?");

        (await forecasts.ResolveAsync(Grant, question, happened: true)).Should().Be(2);
        var settled = await forecasts.ForecastsAsync(Grant, question);
        settled.Single(f => f.Forecaster == IntelForecasters.Owner).Brier.Should().BeApproximately(0.09, 1e-9);
        settled.Single(f => f.Forecaster == IntelForecasters.Model).Brier.Should().BeApproximately(0.49, 1e-9);

        var scores = await forecasts.ScoresAsync(Grant);
        scores.Single(s => s.Forecaster == IntelForecasters.Owner).Brier.Should().Be(0.09);
        scores.Single(s => s.Forecaster == IntelForecasters.Model).Calibration.Should().ContainSingle(c => c.From == 0.3 && c.Observed == 1);
        (await ledger.ListAsync(Grant)).Select(e => e.Kind).Should().Contain(["forecast", "resolution"]);
        (await forecasts.ResolveAsync(Grant, question, happened: false)).Should().Be(0, "nothing is left open");
    }

    [Fact]
    public async Task Forecasts_ShouldRefuseCertaintyThePastAndOtherPeoplesQuestions()
    {
        var (watches, forecasts, _, _) = await ForecastServicesAsync();
        var question = await watches.AddRequirementAsync(Grant, "Will Acme win the water contract?");

        await ((Func<Task>)(() => forecasts.AddAsync(Grant, question, 1, new DateOnly(2027, 1, 1), null))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(() => forecasts.AddAsync(Grant, question, 0.5, new DateOnly(2026, 12, 10), null))).Should().ThrowAsync<ArgumentException>();
        await ((Func<Task>)(() => forecasts.AddAsync("someone-else", question, 0.5, new DateOnly(2027, 1, 1), null))).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task AskingTheModel_ShouldRecordNothing_WhenItsAnswerHasNoProbability()
    {
        var (watches, forecasts, _, _) = await ForecastServicesAsync("I can't say.");
        var question = await watches.AddRequirementAsync(Grant, "Will Acme win the water contract?");

        var (forecast, note) = await forecasts.AskModelAsync(Grant, question, new DateOnly(2027, 1, 31));

        forecast.Should().BeNull();
        note.Should().Contain("no probability");
        (await forecasts.ForecastsAsync(Grant)).Should().BeEmpty();
    }

    [Fact]
    public async Task NightShift_ShouldAddTheModelsForecast_BesideEachOpenOneOfYours_Once()
    {
        var (watches, forecasts, model, _) = await ForecastServicesAsync("Probability: 40%\nWhy: Mixed.");
        var question = await watches.AddRequirementAsync(Grant, "Will Acme win the water contract?");
        await forecasts.AddAsync(Grant, question, 0.6, new DateOnly(2027, 1, 31), null);
        var briefs = new IntelBriefService(new Factory(_connection), watches, Scopes(model), new OllamaWorkloadScheduler(_time),
            Options.Create(new ContentStudioOptions()), _time, NullLogger<IntelBriefService>.Instance, null, null, forecasts);

        (await briefs.RunNightShiftAsync()).Should().Be(1);
        (await forecasts.MatchOpenForecastsAsync(Grant)).Should().Be(0, "it already has SentinelGPT's");

        (await forecasts.ForecastsAsync(Grant)).Should().ContainSingle(f => f.Forecaster == IntelForecasters.Model && f.Probability == 0.4);
        model.Background.Should().BeTrue();
    }

    [Theory]
    [InlineData("Probability: 42%\nWhy: Some signs.", 0.42, "Some signs.")]
    [InlineData("I'd put it at 0.35", 0.35, null)]
    [InlineData("Probability: 7 %", 0.07, null)]
    public void Composer_ShouldReadTheProbability(string answer, double expected, string? why)
    {
        var parsed = ForecastComposer.Parse(answer)!.Value;
        parsed.Probability.Should().BeApproximately(expected, 1e-9);
        parsed.Why.Should().Be(why);
    }

    [Theory]
    [InlineData("Probability: 100%")]
    [InlineData("No idea.")]
    [InlineData("")]
    public void Composer_ShouldRefuseAnswersWithoutAUsableProbability(string answer) =>
        ForecastComposer.Parse(answer).Should().BeNull();

    [Fact]
    public void Scoring_ShouldFollowBrierAndBinByTens()
    {
        ForecastScoring.Brier(0.5, true).Should().Be(0.25);
        ForecastScoring.Brier(0.9, false).Should().Be(0.81);
        ForecastScoring.MeanBrier([]).Should().BeNull();
        var bins = ForecastScoring.Calibration([(0.72, true), (0.78, false), (0.99, true)]);
        bins.Should().HaveCount(2);
        bins[0].Should().Be(new CalibrationBin(0.7, 0.8, 2, 0.75, 0.5));
        ForecastScoring.Judge(0.09).Should().Be("Sharp and well calibrated");
        ForecastScoring.Judge(0.3).Should().Be("Worse than always saying 50%");
    }

    [Fact]
    public void WatchTab_ShouldShowForecastsTimeTravelAndTheProofLog()
    {
        var panel = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/ThreatWatchPanel.razor")));
        panel.Should().Contain("<IntelForecasts ").And.Contain("<IntelForecastScores ").And.Contain("<IntelTimeTravel />").And.Contain("<IntelProofLog />");
    }

    // ---- Helpers ----

    private async Task<IntelLedgerService> LedgerAsync() => new(await FactoryAsync(), _time);

    private async Task<(IntelWatchService, IntelForecastService, FakeModel, IntelLedgerService)> ForecastServicesAsync(string answer = "")
    {
        var factory = await FactoryAsync();
        var ledger = new IntelLedgerService(factory, _time);
        var watches = new IntelWatchService(factory, _time, null, ledger);
        var model = new FakeModel(answer);
        var forecasts = new IntelForecastService(factory, watches, Scopes(model), new OllamaWorkloadScheduler(_time),
            Options.Create(new ContentStudioOptions()), _time, NullLogger<IntelForecastService>.Instance, ledger);
        return (watches, forecasts, model, ledger);
    }

    private static IServiceScopeFactory Scopes(FakeModel model) =>
        new ServiceCollection().AddSingleton<IOllamaService>(model).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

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
    }

    private sealed class FakeModel(string answer) : IOllamaService
    {
        public List<string> Prompts { get; } = [];
        public bool Background { get; private set; }

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            Prompts.Add(userPrompt);
            Background |= OllamaWorkloadScheduler.AmbientIsBackground;
            return Task.FromResult(answer);
        }

        public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
