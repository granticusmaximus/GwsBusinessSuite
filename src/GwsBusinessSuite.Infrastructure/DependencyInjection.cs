using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.AffiliateAnalytics;
using GwsBusinessSuite.Application.BusinessIntelligence;
using GwsBusinessSuite.Application.DeveloperApi;
using GwsBusinessSuite.Application.AffiliateSuggestions;
using GwsBusinessSuite.Application.AffiliateRotations;
using GwsBusinessSuite.Application.AppGeneration;
using GwsBusinessSuite.Application.Automation;
using GwsBusinessSuite.Application.Billing;
using GwsBusinessSuite.Application.Support;
using GwsBusinessSuite.Application.CameraIntel;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.CmsKnowledge;
using GwsBusinessSuite.Application.Comments;
using GwsBusinessSuite.Application.Community;
using GwsBusinessSuite.Application.Crm;
using GwsBusinessSuite.Application.DockerHealth;
using GwsBusinessSuite.Application.DigitalOcean;
using GwsBusinessSuite.Application.CjAds;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Geocoding;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.LiveShow;
using GwsBusinessSuite.Application.MindMaps;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Application.Podcasts;
using GwsBusinessSuite.Application.Privacy;
using GwsBusinessSuite.Application.Resume;
using GwsBusinessSuite.Application.SecurityAudit;
using GwsBusinessSuite.Application.SemanticSearch;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Application.TrafficIncidents;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using GwsBusinessSuite.Application.SshTerminal;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Application.Weather;
using GwsBusinessSuite.Application.MessageSigns;
using GwsBusinessSuite.Application.RoadWeather;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polly;

namespace GwsBusinessSuite.Infrastructure;

public static class DependencyInjection
{
    // Host, source name (as the coverage list shows it) and coverage box (North, South, East, West).
    public static readonly IReadOnlyList<(string Host, string Name, BoundingBox Coverage)> Platform511Sites =
    [
        ("511.alaska.gov", "511 Alaska", new(68.6, 54.5, -130.0, -170.0)),
        ("511.novascotia.ca", "511 Nova Scotia", new(47.4, 43.2, -59.5, -66.6)),
        ("511.gnb.ca", "511 New Brunswick", new(48.5, 44.6, -63.4, -69.1)),
        ("www.manitoba511.ca", "Manitoba 511", new(60.0, 48.5, -88.5, -102.1)),
        ("hotline.gov.sk.ca", "Saskatchewan Highway Hotline", new(60.1, 48.6, -101.3, -110.1)),
        ("511yukon.ca", "511 Yukon", new(69.7, 59.3, -123.5, -141.1)),
        ("511.gov.pe.ca", "511 PEI", new(47.3, 45.7, -61.8, -64.6)),
        ("az511.gov", "AZ511", new(37.4, 30.9, -108.6, -115.1)),
        ("511wi.gov", "511WI", new(47.4, 42.3, -86.2, -93.2)),
        ("www.nvroads.com", "NVRoads", new(42.4, 34.7, -113.7, -120.5)),
        ("udottraffic.utah.gov", "UDOT Traffic", new(42.4, 36.5, -108.9, -114.4)),
        ("www.511la.org", "511LA", new(33.4, 28.6, -88.6, -94.4)),
        ("ctroads.org", "CTroads", new(42.4, 40.5, -71.5, -74.1)),
        ("www.511pa.com", "511PA", new(42.6, 39.2, -74.3, -81.0)),
        ("511on.ca", "511 Ontario", new(57.0, 41.6, -74.0, -95.4)),
        ("511.alberta.ca", "511 Alberta", new(60.1, 48.6, -109.7, -120.3)),
        // 05-12-26: the same platform, key-less, confirmed answering that day.
        ("www.drivenc.gov", "DriveNC", new(36.6, 33.8, -75.4, -84.4)),
        ("511.idaho.gov", "Idaho 511", new(49.1, 41.9, -111.0, -117.3)),
        ("511nl.ca", "511 Newfoundland and Labrador", new(60.4, 46.6, -52.6, -67.8))
    ];

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection") ?? "Data Source=gws-suite.db";
        var serverAiMode = configuration.GetValue<ServerAiMode>($"{ServerAiOptions.SectionName}:Mode");

        // Persist Data Protection keys to the data volume so encrypted values
        // (like the CJ developer key) survive Docker container rebuilds on deploy. One path for the
        // whole app (DataProtectionKeyRing); keys from the old dp-keys folder are brought in.
        var dpKeysPath = DataProtectionKeyRing.Resolve(configuration);
        DataProtectionKeyRing.ImportLegacyKeys(dpKeysPath, DataProtectionKeyRing.LegacyPath);
        services.AddDataProtection()
            .PersistKeysToFileSystem(new System.IO.DirectoryInfo(dpKeysPath))
            .SetApplicationName("GwsBusinessSuite");

