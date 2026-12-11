using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Web;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;

namespace GwsBusinessSuite.Tests;

// World News headlines embedded on the Mac (30-10-26): only a Mac with the server's own embedding
// model gets any, the server stands aside while it keeps asking, and the vectors it sends back are
// checked, saved where still missing and grouped straight away.
public sealed class WorldNewsEmbedRelayTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gws-embed-relay", Guid.NewGuid().ToString("N"));

    [Fact]
    public void OnlyAMacWithTheServersModel_ShouldGetHeadlines_AndTheServerThenStandsAside()
    {
        var news = NewService();
        news.Store.AddArticles([Article("a1", "Flood in Izmir"), Article("a2", "Izmir flood rescue")]);

        var (model, jobs) = news.EmbedJobsForRelay(["llama3.2", "nomic-embed-text"], 64);
        model.Should().Be("embeddinggemma");
        jobs.Should().BeEmpty("its vectors couldn't be compared with the server's");
        news.EmbedRelayActive(DateTimeOffset.UtcNow).Should().BeFalse("so the server keeps embedding");

        (_, jobs) = news.EmbedJobsForRelay(["gemma4", "embeddinggemma:latest"], 64);
        jobs.Select(job => job.Id).Should().BeEquivalentTo(["a1", "a2"]);
        news.EmbedRelayActive(DateTimeOffset.UtcNow).Should().BeTrue();
        news.EmbedRelayActive(DateTimeOffset.UtcNow.AddMinutes(11)).Should().BeFalse("ten minutes without the Mac and the server embeds again");
    }

    [Fact]
    public void TheMacsVectors_ShouldBeChecked_AndGroupedStraightAway()
    {
        var news = NewService();
        news.Store.AddArticles([Article("a1", "Flood in Izmir"), Article("a2", "Izmir flood rescue")]);

        news.SaveRelayEmbeddings("nomic-embed-text", [("a1", [1f, 0f])]).Should().Contain("embeddinggemma");
        news.SaveRelayEmbeddings("embeddinggemma", [("a1", [1f, 0f]), ("a2", [1f, 0f, 0f])]).Should().Contain("2 numbers");
        news.Store.TopEvents(DateTimeOffset.UtcNow.AddDays(-1), 5).Should().BeEmpty("nothing was saved from a refused batch");

        news.SaveRelayEmbeddings("embeddinggemma", [("a1", [1f, 0f]), ("a2", [0.99f, 0.05f])]).Should().BeNull();

        news.Store.TopEvents(DateTimeOffset.UtcNow.AddDays(-1), 5).Should().ContainSingle()
            .Which.ArticleCount.Should().Be(2, "grouped as they arrived, not at the next read");
        news.Store.FillEmbeddings([("a1", [0f, 1f])]).Should().Be(0, "a grouped report keeps what it has");
    }

    // 05-11-26: with no model on the server, kinds had fallen back to keywords since 31-10-26.
    [Fact]
    public void TheKindsExamples_ShouldBeEmbeddedByTheMac_AlongsideHeadlines_UntilTheyHaveVectors()
    {
        var news = NewService();
        news.Store.AddArticles([Article("a1", "Flood in Izmir")]);
        news.KindExampleJobsForRelay(["llama3.2"]).Should().BeEmpty("only the server's embedding model can make comparable vectors");

        var kinds = news.KindExampleJobsForRelay(["embeddinggemma:latest"]);
        var examples = SituationKinds.Examples.Sum(pair => pair.Value.Length);
        kinds.Should().HaveCount(examples).And.OnlyContain(job => job.Id.StartsWith(WorldNewsService.KindJobPrefix));
        kinds.Select(job => job.Text).Should().Contain(SituationKinds.Examples.First().Value.First());

        // Half of them arrive with a headline; the headline is saved, the kinds wait for the rest.
        var half = kinds.Take(examples / 2).Select(job => (job.Id, new[] { 1f, 0f })).ToList();
        news.SaveRelayEmbeddings("embeddinggemma", [.. half, ("a1", [0f, 1f])]).Should().BeNull();
        news.KindExampleJobsForRelay(["embeddinggemma:latest"]).Should().HaveCount(examples, "they're still asked for until every one has a vector");
        news.Store.FillEmbeddings([("a1", [1f, 0f])]).Should().Be(0, "the headline's vector was saved");

        news.SaveRelayEmbeddings("embeddinggemma", kinds.Skip(examples / 2).Select(job => (job.Id, new[] { 0f, 1f })).ToList()).Should().BeNull();
        news.KindExampleJobsForRelay(["embeddinggemma:latest"]).Should().BeEmpty("kinds are classified by meaning again");
    }

    [Fact]
    public void WhenTheServersModelIsTheOnlySource_TheMacShouldGetNoWork_AndTheServerNeverStandsAside()
    {
        var news = NewService(new() { ["ServerAi:Mode"] = "Full", ["ServerAi:SingleSource"] = "true" });
        news.Store.AddArticles([Article("a1", "Flood in Izmir")]);
        news.Store.SetLastFetched("world-news:embed-relay", DateTimeOffset.UtcNow);

        news.EmbedJobsForRelay(["embeddinggemma:latest"], 64).Jobs.Should().BeEmpty();
        news.KindExampleJobsForRelay(["embeddinggemma:latest"]).Should().BeEmpty();
        news.SummaryJobsForRelay(5).Should().BeEmpty();
        news.EmbedRelayActive(DateTimeOffset.UtcNow).Should().BeFalse("a Mac that asked earlier doesn't make the server stand aside");
        news.RelayActive(DateTimeOffset.UtcNow).Should().BeFalse();
    }

    [Fact]
    public async Task EnglishPass_UsesMachineTranslationFirst_AndTheModelOnlyForWhatItCantDo()
    {
        var model = new EnglishAi();
        var machine = new FakeMachine();
        using var news = NewService(ollama: model, translator: machine);
        news.Store.AddArticles([
            Article("es", "Inundaciones en Madrid") with { Language = "Spanish" },
            Article("th", "น้ำท่วมกรุงเทพ") with { Language = "Thai" }]);

        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeTrue();
        model.HeadlineCalls.Should().Be(0, "the machine translator did what it could; the model wasn't needed this pass");
        news.Store.RecentReports(DateTimeOffset.UtcNow.AddDays(-1)).Single(r => r.Id == "es").DisplayTitle.Should().Be("Floods in Madrid");

        // Next pass: only the Thai report is left, which the translator doesn't have, so the model does it.
        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeTrue();
        model.HeadlineCalls.Should().Be(1);
        news.Store.RecentReports(DateTimeOffset.UtcNow.AddDays(-1)).Single(r => r.Id == "th").IsReadable.Should().BeTrue();

        machine.Down = true;
        news.Store.AddArticles([Article("es2", "Lluvia en Sevilla") with { Language = "Spanish" }]);
        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeTrue("a translator that's down falls back to the model");
        model.HeadlineCalls.Should().Be(2);
    }

    // 10-12-26: the queue's top was always languages the translator lacked, so every machine batch came
    // back empty and fell to the model (331 headlines a day of 27,000). It is asked only for its languages.
    [Fact]
    public async Task EnglishPass_ShouldGiveTheMachineOnlyItsLanguages_EvenBehindManyItLacks()
    {
        var model = new EnglishAi();
        var machine = new FakeMachine();
        using var news = NewService(ollama: model, translator: machine);
        var now = DateTimeOffset.UtcNow;
        news.Store.AddArticles([
            .. Enumerable.Range(0, 120).Select(i => Article($"th-{i}", $"ข่าว {i}") with { Language = "Thai", SeenAt = now.AddMinutes(-i) }),
            Article("es", "Inundaciones en Madrid") with { Language = "Spanish", SeenAt = now.AddHours(-3) }]);

        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeTrue();

        model.HeadlineCalls.Should().Be(0, "the machine had Spanish to do, however far down the queue it was");
        news.Store.RecentReports(now.AddDays(-1), limit: 200).Single(r => r.Id == "es").DisplayTitle.Should().Be("Floods in Madrid");
        news.EnglishStatus.Should().Contain("machine translation");
    }

    [Fact]
    public async Task TheEvidenceEngine_PlansSearchesReadsSourcesAndCapsItsConfidence()
    {
        var web = new FakeWeb();
        var model = new EvidenceAi();
        var services = new ServiceCollection();
        services.AddSingleton<IOllamaService>(model);
        services.AddSingleton<IOllamaWebSearchService>(web);
        using var news = new WorldNewsService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["WorldNews:DatabasePath"] = Path.Combine(_folder, "worldnews.db") }).Build(),
            Options.Create(new ContentStudioOptions()), new PlainHttp(), services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorldNewsService>.Instance);
        await news.WarmUp.WaitAsync(TimeSpan.FromSeconds(30));
        news.ClaimStepLimit = TimeSpan.FromSeconds(2); // the worldwide search isn't faked; don't wait for it

        var result = await news.CheckClaimAsync("A senator-elect faked her citizenship papers", "grant");

        web.Queries.Should().Contain(["A senator-elect faked her citizenship papers", "senator citizenship records", "A senator-elect faked her citizenship papers fact check"],
            "the claim, SentinelGPT's planned searches and a fact-check search");
        web.Queries.Should().Contain(q => q.Contains("site:.gov"), "official records are searched too");
        result.Sources.Select(s => s.Class).Should().Contain([ClaimCheck.Classes.Official, ClaimCheck.Classes.FactCheck, ClaimCheck.Classes.Forum]);
        result.Sources.Single(s => s.Url == "https://www.uscis.gov/record").Text.Should().StartWith("Full page", "the top pages are read in full");
        result.Verdict.Leaning.Should().Be(ClaimCheck.Leanings.Contradicted);
        result.Verdict.CappedFrom.Should().Be(99, "one independent outlet can't make it near-certain");
        result.Id.Should().NotBeNull();
        news.Store.ClaimChecks("grant").Should().ContainSingle("every check is saved for whoever ran it");
    }

    [Fact]
    public async Task FactCheckingAText_ChecksEachClaimAndSumsUp()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOllamaService>(new EvidenceAi());
        services.AddSingleton<IOllamaWebSearchService>(new FakeWeb());
        using var news = new WorldNewsService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["WorldNews:DatabasePath"] = Path.Combine(_folder, "worldnews.db") }).Build(),
            Options.Create(new ContentStudioOptions()), new PlainHttp(), services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorldNewsService>.Instance);
        await news.WarmUp.WaitAsync(TimeSpan.FromSeconds(30));
        news.ClaimStepLimit = TimeSpan.FromSeconds(2);

        var check = await news.FactCheckTextAsync("Post: The senator-elect was born in Canada in 1980 and naturalized in 2001. Isn't it awful?", "grant");

        check.Claims.Select(c => c.Claim).Should().Equal(["The senator-elect was born in Canada in 1980", "She was naturalized in 2001"],
            "each factual claim is checked; the too-short opinion line is left out");
        check.Summary.Mode.Should().Be(ClaimCheck.Modes.Text);
        check.Summary.Report.Should().Contain("## Overall");
        check.Summary.Verdict.Leaning.Should().Be(ClaimCheck.Leanings.Contradicted, "a well-evidenced claim in it is contradicted");
        news.Store.ClaimChecks("grant").Should().HaveCount(3, "the text and each of its claims are kept");
        var reopened = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        var id = check.Summary.Id!;
        var parts = reopened.ClaimCheckTextParts(id, "grant");
        parts.Select(part => (part.Claim, part.Verdict, part.Report)).Should()
            .Equal(check.Claims.Select(part => (part.Claim, part.Verdict, part.Report)));
        parts[0].Sources.Select(source => (source.Number, source.Url)).Should()
            .Equal(check.Claims[0].Sources.Select(source => (source.Number, source.Url)));
        parts.SelectMany(part => part.Sources).Should().OnlyContain(source => source.Text == null);
        reopened.ClaimCheckTextParts(id, "another-user").Should().BeEmpty();
        var markdown = ClaimCheck.ToMarkdown(reopened.GetClaimCheck(id, "grant")!, parts);
        markdown.Should().Contain("## Individual claim reports")
            .And.Contain("### The senator-elect was born in Canada in 1980")
            .And.Contain("**Sources for this claim**").And.Contain("https://www.uscis.gov/record");
    }

    private sealed class FakeWeb : IOllamaWebSearchService
    {
        public List<string> Queries { get; } = [];
        public bool IsConfigured => true;
        public Task<IReadOnlyList<OllamaWebSearchResult>> SearchAsync(string query, int? maxResults = null, CancellationToken ct = default)
        {
            lock (Queries) Queries.Add(query);
            return Task.FromResult<IReadOnlyList<OllamaWebSearchResult>>([
                new("Citizenship record", "https://www.uscis.gov/record", "Records show naturalization in 2001."),
                new("Fact check: senator-elect citizenship", "https://www.politifact.com/factchecks/x", "False."),
                new("Local paper on the rumour", "https://paper.example/a", "The rumour began online."),
                new("Thread", "https://www.reddit.com/r/x/1", "Is it true??")]);
        }
        public Task<OllamaWebSearchResult> FetchAsync(string url, CancellationToken ct = default) =>
            Task.FromResult(new OllamaWebSearchResult("page", url, "Full page text " + new string('x', 300)));
    }

    private sealed class EvidenceAi : IOllamaService
    {
        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
            Task.FromResult(systemPrompt.Contains("checkable factual claims")
                ? "The senator-elect was born in Canada in 1980\nShe was naturalized in 2001\nawful!"
                : systemPrompt.Contains("fact-check results for each claim")
                ? "## Overall\nThe text mixes a true claim with a false one."
                : systemPrompt.Contains("plan research")
                ? "senator citizenship records\nwho first alleged it"
                : "## Bottom line\nRecords contradict it [1][2].\n\nVERDICT: Contradicted | CONFIDENCE: 99% | WHY: Records and a fact-check contradict it.");
        public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task PullModelAsync(string model, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeMachine : IMachineTranslator
    {
        public bool Down { get; set; }
        public bool IsConfigured => true;
        public Task<IReadOnlyCollection<string>> LanguagesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyCollection<string>>(Down ? [] : ["Spanish"]);
        public Task<IReadOnlyDictionary<string, string>?> ToEnglishAsync(IReadOnlyList<MachineTranslationItem> items, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>?>(Down ? null : items
                .Where(i => i.Language == "Spanish")
                .ToDictionary(i => i.Id, i => i.Text.Replace("Inundaciones en", "Floods in").Replace("Lluvia en", "Rain in")));
    }

    [Fact]
    public async Task EnglishPass_TranslatesOtherLanguagesHeadlinesFirst_SoTheyCanBeShown()
    {
        var model = new EnglishAi();
        using var news = NewService(ollama: model);
        news.Store.AddArticles([
            Article("jp", "東京で洪水") with { Language = "Japanese", SeenAt = DateTimeOffset.UtcNow },
            Article("jp-old", "古い洪水") with { Language = "Japanese", SeenAt = DateTimeOffset.UtcNow.AddDays(-10) },
            Article("en", "City roads reopen") with { SeenAt = DateTimeOffset.UtcNow }]);
        news.Store.RecentReports(DateTimeOffset.UtcNow.AddDays(-30)).Single(r => r.Id == "jp").IsReadable.Should().BeFalse("it isn't shown before it's in English");

        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeTrue();

        model.HeadlineCalls.Should().Be(1, "headlines go first, before any summary");
        var reports = news.Store.RecentReports(DateTimeOffset.UtcNow.AddDays(-30));
        reports.Single(r => r.Id == "jp").Should().Match<WorldArticle>(r => r.IsReadable && r.DisplayTitle == "Translated flood headline");
        reports.Single(r => r.Id == "jp-old").IsReadable.Should().BeFalse("reports older than the English window aren't translated or shown");
        reports.Single(r => r.Id == "en").IsReadable.Should().BeTrue("English reports show straight away");
    }

    [Fact]
    public async Task EnglishPass_ShouldProcessBoundedUngroupedReports_WithoutOpeningAnAnalysis()
    {
        var model = new EnglishAi();
        using var news = NewService(ollama: model);
        news.Store.StorySummariesOnly = false; // ungrouped reports, to test the pass itself
        var reports = Enumerable.Range(0, 12).Select(i =>
            Article($"report-{i}", $"City roads reopen after flooding {i}") with
            { SeenAt = DateTimeOffset.UtcNow.AddHours(-5 * i) }).ToArray();
        news.Store.AddArticles(reports);

        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeTrue();

        var processed = news.Store.RecentReports(DateTimeOffset.UtcNow.AddDays(-30))
            .Where(report => report.English?.Summary is not null).ToList();
        processed.Should().HaveCount(HeadlineTranslator.ReportsPerCall);
        processed.Select(report => report.Id).Should().Contain(["report-0", "report-1", "report-10", "report-11"],
            "each pass serves incoming reports and the retained backlog");
        news.Store.TopEvents(DateTimeOffset.UtcNow.AddDays(-30), 10).Should().BeEmpty("translation does not require or fabricate a grouped event");
    }

    [Fact]
    public async Task EnglishPass_ShouldWaitForUnavailableAi_WithoutMarkingReportsTranslatedOrHotLooping()
    {
        var model = new EnglishAi { Available = false };
        using var news = NewService(ollama: model);
        news.Store.StorySummariesOnly = false; // ungrouped reports, to test the pass itself
        news.Store.AddArticles([Article("waiting", "City roads reopen after flooding")]);

        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeFalse();
        news.EnglishStatus.Should().Contain("waiting");
        news.Store.RecentReports(DateTimeOffset.UtcNow.AddDays(-1)).Single().English.Should().BeNull();
        (await news.ProcessEnglishAsync(CancellationToken.None)).Should().BeFalse();
        model.Calls.Should().Be(1, "failed reports have a durable retry delay");
        news.Store.ReportsDueEnglish(DateTimeOffset.UtcNow.AddMinutes(16), 8).Single().Id.Should().Be("waiting");
    }

    [Fact]
    public async Task SharePdf_ShouldTranslateEverySource_AndKeepARevocableSnapshot()
    {
        var model = new EnglishAi { TranslateForeign = true };
        using var news = NewService(ollama: model);
        SeedShareStory(news);

        var share = await news.SharePdfAsync("shared-event");
        var file = news.Store.SharedPdf(share.Token)!;
        using (var document = PdfDocument.Open(file.Pdf))
        {
            var text = string.Join(" ", document.GetPages().SelectMany(page => page.GetWords()).Select(word => word.Text));
            text.Should().Contain("Translated flood headline").And.Contain("Translated flood description")
                .And.NotContain("English translation pending").And.NotContain("English translation or summary pending");
            document.GetPages().SelectMany(page => page.GetHyperlinks()).Select(link => link.Uri)
                .Should().Contain(["https://example.com/foreign", "https://example.com/english"]);
        }

        var reopened = new WorldNewsStore(Path.Combine(_folder, "worldnews.db"));
        reopened.Prune(DateTimeOffset.UtcNow.AddDays(1));
        reopened.Event("shared-event").Should().BeNull();
        reopened.SharedPdfs().Should().ContainSingle(x => x.Token == share.Token);
        reopened.SharedPdf(share.Token)!.Pdf.Should().Equal(file.Pdf);
        reopened.RevokeSharedPdf(share.Token).Should().BeTrue();
        news.Store.SharedPdf(share.Token).Should().BeNull();
        reopened.RevokeSharedPdf(share.Token).Should().BeFalse();
    }

    [Fact]
    public async Task SharePdf_ShouldNotPublish_WhenAnyTranslationFails()
    {
        var model = new EnglishAi { TranslateForeign = true, OmitForeign = true };
        using var news = NewService(ollama: model);
        SeedShareStory(news);

        var action = () => news.SharePdfAsync("shared-event");
        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Outlet foreign*");
        news.Store.SharedPdfs().Should().BeEmpty();
        model.Calls.Should().BeGreaterThan(1, "an omitted report is retried individually");
    }

    [Fact]
    public async Task SharePdf_ShouldIncludeAllSourcesAcrossTranslationBatches()
    {
        var model = new EnglishAi();
        using var news = NewService(ollama: model);
        var reports = Enumerable.Range(0, 10).Select(i => Article($"many-{i}", $"City flooding report number {i}")).ToArray();
        news.Store.AddArticles(reports);
        news.Store.SaveClustering(new ClusterResult(reports.Select(report => (report.Id, "many")).ToList(),
        [
            new NewsEvent
            {
                Id = "many", Title = reports[0].Title, TitleLanguage = "English", Sum = [10f, 0f],
                ArticleCount = reports.Length, FirstSeen = DateTimeOffset.UtcNow.AddMinutes(-5), LastSeen = DateTimeOffset.UtcNow
            }
        ], 1));

        var share = await news.SharePdfAsync("many");
        using var document = PdfDocument.Open(news.Store.SharedPdf(share.Token)!.Pdf);
        document.GetPages().SelectMany(page => page.GetHyperlinks()).Select(link => link.Uri)
            .Should().BeEquivalentTo(reports.Select(report => report.Url));
        model.Calls.Should().Be(2);
    }

    [Fact]
    public async Task SharedPdfEndpoint_ShouldServeAnAnonymousInlinePdf_AndReturn404AfterRevocation()
    {
        using var news = NewService();
        var pdf = MarkdownPdf.Render("# Shared report", "test");
        var share = news.Store.SaveSharedPdf("event", "Title", "report.pdf", pdf, DateTimeOffset.UtcNow);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(news);
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization(options => options.FallbackPolicy =
            new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("public-read", limiter =>
        {
            limiter.PermitLimit = 20;
            limiter.Window = TimeSpan.FromMinutes(1);
        }));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapWorldNewsSharedPdf();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient();

        using var response = await client.GetAsync($"{address}/world-news/shared/{share.Token}.pdf");
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(pdf);
        news.Store.RevokeSharedPdf(share.Token);
        using var revoked = await client.GetAsync($"{address}/world-news/shared/{share.Token}.pdf");
        revoked.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
    }

    private static void SeedShareStory(WorldNewsService news)
    {
        var now = DateTimeOffset.UtcNow;
        var reports = new[]
        {
            Article("foreign", "イスタンブールで大洪水が発生") with { Language = "Japanese", Snippet = "広範囲の道路が冠水しています" },
            Article("english", "City roads reopen after flooding")
        };
        news.Store.AddArticles(reports);
        news.Store.SaveClustering(new ClusterResult(reports.Select(report => (report.Id, "shared-event")).ToList(),
        [
            new NewsEvent
            {
                Id = "shared-event", Title = reports[0].Title, TitleLanguage = "Japanese", Sum = [2f, 0f],
                ArticleCount = reports.Length, FirstSeen = now.AddMinutes(-5), LastSeen = now
            }
        ], 1));
    }

    // 04-12-26: after a deploy, upkeep held worldnews.db's write lock for two minutes outside the
    // read's turn, and the read due then failed with "database is locked". Upkeep now takes the turn,
    // so a scheduled read during it is skipped at once instead.
    [Fact]
    public async Task ScheduledRead_DuringUpkeep_IsSkipped_InsteadOfFailingOnALockedDatabase()
    {
        var news = NewService();
        var inUpkeep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishUpkeep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        news.DuringUpkeep = async () => { inUpkeep.TrySetResult(); await finishUpkeep.Task; };
        var upkeep = news.RunUpkeepAsync();
        await inUpkeep.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var before = news.Status;

        await news.RefreshAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        news.Status.Should().Be(before, "the read is skipped while upkeep has the turn, not run against a locked database");
        finishUpkeep.SetResult();
        await upkeep.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private WorldNewsService NewService(Dictionary<string, string?>? settings = null, IOllamaService? ollama = null, IMachineTranslator? translator = null)
    {
        var values = new Dictionary<string, string?>(settings ?? []) { ["WorldNews:DatabasePath"] = Path.Combine(_folder, "worldnews.db") };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var services = new ServiceCollection();
        if (ollama is not null) services.AddSingleton(ollama);
        if (translator is not null) services.AddSingleton(translator);
        var news = new WorldNewsService(configuration, Options.Create(new ContentStudioOptions()), new PlainHttp(),
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<WorldNewsService>.Instance);
        // Startup upkeep takes the read's turn (04-12-26); let it finish so grouping isn't deferred.
        news.WarmUp.Wait(TimeSpan.FromSeconds(30));
        return news;
    }

    private static WorldArticle Article(string id, string title) =>
        new(id, $"https://example.com/{id}", title, "Outlet " + id, "English", "Turkey", DateTimeOffset.UtcNow.AddMinutes(-5), "test", null);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }

    private sealed class PlainHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class EnglishAi : IOllamaService
    {
        public bool Available { get; init; } = true;
        public bool TranslateForeign { get; init; }
        public bool OmitForeign { get; init; }
        public int Calls { get; private set; }
        public int HeadlineCalls { get; private set; }

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            if (!Available) throw new ServerAiUnavailableException("Test AI", "Wait for a model.");
            if (!userPrompt.TrimStart().StartsWith('['))
            {
                // The headline pass (05-12-26): numbered lines in, numbered English lines out.
                HeadlineCalls++;
                return Task.FromResult(string.Join('\n', userPrompt.Split('\n').Select(line => line.Split('.')[0] + ". Translated flood headline")));
            }
            using var input = JsonDocument.Parse(userPrompt);
            return Task.FromResult(JsonSerializer.Serialize(input.RootElement.EnumerateArray()
                .Where(report => !OmitForeign || report.GetProperty("language").GetString() != "Japanese")
                .Select(report => new
            {
                number = report.GetProperty("number").GetInt32(),
                headline = TranslateForeign && report.GetProperty("language").GetString() == "Japanese"
                    ? "Translated flood headline" : report.GetProperty("headline").GetString(),
                description = TranslateForeign && report.GetProperty("language").GetString() == "Japanese"
                    ? "Translated flood description" : report.GetProperty("description").GetString(),
                summary = "English feed report summary based on the supplied headline."
            })));
        }

        public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task PullModelAsync(string model, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
