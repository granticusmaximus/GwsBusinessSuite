using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Automation;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.SecurityAudit;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

public sealed class AutomationRelease10Tests
{
    [Fact]
    public async Task PinnedData_AndOpenTelemetry_ShouldSubstituteMockOutputWithoutRunningSideEffects()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var httpCalled = false;
        var httpClient = new FakeAutomationHttpClient(() => { httpCalled = true; return new AutomationHttpResponse(200, "{}", new Dictionary<string, string>()); });
        var registry = new AutomationNodeRegistry(httpClient);
        var credentials = new AutomationCredentialService(db, new PassThroughProtector(), TimeProvider.System, httpClient);
        var workflowService = new AutomationWorkflowService(db, registry, TimeProvider.System);
        var executionService = new AutomationExecutionService(db, workflowService, registry, credentials, TimeProvider.System);

        var wf = await workflowService.CreateAsync("Pinned Test");
        var trigger = wf.Nodes.Single();
        var httpNode = await workflowService.SaveNodeAsync(wf.Id, new AutomationNodeEditor
        {
            Name = "Fetch API",
            TypeKey = "core.httpRequest",
            ParametersJson = """{"method":"GET","url":"https://api.example.com/data"}""",
            PinnedOutputJson = """{"status":200,"body":{"pinned":true,"orderId":"MOCK-42"}}"""
        });
        await workflowService.AddConnectionAsync(wf.Id, trigger.Id, "main", httpNode.Id);
        await workflowService.PublishAsync(wf.Id, "Pinned v1");