        services.Configure<ContentStudioOptions>(configuration.GetSection(ContentStudioOptions.SectionName));
        services.AddScoped<IArticleFactCheckService, ContentStudioArticleFactCheckService>();
        services.AddOptions<ServerAiOptions>()
            .Bind(configuration.GetSection(ServerAiOptions.SectionName))
            .Validate(options => !options.ServerModelOnly || options.HasFailover,
                "ServerAi:PrimaryOllamaUrl is required when SingleSource is enabled with a server model. The Mac must be the primary and the AI droplet only the fallback.")
            .Validate(options => string.IsNullOrWhiteSpace(options.PrimaryOllamaUrl)
                || Uri.TryCreate(options.PrimaryOllamaUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
                "ServerAi:PrimaryOllamaUrl must be an absolute HTTP or HTTPS URL.")
            .ValidateOnStart();
        services.AddOptions<StripeBillingOptions>()
            .Bind(configuration.GetSection(StripeBillingOptions.SectionName));
        services.AddOptions<AnalyticsGeoIpOptions>()
            .Bind(configuration.GetSection(AnalyticsGeoIpOptions.SectionName));
        services.AddOptions<OllamaWebOptions>()
            .Bind(configuration.GetSection(OllamaWebOptions.SectionName))
            .Validate(options =>
                Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps,
                "OllamaWeb:BaseUrl must be an absolute HTTPS URL.")
            .Validate(options => options.MaxResults is >= 1 and <= 10,
                "OllamaWeb:MaxResults must be between 1 and 10.")
            .ValidateOnStart();
        services.AddOptions<SemanticSearchOptions>()
            .Bind(configuration.GetSection(SemanticSearchOptions.SectionName))
            .Validate(options => !options.Enabled || !string.IsNullOrWhiteSpace(options.Model),
                "SemanticSearch:Model is required when semantic search is enabled.")
            .Validate(options => options.BatchSize is >= 1 and <= 50,
                "SemanticSearch:BatchSize must be between 1 and 50.")
            .Validate(options => options.ReconciliationMinutes is >= 1 and <= 1440,
                "SemanticSearch:ReconciliationMinutes must be between 1 and 1440.")
            .Validate(options => options.SimilarityThreshold is >= -1 and <= 1,
                "SemanticSearch:SimilarityThreshold must be between -1 and 1.")
            .ValidateOnStart();

        services.TryAddSingleton<IPublicContentCacheInvalidator, NoOpPublicContentCacheInvalidator>();
        services.AddSingleton<PublicContentCacheInvalidationInterceptor>();
        services.AddSingleton<SemanticIndexQueue>();
        services.AddSingleton<SemanticIndexSaveChangesInterceptor>();
        services.AddSingleton<ActivityFeedSaveChangesInterceptor>();
        services.AddSingleton(_ => GwsBusinessSuite.Application.Automation.AutomationConnectorAllowlist.Parse(configuration["Automation:ConnectorAllowlist"]));
        services.AddSingleton<WikiDatabaseChangeNotifier>();
        services.AddSingleton<SentinelTreeChangeNotifier>();
        services.AddSingleton<SupportTicketNotifier>();
        services.AddSingleton<BillingNotifier>();
        services.AddSingleton<RecordPresenceTracker>();
        services.AddSingleton<GwsBusinessSuite.Application.Boards.KanbanPresence>();
        services.AddSingleton<WikiDatabaseChangeInterceptor>();
        services.AddSingleton<SlowQueryInterceptor>();
        services.AddDbContextFactory<ApplicationDbContext>((serviceProvider, options) => options
            // Single queries stay the default, as they always were. Choosing explicitly stops EF's
            // MultipleCollectionIncludeWarning on every query loading two collections (05-11-26);
            // the queries where that multiplies rows (a Sentinel database's Properties x Rows) say
            // AsSplitQuery() themselves.
            .UseSqlite(connectionString, sqlite => sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SingleQuery))
            .AddInterceptors(
                // First, so a rehearsal stops a write to the real database before anything else sees it.
                GwsBusinessSuite.Infrastructure.Data.RehearsalDatabaseGuard.Instance,
                serviceProvider.GetRequiredService<ActivityFeedSaveChangesInterceptor>(),
                serviceProvider.GetRequiredService<PublicContentCacheInvalidationInterceptor>(),
                serviceProvider.GetRequiredService<SemanticIndexSaveChangesInterceptor>(),
                serviceProvider.GetRequiredService<WikiDatabaseChangeInterceptor>(),
                serviceProvider.GetRequiredService<SlowQueryInterceptor>()));
        // During a rehearsal (12-12-26) the scope's context opens the rehearsal's copy of the database.
        services.AddScoped<IAppDbContext>(sp =>
        {
            var context = sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();
            if (SentinelRehearsalRun.Current is { } rehearsal) context.Database.SetConnectionString(rehearsal.ConnectionString);
            return context;
        });
        services.AddScoped<IAppDbContextFactory, AppDbContextFactory>();
        services.AddScoped<IAdminPortalSummaryService, AdminPortalSummaryService>();
        services.AddScoped<IUserShortcutService, UserShortcutService>();
        services.AddScoped<IAdminListViewService, AdminListViewService>();
        services.AddScoped<IUserPreferenceService, UserPreferenceService>();
        services.AddScoped<INotificationInboxStateService, NotificationInboxStateService>();
        services.AddScoped<ISecretProtector, DataProtectionSecretProtector>();
        // Non-web hosts and startup probes do not have an authenticated HTTP/circuit
        // accessor. The web app registers its CurrentUserAccessor afterward and becomes
        // the effective resolution there; background/minimal hosts safely use "unknown".
        services.TryAddScoped<ICurrentUserAccessor>(_ => FixedCurrentUserAccessor.Unknown);
        services.AddHttpClient<ICjAffiliateService, CjAffiliateService>(client =>
        {
            // Was previously unconfigured (silently inheriting HttpClient's 100s default)
            // rather than the ~20s bound used elsewhere in this file for third-party calls.
            client.Timeout = TimeSpan.FromSeconds(60); // 06-12-26: CJ link searches for one advertiser often take over 20 s (3,000 timeouts in 3 days).
        });
        services.AddSingleton<OllamaWorkloadScheduler>();
        // Failed background AI items wait before they are retried (06-12-26).
        services.AddSingleton(sp => new GwsBusinessSuite.Application.Abstractions.AiRetryBackoff(sp.GetService<TimeProvider>()));
        // Sites that refuse this server are left alone for a day (RefusedHostPause).
        services.AddSingleton<RefusedHostPause>();
        // New identity watch finds, for Web Push (06-12-26).
        services.AddSingleton<GwsBusinessSuite.Application.ThreatIntel.IdentityWatchNotifier>();
        services.AddSingleton<GwsBusinessSuite.Application.ThreatIntel.ThreatAlertNotifier>();
        services.AddTransient<RefusedHostPauseHandler>();
        // "Changed since last time?" for clients that re-read the same pages on a timer (06-12-26).
        services.AddSingleton<ConditionalGetCache>();
        services.AddTransient<ConditionalGetHandler>();
        services.AddSingleton<OllamaPerformanceTracker>();
        services.AddSingleton<OperatorInboxNotifier>();
        if (serverAiMode == ServerAiMode.None)
        {
            // Fails closed like DisabledOllamaService, except shared work, which runs on an Admin's Mac.
            services.AddSingleton<IOllamaService, MacRelayOllamaService>();
            // No server model to load; the loader stays switched off (Enabled is false).
            services.AddSingleton<SentinelModelLoader>();
        }
        else if (configuration.GetSection(ServerAiOptions.SectionName).Get<ServerAiOptions>() is { HasFailover: true } failover)
        {
            // Mac first, AI droplet second (OllamaFailover.cs). No retry handler on the Mac: a
            // failure should move to the droplet at once, not try the Mac again.
            services.AddHttpClient(OllamaFailoverMonitor.PrimaryClient, client =>
            {
                client.BaseAddress = new Uri(failover.PrimaryOllamaUrl.TrimEnd('/') + "/");
                client.Timeout = TimeSpan.FromHours(2);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(3) });
            services.AddHttpClient(OllamaFailoverMonitor.SecondaryClient, (serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ContentStudioOptions>>().Value;
                client.BaseAddress = new Uri((string.IsNullOrWhiteSpace(options.BaseUrl) ? ContentStudioOptions.DefaultBaseUrl : options.BaseUrl).TrimEnd('/') + "/");
                client.Timeout = TimeSpan.FromHours(2);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) });
            services.AddSingleton<OllamaFailoverMonitor>();
            // The AI health page's record of recent jobs (which machine, how long, how it ended).
            services.AddSingleton<OllamaJobLog>();
            services.AddHostedService(sp => sp.GetRequiredService<OllamaFailoverMonitor>());
            services.AddTransient<IOllamaService>(sp =>
            {
                var clients = sp.GetRequiredService<IHttpClientFactory>();
                var monitor = sp.GetRequiredService<OllamaFailoverMonitor>();
                var tracker = sp.GetRequiredService<OllamaPerformanceTracker>();
                var logger = sp.GetRequiredService<ILogger<OllamaService>>();
                var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ContentStudioOptions>>();
                return new FailoverOllamaService(
                    // The Mac also renders the native Overwatch map. Release large model memory
                    // promptly so several local models do not crowd a dense MapKit session.
                    new OllamaService(clients.CreateClient(OllamaFailoverMonitor.PrimaryClient), monitor.PrimaryLane, tracker, logger, options, "5m", respectPinnedContext: false),
                    // Auto may choose a Mac model the droplet lacks: the droplet then answers with the default.
                    new BackupModelOllamaService(
                        new OllamaService(clients.CreateClient(OllamaFailoverMonitor.SecondaryClient), monitor.SecondaryLane, tracker, logger, options, "24h", respectPinnedContext: true),
                        monitor, GwsBusinessSuite.Application.Wiki.SentinelGptDefaults.Model),
                    monitor, sp.GetRequiredService<ILogger<FailoverOllamaService>>(), sp.GetRequiredService<OllamaJobLog>());
            });
            services.AddHostedService<OllamaModelWarmupBackgroundService>();
            // Model upkeep (12-12-26): the machines by name, the registry, the nightly service.
            services.AddTransient<IOllamaMachines>(sp =>
            {
                var clients = sp.GetRequiredService<IHttpClientFactory>();
                var monitor = sp.GetRequiredService<OllamaFailoverMonitor>();
                var tracker = sp.GetRequiredService<OllamaPerformanceTracker>();
                var logger = sp.GetRequiredService<ILogger<OllamaService>>();
                var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ContentStudioOptions>>();
                return new OllamaMachineServices(
                    new OllamaService(clients.CreateClient(OllamaFailoverMonitor.PrimaryClient), monitor.PrimaryLane, tracker, logger, options, "5m", respectPinnedContext: false),
                    new OllamaService(clients.CreateClient(OllamaFailoverMonitor.SecondaryClient), monitor.SecondaryLane, tracker, logger, options, "24h", respectPinnedContext: true),
                    monitor);
            });
            services.AddHttpClient(AiModelUpkeepService.RegistryClient, client =>
            {
                client.BaseAddress = new Uri(ModelUpkeep.RegistryHost);
                client.Timeout = TimeSpan.FromSeconds(20);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-ModelUpkeep/1.0");
            });
            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<AiModelUpkeepService>(sp, new AppDbContextFactory(sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>())));
            services.AddHostedService(sp => sp.GetRequiredService<AiModelUpkeepService>());
            // Lazy model loading on the connection that will answer (SentinelModelLoader).
            services.AddSingleton(sp => new SentinelModelLoader(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<SentinelModelLoader>>(), sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerAiOptions>>(),
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ContentStudioOptions>>(), sp.GetService<TimeProvider>(),
                sp.GetRequiredService<OllamaFailoverMonitor>()));
        }
        else
        {
            services.AddHttpClient<IOllamaService, OllamaService>((serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ContentStudioOptions>>().Value;
                var baseUrl = string.IsNullOrWhiteSpace(options.BaseUrl)
                    ? ContentStudioOptions.DefaultBaseUrl
                    : options.BaseUrl;

                client.BaseAddress = new Uri(baseUrl);
                client.Timeout = TimeSpan.FromHours(2);
            }).AddResilienceHandler("ollama-transient-retry", builder =>
            {
                builder.AddRetry(new HttpRetryStrategyOptions
                {
                    ShouldHandle = args => ValueTask.FromResult(args.Outcome.Exception is HttpRequestException),
                    MaxRetryAttempts = 2,
                    BackoffType = DelayBackoffType.Exponential,
                    Delay = TimeSpan.FromSeconds(1)
                });
            });
            services.AddHostedService<OllamaModelWarmupBackgroundService>();
            services.AddHttpClient(SentinelModelLoader.SingleClient, (serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ContentStudioOptions>>().Value;
                client.BaseAddress = new Uri((string.IsNullOrWhiteSpace(options.BaseUrl) ? ContentStudioOptions.DefaultBaseUrl : options.BaseUrl).TrimEnd('/') + "/");
                client.Timeout = TimeSpan.FromMinutes(5);
            });
            services.AddSingleton<SentinelModelLoader>();
            services.AddHttpClient(OllamaWatchdogBackgroundService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
            services.AddHostedService<OllamaWatchdogBackgroundService>();
        }
        services.AddHttpClient<IOllamaWebSearchService, OllamaWebSearchService>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<
                Microsoft.Extensions.Options.IOptions<OllamaWebOptions>>().Value;
            client.BaseAddress = new Uri(string.IsNullOrWhiteSpace(options.BaseUrl)
                ? OllamaWebOptions.DefaultBaseUrl
                : options.BaseUrl);
            client.Timeout = TimeSpan.FromSeconds(45);
        });
        // Pages SentinelGPT reads when search is key-less (SearXNG): public addresses only, checked on
        // every connection like automation's HTTP client.
        services.AddHttpClient(OllamaWebSearchService.FetchClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-SentinelGPT/1.0 (+https://grantwatson.dev)");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = AutomationDestinationValidator.ConnectAsync,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<NewsRefreshState>();
        services.AddHttpClient<ITrendResearchService, TrendResearchService>(client =>
        {
            // Was previously unconfigured (silently inheriting HttpClient's 100s default)
            // rather than the ~20s bound used elsewhere in this file for third-party calls.
            client.Timeout = TimeSpan.FromSeconds(20);

            // dev.to's API returns 403 for any request with no User-Agent header at all -
            // confirmed against the live API (curl with the header stripped entirely also
            // gets 403; adding any real UA gets 200). HttpClient sends no default User-Agent,
            // unlike curl/browsers, so every dev.to call from this service was silently
            // failing with 403 (caught and logged as a warning, contributing zero signals)
            // regardless of focus area - not the narrow-filter issue the HN/dev.to fallback
            // logic elsewhere in TrendResearchService addresses.
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-ContentStudio/1.0");
        });
        services.AddScoped<IDockerDeploymentService, DockerDeploymentService>();
        services.AddScoped<ICjAdsService, CjAdsService>();
        services.AddScoped<ISiteSettingsService, SiteSettingsService>();
        services.AddScoped<IAffiliateOfferScoringService, AffiliateOfferScoringService>();
        services.AddScoped<ICmsBuilderService, CmsBuilderService>();
        services.AddScoped<ICmsSectionAiCopilotService, CmsSectionAiCopilotService>();
        services.AddScoped<GwsBusinessSuite.Application.Articles.IArticleWorkbenchService, ArticleWorkbenchService>();
        services.AddScoped<ICmsSiteRegionService, CmsSiteRegionService>();
        services.AddScoped<IGlobalBlockService, GlobalBlockService>();
        services.AddScoped<GlobalBlockResolver>();
        services.Configure<MediaStorageOptions>(configuration.GetSection(MediaStorageOptions.SectionName));
        services.AddSingleton<IMediaFileStore, FileSystemMediaFileStore>();
        services.AddScoped<IMediaLibraryService, MediaLibraryService>();
        services.AddHostedService<MediaStorageBackgroundService>();
        services.AddScoped<IFormSubmissionService, FormSubmissionService>();
        services.AddScoped<ICommentService, CommentService>();
        services.AddScoped<IRelatedArticlesService, RelatedArticlesService>();
        services.AddScoped<ICommunityDirectoryService, CommunityDirectoryService>();
        services.AddScoped<IActivityFeedService, ActivityFeedService>();
        services.AddSingleton<ChatNotifier>();
        services.AddSingleton<IChatNotifier>(sp => sp.GetRequiredService<ChatNotifier>());
        services.AddScoped<IChatService, ChatService>();
        services.AddHostedService<ChatUnreadEmailBackgroundService>();
        services.AddScoped<IDockerHealthService, DockerHealthService>();
        services.AddSingleton<DockerHealthNotifier>();
        services.AddHostedService<DockerHealthMonitorBackgroundService>();
        services.AddHttpClient<IDigitalOceanService, DigitalOceanService>(client =>
        {
            client.BaseAddress = new Uri("https://api.digitalocean.com/v2/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<IDropletRemoteDockerService, DropletRemoteDockerService>();
        services.AddScoped<ISshTerminalService, SshTerminalService>();
        services.AddScoped<IPageRevisionService, PageRevisionService>();
        services.AddScoped<ICmsKnowledgeService, CmsKnowledgeService>();
        services.AddScoped<IContentStudioService, ContentStudioService>();
        services.AddScoped<ICrmService, CrmService>();
        services.AddScoped<IContactTimelineService, ContactTimelineService>();
        services.AddScoped<GwsBusinessSuite.Application.DeveloperApi.IDeveloperApiStatusService, DeveloperApiStatusService>();
        services.AddScoped<GwsBusinessSuite.Application.ContentCalendar.IContentCalendarService, ContentCalendarService>();
        services.AddScoped<GwsBusinessSuite.Application.TimeTracking.ITimeTrackingService, TimeTrackingService>();
        services.AddScoped<IStripeInvoicingClient, StripeInvoicingClient>();
        services.AddScoped<IBillingService, BillingService>();
        services.AddOptions<GwsBusinessSuite.Application.Support.SupportNotificationOptions>()
            .Bind(configuration.GetSection(GwsBusinessSuite.Application.Support.SupportNotificationOptions.SectionName));
        services.AddScoped<GwsBusinessSuite.Application.Support.ISupportTicketService, SupportTicketService>();
        services.AddHostedService<SupportTicketSlaBackgroundService>();
        services.AddScoped<GwsBusinessSuite.Application.Support.ISupportTicketCannedResponseService, SupportTicketCannedResponseService>();
        // Every email feature hands its message to this one transport: SMTP/pickup from its
        // (shared-fallback) settings, else the Google account connected under Automation.
        services.AddHttpClient(nameof(MailTransport), client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<AppMailAccount>();
        services.AddSingleton<GoogleMailConnection>();
        services.AddSingleton<OwnerMailbox>();
        // SMTP leaves through the Mac while DigitalOcean blocks mail ports (SmtpRelay).
        SmtpRelay.Current = SmtpRelay.From(configuration);
        // Mail (/admin/mail): each person's own mailbox.
        services.AddHttpClient(GmailMailboxBackend.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<IMailboxBackend, GmailMailboxBackend>();
        services.AddScoped<IMailboxBackend, ImapMailboxBackend>();
        services.AddScoped<GwsBusinessSuite.Application.Mail.IMailService, MailService>();
        services.AddSingleton<MailInboxCache>();
        services.AddScoped<MailTabAiService>();
        services.AddHostedService<MailTabAiBackgroundService>();
        services.AddHostedService<MailRulesBackgroundService>();
        services.AddHostedService<MailScheduleBackgroundService>();
        services.AddSingleton<MailUnreadCounter>();
        services.AddScoped<GwsBusinessSuite.Application.Operations.IMailServerSettingsService, MailServerSettingsService>();
        services.AddSingleton<IMailTransport, MailTransport>();
        services.AddSingleton<GwsBusinessSuite.Application.Operations.IEmailDeliveryStatusService, EmailDeliveryStatusService>();
        services.AddHostedService<MailTransportStatusService>();
        services.AddOptions<BookingEmailOptions>()
            .Bind(configuration.GetSection(BookingEmailOptions.SectionName))
            .WithSharedSmtpFallback(configuration);
        services.AddSingleton<GwsBusinessSuite.Application.Scheduling.IBookingEmailSender, BookingEmailSender>();
        services.AddScoped<GwsBusinessSuite.Application.Scheduling.IBookingService, BookingService>();
        // Booking calendar sync: owners' iCal feeds read in the background through a client whose
        // every connection is checked to be a public address (the address is admin-entered).
        services.AddHttpClient(BookingCalendarService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Calendar/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = AutomationDestinationValidator.ConnectAsync,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddScoped<GwsBusinessSuite.Application.Scheduling.IBookingCalendarService, BookingCalendarService>();
        services.AddHostedService<BookingCalendarBackgroundService>();
        services.AddScoped<GwsBusinessSuite.Application.Scoring.IDealScoringService, DealScoringService>();
        services.AddOptions<EmailCampaignEmailOptions>()
            .Bind(configuration.GetSection(EmailCampaignEmailOptions.SectionName))
            .WithSharedSmtpFallback(configuration);
        // One sender instance serves both drip steps and article alerts (same SMTP transport).
        services.AddSingleton<EmailCampaignEmailSender>();
        services.AddSingleton<GwsBusinessSuite.Application.Campaigns.IEmailCampaignEmailSender>(sp => sp.GetRequiredService<EmailCampaignEmailSender>());
        services.AddSingleton<GwsBusinessSuite.Application.Campaigns.IArticleAlertEmailSender>(sp => sp.GetRequiredService<EmailCampaignEmailSender>());
        services.AddScoped<GwsBusinessSuite.Application.Campaigns.IEmailCampaignService, EmailCampaignService>();
        services.AddHostedService<EmailCampaignBackgroundService>();
        services.AddHostedService<InvoiceReminderBackgroundService>();
        services.AddScoped<GwsBusinessSuite.Application.Campaigns.IArticleAlertService, ArticleAlertService>();
        services.AddHostedService<ArticleAlertBackgroundService>();
        services.AddScoped<GwsBusinessSuite.Application.SeoAudit.ISeoAuditService, SeoAuditService>();
        services.AddScoped<GwsBusinessSuite.Application.Localization.IContentLocalizationService, ContentLocalizationService>();
        services.AddOptions<SlackOAuthOptions>()
            .Bind(configuration.GetSection(SlackOAuthOptions.SectionName));
        services.AddHttpClient<GwsBusinessSuite.Application.Automation.ISlackOAuthService, SlackOAuthService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddOptions<GoogleOAuthOptions>()
            .Bind(configuration.GetSection(GoogleOAuthOptions.SectionName));
        services.AddHttpClient<GwsBusinessSuite.Application.Automation.IGoogleOAuthService, GoogleOAuthService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<GwsBusinessSuite.Application.MissionControl.IMissionControlService, MissionControlService>();
        services.AddScoped<GwsBusinessSuite.Application.Mobile.IMobilePushRegistrationService, MobilePushRegistrationService>();
        services.AddScoped<GwsBusinessSuite.Application.Mobile.IMobileApprovalService, MobileApprovalService>();
        services.AddScoped<GwsBusinessSuite.Application.Mobile.IPushNotificationSender, NoOpPushNotificationSender>();
        // Accounts are the app owner's to run (12-12-26): Sentinel:SystemOwner, else the longest-standing Admin.
        services.AddSingleton(new AppOwnerSetting(configuration["Sentinel:SystemOwner"]));
        services.AddSingleton<AccountNotificationService>();
        services.AddSingleton<IAccountNotifications>(sp => sp.GetRequiredService<AccountNotificationService>());
        services.AddScoped<IUserManagementService, UserManagementService>();
        services.AddScoped<ISentinelOwnershipTransferService, SentinelOwnershipTransferService>();
        services.AddScoped<ISecurityAuditService, SecurityAuditService>();
        services.AddScoped<IPrivacyOperationsService, PrivacyOperationsService>();
        services.AddHostedService<PrivacyRetentionPurgeBackgroundService>();
        services.AddOptions<OperationalDataRetentionOptions>()
            .Bind(configuration.GetSection(OperationalDataRetentionOptions.SectionName));
        services.AddScoped<GwsBusinessSuite.Application.Operations.IOperationalDataRetentionService, OperationalDataRetentionService>();
        services.AddHostedService<OperationalDataRetentionBackgroundService>();
        services.AddScoped<IResumePdfService, ResumePdfService>();
        services.AddScoped<IAffiliateSuggestionService, AffiliateSuggestionService>();
        services.AddScoped<IAffiliateAnalyticsService, AffiliateAnalyticsService>();
        services.AddScoped<IBusinessIntelligenceService, BusinessIntelligenceService>();
        services.AddScoped<IBiReportEmailService, BiReportEmailService>();
        services.AddScoped<IMindMapService, MindMapService>();
        // Project Rewire (14-12-26): private, per-person behavioural practice.
        services.AddScoped<GwsBusinessSuite.Application.Rewire.RewireService>();
        services.AddScoped<GwsBusinessSuite.Application.Rewire.RewireProgramService>();
        services.AddScoped<GwsBusinessSuite.Application.Rewire.RewireInsightsService>();
        services.AddScoped<GwsBusinessSuite.Application.Rewire.RewireCoachService>();
        // 28-11-26: old mind maps are copied into Sentinel pages (mindmap blocks), once.
        services.AddScoped<MindMapPageMigrator>();
        services.AddHostedService<MindMapPageMigrationBackgroundService>();
        services.AddScoped<IDeveloperApiKeyService, DeveloperApiKeyService>();
        services.AddScoped<IDeveloperApiResourceService, DeveloperApiResourceService>();
        services.AddScoped<IDeveloperApiSentinelReadService, DeveloperApiSentinelReadService>();
        services.AddSingleton<IAnalyticsGeoLocationResolver, AnalyticsGeoLocationResolver>();
        services.AddScoped<IGrowthAnalyticsService, GrowthAnalyticsService>();
        services.AddOptions<GrowthReportEmailOptions>()
            .Bind(configuration.GetSection(GrowthReportEmailOptions.SectionName))
            .WithSharedSmtpFallback(configuration);
        services.AddSingleton<IGrowthReportEmailSender, GrowthReportEmailSender>();
        services.AddOptions<FormNotificationOptions>()
            .Bind(configuration.GetSection(FormNotificationOptions.SectionName));
        services.AddOptions<ClientPortalEmailOptions>()
            .Bind(configuration.GetSection(ClientPortalEmailOptions.SectionName))
            .WithSharedSmtpFallback(configuration);
        services.AddSingleton<GwsBusinessSuite.Application.ClientPortal.IClientPortalEmailSender, ClientPortalEmailSender>();
        services.AddScoped<GwsBusinessSuite.Application.ClientPortal.IClientPortalAuthService, ClientPortalAuthService>();
        services.AddOptions<OperationalAlertOptions>()
            .Bind(configuration.GetSection(OperationalAlertOptions.SectionName));
        services.AddSingleton<GwsBusinessSuite.Application.Operations.IOperationalAlertService, OperationalAlertService>();
        services.AddScoped<IGrowthReportService, GrowthReportService>();
        services.AddHostedService<GrowthReportBackgroundService>();
        // Overwatch's camera sources. WSDOT/Windy require a free, self-registered API key
        // (see CameraIntelOptions) and simply return no cameras for their source when
        // unconfigured. GDOT and Datumfeed need no configuration at all - both work out of the
        // box on a fresh deployment (Datumfeed's anonymous tier is rate-limited but functional;
        // its own optional key only raises that limit).
        services.AddOptions<CameraIntelOptions>()
            .Bind(configuration.GetSection(CameraIntelOptions.SectionName));
        // Each provider is registered against its own concrete type, not the shared
        // ICameraFeedProvider interface, as the typed-client's TClient parameter - a real,
        // confirmed production bug: AddHttpClient<TClient, TImplementation> names its underlying
        // HttpClient after TClient, and named-client configuration is additive across every
        // registration sharing that name. With all four providers previously registered as
        // AddHttpClient<ICameraFeedProvider, ...>, every one of their `configureClient` actions
        // (including BaseAddress) ran against the SAME named client, so whichever provider was
        // registered *last* silently won for all of them - confirmed live: GDOT's HttpClient was
        // actually calling https://datumfeed.com/ (Datumfeed's own BaseAddress, registered last)
        // instead of ArcGIS, returning zero real cameras for Georgia. Each provider now gets its
        // own uniquely-named client; the separate AddScoped<ICameraFeedProvider, ...> calls right
        // after each one keep them all resolvable via IEnumerable<ICameraFeedProvider> exactly as
        // before, since CameraDirectoryService only depends on that interface, never a concrete
        // provider type.
        services.AddHttpClient<WsdotTrafficCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://wsdot.wa.gov/Traffic/api/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<WsdotTrafficCameraProvider>());
        services.AddHttpClient<WindyWebcamProvider>(client =>
        {
            client.BaseAddress = new Uri("https://api.windy.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<WindyWebcamProvider>());
        services.AddHttpClient<GdotTrafficCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services1.arcgis.com/2iUE8l8JKrP2tygQ/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<GdotTrafficCameraProvider>());
        // Same free, unauthenticated GDOT ArcGIS org as the camera layer above, just a
        // different one (GDOT_511_Events_Public_View) - real-time accidents/roadwork/closures.
        // Registered against its own concrete type, not the shared ITrafficIncidentProvider
        // interface as TClient - the exact same fix already applied to the camera providers
        // above, now applied here too since more incident providers are being added below and
        // would otherwise silently collide on the same named HttpClient the same way the camera
        // providers once did.
        services.AddHttpClient<GdotTrafficIncidentProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services1.arcgis.com/2iUE8l8JKrP2tygQ/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => sp.GetRequiredService<GdotTrafficIncidentProvider>());
        services.AddHttpClient<DatumfeedCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://datumfeed.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<DatumfeedCameraProvider>());
        // KartaView - genuinely no API key required (verified directly), worldwide but
        // sparse/uneven street-level photo coverage.
        services.AddHttpClient<KartaViewProvider>(client =>
        {
            // api.openstreetcam.org's certificate stopped matching its name (20-11-26: every request
            // failed TLS); KartaView serves the same API at its own host.
            client.BaseAddress = new Uri("https://api.kartaview.org/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<KartaViewProvider>());
        // Mapillary - free but requires a self-registered access token (MapillaryAccessToken);
        // returns no cameras for this source when unconfigured, same as WSDOT/Windy.
        services.AddHttpClient<MapillaryImageryProvider>(client =>
        {
            client.BaseAddress = new Uri("https://graph.mapillary.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<MapillaryImageryProvider>());
        // Overwatch street view ("drop the person"): Mapillary/KartaView photos near a point.
        // Full URLs, so no base address; each source has its own shorter timeout inside.
        services.AddHttpClient<StreetLevelImageryService>(client => client.Timeout = TimeSpan.FromSeconds(20));

        // Nationwide/worldwide coverage expansion - every source below is genuinely free with no
        // API key or registration, confirmed directly against each live endpoint before being
        // built (never assumed from documentation alone). Sources needing a free-but-gated key
        // (Ohio/Arizona/Wisconsin/Singapore/NSW Australia) are deliberately not built here - see
        // CameraIntelOptions.cs for the established "optional key, absent disables the feature"
        // pattern they'd follow if ever added.
        services.AddHttpClient<NycDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://webcams.nyctmc.org/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<NycDotCameraProvider>());
        services.AddHttpClient<NzTransportAgencyCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services.arcgis.com/XTtANUDT8Va4DLwI/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<NzTransportAgencyCameraProvider>());
        services.AddHttpClient<QueenslandTrafficCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://data.qldtraffic.qld.gov.au/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<QueenslandTrafficCameraProvider>());
        services.AddHttpClient<QueenslandTrafficIncidentProvider>(client =>
        {
            client.BaseAddress = new Uri("https://data.qldtraffic.qld.gov.au/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => sp.GetRequiredService<QueenslandTrafficIncidentProvider>());
        // Iowa DOT's ArcGIS Hub download endpoint - a fixed absolute item URL, not a per-org
        // "BaseAddress + relative path" shape like the other ArcGIS providers, but AddHttpClient
        // still needs some BaseAddress to construct a valid HttpClient; the provider itself
        // passes the full path including host-relative query string against this base.
        services.AddHttpClient<IowaDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://hub.arcgis.com/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<IowaDotCameraProvider>());
        services.AddHttpClient<CaltransCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://cwwp2.dot.ca.gov/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<CaltransCameraProvider>());
        services.AddHttpClient<FloridaDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services.arcgis.com/3wFbqsFPLeKqOlIK/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<FloridaDotCameraProvider>());
        services.AddHttpClient<IllinoisDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services2.arcgis.com/aIrBD8yn1TDTEXoz/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<IllinoisDotCameraProvider>());
        services.AddHttpClient<OregonDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services.arcgis.com/uUvqNMGPm7axC2dD/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<OregonDotCameraProvider>());
        // CARS511 (Minnesota + Nebraska incidents) - both states share the identical ArcGIS org
        // and schema (confirmed live), so one named HttpClient covers both; each state gets its
        // own Cars511IncidentProvider instance via a factory rather than plain DI construction,
        // since the class takes plain string parameters (state code / display name / attribution
        // URL) that aren't themselves services.
        services.AddHttpClient("cars511", client =>
        {
            client.BaseAddress = new Uri("https://services.arcgis.com/8lRhdTsQyJpO52F1/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => new Cars511IncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("cars511"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<Cars511IncidentProvider>>(),
            layerName: "CARS511_MN_Events_View", stateCode: "MN", sourceName: "511MN", sourceAttributionUrl: "https://511mn.org"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new Cars511IncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("cars511"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<Cars511IncidentProvider>>(),
            layerName: "CARS511_NE_Events_View", stateCode: "NE", sourceName: "511NE", sourceAttributionUrl: "https://511.nebraska.gov"));
        // Iowa's own layer on the same shared org uses the full state name, not a 2-letter code
        // (confirmed live via this org's full service catalog) - a real naming inconsistency, not
        // a typo, which is why layerName is passed explicitly rather than derived from stateCode.
        services.AddScoped<ITrafficIncidentProvider>(sp => new Cars511IncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("cars511"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<Cars511IncidentProvider>>(),
            layerName: "CARS511_Iowa_View", stateCode: "IA", sourceName: "511IA", sourceAttributionUrl: "https://511ia.org"));

        // Second nationwide/worldwide coverage expansion batch (2026-09-27) - every source below
        // is genuinely free with no API key, confirmed directly against each live endpoint by a
        // parallel research sweep before being built. See the Overwatch master plan
        // (.claude/plans - "Workstream A") for the full research trail, confirmed leads, and
        // documented exclusions (key-gated and dead-end states) this batch is based on.
        services.AddHttpClient<DelawareDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://enterprise.firstmaptest.delaware.gov/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<DelawareDotCameraProvider>());
        services.AddHttpClient<RhodeIslandDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://risegis.ri.gov/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<RhodeIslandDotCameraProvider>());
        services.AddHttpClient<VirginiaDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services.arcgis.com/hRUr1F8lE8Jq2uJo/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<VirginiaDotCameraProvider>());
        services.AddHttpClient<KentuckyDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://kygisserver.ky.gov/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<KentuckyDotCameraProvider>());
        services.AddHttpClient<SouthCarolinaDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://sc.cdn.iteris-atis.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<SouthCarolinaDotCameraProvider>());
        services.AddHttpClient<MissouriDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://mapping.modot.org/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<MissouriDotCameraProvider>());
        services.AddHttpClient<MissouriDotIncidentProvider>(client =>
        {
            client.BaseAddress = new Uri("https://mapping.modot.org/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => sp.GetRequiredService<MissouriDotIncidentProvider>());
        services.AddHttpClient<MichiganDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services2.arcgis.com/67lKNkQ2TO1I3lhR/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<MichiganDotCameraProvider>());
        services.AddHttpClient<NorthDakotaDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://travelfiles.dot.nd.gov/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<NorthDakotaDotCameraProvider>());
        services.AddHttpClient<NorthDakotaDotIncidentProvider>(client =>
        {
            client.BaseAddress = new Uri("https://travelfiles.dot.nd.gov/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => sp.GetRequiredService<NorthDakotaDotIncidentProvider>());
        // Not registered as an active ICameraFeedProvider (2026-09-29): CDOT retired the
        // www.cotrip.org/images/camera?imageURL=... endpoint this class's URL_Cam field points
        // at - every request now returns their new 511.cotrip.org SPA's HTML shell instead of a
        // JPEG (confirmed live: HTTP 200, content-type text/html), so every one of ~908 Colorado
        // cameras showed "FEED UNAVAILABLE" on click. The provider class and its JSON-parsing
        // tests are kept as-is (the parsing logic is still correct); only the DI wiring that
        // surfaces it on the map is disabled. A real replacement API exists at
        // https://api-511x-co.carsprogram.org (CARS511/511.cotrip.org's new backend) but its
        // camera endpoint isn't publicly documented - re-enable once a working image URL pattern
        // is found. See docs/OVERWATCH_USER_GUIDE.md's Known Limitations.
        services.AddHttpClient<ColoradoDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services.arcgis.com/DO4gTjwJVIJ7O9Ca/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddHttpClient<HawaiiDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services.arcgis.com/6I1ysurtNWNxkuwd/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<HawaiiDotCameraProvider>());
        services.AddHttpClient<TexasDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://services7.arcgis.com/bF49JeI2xZRhCsD9/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<TexasDotCameraProvider>());
        services.AddHttpClient<AlabamaDotCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://api.algotraffic.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<AlabamaDotCameraProvider>());
        services.AddHttpClient<TennesseeDotIncidentProvider>(client =>
        {
            client.BaseAddress = new Uri("https://spatial.tdot.tn.gov/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => sp.GetRequiredService<TennesseeDotIncidentProvider>());
        services.AddHttpClient<NewYorkThruwayIncidentProvider>(client =>
        {
            client.BaseAddress = new Uri("https://webdataapi.thruway.ny.gov/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => sp.GetRequiredService<NewYorkThruwayIncidentProvider>());

        // New England Compass (Maine/New Hampshire/Vermont incidents) - same shared-HttpClient +
        // per-state-factory pattern as CARS511 above; only incidents are built from this portal
        // (see NewEnglandCompassIncidentProvider's own doc comment for why cameras aren't).
        services.AddHttpClient("necompass", client =>
        {
            client.BaseAddress = new Uri("https://nec-por.ne-compass.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ITrafficIncidentProvider>(sp => new NewEnglandCompassIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("necompass"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<NewEnglandCompassIncidentProvider>>(),
            network: "Maine", sourceName: "511ME", sourceAttributionUrl: "https://newengland511.org"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new NewEnglandCompassIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("necompass"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<NewEnglandCompassIncidentProvider>>(),
            network: "NewHampshire", sourceName: "511NH", sourceAttributionUrl: "https://newengland511.org"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new NewEnglandCompassIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("necompass"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<NewEnglandCompassIncidentProvider>>(),
            network: "Vermont", sourceName: "511VT", sourceAttributionUrl: "https://newengland511.org"));

        // WZDx (Work Zone Data Exchange, a federal standard) - one shared, BaseAddress-less named
        // HttpClient since each state's feed lives on a completely different domain and this
        // provider is always called with a full absolute feed URL (GetFromJsonAsync supports an
        // absolute URI with no BaseAddress set). Per an explicit decision, these work-zone events
        // are surfaced as regular Overwatch incidents.
        // Automatic decompression: Florida's feed is served gzip-encoded even when the request
        // doesn't ask for it (confirmed live 2026-10-04), which plain HttpClient can't parse.
        // User-Agent: Wisconsin's 511 platform answers 403 without one.
        services.AddHttpClient("wzdx", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-OverwatchGrid/1.0 (+https://www.gwsapp.net)");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
        services.AddScoped<ITrafficIncidentProvider>(sp => new WzdxIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("wzdx"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<WzdxIncidentProvider>>(),
            feedUrl: "https://az511.gov/api/wzdx", sourceKey: "az", sourceName: "AZ511 WZDx", sourceAttributionUrl: "https://az511.gov"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new WzdxIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("wzdx"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<WzdxIncidentProvider>>(),
            feedUrl: "https://www.nvroads.com/api/wzdx", sourceKey: "nv", sourceName: "NVRoads WZDx", sourceAttributionUrl: "https://nvroads.com"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new WzdxIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("wzdx"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<WzdxIncidentProvider>>(),
            feedUrl: "https://udottraffic.utah.gov/wzdx/udot/v40/data", sourceKey: "ut", sourceName: "UDOT WZDx", sourceAttributionUrl: "https://udottraffic.utah.gov"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new WzdxIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("wzdx"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<WzdxIncidentProvider>>(),
            feedUrl: "https://oktraffic.org/api/Geojsons/workzones?&access_token=feOPynfHRJ5sdx8tf3IN5yOsGz89TAUuzHsN3V0jo1Fg41LcpoLhIRltaTPmDngD",
            sourceKey: "ok", sourceName: "OK Traffic WZDx", sourceAttributionUrl: "https://oktraffic.org"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new WzdxIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("wzdx"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<WzdxIncidentProvider>>(),
            feedUrl: "https://ai.blyncsy.io/wzdx/hidot/feed", sourceKey: "hi", sourceName: "HDOT WZDx", sourceAttributionUrl: "https://hidot.hawaii.gov"));
        services.AddScoped<ITrafficIncidentProvider>(sp => new WzdxIncidentProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("wzdx"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<WzdxIncidentProvider>>(),
            feedUrl: "https://511.idaho.gov/api/wzdx", sourceKey: "id", sourceName: "Idaho 511 WZDx", sourceAttributionUrl: "https://511.idaho.gov"));
        // Second WZDx batch (2026-10-04) - every key-less feed in USDOT's WZDx feed registry
        // (datahub.transportation.gov 69qe-yiui) for a state without Overwatch incidents yet,
        // each fetched live and checked against this provider's schema (string ids, road_names
        // arrays, v4.0-4.2). Left out: New York (the registry URL now serves a web app, not
        // data), New Mexico (503 at the time), Minnesota (its CARS511 events already carry
        // roadwork), and county feeds inside states already covered.
        foreach (var (feedUrl, sourceKey, sourceName, attributionUrl) in new[]
        {
            ("https://us-datacloud.one.network/fdot/feed.json?app_key=c4090b04-26de-c9ee-873b2bd9a38c", "fl", "FL511 WZDx", "https://fl511.com"),
            ("https://filter.ritis.org/wzdx_v4.1/mdot.geojson", "md", "MDOT WZDx", "https://md511.maryland.gov"),
            ("https://511wi.gov/api/wzdx", "wi", "511WI WZDx", "https://511wi.gov"),
            ("https://wzdx.wsdot.wa.gov/api/v4/WorkZoneFeed", "wa", "WSDOT WZDx", "https://wsdot.wa.gov/travel"),
            ("https://storage.googleapis.com/kytc-its-2020-openrecords/public/feeds/WZDx/kytc_wzdx_v4.1.geojson", "ky", "KYTC WZDx", "https://goky.ky.gov"),
            ("https://smartworkzones.njit.edu/nj/wzdx", "nj", "NJ Smart Work Zones WZDx", "https://smartworkzones.njit.edu"),
            ("https://ks.carsprogram.org/carsapi_v1/api/wzdx", "ks", "KanDrive WZDx", "https://www.kandrive.gov"),
            ("https://in.carsprogram.org/carsapi_v1/api/wzdx", "in", "INDOT WZDx", "https://511in.org"),
            ("https://drivenc.gov/api/wzdx", "nc", "DriveNC WZDx", "https://drivenc.gov"),
            ("https://api.mdottraffic.com/prod/v3/data/wzdx", "ms", "MDOT Traffic WZDx", "https://www.mdottraffic.com"),
            ("https://wzdx.e-dot.com/del_dot_feed_wzdx_v4.1.geojson", "de", "DelDOT WZDx", "https://deldot.gov"),
            ("https://wzdx.e-dot.com/la_dot_d_feed_wzdx_v4.1.geojson", "la", "LA DOTD WZDx", "https://www.511la.org"),
            ("https://traveler.modot.org/timconfig/feed/desktop/mo_wzdx.json", "mo", "MoDOT WZDx", "https://traveler.modot.org"),
            ("https://data.austintexas.gov/download/d9mm-cjw9", "atx", "Austin WZDx", "https://data.austintexas.gov"),
        })
        {
            services.AddScoped<ITrafficIncidentProvider>(sp => new WzdxIncidentProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("wzdx"),
                sp.GetRequiredService<IMemoryCache>(),
                sp.GetRequiredService<ILogger<WzdxIncidentProvider>>(),
                feedUrl: feedUrl, sourceKey: sourceKey, sourceName: sourceName, sourceAttributionUrl: attributionUrl));
        }

        // International cameras.
        services.AddHttpClient<DriveBcCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://catalogue.data.gov.bc.ca/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<DriveBcCameraProvider>());
        services.AddHttpClient<MadridCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://informo.madrid.es/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<MadridCameraProvider>());
        // Fintraffic's Digitraffic API returns HTTP 406 without an explicit Accept-Encoding: gzip
        // request header (confirmed live) - AutomaticDecompression is enabled on this client's own
        // handler so the gzip response body is still transparently decoded back to plain JSON.
        services.AddHttpClient<FinlandCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://tie.digitraffic.fi/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.AcceptEncoding.Add(new System.Net.Http.Headers.StringWithQualityHeaderValue("gzip"));
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<FinlandCameraProvider>());
        // Overwatch camera health (frozen/stale/offline): fetched server-side because the page
        // can't read cross-origin camera pixels. History lives in IMemoryCache.
        services.AddHttpClient<CameraHealthService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; GWSuite-Overwatch/1.0; +https://grantwatson.dev)");
        });
        // Camera health history survives restarts (camera-health.json beside World News' database).
        services.AddSingleton(new CameraHealthStateFile(configuration["Overwatch:CameraHealthPath"] is { Length: > 0 } healthPath ? healthPath
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configuration["WorldNews:DatabasePath"] ?? "/app/data/worldnews.db"))!, "camera-health.json")));
        services.AddHostedService<CameraHealthBackgroundService>();
        services.AddSingleton(sp => new CameraTimelapseStore(
            configuration["Overwatch:TimelapsePath"] ?? "/app/data/overwatch-timelapse",
            sp.GetRequiredService<ILogger<CameraTimelapseStore>>()));
        // Overwatch SAVE REPORT: copies the frame into the media library and files a Sentinel page.
        services.AddHttpClient<CameraIncidentReportService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; GWSuite-Overwatch/1.0; +https://grantwatson.dev)");
        });
        AddNovember2026CameraProviders(services);
        AddWebPush(services);
        // October 2026 international batch (each verified live 2026-10-08, no key).
        services.AddHttpClient<IcelandRoadCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://gagnaveita.vegagerdin.is/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<IcelandRoadCameraProvider>());
        services.AddHttpClient<SingaporeLtaCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://api.data.gov.sg/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<SingaporeLtaCameraProvider>());
        services.AddHttpClient<HongKongTdCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://static.data.gov.hk/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<HongKongTdCameraProvider>());
        services.AddHttpClient<EstoniaRoadCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://tarktee.ee/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<EstoniaRoadCameraProvider>());
        services.AddHttpClient<NorwayRoadCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://road-weather-and-view.atlas.vegvesen.no/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.svv.v1+json; charset=utf-8");
            client.DefaultRequestHeaders.Add("X-System-ID", "vvtraf");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<NorwayRoadCameraProvider>());
        services.AddHttpClient<NmRoadsCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://servicev5.nmroads.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<NmRoadsCameraProvider>());
        services.AddHttpClient<WestVirginia511CameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://wv511.org/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-OverwatchGrid/1.0 (+https://www.gwsapp.net)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<WestVirginia511CameraProvider>());
        // Iteris ATIS 511 states (verified live 2026-10-09, no key): the public 511 map's own
        // GeoJSON layers on {state}.cdn.iteris-atis.com. Absolute URLs, so no BaseAddress.
        services.AddHttpClient("iteris-atis", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<ICameraFeedProvider>(sp => new IterisAtisCameraProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("iteris-atis"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<IterisAtisCameraProvider>>(),
            stateCode: "sd", sourceName: "SD511", sourceAttributionUrl: "https://www.sd511.org",
            coverage: new BoundingBox(North: 46.2, South: 42.3, East: -96.2, West: -104.3)));
        // Montana's camera layer also carries neighbouring Wyoming/Idaho/North Dakota and
        // Canadian border cameras MDT republishes, hence the box reaching past the state line.
        services.AddScoped<ICameraFeedProvider>(sp => new IterisAtisCameraProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("iteris-atis"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<IterisAtisCameraProvider>>(),
            stateCode: "mt", sourceName: "511MT", sourceAttributionUrl: "https://www.511mt.net",
            coverage: new BoundingBox(North: 50.6, South: 44.0, East: -103.0, West: -116.8)));

        // The 511 platform's key-less public camera list (Grant chose key-less over registering
        // developer keys, 29-10-26; verified live on all 16 sites that day). Boxes are each site's
        // own cameras with a margin; a camera outside its box (Wisconsin lists some at 0,0) is
        // dropped. Newfoundland and North Carolina answer 500 and New Jersey 403, so they're out.
        services.AddHttpClient("511-platform", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-OverwatchGrid/1.0 (+https://www.gwsapp.net)");
        });
        foreach (var (host, name, box) in Platform511Sites)
        {
            services.AddScoped<ICameraFeedProvider>(sp => new Platform511CameraProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("511-platform"),
                sp.GetRequiredService<IMemoryCache>(),
                sp.GetRequiredService<ILogger<Platform511CameraProvider>>(),
                host, name, box));
        }

        // Highway message signs (Overwatch SIGNS layer + route watch), verified live 2026-10-09.
        services.AddHttpClient<CaltransMessageSignProvider>(client =>
        {
            client.BaseAddress = new Uri("https://cwwp2.dot.ca.gov/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<IMessageSignProvider>(sp => sp.GetRequiredService<CaltransMessageSignProvider>());
        services.AddScoped<IMessageSignProvider>(sp => new IterisMessageSignProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("iteris-atis"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<IterisMessageSignProvider>>(),
            stateCode: "mt", sourceName: "511MT", sourceAttributionUrl: "https://www.511mt.net",
            coverage: new BoundingBox(North: 49.1, South: 44.3, East: -104.0, West: -116.1)));
        services.AddScoped<MessageSignDirectoryService>();
        // Road weather stations (pavement temperature / ice risk), Iteris 511 RWIS layers.
        services.AddScoped<IRoadWeatherProvider>(sp => new IterisRoadWeatherProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("iteris-atis"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<IterisRoadWeatherProvider>>(),
            stateCode: "mt", sourceName: "511MT", sourceAttributionUrl: "https://www.511mt.net",
            coverage: new BoundingBox(North: 49.1, South: 44.3, East: -104.0, West: -116.1)));
        services.AddScoped<IRoadWeatherProvider>(sp => new IterisRoadWeatherProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("iteris-atis"),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<ILogger<IterisRoadWeatherProvider>>(),
            stateCode: "sd", sourceName: "SD511", sourceAttributionUrl: "https://www.sd511.org",
            coverage: new BoundingBox(North: 46.0, South: 42.4, East: -96.4, West: -104.1)));
        services.AddScoped<RoadWeatherDirectoryService>();
        services.AddHttpClient<CameraSnapshotDownloader>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; GWSuite-Overwatch/1.0; +https://grantwatson.dev)");
        });

        services.AddSingleton<SourceStatusTracker>();
        // Overwatch watched areas: 10-minute checks -> notification bell.
        services.AddSingleton<OverwatchAreaNotifier>();
        services.AddSingleton(sp => new IncidentCaptureManifestStore(
            configuration["Overwatch:TimelapsePath"] ?? "/app/data/overwatch-timelapse",
            sp.GetRequiredService<ILogger<IncidentCaptureManifestStore>>()));
        services.AddScoped<IncidentCaptureService>();
        // Camera watch: the Mac app's local vision model reads watched cameras; alerts go to the bell.
        services.AddSingleton(sp => new CameraWatchFrameStore(
            configuration["Overwatch:TimelapsePath"] ?? "/app/data/overwatch-timelapse",
            sp.GetRequiredService<ILogger<CameraWatchFrameStore>>()));
        services.AddScoped<CameraWatchService>();
        services.AddScoped<GwsBusinessSuite.Application.Overwatch.PhotoLocationService>();
        services.AddSingleton<GwsBusinessSuite.Application.ThreatIntel.IFileMetadataService, FileMetadataService>();
        // Overwatch time machine: incident history (buffered, flushed every minute) + the snapshot service.
        services.AddSingleton<IncidentHistoryRecorder>();
        // #6: live-layer history beside World News' database (live-history.db), so local runs and
        // tests that move that database move this one too.
        services.AddSingleton<GwsBusinessSuite.Application.LiveLayers.ILiveTrackHistory>(sp => new LiveTrackHistoryStore(
            configuration["Overwatch:LiveHistoryPath"] is { Length: > 0 } livePath ? livePath
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configuration["WorldNews:DatabasePath"] ?? "/app/data/worldnews.db"))!, "live-history.db"),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<LiveTrackHistoryStore>>()));
        services.AddSingleton<GwsBusinessSuite.Application.TrafficIncidents.IIncidentHistoryRecorder>(sp => sp.GetRequiredService<IncidentHistoryRecorder>());
        services.AddHostedService<IncidentHistoryFlushService>();
        services.AddScoped<TimeMachineService>();
        services.AddHostedService<IncidentCaptureBackgroundService>();
        services.AddScoped<OverwatchAreaService>();
        services.AddScoped<OverwatchTripService>();
        services.AddHostedService<OverwatchAreaBackgroundService>();
        services.AddSingleton<WorldNewsMapCache>();
        services.AddScoped(sp => new WorldNewsMapService(sp.GetRequiredService<WorldNewsService>().Store, sp.GetRequiredService<WorldNewsMapCache>()));
        services.AddScoped<WorldNewsContextService>();
        // The World News desk (trust plan N2, 13-11-26): a verified story as a draft article.
        services.AddScoped<WorldNewsDeskService>();
        // Overwatch briefings: facts for "Brief me" (written by the local model) + the daily morning briefing.
        services.AddScoped<OverwatchBriefingService>();
        services.AddHostedService<OverwatchBriefingBackgroundService>();
        services.AddScoped<MapNoteService>();
        services.AddScoped<MapNoteMediaService>();
        // Overwatch incident report PDF (QuestPDF); its own client fetches Esri's key-less static map export.
        services.AddHttpClient<IncidentReportService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        // Overwatch live layers, both key-less: OpenSky aircraft and Open-Meteo air quality.
        services.AddHttpClient<GwsBusinessSuite.Application.LiveLayers.AircraftService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        // Clicked-aircraft details, also key-less: adsbdb (registration, type, route) + OpenSky's track.
        services.AddHttpClient<GwsBusinessSuite.Application.LiveLayers.AircraftDetailService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        // World News (Intelligence): Google News country editions, grouped across languages on the
        // server's Ollama (embeddinggemma) every 15 minutes. See WorldNewsService.
        services.AddHttpClient(WorldNewsService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; GwsBusinessSuite-WorldNews/1.0; +https://www.gwsapp.net)");
        })
            // Feeds sent compressed (UN News, 20-11-26) were read as gzip bytes ("0x1F is an invalid
            // character"); the handler now decompresses them.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
        // Wikipedia's most-read list beside a story (07-11-26), key-less; Wikimedia asks for a UA that
        // says who's asking.
        services.AddHttpClient<WikipediaMostReadService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; GwsBusinessSuite-WorldNews/1.0; +https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // The outlets' own articles, for SentinelGPT's analysis of an event: links come from feeds, so
        // every connection (redirects included) is refused if it resolves to a private address, and a
        // site that refuses this server is left alone for a day.
        services.AddHttpClient(WorldNewsArticleReader.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 3 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; GwsBusinessSuite-WorldNews/1.0; +https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = AutomationDestinationValidator.ConnectAsync,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddSingleton<WorldNewsArticleReader>();
        services.AddSingleton<GwsBusinessSuite.Application.NewsIntelligence.IArticleReader, ArticleReaderService>();
        services.AddSingleton<WorldNewsService>();
        services.AddSingleton<GwsBusinessSuite.Application.NewsIntelligence.IWorldNewsSearch, WorldNewsAssistantSearch>();
        services.AddHostedService<WorldNewsBackgroundService>();
        // Ships: a singleton (one shared aisstream WebSocket when OVERWATCH_AISSTREAM_API_KEY is set;
        // otherwise Finland's key-less open AIS for the Baltic, read through the "open-ais" client).
        services.AddHttpClient("open-ais", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            // Digitraffic asks callers to name themselves.
            client.DefaultRequestHeaders.Add("Digitraffic-User", "GwsBusinessSuite/Overwatch");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
        services.AddSingleton(provider => new GwsBusinessSuite.Application.LiveLayers.ShipService(
            configuration["Overwatch:AisStreamApiKey"]?.Trim(),
            provider.GetRequiredService<ILogger<GwsBusinessSuite.Application.LiveLayers.ShipService>>(),
            TimeProvider.System,
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("open-ais")));
        services.AddHttpClient<GwsBusinessSuite.Application.LiveLayers.AirQualityService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        // City traffic (key-less): FHWA HPMS road volumes for every state (geo.dot.gov) and live
        // speeds where a city or country publishes them (NYC DOT, Finland's Digitraffic - one ILiveRoadSpeedProvider each).
        services.AddHttpClient<GwsBusinessSuite.Application.RoadTraffic.HpmsRoadTrafficService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        services.AddHttpClient<GwsBusinessSuite.Application.RoadTraffic.NycDotSpeedProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        services.AddTransient<GwsBusinessSuite.Application.RoadTraffic.ILiveRoadSpeedProvider>(provider =>
            provider.GetRequiredService<GwsBusinessSuite.Application.RoadTraffic.NycDotSpeedProvider>());
        // Finland's traffic stations (Digitraffic, key-less; it asks for a Digitraffic-User name).
        services.AddHttpClient<GwsBusinessSuite.Application.RoadTraffic.DigitrafficTmsSpeedProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
            client.DefaultRequestHeaders.Add(GwsBusinessSuite.Application.RoadTraffic.DigitrafficTmsSpeedProvider.UserHeader, "GwsBusinessSuite/Overwatch");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
        services.AddTransient<GwsBusinessSuite.Application.RoadTraffic.ILiveRoadSpeedProvider>(provider =>
            provider.GetRequiredService<GwsBusinessSuite.Application.RoadTraffic.DigitrafficTmsSpeedProvider>());
        services.AddTransient<GwsBusinessSuite.Application.RoadTraffic.LiveRoadSpeedService>();
        // Live flow (TomTom, worldwide): the key is passed in the query string, so this client
        // logs nothing at all - no request URL (with the key) can reach a log.
        services.AddSingleton(new GwsBusinessSuite.Application.RoadTraffic.TomTomTrafficOptions(
            configuration["Overwatch:TomTomApiKey"]?.Trim(), configuration["Overwatch:TomTomReferer"]?.Trim()));
        services.AddHttpClient<GwsBusinessSuite.Application.RoadTraffic.TomTomTrafficService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).RemoveAllLoggers();
        // Power outages: DOE/ORNL ODIN's anonymous county-level map API (key-less).
        services.AddHttpClient<GwsBusinessSuite.Application.LiveLayers.PowerOutageService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        // Overwatch hazard layers (USGS quakes, WFIGS fires, NOAA river gauges) - key-less.
        services.AddHttpClient<GwsBusinessSuite.Application.Hazards.HazardLayerService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        // Internet outages by country (IODA, key-less) and where Overwatch's signals converge (05-11-26).
        services.AddHttpClient<InternetOutageService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddScoped<SignalConvergenceService>();
        services.AddHostedService<ConvergenceRefreshService>();
        // FAA airport status and NOAA SWPC aurora/Kp for the AIR and SPACE groups (05-11-26), key-less.
        // Overwatch briefing PDF (13-11-26): Esri map export of the view.
        services.AddHttpClient<OverwatchViewBriefingPdf>(client => client.Timeout = TimeSpan.FromSeconds(30));
        // Satellite scenes on click (Planetary Computer, key-less), 13-11-26.
        services.AddHttpClient<GwsBusinessSuite.Application.Overwatch.SatelliteSceneService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Mapped surveillance cameras and plate readers (OpenStreetMap via Overpass, key-less), 04-12-26.
        services.AddHttpClient<GwsBusinessSuite.Application.Overwatch.SurveillanceCameraService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(50);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Infrastructure: power lines, substations, plants, telecom masts, pipelines (OSM via Overpass), 04-12-26.
        services.AddHttpClient<GwsBusinessSuite.Application.Overwatch.InfrastructureService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Submarine cables (TeleGeography's public cable map GeoJSON, key-less), 04-12-26.
        services.AddHttpClient<GwsBusinessSuite.Application.Overwatch.SubmarineCableService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Historical imagery releases (Esri World Imagery Wayback, key-less), 04-12-26.
        services.AddHttpClient<GwsBusinessSuite.Application.Overwatch.WaybackImageryService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Chokepoints and ports (IMF PortWatch, key-less), 13-11-26.
        services.AddHttpClient<GwsBusinessSuite.Application.LiveLayers.ChokepointService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Severe-weather warnings worldwide (WMO SWIC's public alert index), 19-11-26.
        services.AddHttpClient<WmoWarningService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<GwsBusinessSuite.Application.LiveLayers.AirportStatusService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Threat Intelligence fresh feeds (06-11-26): CIRCL new CVEs, GitHub malicious packages, and
        // SEC 8-K Item 1.05 filings once SecEdgar:ContactEmail is set.
        services.AddOptions<SecEdgarOptions>().Bind(configuration.GetSection(SecEdgarOptions.SectionName));
        services.AddSingleton<Microsoft.Extensions.Options.IPostConfigureOptions<SecEdgarOptions>, SecEdgarContactFromSite>();
        services.AddHttpClient<IThreatFeedService, ThreatFeedService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-ThreatIntel/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Satellites from CelesTrak's elements (06-11-26), fetched at most every 2 hours; since
        // 07-11-26 also NASA GIBS's capabilities (about 6 MB, every 6 hours) and the ISS crew list.
        services.AddHttpClient<SatelliteService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Key-less world layers (07-11-26): State Department travel advice, NASA FIRMS fire hotspots
        // (two files of up to about 10 MB), GDELT and UCDP conflict events, and IFRC GO's
        // humanitarian emergencies (ReliefWeb's RSS answered 406, so it isn't used).
        services.AddHttpClient<TravelAdvisoryService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<GwsBusinessSuite.Application.Hazards.FireHotspotService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<GwsBusinessSuite.Application.Hazards.ConflictEventService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<HumanitarianService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<GwsBusinessSuite.Application.LiveLayers.SpaceWeatherService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddScoped<TrafficIncidentDirectoryService>();
        services.AddScoped<CameraDirectoryService>();
        // Overwatch route watch: OSRM public router (key-less) + the camera/incident/alert directories.
        services.AddScoped<GwsBusinessSuite.Application.RouteWatch.DeparturePlannerService>();
        services.AddHttpClient<GwsBusinessSuite.Application.RouteWatch.RouteWatchService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-Overwatch/1.0 (+https://www.gwsapp.net)");
        });
        // Overpass + Wikimedia Commons - both called via a plain IHttpClientFactory.CreateClient()
        // client with full absolute URLs (two different hosts, neither needs a dedicated
        // BaseAddress/timeout), so no AddHttpClient<T> registration is needed here.
        services.AddScoped<IBusinessInfoService, OverpassBusinessInfoService>();
        services.AddScoped<ICameraFavoritesService, CameraFavoritesService>();
        // Camera sources' terms reviews and the on/off switch the camera directory reads (19-11-26).
        services.AddSingleton<CameraSourceReviewService>();
        // Loose ends (19-11-26): follow-ups, invoices, tickets and deals that slipped.
        services.AddScoped<LooseEndsService>();
        // 12-12-26: the business picture (SentinelGPT operator plan 1.3), cached across admins.
        services.AddSingleton(sp => new BusinessPictureService(
            new AppDbContextFactory(sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>()),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<GwsBusinessSuite.Application.SentinelAgent.ISentinelEventBus>()));
        services.AddScoped<CashFlowService>();
        services.AddScoped<ArticleRefreshService>();
        services.AddScoped<ClientRadarService>();
        services.AddScoped<FieldKitService>();
        services.AddSingleton<ICameraSourceSwitch>(sp => sp.GetRequiredService<CameraSourceReviewService>());
        // Threat Intelligence page. OtxApiKey/FocsecApiKey are optional, self-registered keys
        // (same "absent disables just that section" shape as CameraIntelOptions) - RDAP and the
        // defend.network feed need no key at all and already work on a fresh deployment.
        services.AddOptions<ThreatIntelOptions>()
            .Bind(configuration.GetSection(ThreatIntelOptions.SectionName));
        services.AddHttpClient<IOtxThreatIntelService, OtxThreatIntelService>(client =>
        {
            client.BaseAddress = new Uri("https://otx.alienvault.com/api/v1/");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        // No BaseAddress - RDAP (rdap.org) and Focsec (api.focsec.com) are two different hosts
        // called with full absolute URLs from within the same service. A User-Agent is required
        // here, not just polite: confirmed directly that rdap.org's Cloudflare front returns a
        // real 403 for a request with no User-Agent at all (the .NET HttpClient default), while
        // the exact same request with any User-Agent set succeeds with its normal 302 redirect.
        services.AddHttpClient<IDomainIntelService, DomainIntelService>(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-ThreatIntel/1.0 (+https://www.gwsapp.net)");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        // Thin seams around System.Net.Dns / a live SslStream handshake, purely so
        // DomainIntelService's DNS/TLS lookups are exercisable in tests without a real network
        // call - see IDnsResolver/ITlsCertificateFetcher's own doc comments.
        services.AddScoped<IDnsResolver, SystemDnsResolver>();
        services.AddScoped<ITlsCertificateFetcher, SslStreamTlsCertificateFetcher>();
        // Plain IHttpClientFactory.CreateClient() default client - same rationale as
        // OverpassBusinessInfoService above (one absolute-URL host, no dedicated config needed).
        services.AddScoped<IDefendNetworkFeedService, DefendNetworkFeedService>();
        // Free, no-key intelligence sources (approved 2026-10-04): CISA KEV + NVD + EPSS,
        // abuse.ch bulk feeds, InternetDB/Tor/Spamhaus/certspotter/urlscan/Wayback exposure
        // checks, and HIBP's public breach list. HIBP and several others reject requests without
        // a User-Agent; the abuse.ch exports are ~7MB, hence the longer timeout.
        static void ThreatIntelClient(HttpClient client, TimeSpan timeout)
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-ThreatIntel/1.0 (+https://www.gwsapp.net)");
            client.Timeout = timeout;
        }
        services.AddHttpClient<IVulnerabilityIntelService, VulnerabilityIntelService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)));
        services.AddOptions<AbuseChOptions>().Bind(configuration.GetSection(AbuseChOptions.SectionName));
        services.AddHttpClient<IMalwareFeedService, MalwareFeedService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(60)));
        services.AddHttpClient<IExposureIntelService, ExposureIntelService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)));
        services.AddHttpClient<IDataBreachFeedService, DataBreachFeedService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)));
        services.AddHttpClient<IDnsRecordLookup, DnsOverHttpsLookup>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(10)));
        // OSINT expansion phase 2a (04-12-26): network owner and abuse contact (RIPEstat, PeeringDB,
        // Team Cymru over DNS), public exploits and CISA SSVC per CVE, and CIRCL's known-file hashes.
        services.AddHttpClient<INetworkIntelService, NetworkIntelService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(15)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<IExploitIntelService, ExploitIntelService>(client =>
        {
            ThreatIntelClient(client, TimeSpan.FromSeconds(60));
            client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<IKnownFileService, KnownFileService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(10)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Phase 2b (04-12-26): public blocklists and phishing feeds, and IP activity (SANS ISC,
        // GreyNoise Community, Onionoo).
        services.AddHttpClient<IBlocklistService, BlocklistService>(client =>
        {
            ThreatIntelClient(client, TimeSpan.FromSeconds(60));
            client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<IIpActivityService, IpActivityService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(15)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Phase 2c (04-12-26): website reports (fetches the site itself, through a handler that
        // refuses non-public addresses), crypto addresses, GLEIF organisations and sanctions lists.
        services.AddHttpClient<IWebsiteReportService, WebsiteReportService>(client =>
        {
            ThreatIntelClient(client, TimeSpan.FromSeconds(30));
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(WebsiteReportService.CreateHandler);
        services.AddHttpClient<ISanctionsService, SanctionsService>(client => ThreatIntelClient(client, TimeSpan.FromMinutes(3)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHostedService<SanctionsWarmupBackgroundService>();
        services.AddHttpClient<ICryptoAddressService, CryptoAddressService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<IOrganisationIntelService, OrganisationIntelService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Source health: one small request to each key-less Threat Intel source, 04-12-26.
        services.AddHttpClient<ISourceHealthService, SourceHealthService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(15)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // MITRE ATT&CK techniques from the MISP galaxy (key-less), 04-12-26.
        // Federal awards by organization (06-12-26, USAspending.gov, key-less).
        services.AddHttpClient<IFederalAwardsService, FederalAwardsService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)));
        services.AddHttpClient<IAttackTechniqueService, AttackTechniqueService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddHttpClient<IThreatActorService, ThreatActorService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // The email (.eml) analyzer (04-12-26): parsing only, no network.
        services.AddSingleton<IEmailAnalyzer, EmailAnalyzer>();
        // Ransomware leak-site victims (RansomLook, key-less), 04-12-26.
        services.AddHttpClient<IRansomwareLeakService, RansomwareLeakService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Security news RSS with the indicators each article names (key-less), 04-12-26.
        services.AddHttpClient<ISecurityNewsService, SecurityNewsService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // CIRCL's MISP OSINT feed: curated events with actor and ATT&CK tags (key-less), 04-12-26.
        services.AddHttpClient<IMispFeedService, MispFeedService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(60)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Paste watch: new public gists and paste.gg pastes naming a watched domain (key-less), 04-12-26.
        // World News headlines by machine translation on the AI droplet (05-12-26, LibreTranslate).
        services.AddHttpClient<IMachineTranslator, LibreTranslateClient>(client => client.Timeout = TimeSpan.FromSeconds(60));
        services.AddHttpClient<IPasteWatchService, PasteWatchService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Phase 4 (04-12-26): self-checks of registered identities, lookalike domains, mail blocklists.
        services.AddHttpClient<IIdentityExposureService, IdentityExposureService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(100)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddTransient<IUsernamePresenceService>(sp => (IUsernamePresenceService)sp.GetRequiredService<IIdentityExposureService>());
        // Knowledge graph and people search (10-12-26, intelligence plan G1, G2, P).
        // The proof log (G7) and forecast ledger (G6), 11-12-26.
        services.AddSingleton<IIntelLedger, Services.Intelligence.IntelLedgerService>();
        services.AddSingleton<IIntelForecastService, Services.Intelligence.IntelForecastService>();
        services.AddSingleton<IIntelGraphService, Services.Intelligence.IntelGraphService>();
        // Standing questions, tripwires and the night shift (G3-G5, 11-12-26).
        services.AddSingleton<IntelAlertNotifier>();
        services.AddSingleton<Services.Intelligence.IntelWatchService>();
        services.AddSingleton<IIntelWatchService>(sp => sp.GetRequiredService<Services.Intelligence.IntelWatchService>());
        services.AddSingleton<IIntelTripwires>(sp => sp.GetRequiredService<Services.Intelligence.IntelWatchService>());
        services.AddSingleton<IIntelBriefService, Services.Intelligence.IntelBriefService>();
        services.AddHostedService<Services.Intelligence.IntelNightShiftBackgroundService>();
        // People search retention (11-12-26): unattached people-search reads go after 180 days.
        services.AddSingleton<Services.Intelligence.PeopleRetentionService>();
        services.AddHostedService(sp => sp.GetRequiredService<Services.Intelligence.PeopleRetentionService>());
        // A Fediverse handle names its own server, so this client only connects to public
        // addresses (the automation guard), never the droplet's own network.
        // Records about anyone (15-12-26): FEC with the api.data.gov key the deploy already writes
        // (DataGov__ApiKey, else DEMO_KEY), CourtListener with CourtListener__ApiToken.
        services.AddOptions<Services.Intelligence.PeopleRecordsOptions>().Configure(options =>
        {
            options.FecApiKey = configuration["Fec:ApiKey"] ?? configuration["DataGov:ApiKey"];
            options.CourtListenerToken = configuration["CourtListener:ApiToken"];
            options.GoogleFactCheckApiKey = configuration["GoogleFactCheck:ApiKey"];
            options.UkCompaniesHouseApiKey = configuration["UkCompaniesHouse:ApiKey"];
            options.TwilioAccountSid = configuration["Twilio:AccountSid"];
            options.TwilioAuthToken = configuration["Twilio:AuthToken"];
            options.AbstractPhoneApiKey = configuration["AbstractPhone:ApiKey"];
            options.NumverifyApiKey = configuration["Numverify:ApiKey"];
            options.XApiBearerToken = configuration["XApi:BearerToken"];
        });
        services.AddHttpClient<IPeopleSearchService, Services.Intelligence.PeopleSearchService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = AutomationDestinationValidator.ConnectAsync,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });
        services.AddScoped<IPeopleOsintService, Services.Intelligence.PeopleOsintService>();
        services.AddHttpClient<IPhoneIntelService, Services.Intelligence.PhoneIntelService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = AutomationDestinationValidator.ConnectAsync,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });
        services.AddHttpClient<ISocialOsintService, Services.Intelligence.SocialOsintService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = AutomationDestinationValidator.ConnectAsync,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });
        services.AddHttpClient<IPeopleAutonomousService, Services.Intelligence.PeopleAutonomousService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(20)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = AutomationDestinationValidator.ConnectAsync,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });
        services.AddScoped<IPersonProfileService, Services.Intelligence.PersonProfileService>();
        // People search unit C (11-12-26): list screening, adverse news over World News and the Media
        // Watch crawl, the weekly re-check of watched people, and names from case evidence.
        services.AddTransient<IPeopleListSources>(sp => (Services.Intelligence.PeopleSearchService)sp.GetRequiredService<IPeopleSearchService>());
        services.AddSingleton<IAdverseNewsSearch, Services.Intelligence.AdverseNewsSearch>();
        services.AddScoped<IPeopleScreeningService, Services.Intelligence.PeopleScreeningService>();
        services.AddSingleton<IPersonWatchService, Services.Intelligence.PersonWatchService>();
        services.AddHostedService<Services.Intelligence.PersonWatchBackgroundService>();
        services.AddScoped<IEvidenceNamesService, Services.Intelligence.EvidenceNamesService>();
        // Overwatch's People intelligence layers (unit F): the sanctions service tallies by programme country.
        services.AddTransient(sp => (ISanctionsCountryTally)sp.GetRequiredService<GwsBusinessSuite.Application.ThreatIntel.ISanctionsService>());
        services.AddScoped<IPeopleCountryLayerService, Services.Intelligence.PeopleCountryLayerService>();
        services.AddScoped<GwsBusinessSuite.Application.Overwatch.IWorldMonitorService, Services.Overwatch.WorldMonitorService>();
        services.AddScoped<IThreatIntelWorkspaceService, ThreatIntelWorkspaceService>();
        // Investigation cases (04-12-26, phase 3); the client is for Wayback "save now".
        services.AddHttpClient<IThreatCaseService, ThreatCaseService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(90)))
            .AddHttpMessageHandler<RefusedHostPauseHandler>();
        // "My exposure" monitor (2026-10-05): email posture, OSV.dev package advisories, the
        // watched-asset/stack checks and the daily digest. All free, no key.
        services.AddHttpClient<IEmailSecurityService, EmailSecurityService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(10)));
        services.AddHttpClient<IDependencyAdvisoryService, DependencyAdvisoryService>(client => ThreatIntelClient(client, TimeSpan.FromSeconds(30)));
        services.AddSingleton<IDependencyInventory, RuntimeDependencyInventory>();
        services.AddScoped<IThreatMonitorService, ThreatMonitorService>();
        services.AddScoped<ICaseIndicatorWatch, CaseIndicatorWatch>();
        services.AddScoped<IThreatInvestigator, ThreatInvestigator>();
        services.AddScoped<IThreatPlaybookService, ThreatPlaybookService>();
        services.AddSingleton<NotificationInboxCollector>();
        services.AddSingleton<AlertDigestService>();
        services.AddHostedService(sp => sp.GetRequiredService<AlertDigestService>());
        services.AddHostedService<ThreatMonitorBackgroundService>();
        // Separate, short-timeout HttpClient for fetching camera snapshot bytes - distinct from
        // IOllamaService's own 2-hour client, since the snapshot fetch itself should fail fast;
        // the vision call's own ~90s budget is enforced separately, inside the service itself.
        services.AddHttpClient<ICameraSnapshotAnalysisService, CameraSnapshotAnalysisService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        // NWS's docs ask every consumer for a descriptive User-Agent identifying the app/contact -
        // a browser fetch() can never set this (forbidden header), so alerts are always fetched
        // server-side (see NwsAlertsService's own comment). No API key needed.
        services.AddHttpClient<INwsAlertsService, NwsAlertsService>(client =>
        {
            client.BaseAddress = new Uri("https://api.weather.gov/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-OverwatchGrid/1.0 (+https://www.gwsapp.net)");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddHttpClient<INwsForecastService, NwsForecastService>(client =>
        {
            client.BaseAddress = new Uri("https://api.weather.gov/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-OverwatchGrid/1.0 (+https://www.gwsapp.net)");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddHttpClient<IRadarTimelineService, RadarTimelineService>(client =>
        {
            client.BaseAddress = new Uri("https://mesonet.agron.iastate.edu/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-OverwatchGrid/1.0 (+https://www.gwsapp.net)");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        // Both free, no API key/registration - see GeocodingService's own comment for why each
        // is called server-side rather than straight from the browser.
        services.AddHttpClient<IPhotonGeocoder, PhotonGeocoder>(client =>
        {
            client.BaseAddress = new Uri("https://photon.komoot.io/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-OverwatchGrid/1.0 (+https://www.gwsapp.net)");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddHttpClient<ICensusGeocoder, CensusGeocoder>(client =>
        {
            client.BaseAddress = new Uri("https://geocoding.geo.census.gov/");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddScoped<IGeocodingService, GeocodingService>();
        services.AddHttpClient<ISocialPublishingService, SocialPublishingService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-SocialPublisher/1.0");
        });
        services.AddHttpClient<ISocialOAuthService, SocialOAuthService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-SocialOAuth/1.0");
        });
        services.AddSingleton<SocialPublishingNotifier>();
        services.AddHostedService<SocialPublishingBackgroundService>();
        services.AddScoped<IAffiliateRotationService, AffiliateRotationService>();
        services.AddScoped<IAppGenerationService, AppGenerationService>();
        services.AddHttpClient<IAutomationHttpClient, AutomationHttpClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GwsBusinessSuite-WorkflowAutomation/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            // See AutomationDestinationValidator's own doc comment for why this - in short,
            // a one-time pre-check on the request URL doesn't cover redirects or survive
            // DNS-rebinding; validating inside ConnectCallback (on every real TCP connection
            // this handler makes) does.
            ConnectCallback = AutomationDestinationValidator.ConnectAsync,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        });
        services.AddScoped<IAutomationNodeRegistry, AutomationNodeRegistry>();
        // The Code step's sandboxed JavaScript (Jint); stateless, a fresh engine per run.
        services.AddSingleton<GwsBusinessSuite.Application.Automation.IAutomationCodeRunner, JintAutomationCodeRunner>();
        services.AddScoped<IAutomationCredentialService, AutomationCredentialService>();
        services.AddScoped<IAutomationWorkflowService, AutomationWorkflowService>();
        services.AddScoped<IAutomationExecutionService, AutomationExecutionService>();
        services.AddScoped<IAutomationTriggerService, AutomationTriggerService>();
        services.AddScoped<IAutomationTemplateService, AutomationTemplateService>();
        services.AddHostedService<AutomationScheduleBackgroundService>();
        services.AddHostedService<WikiDatabaseRecurrenceBackgroundService>();
        services.AddHostedService<AutomationResumeBackgroundService>();
        services.AddHostedService<AutomationCredentialRefreshBackgroundService>();
        services.AddHostedService<CmsScheduledPublishBackgroundService>();
        services.AddScoped<IWikiSyncedBlockService, WikiSyncedBlockService>();
        services.AddScoped<SentinelWorkspaceScope>();
        services.AddScoped<ISentinelHomeService, SentinelHomeService>();
        services.AddScoped<IWikiService, WikiService>();
        // SentinelGPT's agent (30-10-26): the runner is a singleton that opens a scope per turn, so
        // the toolsets (scoped) never share a page's DbContext.
        services.AddSingleton<GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner>();
        services.AddSingleton<GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRelay>();
        services.AddSingleton<GwsBusinessSuite.Application.SentinelAgent.SentinelAgentTurns>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.SentinelPageAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.BoardAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.SitePageAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.ResearchAgentTools>();
        // SentinelGPT's reach (05-11-26): GitHub, YouTube, Hacker News, Reddit, Bluesky, Mastodon,
        // podcasts and X through their own APIs. Keys under Reach: are optional (ReachOptions).
        services.AddOptions<Services.Reach.ReachOptions>().Bind(configuration.GetSection(Services.Reach.ReachOptions.SectionName));
        services.AddHttpClient(Services.Reach.ReachHttp.Fixed, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Services.Reach.ReachHttp.UserAgent);
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        // Hosts named by the link itself (a Mastodon server, a podcast's feed): every connection,
        // redirects included, is refused if it resolves to a private or reserved address.
        services.AddHttpClient(Services.Reach.ReachHttp.Open, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Services.Reach.ReachHttp.UserAgent);
        }).AddHttpMessageHandler<RefusedHostPauseHandler>().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = AutomationDestinationValidator.ConnectAsync,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.GitHubReach>();
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.YouTubeReach>();
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.HackerNewsReach>();
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.RedditReach>();
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.BlueskyReach>();
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.MastodonReach>();
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.PodcastReach>();
        services.AddScoped<Services.Reach.IReachChannel, Services.Reach.XReach>();
        services.AddScoped<Services.Reach.ReachService>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.ReachAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.MemoryAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.CrmAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.AutomationAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.SupportAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.TimeAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.BlogAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.MediaAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.EmailAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.SettingsAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.OverwatchAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.ThreatPlaybookAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.SentinelDatabaseAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.BillingAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.FormSubmissionAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.SchedulingAgentTools>();
        // Role coverage pass (05-11-26): comment moderation, the person's own mailbox, Growth and server health.
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.CommentAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.MailAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.InsightsAgentTools>();
        // 29-11-26: the /brief, /story, /news, /watch, /clip and /events commands' tools.
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.BriefingAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.BusinessPictureAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.WorldNewsAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.WorkflowReasoningAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.MediaWatchAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.CivicAgentTools>();
        services.AddSingleton<GwsBusinessSuite.Application.Diagnostics.ILogIssueService, Diagnostics.LogIssueService>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.OperationsAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.OperatorAgentTools>();
        // GWS 1.0 P1: sanitized incremental repository index + versioned evaluation suite.
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelRepositoryIndexService, GwsBusinessSuite.Application.SentinelAgent.SentinelRepositoryIndexService>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelEvaluationService, GwsBusinessSuite.Application.SentinelAgent.SentinelEvaluationService>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.RepositoryAgentTools>();
        // 30-11-26: "tell me when ..." standing questions (checked by SentinelRoutineRunner).
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.StandingQuestionAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.SentinelCommandLibrary>();
        // 29-11-26: routines, a person's commands run for them on a schedule into a private page.
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.SentinelRoutineLibrary>();
        // 30-11-26: Auto on the server, from the Mac's scorecard (SentinelModelChooser).
        services.AddSingleton<MacModelScores>();
        services.AddScoped<ISentinelModelChooser>(sp => new SentinelModelChooser(sp.GetRequiredService<GwsBusinessSuite.Application.Settings.ISiteSettingsService>(),
            sp.GetRequiredService<MacModelScores>(), sp.GetRequiredService<IHttpClientFactory>(), sp.GetService<OllamaFailoverMonitor>(),
            sp.GetService<AiModelUpkeepService>()));
        // The replay set (12-12-26, operator plan 1.4).
        // Singletons can't take the scoped IAppDbContextFactory: each gets one over the singleton EF factory.
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<SentinelReplayService>(sp, new AppDbContextFactory(sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>())));
        // SentinelGPT as an operator (12-12-26, plan phases 2-6): night shift, deck, trust, missions, playbooks, incidents, rehearsals.
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<SentinelOperatorService>(sp, new AppDbContextFactory(sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>())));
        services.AddHostedService(sp => sp.GetRequiredService<SentinelOperatorService>());
        services.AddSingleton<SentinelRoutineRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<SentinelRoutineRunner>());
        // 12-12-26: the app's events, and people's rules on them (SentinelGPT operator plan 1.1).
        services.AddSingleton<GwsBusinessSuite.Application.SentinelAgent.ISentinelEventBus, SentinelEventBus>();
        services.AddHostedService<SentinelEventBridge>();
        // 12-12-26: the commitments ledger (SentinelGPT operator plan 1.2).
        services.AddSingleton<SentinelCommitmentScanner>();
        services.AddHostedService(sp => sp.GetRequiredService<SentinelCommitmentScanner>());
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.CommitmentAgentTools>();
        services.AddScoped<GwsBusinessSuite.Application.SentinelAgent.ISentinelAgentToolset, Services.SentinelAgent.TriggerAgentTools>();
        // 29-11-26: tools chosen by meaning as well as by words (keeps the areas' vectors).
        services.AddSingleton<GwsBusinessSuite.Application.SentinelAgent.SentinelAreaRouter>();
        // 30-11-26: earlier chats recalled by meaning as well as words (keeps the exchanges' vectors).
        services.AddSingleton<GwsBusinessSuite.Application.SentinelAgent.SentinelRecallIndex>();
        services.AddScoped<IQuickNoteService, QuickNoteService>();
        services.AddScoped<IDailyNoteService, DailyNoteService>();
        services.AddScoped<IDailyNoteContextService, DailyNoteContextService>();
        services.AddScoped<ISentinelWebClipService, SentinelWebClipService>();
        services.AddScoped<IWikiDatabaseService, WikiDatabaseService>();
        // Boards (Kanban) over Sentinel databases - .claude/plans/kanban-boards-2026-10.md.
        // One instance per scope behind both interfaces: it is also told of every row change, to free
        // the cards waiting on one that finished (IWikiDatabaseRowsChangedHandler, 28-11-26).
        services.AddScoped<KanbanBoardService>();
        services.AddScoped<GwsBusinessSuite.Application.Boards.IKanbanBoardService>(provider => provider.GetRequiredService<KanbanBoardService>());
        services.AddScoped<GwsBusinessSuite.Application.Wiki.IWikiDatabaseRowsChangedHandler>(provider => provider.GetRequiredService<KanbanBoardService>());
        services.AddHostedService<KanbanHousekeepingBackgroundService>();
        services.AddSingleton<GwsBusinessSuite.Application.Boards.BoardNotificationNotifier>();
        services.AddScoped<GwsBusinessSuite.Application.Boards.IBoardNotificationService, BoardNotificationService>();
        services.AddHostedService<BoardNotificationBackgroundService>();
        services.AddScoped<IWikiDatabaseRecurrenceService, WikiDatabaseRecurrenceService>();
        services.AddScoped<ISentinelTemplateService, SentinelTemplateService>();
        services.AddScoped<ISentinelWorkspaceImportService, SentinelWorkspaceImportService>();
        services.AddScoped<ISentinelWorkspaceService, SentinelWorkspaceService>();
        services.AddScoped<GwsBusinessSuite.Application.SuiteSearch.ISuiteSearchService, SuiteSearchService>();
        services.AddScoped<GwsBusinessSuite.Application.SuiteSearch.ISuiteSearchAssistant, GwsBusinessSuite.Application.SuiteSearch.SuiteSearchAssistantService>();
        services.AddScoped<IHybridSearchService, HybridSemanticSearchService>();
        if (serverAiMode != ServerAiMode.None)
            services.AddHostedService<SemanticIndexBackgroundService>();
        services.AddScoped<ISentinelCollaborationService, SentinelCollaborationService>();
        // Sentinel:SystemOwner owns what the app or a sync made (private Sentinel, 12-11-26).
        services.AddScoped<ISentinelAccessService>(sp => new SentinelAccessService(sp.GetRequiredService<IAppDbContext>(), configuration["Sentinel:SystemOwner"],
            sp.GetService<GwsBusinessSuite.Application.AdminPortal.SentinelInviteNotifier>()));
        services.AddSingleton<SentinelAccessRequestNotifier>();
        // Email notifications (12-12-26): invites and looks, heard by NotificationEmailService.
        services.AddSingleton<GwsBusinessSuite.Application.AdminPortal.SentinelInviteNotifier>();
        services.AddSingleton<GwsBusinessSuite.Application.AdminPortal.SentinelLookNotifier>();
        // The "who looked" log (12-12-26): one singleton, a context per call.
        services.AddSingleton<ISentinelAccessLog>(sp => new SentinelAccessLogService(
            sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SentinelAccessLogService>>(),
            configuration["Sentinel:SystemOwner"], sp.GetService<TimeProvider>(),
            sp.GetService<GwsBusinessSuite.Application.AdminPortal.SentinelLookNotifier>()));
        services.AddScoped<ISentinelAccessRequestService>(sp => new SentinelAccessRequestService(
            sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(), sp.GetService<SentinelAccessRequestNotifier>(), configuration["Sentinel:SystemOwner"], sp.GetService<TimeProvider>()));
        services.AddScoped<ISentinelWorkspaceManager>(sp => new SentinelWorkspaceManager(sp.GetRequiredService<IAppDbContext>(), configuration["Sentinel:SystemOwner"], sp.GetService<TimeProvider>()));
        services.AddScoped<ISentinelPageVerificationService, SentinelPageVerificationService>();
        services.AddScoped<ISentinelDatabaseRuleService, SentinelDatabaseRuleService>();
        services.AddScoped<ISentinelReminderService, SentinelReminderService>();
        services.AddScoped<ISentinelPagePreviewService, SentinelPagePreviewService>();
        services.AddScoped<ISentinelPageAliasService, SentinelPageAliasService>();
        services.AddScoped<ISentinelPageExportService, SentinelPageExportService>();
        services.AddScoped<ISentinelAskService, SentinelAskService>();
        services.AddScoped<ISentinelConnectionsService, SentinelConnectionsService>();
        services.AddScoped<ISentinelInsightsService, SentinelInsightsService>();
        services.AddScoped<ISentinelNoteCleanupService, SentinelNoteCleanupService>();
        services.AddScoped<ISentinelCaretakerService, SentinelCaretakerService>();
        services.AddScoped<ISentinelMeetingNotesService, SentinelMeetingNotesService>();
        services.AddScoped<ISentinelLiveBlockService, SentinelLiveBlockService>();
        services.AddScoped<ISentinelPublishedSiteService, SentinelPublishedSiteService>();
        services.AddScoped<ISentinelPublicFormService, SentinelPublicFormService>();
        services.AddScoped<ISentinelSuggestionService, SentinelSuggestionService>();
        services.AddHostedService<SentinelReminderBackgroundService>();
        services.AddHostedService<SentinelPageVerificationBackgroundService>();
        // Media Watch's web crawler: its own SQLite index (WebCrawl:DatabasePath), a background
        // service that crawls politely, and every connection checked to be a public address.
        services.Configure<GwsBusinessSuite.Infrastructure.WebCrawl.WebCrawlOptions>(configuration.GetSection(GwsBusinessSuite.Infrastructure.WebCrawl.WebCrawlOptions.SectionName));
        services.AddHttpClient(GwsBusinessSuite.Infrastructure.WebCrawl.WebCrawler.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(GwsBusinessSuite.Infrastructure.WebCrawl.WebCrawler.UserAgent);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = AutomationDestinationValidator.ConnectAsync,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddSingleton<GwsBusinessSuite.Infrastructure.WebCrawl.WebCrawler>();
        services.AddSingleton<GwsBusinessSuite.Application.NewsIntelligence.IWebCrawlService>(provider =>
            provider.GetRequiredService<GwsBusinessSuite.Infrastructure.WebCrawl.WebCrawler>());
        services.AddHostedService<GwsBusinessSuite.Infrastructure.WebCrawl.WebCrawlBackgroundService>();
        // The .env SMTP login, lent to the two mail-in features when no mailbox is saved for them.
        services.AddSingleton<ServerMailAccount>();
        services.AddScoped<ISentinelEmailInService, SentinelEmailInService>();
        services.AddScoped<GwsBusinessSuite.Application.Support.ISupportEmailInService, SupportEmailInService>();
        services.AddScoped<ISentinelPageTypeService, SentinelPageTypeService>();
        services.AddScoped<ISentinelOfflineService, SentinelOfflineService>();
        services.AddSingleton<ISentinelPageLockCrypto, DataProtectionPageLockCrypto>();
        services.AddScoped<ISentinelPageLockService, SentinelPageLockService>();
        services.AddScoped<ISentinelLockRecoveryService, SentinelLockRecoveryService>();
        services.AddScoped<ISentinelPasskeyService, SentinelPasskeyService>();
        services.AddScoped<ISentinelDeviceKeyService, SentinelDeviceKeyService>();
        services.AddHostedService<SentinelEmailInBackgroundService>();
        services.AddHostedService<SupportEmailInBackgroundService>();
        services.AddScoped<ISentinelAiService, SentinelAiService>();
        services.AddScoped<ISentinelWritingAssistant, SentinelWritingAssistantService>();
        services.AddSingleton<SentinelCollaborationNotifier>();
        services.AddSingleton<SentinelPresenceTracker>();
        services.AddSingleton<SentinelCursorTracker>();
        services.AddScoped<ISentinelPresenceService, SentinelPresenceService>();
        var liveShowRecordingsPath = configuration["LiveShow:RecordingsPath"] ?? "/app/data/live-show-recordings";
        services.AddScoped<ILiveShowService>(sp => new LiveShowService(
            sp.GetRequiredService<IAppDbContext>(),
            liveShowRecordingsPath,
            sp.GetService<ICurrentUserAccessor>()));
        services.AddHttpClient<INewsIntelligenceService, NewsIntelligenceService>(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (compatible; GWSuite/1.0; +https://grantwatson.dev)");
            client.Timeout = TimeSpan.FromSeconds(15);
        }).AddHttpMessageHandler<ConditionalGetHandler>();
        // Media Watch extras: read state, saved articles, Trends, feed discovery, clips, digest.
        // Bluesky keyword watch (intelligence unit 19): the open Jetstream firehose, only while a topic asks.
        // A singleton, so it can't take the scoped IAppDbContextFactory: it wraps the singleton EF factory itself.
        services.AddSingleton(sp => new BlueskyFirehoseService(
            new AppDbContextFactory(sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>()),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<BlueskyFirehoseService>>()));
        services.AddSingleton<GwsBusinessSuite.Application.NewsIntelligence.IBlueskyWatchService>(sp => sp.GetRequiredService<BlueskyFirehoseService>());
        services.AddHostedService(sp => sp.GetRequiredService<BlueskyFirehoseService>());
        services.AddHttpClient<INewsWatchService, NewsWatchService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; GwsBusinessSuite-MediaWatch/1.0; +https://www.gwsapp.net)");
        });
        services.AddHttpClient<IGovernmentIntelligenceService, GovernmentIntelligenceService>(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (compatible; GWSuite/1.0; +https://grantwatson.dev)");
            client.Timeout = TimeSpan.FromSeconds(20);
        }).AddHttpMessageHandler<RefusedHostPauseHandler>().AddHttpMessageHandler<ConditionalGetHandler>();
        services.AddHostedService<GovernmentIntelligenceRefreshBackgroundService>();
        // The Civic Watch Events desk's feed sources (28-11-26): an honest name, and a site that refuses
        // the server is left alone for a day. Eventbrite (refused, 405) was dropped.
        services.AddHttpClient(LocalEventFeedReader.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"Mozilla/5.0 (compatible; {LocalEventFeedReader.ProductToken}/1.0; +https://www.gwsapp.net)");
        }).AddHttpMessageHandler<RefusedHostPauseHandler>();
        services.AddSingleton<LocalEventFeedReader>();
        services.AddSingleton<LocalEventStore>();
        services.AddSingleton<ILocalEventsService, LocalEventsService>();
        services.AddSingleton<ILocalEventsScraperService, LocalEventsScraperService>();
        services.AddHostedService<LocalEventsRefreshBackgroundService>();
        var congressApiKey = configuration["CongressApi:ApiKey"] is { Length: > 0 } key ? key : "DEMO_KEY";
        services.AddSingleton(new CongressApiSettings(congressApiKey));
        services.AddHttpClient<IFederalCivicFeedService, FederalCivicFeedService>(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (compatible; GWSuite/1.0; +https://grantwatson.dev)");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddHostedService<FederalCivicRefreshBackgroundService>();
        // Civic Watch extras: location/districts, representatives, Federal Register, Grants.gov,
        // bill watchlist, what-changed sightings, county agendas, elections.
        services.AddHttpClient<ICivicWatchService, CivicWatchService>(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (compatible; GWSuite/1.0; +https://grantwatson.dev)");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddHostedService<CivicWatchBackgroundService>();
        services.AddHttpClient<IPodcastDirectoryService, PodcastDirectoryService>(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (compatible; GWSuite/1.0; +https://grantwatson.dev)");
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddHostedService<NewsRefreshBackgroundService>();
        services.AddHostedService<BiGoalBackgroundService>();
        services.AddHostedService<TopNewsRefreshBackgroundService>();
        services.AddHostedService<CjAdsSyncBackgroundService>();
        services.AddScoped<IPodcastListenProgressService, PodcastListenProgressService>();

        return services;
    }

    // Web Push for the installed app (PWA phase 2, 07-11-26): the bell's notifications on phones,
    // tablets and computers, sent by WebPushDispatcher.
    private static void AddWebPush(IServiceCollection services)
    {
        services.AddHttpClient(WebPushService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-WebPush/1.0 (+https://grantwatson.dev)");
        });
        services.AddSingleton<WebPushService>();
        services.AddSingleton<IWebPushSender>(sp => sp.GetRequiredService<WebPushService>());
        // Email notifications (12-12-26): "email right away" kinds, privacy emails, others' looks.
        services.AddSingleton<NotificationEmailService>();
        services.AddHostedService(sp => sp.GetRequiredService<NotificationEmailService>());
        // Project Rewire reminders pushed when they come due (15-12-26).
        services.AddSingleton<RewireReminderSweep>();
        services.AddHostedService(sp => sp.GetRequiredService<RewireReminderSweep>());
        services.AddHostedService<WebPushDispatcher>();
    }

    // November 2026 camera batch (each verified live 07-11-26, no key): London, Toronto, Calgary,
    // Luxembourg. Its own method: AddInfrastructure is one very long method already.
    private static void AddNovember2026CameraProviders(IServiceCollection services)
    {
        services.AddHttpClient<TflJamCamProvider>(client =>
        {
            client.BaseAddress = new Uri("https://api.tfl.gov.uk/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<TflJamCamProvider>());
        services.AddHttpClient<TorontoTrafficCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://ckan0.cf.opendata.inter.prod-toronto.ca/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<TorontoTrafficCameraProvider>());
        services.AddHttpClient<CalgaryTrafficCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://data.calgary.ca/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<CalgaryTrafficCameraProvider>());
        // 05-12-26: three more key-less public sources (Maryland live video, wildfire cameras, Austin).
        services.AddHttpClient<MarylandChartCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://chart.maryland.gov/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<MarylandChartCameraProvider>());
        services.AddHttpClient<AlertCaliforniaCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://cameras.alertcalifornia.org/");
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<AlertCaliforniaCameraProvider>());
        services.AddHttpClient<AustinTrafficCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://data.austintexas.gov/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<AustinTrafficCameraProvider>());
        services.AddHttpClient<SpainDgtCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://nap.dgt.es/");
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<SpainDgtCameraProvider>());
        services.AddHttpClient<LithuaniaRoadCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://eismoinfo.lt/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<LithuaniaRoadCameraProvider>());
        services.AddHttpClient<SeattleTrafficCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://web.seattle.gov/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<SeattleTrafficCameraProvider>());
        services.AddHttpClient<OpenTrafficCamMapProvider>(client =>
        {
            client.BaseAddress = new Uri("https://raw.githubusercontent.com/");
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<OpenTrafficCamMapProvider>());
        services.AddHttpClient<LuxembourgCitaCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://www.cita.lu/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<LuxembourgCitaCameraProvider>());
        services.AddHttpClient<TransportForNswCameraProvider>(client =>
        {
            client.BaseAddress = new Uri("https://data.livetraffic.com/");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GWSuite-Overwatch/1.0 (+https://grantwatson.dev)");
        });
        services.AddScoped<ICameraFeedProvider>(sp => sp.GetRequiredService<TransportForNswCameraProvider>());
    }
}