        var recordedSpans = new List<string>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == GwsTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => recordedSpans.Add(activity.OperationName)
        };
        ActivitySource.AddActivityListener(activityListener);

        long observedNodeMetrics = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == GwsTelemetry.SourceName && instrument.Name == "gws.automation.nodes.executed")
                listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((_, val, _, _) => observedNodeMetrics += val);
        meterListener.Start();

        var run = await executionService.ExecuteAsync(wf.Id, "{}");

        httpCalled.Should().BeFalse("pinned mock output must bypass live HTTP execution");
        run.Status.Should().Be(AutomationExecutionStatuses.Succeeded);
        run.OutputJson.Should().Contain("MOCK-42");
        run.Nodes.Single(n => n.NodeId == httpNode.Id).IsPinnedOutput.Should().BeTrue();
        recordedSpans.Should().Contain("automation.workflow.execute");
        recordedSpans.Should().Contain("automation.node.execute");
        observedNodeMetrics.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task CjAndStorageNodes_ConcurrencyLimit_CredentialAudit_AndSocialPublishedTrigger_ShouldWorkEndToEnd()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var audit = new RecordingAuditService();
        var httpClient = new FakeAutomationHttpClient(() => new AutomationHttpResponse(200, """{"access_token":"tok-2","expires_in":3600}""", new Dictionary<string, string>()));
        var media = new MediaLibraryService(db, new SiteSettingsService(db));
        var provider = new SimpleServiceProvider();
        provider.Add<IMediaLibraryService>(media);

        var registry = new AutomationNodeRegistry(httpClient, dbContextFactory: new SimpleDbFactory(options), serviceProvider: provider);
        var credentials = new AutomationCredentialService(db, new PassThroughProtector(), TimeProvider.System, httpClient, audit);
        var workflowService = new AutomationWorkflowService(db, registry, TimeProvider.System, securityAudit: audit);
        var executionService = new AutomationExecutionService(db, workflowService, registry, credentials, TimeProvider.System, securityAudit: audit);
        var triggerService = new AutomationTriggerService(db, workflowService, executionService, credentials, TimeProvider.System, NullLogger<AutomationTriggerService>.Instance);

        db.AppUsers.Add(new AppUser { Username = "grantwatson", Role = AppRoles.Admin, PasswordHash = "hash", IsActive = true });
        await db.SaveChangesAsync();

        // 1. Credential creation + rotation + OAuth refresh write sanitized audit events
        var credId = await credentials.SaveAsync(null, "My OAuth", AutomationCredentialService.OAuth2TypeKey,
            """{"accessToken":"tok-1","refreshToken":"ref-1","tokenEndpoint":"https://auth.example/token","expiresAt":"2020-01-01T00:00:00Z"}""",
            "desc", owner: "grantwatson");
        await credentials.SaveAsync(credId, "My OAuth", AutomationCredentialService.OAuth2TypeKey,
            """{"accessToken":"tok-1b","refreshToken":"ref-1","tokenEndpoint":"https://auth.example/token","expiresAt":"2020-01-01T00:00:00Z"}""",
            "desc", owner: "grantwatson");
        (await credentials.RefreshOAuthCredentialAsync(credId)).Should().BeTrue();
        audit.Events.Select(e => e.Action).Should().Contain(["AutomationCredentialCreated", "AutomationCredentialRotated", "AutomationCredentialOAuthRefreshed"]);
        audit.Events.Should().OnlyContain(e => e.Details == null || !e.Details.Values.Any(v => v != null && v.Contains("tok-1", StringComparison.Ordinal)));

        // 2. Seed CJ offer + article + valid 1x1 PNG for storage.saveMedia
        var offer = new AffiliateOffer { Network = "CJ", AdvertiserId = "adv-1", AdvertiserName = "CloudHost", LinkName = "VPS Deal", Category = "Hosting", TrackingUrl = "https://cj.example/track" };
        var article = new Article { Title = "Best Hosting", Slug = "best-hosting", BodyMarkdown = "Body" };
        db.AffiliateOffers.Add(offer);
        db.Articles.Add(article);
        await db.SaveChangesAsync();

        var tinyPng = Convert.ToBase64String(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));

        var wf = await workflowService.CreateAsync("CJ & Storage Flow");
        await workflowService.UpdateGovernanceAsync(wf.Id, "Marketing", maxConcurrentRuns: 1, concurrencyKey: "mkt-lock", retentionDays: 14);
        var trigger = wf.Nodes.Single();
        var listOffers = await workflowService.SaveNodeAsync(wf.Id, new AutomationNodeEditor
        {
            Name = "List Offers", TypeKey = "cj.listOffers", ParametersJson = """{"query":"CloudHost","limit":5}"""
        });
        var createPlacement = await workflowService.SaveNodeAsync(wf.Id, new AutomationNodeEditor
        {
            Name = "Place Ad", TypeKey = "cj.createPlacement",
            ParametersJson = $$"""{"articleId":"{{article.Id}}","offerId":"{{offer.Id}}","slotToken":"hero-slot"}"""
        });
        var saveMedia = await workflowService.SaveNodeAsync(wf.Id, new AutomationNodeEditor
        {
            Name = "Save Media", TypeKey = "storage.saveMedia",
            ParametersJson = $$"""{"fileName":"pixel.png","contentBase64":"{{tinyPng}}","altText":"1px"}"""
        });
        var listMedia = await workflowService.SaveNodeAsync(wf.Id, new AutomationNodeEditor
        {
            Name = "List Media", TypeKey = "storage.listMedia", ParametersJson = """{"query":"pixel","limit":5}"""
        });
        await workflowService.AddConnectionAsync(wf.Id, trigger.Id, "main", listOffers.Id);
        await workflowService.AddConnectionAsync(wf.Id, listOffers.Id, "main", createPlacement.Id);
        await workflowService.AddConnectionAsync(wf.Id, createPlacement.Id, "main", saveMedia.Id);
        await workflowService.AddConnectionAsync(wf.Id, saveMedia.Id, "main", listMedia.Id);
        await workflowService.PublishAsync(wf.Id, "Initial");

        var run = await executionService.ExecuteAsync(wf.Id, "{}");
        run.Status.Should().Be(AutomationExecutionStatuses.Succeeded);
        run.OutputJson.Should().Contain("cjOfferCount").And.Contain("hero-slot").And.Contain("pixel.png");
        (await db.ArticleAffiliatePlacements.CountAsync(p => p.ArticleId == article.Id)).Should().Be(1);
        (await db.MediaAssets.CountAsync(m => m.FileName == "pixel.png")).Should().Be(1);

        // 3. Concurrency enforcement rejects new run when MaxConcurrentRuns is already occupied
        db.AutomationExecutions.Add(new AutomationExecution
        {
            WorkflowId = wf.Id, WorkflowVersion = 1, Mode = AutomationExecutionModes.Manual,
            Status = AutomationExecutionStatuses.Running, StartedAt = DateTimeOffset.UtcNow, StartedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        await db.SaveChangesAsync();
        var act = () => executionService.ExecuteAsync(wf.Id, "{}");
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*concurrency limit*");

        // 4. Growth: Social Post Published trigger fires automatically when SocialPublishingService publishes
        var socialWf = await workflowService.CreateAsync("On Social Publish");
        await workflowService.DeleteNodeAsync(socialWf.Id, socialWf.Nodes.Single().Id);
        var socialTrigger = await workflowService.SaveNodeAsync(socialWf.Id, new AutomationNodeEditor
        {
            Name = "Social Published", TypeKey = "growth.socialPostPublishedTrigger", ParametersJson = """{"network":"LinkedIn"}"""
        });
        var setNode = await workflowService.SaveNodeAsync(socialWf.Id, new AutomationNodeEditor
        {
            Name = "Ack", TypeKey = "core.set", ParametersJson = """{"values":{"notified":true}}"""
        });
        await workflowService.AddConnectionAsync(socialWf.Id, socialTrigger.Id, "main", setNode.Id);
        await workflowService.PublishAsync(socialWf.Id, "Social trigger");
        await workflowService.SetActiveAsync(socialWf.Id, true);

        var socialHandler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Created);
            resp.Headers.Add("x-restli-id", "urn:li:share:999");
            return Task.FromResult(resp);
        });
        var social = new SocialPublishingService(db, new PassThroughProtector(), new DummyOllama(), new HttpClient(socialHandler),
            NullLogger<SocialPublishingService>.Instance, automationTriggers: triggerService);
        await social.SaveAccountAsync(new SocialAccountInput(null, SocialNetworks.LinkedIn, "Grant", "urn:li:person:1", "tok", true));
        var liAcc = (await social.GetAccountsAsync()).Single();
        var postId = await social.SaveDraftAsync("Trigger Post", "https://grantwatson.dev", [new SocialTargetDraft(liAcc.Id, "Hello LinkedIn!")], null);
        (await social.PublishAsync(postId)).IsSuccess.Should().BeTrue();

        var triggeredExecs = await db.AutomationExecutions.AsNoTracking()
            .Where(e => e.WorkflowId == socialWf.Id && e.Mode == AutomationExecutionModes.SocialPostPublished)
            .ToListAsync();
        triggeredExecs.Should().ContainSingle(e => e.Status == AutomationExecutionStatuses.Succeeded);
    }

    private sealed class SimpleDbFactory(DbContextOptions<ApplicationDbContext> options) : IAppDbContextFactory
    {
        public Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAppDbContext>(new ApplicationDbContext(options));
    }

    private sealed class SimpleServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = [];
        public void Add<T>(T instance) where T : notnull => _map[typeof(T)] = instance;
        public object? GetService(Type serviceType) => _map.TryGetValue(serviceType, out var val) ? val : null;
    }

    private sealed class FakeAutomationHttpClient(Func<AutomationHttpResponse> handler) : IAutomationHttpClient
    {
        public Task<AutomationHttpResponse> SendAsync(AutomationHttpRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler());
    }

    private sealed class RecordingAuditService : ISecurityAuditService
    {
        public List<SecurityAuditInput> Events { get; } = [];
        public Task<Guid> RecordAsync(SecurityAuditInput input, CancellationToken cancellationToken = default)
        {
            Events.Add(input);
            return Task.FromResult(Guid.NewGuid());
        }
        public Task<SecurityAuditPage> QueryAsync(SecurityAuditQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SecurityAuditIntegrityResult> VerifyIntegrityAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class PassThroughProtector : ISecretProtector
    {
        public string Protect(string plaintext) => "enc:" + plaintext;
        public string Unprotect(string protectedData) => protectedData.StartsWith("enc:", StringComparison.Ordinal) ? protectedData[4..] : protectedData;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class DummyOllama : IOllamaService
    {
        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) => Task.FromResult("{}");
        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => Task.FromResult(string.Empty);
    }
}
