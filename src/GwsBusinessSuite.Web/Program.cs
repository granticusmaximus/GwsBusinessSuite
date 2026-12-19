using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.NativeApp;
using GwsBusinessSuite.Application.AffiliateAnalytics;
using GwsBusinessSuite.Application.AffiliateRotations;
using GwsBusinessSuite.Application.Articles;
using GwsBusinessSuite.Application.Automation;
using GwsBusinessSuite.Application.Billing;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.Comments;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.LiveShow;
using GwsBusinessSuite.Application.Localization;
using GwsBusinessSuite.Application.DeveloperApi;
using GwsBusinessSuite.Application.Mobile;
using GwsBusinessSuite.Application.MindMaps;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Resume;
using GwsBusinessSuite.Application.Privacy;
using GwsBusinessSuite.Application.SecurityAudit;
using GwsBusinessSuite.Application.Support;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Application.SuiteSearch;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Web.Services;
using GwsBusinessSuite.Web.Components;
using GwsBusinessSuite.Web.Hubs;
using GwsBusinessSuite.Web.Security;
using GwsBusinessSuite.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;


// Docker-build-time hook: `dotnet GwsBusinessSuite.Web.dll --install-playwright-browsers`
// installs the Chromium binary Microsoft.Playwright needs (LocalEventsScraperService)
// without requiring PowerShell, which the mcr.microsoft.com/dotnet/aspnet base image
// doesn't have (the usual playwright.ps1 install script needs it). Must exit before
// touching WebApplication.CreateBuilder/the DB/anything else below.
if (args is ["--install-playwright-browsers"])
{
    Environment.Exit(Microsoft.Playwright.Program.Main(["install", "chromium"]));
}

var builder = WebApplication.CreateBuilder(args);
var configuredPathBase = builder.Configuration["Hosting:PathBase"];

// Console logging alone doesn't survive a redeploy: every push recreates the gwssuite
// container, and Docker's default json-file driver discards the old container's log
// history with it. Mirroring to a rolling file under the already-persisted gwssuite-data
// volume means logs from before the most recent deploy stay readable. Factored into its
// own file (rather than `using Serilog;` here) because Serilog.ILogger collides with the
// Microsoft.Extensions.Logging.ILogger used throughout this file's endpoint handlers.
SerilogBootstrapper.Configure(builder);

// Add services to the container.
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.Configure<TurnstileOptions>(builder.Configuration.GetSection(TurnstileOptions.SectionName));
builder.Services.AddHttpClient<TurnstileService>(client => client.Timeout = TimeSpan.FromSeconds(10));
// Overwatch's key-less terrain tiles (OverwatchTerrain).
builder.Services.AddHttpClient("terrain-tiles", client => client.Timeout = TimeSpan.FromSeconds(15));

// The key ring is set up once, in AddInfrastructure (DataProtectionKeyRing); backups copy the same folder.
var dataProtectionKeysPath = GwsBusinessSuite.Infrastructure.Services.DataProtectionKeyRing.Resolve(builder.Configuration);
builder.Services.AddOptions<DatabaseBackupOptions>()
    .Bind(builder.Configuration.GetSection(DatabaseBackupOptions.SectionName))
    .PostConfigure(options => options.DataProtectionKeysPath = dataProtectionKeysPath);
builder.Services.AddScoped<DatabaseBackupService>();
builder.Services.AddScoped<IBackupOperations, BackupOperations>();
builder.Services.AddHostedService<DatabaseBackupBackgroundService>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    // Long pasted emails/documents arrive through the Blazor SignalR circuit.
    // Retain a bounded allowance above SentinelGPT's 32,000-character prompt
    // limit so JSON/UTF-8 framing cannot disconnect an otherwise valid paste.
    .AddHubOptions(options =>
    {
        options.MaximumReceiveMessageSize = 256 * 1024;
        // Browsers throttle hidden tabs (Chrome to about one timer a minute) and the Mac app's web
        // view when it's in the background, so the client's 15 s keep-alive can go quiet for a
        // minute or more. At the default 30 s the server dropped those circuits, and coming back
        // showed "Rejoining..." (prod logs 16-18 Oct 2026: 164 drops, only 2 near a server stall).
        options.ClientTimeoutInterval = TimeSpan.FromMinutes(3);
    });
// Compress server-rendered HTML, JSON/API responses, and static assets. Forwarded
// headers surface the original HTTPS scheme behind Cloudflare, so HTTPS compression
// must be enabled explicitly or production traffic would silently skip it.
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
builder.Services.AddOutputCache(options =>
{
    options.AddPolicy(OutputCachePublicContentInvalidator.Tag, policy => policy
        .Expire(TimeSpan.FromMinutes(2))
        .Tag(OutputCachePublicContentInvalidator.Tag));
});
builder.Services.AddSingleton<IPublicContentCacheInvalidator, OutputCachePublicContentInvalidator>();
builder.Services.AddSingleton<PerformanceTelemetry>();
builder.Services.AddSingleton<SentinelGptGenerationCoordinator>();
builder.Services.AddScoped<AssistantContext>();
builder.Services.AddScoped<ShortcutsState>();
builder.Services.AddScoped<NavAudienceProvider>();
// SentinelGPT's /open (29-11-26): every admin page, read from the routes.
builder.Services.AddSingleton<GwsBusinessSuite.Application.SentinelAgent.ISentinelPageDirectory, SentinelPageDirectory>();
builder.Services.AddScoped<ToastState>();
builder.Services.AddScoped<RecordPreviewService>();
builder.Services.AddSingleton(BuildStamp.For(typeof(Program).Assembly));
// The incident lead ties new log issues to the running release (12-12-26).
builder.Services.AddSingleton(sp => new GwsBusinessSuite.Infrastructure.Services.RunningRelease(sp.GetRequiredService<BuildStamp>().Commit ?? "dev"));
// Logging plan, Phase 1 (12-11-26): warnings and errors grouped into issues, and traces read
// back out of the JSON log, for /admin/logs.
builder.Services.AddSingleton<GwsBusinessSuite.Application.Diagnostics.ILogTraceReader>(new GwsBusinessSuite.Infrastructure.Diagnostics.JsonLogTraceReader(
    Path.GetDirectoryName(Path.GetFullPath(SerilogBootstrapper.JsonLogPath(SerilogBootstrapper.LogFilePath(builder.Configuration)))) ?? "."));
builder.Services.AddHostedService<GwsBusinessSuite.Web.Diagnostics.LogIssueIngestService>();
builder.Services.AddScoped<ShellStatusService>();
builder.Services.AddScoped<RightPanelState>();
builder.Services.AddOptions<LiveShowIceOptions>()
    .Bind(builder.Configuration.GetSection("LiveShow:Ice"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ILiveShowIceServerProvider, LiveShowIceServerProvider>();
builder.Services.AddCascadingAuthenticationState();
// Open pages check the account every minute (12-12-26): a turned-off account is signed out there too.
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, GwsBusinessSuite.Web.Services.PortalAuthenticationRevalidator>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ActingUser>();
builder.Services.AddScoped<ICurrentUserAccessor, CurrentUserAccessor>();
builder.Services.AddScoped<GwsBusinessSuite.Web.Services.CurrentCmsSiteAccessor>();
builder.Services.AddSingleton<GwsBusinessSuite.Web.Services.AdminThemeProvider>();
builder.Services.AddSingleton<GwsBusinessSuite.Web.Security.NativeSignInHandoff>();
builder.Services.AddSignalR();

// Content Studio article generation can take several minutes against Ollama
// (first-time model load especially). Extend the circuit's disconnect grace
// period well past that so a brief network blip over the Cloudflare Tunnel
// doesn't tear down the circuit mid-generation.
builder.Services.Configure<Microsoft.AspNetCore.Components.Server.CircuitOptions>(options =>
{
    options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(10);
});
// Evidence for the periodic "Rejoining the server..." popup - see CircuitDiagnostics.cs.
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, GwsBusinessSuite.Web.Services.CircuitDiagnosticsHandler>();
builder.Services.AddHostedService<GwsBusinessSuite.Web.Services.ServerStallMonitor>();

builder.Services.AddSingleton<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();

// The public React site (apps/public-site) calls /api/blog and /og-image directly
// against this backend's absolute URL rather than through Netlify's redirect-based
// proxy, which proved unreliable. Allow its origins to read those public endpoints.
builder.Services.AddCors(options =>
{
    // The public site only ever issues plain GET fetches against /api/blog and
    // /og-image with no custom headers, so the policy is scoped to that rather
    // than the broader AllowAnyHeader/AllowAnyMethod defaults.
    options.AddDefaultPolicy(policy => policy
        .WithOrigins(
            "https://grantwatson.dev",
            "https://www.grantwatson.dev",
            "http://localhost:5173")
        .WithMethods("GET")
        .WithHeaders("Content-Type"));
});

const string ClientPortalCookieName = "GwsBusinessSuite.ClientPortal";

builder.Services.AddAuthentication(options =>
    {
        // The Blazor Server interactive circuit's own connection endpoint (/_blazor) can't
        // carry a per-page [Authorize(AuthenticationSchemes=...)] policy - it's one shared
        // endpoint, not tied to any single route - so it always authenticates via whatever the
        // DEFAULT scheme resolves to. A plain default of the admin cookie scheme meant a
        // client-portal contact's circuit always saw an anonymous HttpContext.User (they only
        // ever hold the ClientPortal cookie), even though their page's own initial HTTP GET
        // correctly authenticated via ClientPortalAccess's scheme - so every @onclick on a
        // client-portal page ran with an empty contact id. Forwarding the default scheme based
        // on which cookie is actually present fixes this for the circuit (and for any other
        // endpoint relying on ambient default-scheme auth) without weakening admin pages, which
        // keep resolving to the admin cookie scheme exactly as before.
        options.DefaultScheme = "Dynamic";
        options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddPolicyScheme("Dynamic", "Dynamic", options =>
    {
        options.ForwardDefaultSelector = context =>
            context.Request.Cookies.ContainsKey(ClientPortalCookieName)
                ? ClientPortalAuthenticationDefaults.Scheme
                : CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(PortalSessionCookie.Configure)
    // A wholly separate cookie/scheme from the internal staff admin login above - a client
    // contact's session must never be usable against any admin-scoped policy, and vice versa.
    // No MFA here: the passwordless magic-link flow (ClientPortalAuthService) is itself the
    // second factor a real password login would otherwise need.
    .AddCookie(ClientPortalAuthenticationDefaults.Scheme, options =>
    {
        options.Cookie.Name = ClientPortalCookieName;
        options.LoginPath = "/client-portal/login";
        options.AccessDeniedPath = "/client-portal/login";
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromDays(14);
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
    })
    .AddScheme<AuthenticationSchemeOptions, DeveloperApiAuthenticationHandler>(
        DeveloperApiAuthenticationDefaults.Scheme, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("PortalAccess", policy =>
        policy.RequireAuthenticatedUser().RequireRole(AppRoles.Portal));

    options.AddPolicy("AdminOnly", policy =>
        policy.RequireAuthenticatedUser().RequireRole(AppRoles.Admin));

    options.AddPolicy("IntelligenceAccess", policy =>
        policy.RequireAuthenticatedUser().RequireRole(AppRoles.Admin, AppRoles.Intelligence));

    options.AddPolicy("ContentAccess", policy =>
        policy.RequireAuthenticatedUser().RequireRole(AppRoles.Admin, AppRoles.Author, AppRoles.Contributor));

    // Content Studio is intentionally a native-Mac capability. The device-login flow is the
    // only authentication path that issues this amr claim; an ordinary browser session keeps
    // access to Posts and the rest of ContentAccess, but cannot open the Studio by URL.
    options.AddPolicy("NativeContentStudioAccess", policy =>
        policy.RequireAuthenticatedUser()
            .RequireRole(AppRoles.Admin, AppRoles.Author, AppRoles.Contributor)
            .RequireClaim("amr", "device-secret"));

    options.AddPolicy("ContributorAccess", policy =>
        policy.RequireAuthenticatedUser().RequireRole(AppRoles.Admin, AppRoles.Contributor));

    // Deliberately named "ClientPortalAccess", not "PortalAccess" - that name is already taken
    // by the internal staff admin dashboard's own policy above and means something unrelated.
    options.AddPolicy("ClientPortalAccess", policy =>
    {
        policy.AddAuthenticationSchemes(ClientPortalAuthenticationDefaults.Scheme);
        policy.RequireAuthenticatedUser();
    });

    foreach (var scope in DeveloperApiScopes.All)
    {
        options.AddPolicy(DeveloperApiPolicies.ForScope(scope), policy =>
        {
            policy.AddAuthenticationSchemes(DeveloperApiAuthenticationDefaults.Scheme);
            policy.RequireAuthenticatedUser();
            policy.RequireClaim(DeveloperApiAuthenticationDefaults.ScopeClaim, scope);
        });
    }

    options.FallbackPolicy = options.GetPolicy("AdminOnly");
});
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler,
    AuditingAuthorizationMiddlewareResultHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler,
    BlazorCircuitAuthorizationBypassHandler>();

var healthChecks = builder.Services.AddHealthChecks()
    .AddCheck<GwsBusinessSuite.Web.HealthChecks.DatabaseHealthCheck>(
        "database",
        tags: ["ready"])
    .AddCheck<GwsBusinessSuite.Web.HealthChecks.DatabaseBackupHealthCheck>(
        "backups",
        tags: ["ready"])
    .AddCheck<GwsBusinessSuite.Web.HealthChecks.SecurityAuditHealthCheck>(
        "security-audit",
        tags: ["ready"])
    .AddCheck<GwsBusinessSuite.Web.HealthChecks.DiskSpaceHealthCheck>(
        "disk-space",
        tags: ["ready"]);
if (builder.Configuration.GetValue<ServerAiMode>($"{ServerAiOptions.SectionName}:Mode") != ServerAiMode.None)
    healthChecks.AddCheck<GwsBusinessSuite.Web.HealthChecks.OllamaHealthCheck>("ollama", tags: ["ready"]);

// Without this, the checks above only ever run when something hits /health - which nothing
// does proactively today, so an Unhealthy/Degraded result (disk space, Ollama down) could sit
// unnoticed indefinitely. This is the framework's own periodic-evaluation hook: it runs every
// check on Period and hands the report to every registered IHealthCheckPublisher.
builder.Services.Configure<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckPublisherOptions>(options =>
{
    options.Period = TimeSpan.FromMinutes(5);
});
builder.Services.AddSingleton<Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheckPublisher,
    GwsBusinessSuite.Web.HealthChecks.OperationalAlertHealthCheckPublisher>();

// HeaderName enables validating JSON API requests (which can't carry a hidden form
// field) via the X-CSRF-TOKEN header instead, for the /admin/api/articles endpoints.
builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");

builder.Services.AddRateLimiter(options =>
{
    options.AddClientErrorLimit();
    options.AddTipLimit();
    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(15),
                PermitLimit          = 5,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Page-lock recovery and the Mac's one-time handoff are rate-limited independently.
    options.AddPolicy("login-code", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromMinutes(15),
                PermitLimit = 5,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
            }));
    options.AddPolicy("login-key", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(15),
                PermitLimit          = 20,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Unauthenticated GET endpoints that hit the DB (and, for /og-image and /media,
    // decode base64 blobs up to several MB) on every request. Generous since real
    // visitors and crawlers hit these often, but bounded so a single IP can't hammer them.
    options.AddPolicy("public-read", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(1),
                PermitLimit          = 120,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Authenticated admin endpoints that mutate data. RequireAuthorization() already
    // blocks unauthenticated callers; this just dampens abuse from a single compromised
    // or scripted session.
    options.AddPolicy("admin-mutation", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(1),
                PermitLimit          = 30,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Live Show's recording-chunk upload fires every ~3 seconds for the whole duration of
    // a broadcast (see liveShow.js's MediaRecorder timeslice) - the standard 30/min
    // admin-mutation budget is too tight a margin for that cadence (any jitter risks
    // silently dropping chunks with no client-side retry), so this is a separate, more
    // generous budget instead of leaving the endpoint unlimited.
    options.AddPolicy("live-show-chunk", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(1),
                PermitLimit          = 120,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Unauthenticated POST that writes to the database (public "form" widget submissions) —
    // a much smaller budget than read traffic to keep it useless for spam/flood attempts.
    options.AddPolicy("public-write", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(5),
                PermitLimit          = 5,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Web clipper calls (Sentinel item 8): a person clipping by hand, so a generous per-IP cap
    // that still stops a leaked token from flooding the workspace.
    options.AddPolicy("sentinel-clip", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(1),
                PermitLimit          = 30,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Was previously sharing "public-write" (5 requests/5 minutes) - a budget sized for
    // spam-prone form submissions, not for /api/analytics/events firing ~1-2 times per page a
    // visitor navigates to (pageview + an engagement beacon on pagehide). Any visitor viewing
    // 3+ pages tripped it, and public-analytics.js's fetch().catch(() => {}) swallowed the
    // resulting 429 with no signal - dashboards were systematically undercounting exactly the
    // most engaged traffic. Sized the same as "public-read" (120/min): this is read-adjacent,
    // organic browsing traffic, not a spam-prone write surface.
    options.AddPolicy("analytics-ingest", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window               = TimeSpan.FromMinutes(1),
                PermitLimit          = 120,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit           = 0,
            }));

    // Each issued key carries its own requests-per-minute allowance. Authentication runs
    // before rate limiting, so the key id is a stable partition and callers behind the same
    // NAT do not consume one another's budget. Invalid keys fall back to an IP partition.
    options.AddPolicy("developer-api", context =>
    {
        var keyId = context.User.FindFirstValue(DeveloperApiAuthenticationDefaults.KeyIdClaim)
            ?? $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        var limit = int.TryParse(
            context.User.FindFirstValue(DeveloperApiAuthenticationDefaults.RateLimitClaim),
            out var configured)
            ? Math.Clamp(configured, 1, 600)
            : 30;
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: keyId,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromMinutes(1),
                PermitLimit = limit,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    });

    // A sign-in step loaded as a page goes back to the sign-in page saying how long to wait;
    // scripts and the Mac app get a 429 with a JSON error (SignInRateLimits).
    options.OnRejected = (context, cancellationToken) =>
        SignInRateLimits.RejectAsync(context.HttpContext,
            context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter : null, cancellationToken);
});
var app = builder.Build();

// Materialize the persisted key ring before the startup backup runs. Without this, a brand-new
// environment could produce a database snapshot before any cookie/secret operation had forced
// Data Protection to create its first key.
_ = app.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>()
    .CreateProtector("GwsBusinessSuite.BackupKeyRingProbe.v1").Protect("key-ring-ready");

if (args is ["--backup-create"])
{
    using var backupScope = app.Services.CreateScope();
    var backupPath = await backupScope.ServiceProvider.GetRequiredService<DatabaseBackupService>().CreateBackupAsync();
    Console.WriteLine(JsonSerializer.Serialize(new { status = "created", archivePath = backupPath }));
    return;
}

if (args is ["--backup-verify"] or ["--backup-verify", _])
{
    using var backupScope = app.Services.CreateScope();
    var backups = backupScope.ServiceProvider.GetRequiredService<DatabaseBackupService>();
    var verification = args.Length == 2
        ? await backups.VerifyBackupAsync(args[1])
        : await backups.VerifyLatestBackupAsync();
    Console.WriteLine(JsonSerializer.Serialize(verification));
    return;
}

if (args is ["--backup-migration-rehearse"] or ["--backup-migration-rehearse", _])
{
    using var backupScope = app.Services.CreateScope();
    var backups = backupScope.ServiceProvider.GetRequiredService<DatabaseBackupService>();
    var verification = args.Length == 2
        ? await backups.RehearseLatestMigrationAsync(args[1])
        : await backups.RehearseLatestMigrationOnLatestBackupAsync();
    Console.WriteLine(JsonSerializer.Serialize(verification));
    return;
}

var normalizedPathBase = NormalizePathBase(configuredPathBase);

// grantwatson.dev is served by this same app/process (see the RequireHost-gated public
// endpoints below) rather than the retired React app on Netlify — distinguished purely by
// Host header, since admin.gwsapp.net keeps its existing admin-only behavior otherwise.
string[] publicHosts = ["grantwatson.dev", "www.grantwatson.dev"];
// Development only: extra hostnames that also serve the public site, so local browsers and the
// responsive device audit can load it (".dev" is HSTS-preloaded, so a local grantwatson.dev
// mapping can't work over plain http). Ignored outside Development.
if (app.Environment.IsDevelopment()
    && app.Configuration.GetSection("PublicSite:AdditionalHosts").Get<string[]>() is { Length: > 0 } extraPublicHosts)
{
    publicHosts = [.. publicHosts, .. extraPublicHosts];
}
bool IsPublicHost(HttpContext ctx) => publicHosts.Contains(ctx.Request.Host.Host, StringComparer.OrdinalIgnoreCase);

using (var scope = app.Services.CreateScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
    await using var dbContext = await dbFactory.CreateDbContextAsync();
    // Migrations are deliberately NOT caught here - a broken migration means the data layer
    // itself is inconsistent, and the deploy pipeline's post-deploy health check + automatic
    // rollback exists specifically to catch a startup failure at this exact point. Letting it
    // fail loudly is correct.
    await MigrationHistoryCompatibility.NormalizeAsync(dbContext);
    await dbContext.Database.MigrateAsync();

    // Everything below is non-essential bootstrapping (default content, workflow templates,
    // the initial admin account) - a bug in any one step here previously prevented the whole
    // app, including completely unrelated features, from starting at all. Each step now
    // degrades independently: log and move on, rather than crash the host.
    async Task TrySeedStepAsync(string stepName, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "Startup seed step '{StepName}' failed; continuing startup without it.", stepName);
        }
    }

    await TrySeedStepAsync(nameof(EnsureGrantWatsonHomepageAsync), () => EnsureGrantWatsonHomepageAsync(dbContext, app.Configuration, app.Logger));
    await TrySeedStepAsync(nameof(EnsurePortfolioPageAsync), () => EnsurePortfolioPageAsync(dbContext, app.Logger));
    await TrySeedStepAsync(nameof(EnsurePrimaryNavMenuAsync), () => EnsurePrimaryNavMenuAsync(dbContext, app.Logger));
    await TrySeedStepAsync(nameof(EnsureGrantWatsonContactFormFieldsAsync), () => EnsureGrantWatsonContactFormFieldsAsync(dbContext, app.Logger));
    await TrySeedStepAsync(nameof(EnsureGrantWatsonFormNotificationEmailAsync), () => EnsureGrantWatsonFormNotificationEmailAsync(dbContext, app.Logger));
    await TrySeedStepAsync(nameof(EnsurePublishedPagesHavePublishedAtAsync), () => EnsurePublishedPagesHavePublishedAtAsync(dbContext, app.Logger));
    await TrySeedStepAsync(nameof(EnsureAboutPageResumeSectionAsync), () => EnsureAboutPageResumeSectionAsync(dbContext, app.Logger));
    await TrySeedStepAsync(nameof(EnsureWikiPagesHaveBlocksAsync), () => EnsureWikiPagesHaveBlocksAsync(dbContext, app.Logger));
    await TrySeedStepAsync(nameof(EnsureSentinelLearningWorkflowAsync), () => EnsureSentinelLearningWorkflowAsync(scope.ServiceProvider, app.Logger));
    await TrySeedStepAsync(nameof(EnsureUserGuidesInSentinelAsync), () => EnsureUserGuidesInSentinelAsync(scope.ServiceProvider, app.Environment, app.Logger));
    await TrySeedStepAsync(nameof(EnsureAspNetCoreRoadmapMindMapAsync), () => EnsureAspNetCoreRoadmapMindMapAsync(scope.ServiceProvider, app.Configuration, app.Logger));

    await TrySeedStepAsync("SeedAdminAccount", async () =>
    {
        if (!await dbContext.AppUsers.AnyAsync())
        {
            var hasher        = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();
            var seedUsername  = app.Configuration["AdminAuth:Username"]?.Trim();
            var seedPassword  = app.Configuration["AdminAuth:Password"];

            if (!string.IsNullOrWhiteSpace(seedUsername) && !string.IsNullOrWhiteSpace(seedPassword))
            {
                if (IsWeakSeedPassword(seedPassword, seedUsername, out var weakReason))
                {
                    app.Logger.LogError(
                        "Refusing to seed the admin account: AdminAuth:Password {Reason}. " +
                        "Set a stronger password in configuration and restart.",
                        weakReason);
                }
                else
                {
                    var admin = new AppUser { Username = seedUsername, Role = AppRoles.Admin, CreatedBy = "system" };
                    admin.PasswordHash = hasher.HashPassword(admin, seedPassword);
                    dbContext.AppUsers.Add(admin);
                    await dbContext.SaveChangesAsync();
                }
            }
        }
    });
    // E-001 workspaces (03-12-26): everyone gets a personal workspace before the first request, and
    // whoever their content is already shared with joins it as a member, so no share stops working.
    await TrySeedStepAsync("EnsureSentinelPersonalWorkspaces", async () =>
    {
        var made = await scope.ServiceProvider.GetRequiredService<GwsBusinessSuite.Application.Wiki.ISentinelWorkspaceManager>().EnsureAllPersonalWorkspacesAsync();
        if (made > 0) app.Logger.LogInformation("Gave {Count} people their personal Sentinel workspace.", made);
    });
}

// Configure the HTTP request pipeline.

// Must run before anything that reads RemoteIpAddress/Scheme (rate limiting, auth,
// HSTS) - otherwise every rate-limit partition below keys on the proxy's IP instead of
// the real client's, effectively collapsing all per-IP limits (including the login
// attempt limiter) into one shared bucket. Only honors X-Forwarded-For/-Proto when the
// *immediate* connecting peer is loopback or a Docker-assigned private-network address
// (covers both "cloudflared on the same droplet host, forwarding to localhost" and
// "cloudflared as a sibling container on the compose network" - see docker-compose.yml).
// If nothing is actually proxying yet, requests arrive directly from real external IPs,
// which never match these ranges, so the header is correctly ignored and RemoteIpAddress
// stays the real client IP either way.
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
        | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
};
forwardedHeadersOptions.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.16.0.0/12"));
forwardedHeadersOptions.KnownProxies.Add(System.Net.IPAddress.Loopback);
forwardedHeadersOptions.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
app.UseForwardedHeaders(forwardedHeadersOptions);

// Response-header hardening - added wholesale rather than per-endpoint since this app has
// no public API consumers that need cross-origin embedding or inline script injection.
// The CSP allowlist below is deliberately built from every third-party origin actually
// referenced in Components/App.razor and wwwroot/js (jsDelivr for vendored libs, Google
// Fonts, OpenStreetMap tiles/geocoding, and the House Clerk's HLS video proxy for Civic
// Watch's floor-video feature) rather than a generic 'self'-only policy, which would have
// silently broken all of those. style-src needs 'unsafe-inline' because several pages bind
// the style="" attribute directly from C# (e.g. BreakdownTable.razor, Growth.razor) - that's
// a materially different risk than allowing inline <script>, which stays disallowed.
// OnStarting (not a direct header set) so this still applies to redirects, static files, and
// error pages, not just MVC/Razor responses.
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "SAMEORIGIN";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        // geolocation=(self): Overwatch drive mode follows the device's GPS. Same origin only;
        // the browser still asks the person before sharing a location.
        // publickey-credentials-*: Sentinel page lock's Touch ID passkeys (sentinel-passkey.js).
        headers["Permissions-Policy"] = "camera=(self), microphone=(self), geolocation=(self), payment=(), publickey-credentials-create=(self), publickey-credentials-get=(self)";
        // CesiumJS (Overwatch, /admin/osint) genuinely requires 'unsafe-eval' and
        // 'wasm-unsafe-eval' to function - confirmed via real browser console errors, not
        // assumed: Cesium.js itself calls eval()/new Function() internally (unrelated to the
        // OpenStreetMapImageryProvider fix earlier), and separately compiles a WebAssembly
        // module (for compressed-texture/geometry decoding) at startup. Both are flatly blocked
        // by this app's default hardened CSP, which has neither. Scoped to exactly this one
        // route rather than loosened app-wide - every other page keeps the stricter policy.
        var isOverwatchGrid = string.Equals(context.Request.Path.Value, "/admin/osint", StringComparison.OrdinalIgnoreCase);
        var isOverwatchGridScript = string.Equals(context.Request.Path.Value, "/js/tactical-globe.js", StringComparison.OrdinalIgnoreCase);
        var isAdminDocument = context.Request.Method == HttpMethods.Get
            && context.Request.Path.StartsWithSegments("/admin")
            && context.Request.GetTypedHeaders().Accept?.Any(value =>
                value.MediaType.HasValue
                && string.Equals(value.MediaType.Value, "text/html", StringComparison.OrdinalIgnoreCase)) == true;
        var isBlazorBootstrap = string.Equals(context.Request.Path.Value, "/_framework/blazor.web.js", StringComparison.OrdinalIgnoreCase);
        var scriptSrc = isOverwatchGrid
            ? "script-src 'self' https://cdn.jsdelivr.net 'unsafe-eval' 'wasm-unsafe-eval';"
            : "script-src 'self' https://cdn.jsdelivr.net;";
        var allowTurnstile = IsPublicHost(context) || context.Request.Path.StartsWithSegments("/cms")
            || context.Request.Path.StartsWithSegments("/sentinel/form");
        // Public pages also carry CJ's affiliate deep-link script (PublicSiteHtmlRenderer
        // .CjDeepLinkScript, allowed by Grant 2026-10-05): it loads from anrdoezrs.net, which
        // 302s to yceml.net (CSP checks both), and POSTs page impressions to qksrv.net. Admin
        // pages never load it and keep the stricter policy.
        if (allowTurnstile) scriptSrc = scriptSrc.TrimEnd(';') + " https://challenges.cloudflare.com https://www.anrdoezrs.net https://www.yceml.net;";
        // A real incident: a WKWebView's persistent on-disk cache kept serving this page's
        // pre-fix CSP header indefinitely - surviving a full app quit/relaunch - while a
        // browser without that cache picked up the very same server-side fix immediately.
        // Neither this page nor its script carries any per-viewer state worth caching, so
        // never let any client cache either response, closing off this whole class of bug.
        if (isOverwatchGrid || isOverwatchGridScript || isAdminDocument || isBlazorBootstrap)
        {
            // Admin HTML contains viewer-specific data and must never be reused. The Blazor
            // bootstrap has a stable URL across deployments, so force clients (especially the
            // Mac app's persistent WKWebView cache) to revalidate it before starting a circuit.
            headers["Cache-Control"] = isBlazorBootstrap ? "no-cache" : "no-store, no-cache";
            headers["Pragma"] = "no-cache";
        }
        headers["Content-Security-Policy"] = string.Join(' ', [
            "default-src 'self';",
            scriptSrc,
            "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://fonts.googleapis.com;",
            // blob: is required for Overwatch specifically - Safari's CesiumJS texture
            // decode path creates imagery textures via blob: URLs (confirmed via real Safari
            // console errors: "Refused to load blob:... because it does not appear in the
            // img-src directive"), unlike the Chromium path, which doesn't - so this never
            // reproduced in Chromium-based testing. Without it, every tile silently fails to
            // decode and the globe renders as a bare untextured sphere.
            "img-src 'self' data: blob: https:;",
            "font-src 'self' data: https://fonts.gstatic.com https://cdn.jsdelivr.net;",
            // cdn.jsdelivr.net: Overwatch's self-hosted-via-CDN CesiumJS fetches its own
            // Workers/Assets/ThirdParty bundle at runtime from the same jsdelivr origin already
            // trusted in script-src above. server.arcgisonline.com: the globe's base imagery -
            // real satellite/aerial tiles up to zoom 23, confirmed CORS-open, no API key/
            // registration required, not a Google product. mesonet.agron.iastate.edu: the radar
            // timeline's tiles (past NEXRAD scans + HRRR future radar, see RadarTimelineService) -
            // fetched directly by the browser (confirmed CORS-open), unlike NWS alert data which
            // is proxied server-side instead (see NwsAlertsService).
            // Overwatch's own location search is geocoded server-side now (see
            // GeocodingService), so photon.komoot.io needs no browser-side entry here.
            // nominatim.openstreetmap.org and tile.openstreetmap.org are kept only for
            // wikiMapView.js's separate Wiki-page location feature, which still calls them
            // directly and is very likely hitting the same OSM Foundation usage-policy block that
            // this page's own former Nominatim/tile usage did - a real, related issue, not yet
            // fixed here. localhost:11434 / 127.0.0.1:11434: Content Studio relays draft and
            // revision generation to the Ollama on the user's own machine (local-ollama.js), so
            // the server never runs the heavy model in light server-AI mode.
            // api.cesium.com / assets(.ion).cesium.com: Overwatch 3D cities (Cesium ion terrain
            // and OSM buildings), only requested when Overwatch:CesiumIonToken is set.
            // tilecache.rainviewer.com (12-11-26): the radar for the whole planet under the US layer.
            // Live camera video hosts (05-12-26), which hls.js fetches in Chromium (Safari and the Mac app play
            // HLS natively under media-src): Maryland CHART, Tennessee SmartWay, Delaware, Norway,
            // West Virginia (roadsummary.com), Missouri (modot / Ozarks Traffic) and Seattle (streamlock.net).
            // gibs.earthdata.nasa.gov (07-11-26): a satellite's imagery laid over the Overwatch globe,
            // which Cesium fetches as tiles.
            "connect-src 'self' wss: ws: http://localhost:11434 http://127.0.0.1:11434 https://nominatim.openstreetmap.org https://*.azurewebsites.net https://cdn.jsdelivr.net https://server.arcgisonline.com https://tile.openstreetmap.org https://*.tile.openstreetmap.org https://mesonet.agron.iastate.edu https://tilecache.rainviewer.com https://wayback.maptiles.arcgis.com https://*.tiles.openrailwaymap.org https://gibs.earthdata.nasa.gov https://api.cesium.com https://assets.ion.cesium.com https://assets.cesium.com https://api.pwnedpasswords.com https://*.sha.maryland.gov https://*.skyvdn.com https://video.deldot.gov https://kamera.vegvesen.no https://*.roadsummary.com https://*.ozarkstrafficoneview.com https://*.modot.mo.gov https://traveler.modot.org https://*.streamlock.net"
                + (allowTurnstile ? " https://www.qksrv.net;" : ";"),
            "media-src 'self' blob: https:;",
            // A real incident: script-src trusting cdn.jsdelivr.net does NOT cover Worker
            // scripts - that's worker-src's own directive, and it never included jsdelivr. Cesium
            // loads its actual Worker files (terrain/heightmap vertex generation, typed-array
            // transfer capability testing) directly from there, so every one of those requests
            // was silently blocked - confirmed via real Playwright network-failure events, not
            // assumed. Nothing about this ever threw a catchable JS exception; the globe's
            // terrain/surface pipeline just never ran, leaving pins/HUD/camera movement (all
            // main-thread work) fully functional while the globe itself stayed invisible.
            "worker-src 'self' blob: https://cdn.jsdelivr.net;",
            // www.openstreetmap.org: the CMS map widget's official, key-free embed.
            // The embed providers WikiEmbedResolver knows (embed blocks, F-433 embed views): without
            // them here every YouTube/Vimeo/Spotify/Figma/CodePen/Loom embed was blocked (03-12-26).
            (allowTurnstile ? "frame-src 'self' https://challenges.cloudflare.com https://www.openstreetmap.org " : "frame-src 'self' https://www.openstreetmap.org ")
                + GwsBusinessSuite.Application.Wiki.WikiEmbedResolver.FrameSources + ";",
            "frame-ancestors 'self';",
            "object-src 'none';",
            "base-uri 'self';",
            "form-action 'self';"
        ]);
        // F-205 custom HTML blocks: their own document, sandboxed (an opaque origin, so its
        // scripts reach neither this app's cookies, storage nor pages) and allowed to run only
        // its own inline code with no network access.
        if (context.Request.Path.StartsWithSegments(GwsBusinessSuite.Application.Wiki.SentinelHtmlBlocks.RoutePrefix))
            headers["Content-Security-Policy"] = GwsBusinessSuite.Application.Wiki.SentinelHtmlBlocks.ContentSecurityPolicy;
        return Task.CompletedTask;
    });
    await next(context);
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
// API failures must remain machine-readable. In particular, do not re-execute a 401/403
// through the HTML not-found endpoint used by the browser-facing application.
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api/v1"),
    branch => branch.UseStatusCodePages(async statusContext =>
    {
        var response = statusContext.HttpContext.Response;
        response.ContentType = "application/problem+json";
        await response.WriteAsJsonAsync(new Microsoft.AspNetCore.Mvc.ProblemDetails
        {
            Type = "about:blank",
            Title = response.StatusCode switch
            {
                StatusCodes.Status401Unauthorized => "Unauthorized",
                StatusCodes.Status403Forbidden => "Forbidden",
                StatusCodes.Status404NotFound => "Not Found",
                StatusCodes.Status429TooManyRequests => "Too Many Requests",
                _ => "Request failed"
            },
            Status = response.StatusCode
        });
    }));

// grantwatson.dev gets its own styled 404 (matching public-site.css) instead of the
// admin's Bootstrap-styled not-found page — handled by one target endpoint that branches
// internally on IsPublicHost, not two UseWhen-branched re-execute targets. The two-branch
// version reliably broke auth on the admin side: a re-executed request replayed inside a
// UseWhen branch somehow lost track of the target endpoint's AllowAnonymous metadata by the
// time it reached UseAuthorization, bouncing every admin-side 404 through a login redirect.
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/api/v1"),
    branch => branch.UseStatusCodePagesWithReExecute("/__not-found", createScopeForStatusCodePages: true));
// HTTP-only in Docker — remove HTTPS redirect so the container runs cleanly on port 8080

// Serve Blazor static assets before auth checks.
app.UseResponseCompression();
app.UseStaticFiles();

if (!string.IsNullOrWhiteSpace(normalizedPathBase))
{
    app.UsePathBase(normalizedPathBase);
}

app.Use(StandaloneWorkspaceRequest.ConstrainNavigationAsync);
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseUserLogContext();
app.Use(async (context, next) =>
{
    var timer = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        await next(context);
    }
    finally
    {
        timer.Stop();
        context.RequestServices.GetRequiredService<PerformanceTelemetry>().Record(context, timer.Elapsed);
    }
});
app.UseOutputCache();
app.UseAntiforgery();
app.UseRateLimiter();

// Plain-text Healthy/Degraded/Unhealthy with no detail disclosure, intended for the deploy
// pipeline's post-deploy smoke test and any external uptime monitor.
app.MapHealthChecks("/health").AllowAnonymous();
app.MapHealthChecks("/health/live", new()
{
    Predicate = _ => false
}).AllowAnonymous();
app.MapHealthChecks("/health/ready", new()
{
    Predicate = registration => registration.Tags.Contains("ready")
}).AllowAnonymous();

app.MapDeveloperApiEndpoints();
app.MapDeveloperApiSentinelEndpoints();
app.MapDeveloperApiBoardEndpoints();
app.MapNativeOverwatchEndpoints();
app.MapDiagnosticsEndpoints();
app.MapTipEndpoints();

// Stripe billing webhooks - anonymous but signature-verified. Stripe.Event/Stripe.EventUtility/Stripe.Invoice are referenced fully-qualified here
// rather than via a top-level "using Stripe;" because GwsBusinessSuite.Domain.Entities already
// defines its own unqualified "Invoice" (our local billing record), and this file is already
// "using GwsBusinessSuite.Domain.Entities;".
app.MapPost("/webhooks/stripe", async (
    HttpContext context,
    Microsoft.Extensions.Options.IOptions<GwsBusinessSuite.Infrastructure.Services.StripeBillingOptions> stripeOptions,
    IBillingService billingService,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var maxBodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (maxBodySizeFeature is { IsReadOnly: false })
    {
        maxBodySizeFeature.MaxRequestBodySize = 1024 * 1024;
    }

    string rawBody;
    try
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        rawBody = await reader.ReadToEndAsync(cancellationToken);
    }
    catch (Exception) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    var webhookSecret = stripeOptions.Value.WebhookSecret;
    if (string.IsNullOrWhiteSpace(webhookSecret))
    {
        logger.LogWarning("Received a Stripe webhook but Stripe:WebhookSecret is not configured.");
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    Stripe.Event stripeEvent;
    try
    {
        stripeEvent = Stripe.EventUtility.ConstructEvent(
            rawBody, context.Request.Headers["Stripe-Signature"], webhookSecret);
    }
    catch (Stripe.StripeException ex)
    {
        logger.LogWarning(ex, "Rejected a Stripe webhook with an invalid signature.");
        return Results.BadRequest();
    }

    if (stripeEvent.Type == "invoice.paid" && stripeEvent.Data.Object is Stripe.Invoice stripeInvoice)
    {
        await billingService.MarkInvoicePaidByStripeIdAsync(stripeInvoice.Id, cancellationToken);
    }

    return Results.Ok();
})
    .AllowAnonymous()
    .DisableAntiforgery()
    .RequireRateLimiting("public-read");

// Private Sentinel (12-11-26): the uploader, or anyone who can view a page or database linking the
// file. AdminOnly with no check before, which let any Admin open every file.
// Threat Intelligence case evidence (04-12-26): only the case's owner gets the file, always as a
// download (evidence can be malicious, so it is never rendered in the admin origin).
app.MapGet("/admin/threat-intel/cases/{caseId:guid}/evidence/{entryId:guid}", async (
    Guid caseId,
    Guid entryId,
    GwsBusinessSuite.Application.ThreatIntel.IThreatCaseService cases,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var file = await cases.OpenEvidenceAsync(caseId, entryId, httpContext.User.Identity?.Name ?? string.Empty, cancellationToken);
    return file is null ? Results.NotFound() : Results.File(file.Content, file.ContentType, fileDownloadName: file.FileName);
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

// Map pin photos and videos (04-12-26): only the pin's owner. Shown in the page, so served inline;
// safe because only raster images and video are ever accepted (no SVG or HTML) and nosniff stops a
// browser guessing another type. (The site-wide CSP middleware sets this response's CSP.)
app.MapGet("/admin/overwatch/notes/{noteId:guid}/media/{mediaId:guid}", async (
    Guid noteId,
    Guid mediaId,
    GwsBusinessSuite.Infrastructure.Services.MapNoteMediaService media,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var file = await media.OpenAsync(httpContext.User.Identity?.Name ?? string.Empty, noteId, mediaId, cancellationToken);
    if (file is null) return Results.NotFound();
    httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
    return Results.File(file.Content, file.ContentType, enableRangeProcessing: true);
})
    .RequireAuthorization("IntelligenceAccess");

// Case report downloads (04-12-26): PDF, CSV or JSON, masked on request; only the case's owner.
app.MapGet("/admin/threat-intel/cases/{caseId:guid}/report.{format}", async (
    Guid caseId,
    string format,
    bool? masked,
    GwsBusinessSuite.Application.ThreatIntel.IThreatCaseService cases,
    HttpContext httpContext,
    TimeProvider timeProvider,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    if (format is not ("pdf" or "csv" or "json" or "stix" or "intsum")) return Results.NotFound();
    var detail = await cases.GetAsync(caseId, username, cancellationToken);
    if (detail is null) return Results.NotFound();
    var mask = masked ?? true;
    var name = GwsBusinessSuite.Application.ThreatIntel.ThreatCaseReports.FileName(detail.Case, format switch { "stix" => "stix.json", "intsum" => "intsum.md", _ => format });
    return format switch
    {
        "pdf" => Results.File(GwsBusinessSuite.Infrastructure.Services.ThreatCasePdf.Render(detail, mask, username, timeProvider.GetUtcNow()), "application/pdf", name),
        // STIX 2.1 (11-12-26) is always unmasked: it's for MISP, OpenCTI or a SIEM to act on.
        "stix" => Results.File(System.Text.Encoding.UTF8.GetBytes(GwsBusinessSuite.Application.ThreatIntel.ThreatCaseStix.Export(detail, username, timeProvider.GetUtcNow())), GwsBusinessSuite.Application.ThreatIntel.ThreatCaseStix.ContentType, name),
        // The intelligence summary (11-12-26): masked or not as the box says.
        "intsum" => Results.File(System.Text.Encoding.UTF8.GetBytes(GwsBusinessSuite.Application.ThreatIntel.ThreatCaseIntsum.Build(detail, username, timeProvider.GetUtcNow(), mask)), "text/markdown; charset=utf-8", name),
        "csv" => Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(GwsBusinessSuite.Application.ThreatIntel.ThreatCaseReports.Csv(detail, mask))).ToArray(), "text/csv", name),
        _ => Results.File(System.Text.Encoding.UTF8.GetBytes(GwsBusinessSuite.Application.ThreatIntel.ThreatCaseReports.Json(detail, mask)), "application/json", name),
    };
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

app.MapGet("/admin/sentinel/files/{id:guid}", async (
    Guid id,
    IAppDbContext dbContext,
    ISentinelAccessService access,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    if (!await access.CanViewFileAsync(id, httpContext.User.Identity?.Name ?? string.Empty, cancellationToken))
    {
        return Results.NotFound();
    }
    var file = await dbContext.SentinelImportedFiles
        .AsNoTracking()
        .Where(item => item.Id == id)
        .Select(item => new { item.FileName, item.ContentType, item.Content })
        .FirstOrDefaultAsync(cancellationToken);
    if (file is null)
    {
        return Results.NotFound();
    }

    // SVG files can contain active script. Keep them downloadable instead of rendering
    // user-controlled workspace-export markup in the authenticated admin origin.
    var canRenderInline = (file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(file.ContentType, "image/svg+xml", StringComparison.OrdinalIgnoreCase))
        || string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase)
        || file.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
        || file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    return Results.File(
        file.Content,
        file.ContentType,
        fileDownloadName: canRenderInline ? null : file.FileName,
        enableRangeProcessing: true);
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("public-read");

// F-224: the emoji Sentinel offers (page icons, ":name" in the editor). The same for everyone.
app.MapGet("/admin/api/sentinel/emoji", (HttpContext httpContext) =>
{
    httpContext.Response.Headers.CacheControl = "private, max-age=86400";
    return Results.Ok(GwsBusinessSuite.Application.Wiki.SentinelEmojis.All.Select(item => new { emoji = item.Emoji, name = item.Name, keywords = item.Keywords, category = item.Category }));
})
    .RequireAuthorization("ContentAccess");

// F-205 custom HTML: one block's saved markup as its own sandboxed document (see
// SentinelHtmlBlocks; the CSP middleware above gives this route its own policy). A page or a
// database row; only someone who can view it gets the markup, and a locked page has none to give.
app.MapGet(GwsBusinessSuite.Application.Wiki.SentinelHtmlBlocks.RoutePrefix + "/{ownerId:guid}/{blockId:guid}", async (
    Guid ownerId,
    Guid blockId,
    IAppDbContext dbContext,
    ISentinelAccessService access,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    var page = await dbContext.WikiPages.AsNoTracking()
        .Where(item => item.Id == ownerId && item.TrashedAt == null)
        .Select(item => new { item.BlocksJson })
        .FirstOrDefaultAsync(cancellationToken);
    string? blocksJson = null;
    if (page is not null)
    {
        if (await access.CanAccessAsync(ownerId, false, username, GwsBusinessSuite.Domain.Entities.SentinelAccessLevels.View, cancellationToken))
            blocksJson = page.BlocksJson;
    }
    else
    {
        var row = await dbContext.WikiDatabaseRows.AsNoTracking()
            .Where(item => item.Id == ownerId && item.TrashedAt == null)
            .Select(item => new { item.WikiDatabaseId, item.BlocksJson })
            .FirstOrDefaultAsync(cancellationToken);
        if (row is not null && await access.CanAccessAsync(row.WikiDatabaseId, true, username, GwsBusinessSuite.Domain.Entities.SentinelAccessLevels.View, cancellationToken))
            blocksJson = row.BlocksJson;
    }
    if (blocksJson is null) return Results.NotFound();
    var html = GwsBusinessSuite.Application.Wiki.SentinelHtmlBlocks.Find(GwsBusinessSuite.Application.Wiki.WikiBlockJson.ParseBlocks(blocksJson), blockId);
    if (html is null) return Results.NotFound();
    httpContext.Response.Headers.CacheControl = "private, no-cache";
    return Results.Content(GwsBusinessSuite.Application.Wiki.SentinelHtmlBlocks.Document(html), "text/html; charset=utf-8");
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("public-read");

app.MapGet("/admin/api/performance", (
    PerformanceTelemetry telemetry,
    GwsBusinessSuite.Application.NewsIntelligence.INewsIntelligenceService newsService) =>
    Results.Ok(new
    {
        generatedAt = DateTimeOffset.UtcNow,
        routes = telemetry.Snapshot(),
        newsRefresh = newsService.GetRefreshStatus()
    }))
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

app.MapGet("/admin/api/security-audit/export.csv", async (
    HttpContext httpContext,
    ISecurityAuditService securityAudit,
    CancellationToken cancellationToken) =>
{
    const int pageSize = 200;
    var pageNumber = 1;
    var all = new List<SecurityAuditEventView>();
    SecurityAuditPage page;
    do
    {
        page = await securityAudit.QueryAsync(new SecurityAuditQuery(Page: pageNumber, PageSize: pageSize), cancellationToken);
        all.AddRange(page.Events);
        pageNumber++;
    } while (all.Count < page.TotalCount);

    var csv = new StringBuilder("OccurredAtUtc,Severity,Category,Action,Outcome,Actor,TargetType,TargetId,CorrelationId,HasNetworkContext,Details\r\n");
    foreach (var item in all)
    {
        csv.AppendJoin(',', Csv(item.OccurredAt.UtcDateTime.ToString("O")), Csv(item.Severity), Csv(item.Category),
            Csv(item.Action), Csv(item.Outcome), Csv(item.ActorUsername), Csv(item.TargetType), Csv(item.TargetId),
            Csv(item.CorrelationId), Csv(item.HasProtectedNetworkContext ? "Yes" : "No"),
            Csv(JsonSerializer.Serialize(item.Details)));
        csv.Append("\r\n");
    }

    await securityAudit.RecordAsync(new SecurityAuditInput(
        SecurityAuditCategories.DataAccess, "SecurityAuditExport", SecurityAuditOutcomes.Succeeded,
        SecurityAuditSeverities.High, "SecurityAuditEvent", null,
        new Dictionary<string, string?> { ["rowCount"] = all.Count.ToString() },
        httpContext.Connection.RemoteIpAddress?.ToString()), cancellationToken);
    return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8",
        $"gws-security-audit-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.csv");
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/api/growth/export.csv", async (
    string section,
    int days,
    Guid? segmentId,
    IGrowthAnalyticsService analyticsService,
    CancellationToken cancellationToken) =>
{
    var normalizedSection = section.Trim();
    if (normalizedSection is not ("trend" or "topPages" or "topSources" or "campaigns" or "devices" or "countries" or "regions"))
    {
        return Results.BadRequest(new { error = "Unknown Growth Studio export section." });
    }

    var rangeDays = days is 7 or 30 or 90 ? days : 30;
    var to = DateTimeOffset.UtcNow.AddMinutes(1);
    var from = DateTimeOffset.UtcNow.AddDays(-rangeDays);
    var dashboard = await analyticsService.GetDashboardAsync(
        from,
        to,
        segmentId,
        breakdownLimit: 1000,
        cancellationToken);

    var csv = new StringBuilder();
    if (string.Equals(normalizedSection, "trend", StringComparison.Ordinal))
    {
        csv.Append("Date,Visitors,PageViews\r\n");
        foreach (var point in dashboard.Trend)
        {
            csv.AppendJoin(',',
                Csv(point.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                Csv(point.Visitors.ToString(CultureInfo.InvariantCulture)),
                Csv(point.PageViews.ToString(CultureInfo.InvariantCulture)));
            csv.Append("\r\n");
        }
    }
    else
    {
        IReadOnlyList<AnalyticsBreakdownRow> rows = normalizedSection switch
        {
            "topPages" => dashboard.TopPages,
            "topSources" => dashboard.TopSources,
            "campaigns" => dashboard.Campaigns,
            "devices" => dashboard.Devices,
            "countries" => dashboard.Countries,
            "regions" => dashboard.Regions,
            _ => []
        };

        csv.Append("Label,Visitors,Views,Share\r\n");
        foreach (var row in rows)
        {
            csv.AppendJoin(',',
                Csv(row.Label),
                Csv(row.Visitors.ToString(CultureInfo.InvariantCulture)),
                Csv(row.Views.ToString(CultureInfo.InvariantCulture)),
                Csv(row.Share.ToString(CultureInfo.InvariantCulture)));
            csv.Append("\r\n");
        }
    }

    return Results.File(
        Encoding.UTF8.GetBytes(csv.ToString()),
        "text/csv; charset=utf-8",
        $"gws-growth-{normalizedSection}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.csv");
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/api/privacy/requests/{requestId:guid}/export", async (
    Guid requestId,
    IPrivacyOperationsService privacy,
    CancellationToken cancellationToken) =>
{
    try
    {
        var export = await privacy.ExportSubjectDataAsync(requestId, cancellationToken);
        return Results.File(export.Content, "application/json; charset=utf-8", export.FileName);
    }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

// Phase 4.5 Notion-parity export: a page as a standalone Markdown file, a database as CSV. The same
// View check as opening it (private Sentinel, 12-11-26); before, any Admin could export any page.
app.MapGet("/admin/sentinel/pages/{wikiPageId:guid}/export.md", async (
    Guid wikiPageId,
    IWikiService wikiService,
    ISentinelAccessService access,
    GwsBusinessSuite.Application.Wiki.ISentinelAccessLog accessLog,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var page = await access.CanAccessAsync(wikiPageId, false, httpContext.User.Identity?.Name ?? string.Empty, SentinelAccessLevels.View, cancellationToken)
        ? await wikiService.GetPageAsync(wikiPageId, cancellationToken)
        : null;
    if (page is null)
    {
        return Results.NotFound();
    }
    await accessLog.RecordAsync(httpContext.User.Identity?.Name, wikiPageId, false, GwsBusinessSuite.Application.Wiki.SentinelAccessLogActions.Exported, cancellationToken);

    var markdown = WikiMarkdownExporter.ExportPage(page.Title, WikiBlockJson.ParseBlocks(page.BlocksJson));
    return Results.File(
        Encoding.UTF8.GetBytes(markdown),
        "text/markdown; charset=utf-8",
        $"{(string.IsNullOrWhiteSpace(page.Slug) ? "sentinel-page" : page.Slug)}.md");
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("public-read");

// PDF, Word, and HTML exports (Sentinel item 20 + F-357): the page, plus its sub-pages with ?subpages=true.
// ContentAccess like Sentinel itself (authors too); the service applies the same View check as
// opening the page and skips sub-pages the user can't see.
foreach (var (extension, format) in new[] { ("pdf", SentinelExportFormat.Pdf), ("docx", SentinelExportFormat.Docx), ("html", SentinelExportFormat.Html) })
{
    app.MapGet($"/admin/sentinel/pages/{{wikiPageId:guid}}/export.{extension}", async (
        Guid wikiPageId,
        bool? subpages,
        HttpContext httpContext,
        ISentinelPageExportService exports,
        CancellationToken cancellationToken) =>
    {
        var file = await exports.ExportAsync(wikiPageId, httpContext.User.Identity?.Name ?? string.Empty, format, subpages == true, cancellationToken);
        return file is null ? Results.NotFound() : Results.File(file.Content, file.ContentType, file.FileName);
    })
        .RequireAuthorization("ContentAccess")
        .RequireRateLimiting("public-read");
}

// F-355: Portable ZIP export of all Sentinel pages and databases accessible to the signed-in user.
app.MapGet("/admin/sentinel/export.zip", async (
    HttpContext httpContext,
    ISentinelPageExportService exports,
    CancellationToken cancellationToken) =>
{
    var file = await exports.ExportWorkspaceZipAsync(httpContext.User.Identity?.Name ?? string.Empty, cancellationToken);
    return Results.File(file.Content, file.ContentType, file.FileName);
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("public-read");

app.MapGet("/admin/sentinel/databases/{wikiDatabaseId:guid}/export.csv", async (
    Guid wikiDatabaseId,
    IWikiDatabaseService wikiDatabaseService,
    ISentinelAccessService access,
    GwsBusinessSuite.Application.Wiki.ISentinelAccessLog accessLog,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var database = await access.CanAccessAsync(wikiDatabaseId, true, httpContext.User.Identity?.Name ?? string.Empty, SentinelAccessLevels.View, cancellationToken)
        ? await wikiDatabaseService.GetDatabaseAsync(wikiDatabaseId, cancellationToken)
        : null;
    if (database is null)
    {
        return Results.NotFound();
    }
    await accessLog.RecordAsync(httpContext.User.Identity?.Name, wikiDatabaseId, true, GwsBusinessSuite.Application.Wiki.SentinelAccessLogActions.Exported, cancellationToken);

    var csv = WikiCsvExporter.ExportDatabase(database);
    return Results.File(
        Encoding.UTF8.GetBytes(csv),
        "text/csv; charset=utf-8",
        $"{SlugForFileName(database.Title)}.csv");
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("public-read");

// World News: one event's combined document (overview, how the coverage compares, every source
// with its link and outlet description) as a PDF made from the Markdown the page shows rendered,
// downloaded from the event on /admin/world-news. (A Markdown download until 06-11-26.)
app.MapGet("/admin/world-news/events/{eventId}/document.pdf", (string eventId, GwsBusinessSuite.Infrastructure.Services.WorldNewsService news) =>
    news.DocumentPdf(eventId) is { } document
        ? Results.File(document.Pdf, "application/pdf", document.FileName)
        : Results.NotFound())
    .RequireAuthorization("IntelligenceAccess")
    .RequireRateLimiting("public-read");

app.MapWorldNewsSharedPdf();

// The offline field kit (19-11-26): a watched area as one self-contained page the phone app keeps
// for use without signal (FieldKitService, wwwroot/js/field-kit.js, sw.js).
app.MapGet("/admin/field-kit/{areaId:guid}", async (Guid areaId, HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.FieldKitService kits, CancellationToken cancellationToken) =>
{
    var page = await kits.PageAsync(httpContext.User.Identity?.Name ?? string.Empty, areaId, cancellationToken);
    if (page is null) return Results.NotFound();
    httpContext.Response.Headers.CacheControl = "no-store";
    return Results.Content(page, "text/html; charset=utf-8");
})
    .RequireAuthorization("IntelligenceAccess");

// A note written in the field kit, sent once there's signal. The custom header can't be sent by a
// cross-site form, so this only accepts the kit's own script.
app.MapPost("/admin/api/field-kit/{areaId:guid}/notes", async (Guid areaId, FieldKitNoteRequest note, HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.FieldKitService kits, CancellationToken cancellationToken) =>
{
    if (httpContext.Request.Headers["X-Field-Kit"] != "1") return Results.BadRequest();
    if (string.IsNullOrWhiteSpace(note.Title) || note.Title.Length > 120 || (note.Body?.Length ?? 0) > 2000
        || note.Latitude is < -90 or > 90 || note.Longitude is < -180 or > 180)
        return Results.BadRequest();
    await kits.AddNoteAsync(httpContext.User.Identity?.Name ?? string.Empty, note.Title.Trim(), note.Body, note.Latitude, note.Longitude, cancellationToken);
    return Results.Ok();
})
    .RequireAuthorization("IntelligenceAccess")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/world-news/events/{eventId}/dossier.pdf", async (string eventId, HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.WorldNewsDeskService desk, CancellationToken cancellationToken) =>
{
    try
    {
        var file = await desk.ExportDossierPdfAsync(eventId, httpContext.User.Identity?.Name ?? string.Empty, cancellationToken);
        httpContext.Response.Headers.CacheControl = "no-store";
        // The evidence pack's ledger entry (19-11-26): its number and the file's SHA-256.
        httpContext.Response.Headers["X-Evidence-Pack"] = file.Pack.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Evidence-Sha256"] = file.Pack.Sha256;
        return Results.File(file.Pdf, "application/pdf", file.FileName);
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Forbid();
    }
    catch (InvalidOperationException)
    {
        return Results.NotFound();
    }
})
    .RequireAuthorization("IntelligenceAccess")
    .RequireRateLimiting("public-read");

// Web Push for the installed app (PWA phase 2, 07-11-26): js/push.js turns it on per device from
// the bell, and WebPushDispatcher sends the bell's notifications. Writes need the X-GWS-Push header,
// which makes them requests another site can't send without CORS (this app allows none), on top
// of the SameSite sign-in cookie.
var webPushApi = app.MapGroup("/admin/api/push").RequireAuthorization("PortalAccess");
webPushApi.MapGet("/key", async (GwsBusinessSuite.Infrastructure.Services.WebPushService webPush, CancellationToken ct) =>
    Results.Json(new { publicKey = await webPush.PublicKeyAsync(ct) }));
webPushApi.MapGet("/devices", async (HttpContext httpContext, GwsBusinessSuite.Infrastructure.Services.WebPushService webPush, CancellationToken ct) =>
    Results.Json((await webPush.DevicesAsync(httpContext.User.Identity?.Name ?? string.Empty, ct))
        .Select(device => new { device.Id, device.Device, device.Endpoint, addedAt = device.AddedAt.ToLocalGwsDateTime() })));
webPushApi.MapPost("/subscriptions", async (PushSubscribeRequest request, HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.WebPushService webPush, CancellationToken ct) =>
{
    if (!httpContext.Request.Headers.ContainsKey("X-GWS-Push")) return Results.BadRequest(new { error = "Missing X-GWS-Push." });
    try
    {
        var device = await webPush.SubscribeAsync(httpContext.User.Identity?.Name ?? string.Empty, request.Endpoint ?? string.Empty,
            request.Keys?.P256dh ?? string.Empty, request.Keys?.Auth ?? string.Empty, request.Device, ct);
        return Results.Json(new { device.Id, device.Device });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});
webPushApi.MapPost("/unsubscribe", async (PushUnsubscribeRequest request, HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.WebPushService webPush, CancellationToken ct) =>
{
    if (!httpContext.Request.Headers.ContainsKey("X-GWS-Push")) return Results.BadRequest(new { error = "Missing X-GWS-Push." });
    return Results.Json(new { removed = await webPush.UnsubscribeAsync(httpContext.User.Identity?.Name ?? string.Empty, request.Endpoint ?? string.Empty, ct) });
});
webPushApi.MapPost("/test", async (HttpContext httpContext, GwsBusinessSuite.Infrastructure.Services.WebPushService webPush, CancellationToken ct) =>
{
    if (!httpContext.Request.Headers.ContainsKey("X-GWS-Push")) return Results.BadRequest(new { error = "Missing X-GWS-Push." });
    var sent = await webPush.SendAsync([httpContext.User.Identity?.Name ?? string.Empty],
        new GwsBusinessSuite.Infrastructure.Services.PushNotice("GWS Business Suite", "Notifications are on. The bell's alerts now reach this device too.", "/admin", "test"), ct);
    return Results.Json(new { sent });
});

// Portable JSON export of a workflow's live draft (positions/notes included, unlike the
// position-free publish snapshot) - imported back via AutomationTemplateService-style graph
// rebuild (Automation.razor's Import button), which mints fresh node/connection ids and never
// carries CredentialId across. Same Results.File download pattern as the Sentinel export
// endpoints above.
app.MapGet("/admin/api/automation/{workflowId:guid}/export.json", async (
    Guid workflowId,
    IAutomationWorkflowService workflowService,
    CancellationToken cancellationToken) =>
{
    var workflow = await workflowService.GetAsync(workflowId, cancellationToken);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    var envelope = new AutomationWorkflowExportEnvelope(
        1,
        DateTimeOffset.UtcNow,
        new AutomationWorkflowGraphPackage(workflow.Name, workflow.Description, workflow.Nodes, workflow.Connections));
    var json = JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
    return Results.File(
        Encoding.UTF8.GetBytes(json),
        "application/json; charset=utf-8",
        $"{SlugForFileName(workflow.Name)}.workflow.json");
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

// Backs MainLayout.razor's suite-wide Cmd/Ctrl+K command palette (app.js's renderCommandResults)
// - a plain JSON GET rather than a Blazor circuit call since app.js runs outside any component's
// lifecycle and needs to work identically on every admin page. Any signed-in user, not just
// admins, since the existing nav-entry palette this widens is already available to every user.
// The person's pins and recent records (the rail's, R1b) for the empty ⌘K palette.
app.MapGet("/admin/api/shortcuts", async (
    HttpContext httpContext,
    GwsBusinessSuite.Application.AdminPortal.IUserShortcutService shortcuts,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    return Results.Json(await shortcuts.ListAsync(username, cancellationToken));
})
    .RequireAuthorization("PortalAccess")
    .RequireRateLimiting("public-read");

app.MapGet("/admin/api/suite-search", async (
    string? q,
    HttpContext httpContext,
    ISuiteSearchService suiteSearchService,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    var results = await suiteSearchService.SearchAsync(q ?? string.Empty, username, cancellationToken: cancellationToken);
    return Results.Json(GwsBusinessSuite.Application.SuiteSearch.SuiteSearchVisibility.For(
        results, httpContext.User.IsInRole(GwsBusinessSuite.Domain.Entities.AppRoles.Admin)));
})
    .RequireAuthorization("PortalAccess")
    .RequireRateLimiting("public-read");

// SentinelGPT in ⌘K (tech-forward T1b): a plain-language request ("unpaid invoices for Dana")
// becomes one structured search. The palette calls this after its keyword results are showing,
// so the budget only limits how long that extra group can take; 204 means no answer.
app.MapGet("/admin/api/suite-search/ask", async (
    string? q,
    HttpContext httpContext,
    GwsBusinessSuite.Application.SuiteSearch.ISuiteSearchAssistant assistant,
    CancellationToken cancellationToken) =>
{
    using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    budget.CancelAfter(TimeSpan.FromSeconds(15));
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    try
    {
        var answer = await assistant.AskAsync(q ?? string.Empty, username, budget.Token);
        return answer is null ? Results.NoContent() : Results.Json(answer);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.NoContent();
    }
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

// Hover previews (tech-forward T2): a contact, ticket or invoice summarised for the card.
app.MapGet("/admin/api/preview/{kind}/{id:guid}", async (string kind, Guid id, RecordPreviewService previews, CancellationToken cancellationToken) =>
    await previews.GetAsync(kind, id, cancellationToken) is { } preview ? Results.Json(preview) : Results.NotFound())
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

// An invoice as a PDF, whatever its status: Billing's list, inspector and editor link here.
app.MapGet("/admin/billing/invoices/{id:guid}/pdf", async (Guid id, IBillingService billing, CancellationToken cancellationToken) =>
    await billing.RenderPdfAsync(id, cancellationToken) is { } file ? Results.File(file.Content, "application/pdf", file.FileName) : Results.NotFound())
    .RequireAuthorization("AdminOnly");

// The shell's status strip (tech-forward T4): app.js polls this every 30 s while the tab shows.
app.MapGet("/admin/api/shell-status", async (ShellStatusService status, CancellationToken cancellationToken) =>
    Results.Json(await status.GetAsync(cancellationToken)))
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

// Part 4.8 - server-side readiness for mobile push approvals only. A future MAUI client can
// register a device, poll for pending core.approval waits, and resolve them today with no push
// delivery required (poll-based, like many mobile apps' v1 before true push is wired up); actual
// APNs/FCM delivery and the MAUI client itself are out of scope for this environment - see
// IPushNotificationSender/NoOpPushNotificationSender. AdminOnly (not the broader ContentAccess
// used elsewhere for automation) because these endpoints don't yet thread through the
// per-workflow access grants Part 4.9 added to the web editor - a safe, conservative default
// until that's built out, not an oversight.
app.MapPost("/admin/api/mobile/devices", async (
    MobileDeviceRegistrationRequest request,
    HttpContext httpContext,
    IMobilePushRegistrationService registrationService,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    var device = await registrationService.RegisterDeviceAsync(username, request.Platform, request.PushToken, request.DeviceName ?? string.Empty, cancellationToken);
    return Results.Json(device);
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

app.MapDelete("/admin/api/mobile/devices/{pushToken}", async (
    string pushToken,
    HttpContext httpContext,
    IMobilePushRegistrationService registrationService,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    await registrationService.UnregisterDeviceAsync(username, pushToken, cancellationToken);
    return Results.NoContent();
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

// The Mac app's voice notes and screen captures land in Sentinel as Quick Notes. Cookie session
// (the app reads it from its own WebView), AdminOnly like the mobile endpoints above. The
// X-GWS-Native header is an extra guard on top of the session cookie's SameSite=Lax: a page on
// another site can't add a custom header to a cross-site request without a CORS preflight this
// app never answers.
app.MapGet("/admin/api/content-studio/training-dataset.jsonl", async (
    GwsBusinessSuite.Application.ContentStudio.IContentStudioService contentStudio,
    CancellationToken cancellationToken) =>
{
    var export = await contentStudio.ExportApprovedTrainingDatasetJsonlAsync(cancellationToken);
    var bytes = System.Text.Encoding.UTF8.GetBytes(export.JsonlContent);
    return Results.File(bytes, "application/x-ndjson; charset=utf-8", export.FileName);
}).RequireAuthorization("NativeContentStudioAccess").RequireRateLimiting("public-read");

app.MapGet("/admin/api/native/session", async (
    HttpContext httpContext,
    GwsBusinessSuite.Application.AdminPortal.IUserPreferenceService preferences,
    IUserManagementService users,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var username = httpContext.User.Identity?.Name;
    var theme = string.IsNullOrWhiteSpace(username)
        ? GwsBusinessSuite.Application.AdminPortal.ThemePreferences.System
        : await preferences.GetAsync(username, GwsBusinessSuite.Application.AdminPortal.UserPreferenceKeys.Theme, cancellationToken);
    return Results.Json(new
    {
        nativeContentStudio = httpContext.User.HasClaim("amr", "device-secret"),
        // Whether this person may sign in with Touch ID (the owner, for now): each Mac app, the
        // standalone ones included, offers to set up its own key only then.
        biometricSignIn = GwsBusinessSuite.Web.Security.BiometricSignIn.IsAllowed(username, await users.GetAccountOwnerAsync(cancellationToken)),
        theme
    });
})
    .RequireAuthorization()
    .RequireRateLimiting("public-read");

app.MapPost("/admin/api/preferences/theme", async (
    HttpContext httpContext,
    GwsBusinessSuite.Application.AdminPortal.IUserPreferenceService preferences,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name;
    if (string.IsNullOrWhiteSpace(username)) return Results.Unauthorized();
    var body = await httpContext.Request.ReadFromJsonAsync<Dictionary<string, string>>(cancellationToken);
    var value = body is not null && body.TryGetValue("theme", out var t) ? t?.Trim().ToLowerInvariant() ?? "" : "";
    if (!GwsBusinessSuite.Application.AdminPortal.UserPreferenceRules.IsAllowed(
            GwsBusinessSuite.Application.AdminPortal.UserPreferenceKeys.Theme, value))
        return Results.BadRequest(new { error = "Theme must be system, dark, or light." });
    await preferences.SetAsync(username, GwsBusinessSuite.Application.AdminPortal.UserPreferenceKeys.Theme, value, cancellationToken);
    return Results.Ok(new { theme = value });
})
    .RequireAuthorization()
    .RequireRateLimiting("admin-mutation");

app.MapPost("/admin/api/native/quick-notes", async (
    NativeQuickNoteRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.IQuickNoteService quickNotes,
    GwsBusinessSuite.Application.Wiki.IDailyNoteService dailyNotes,
    GwsBusinessSuite.Application.Wiki.ISentinelMeetingNotesService meetingNotes,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var title = (request.Title ?? string.Empty).Trim();
    var markdown = request.Markdown ?? string.Empty;
    if (title.Length is 0 or > 200) return Results.BadRequest(new { error = "Give the note a title (up to 200 characters)." });
    if (markdown.Length > 200_000) return Results.BadRequest(new { error = "The note is too long to save as one page." });
    var performedBy = httpContext.User.Identity?.Name ?? "mac-app";
    // DailyNote: add it as a section of today's daily note rather than a page of its own. A note
    // linked to a contact or booking (meeting notes, Sentinel item 28) is always its own page, so
    // the link means that note and nothing else.
    var linked = request.ContactId is not null || request.BookingId is not null;
    WikiPage page;
    try
    {
        page = request.DailyNote == true && !linked
            ? await dailyNotes.AppendAsync(DateOnly.FromDateTime(DateTime.Now), title, markdown, performedBy, cancellationToken)
            : await quickNotes.AddQuickNoteAsync(title, markdown, performedBy, cancellationToken);
    }
    catch (GwsBusinessSuite.Application.Wiki.SentinelPageLockedException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    if (linked)
    {
        try { await meetingNotes.LinkAsync(page.Id, request.ContactId, request.BookingId, cancellationToken); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = $"Saved, but not linked: {ex.Message}" }); }
    }
    return Results.Json(new { id = page.Id, url = $"/admin/sentinel?page={page.Id}" });
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

// Web clipper (Sentinel item 8): the Chrome/Edge/Safari extension authenticates with a per-user
// clip token (Authorization: Bearer gwsclip_...), never the browser's cookie, and the token can
// only create clips. The extension calls from its own origin with host permission, so no CORS.
static async Task<string?> ClipUserAsync(HttpContext httpContext, GwsBusinessSuite.Application.Wiki.ISentinelWebClipService clips, CancellationToken cancellationToken)
{
    var header = httpContext.Request.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? await clips.ResolveTokenAsync(header["Bearer ".Length..].Trim(), cancellationToken)
        : null;
}

app.MapGet("/api/sentinel/clip/whoami", async (
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelWebClipService clips,
    CancellationToken cancellationToken) =>
{
    var username = await ClipUserAsync(httpContext, clips, cancellationToken);
    return username is null
        ? Results.Json(new { error = "That clip token isn't valid. Create a new one in Sentinel > Web clipper." }, statusCode: StatusCodes.Status401Unauthorized)
        : Results.Json(new { username });
})
    .AllowAnonymous()
    .RequireRateLimiting("sentinel-clip");

app.MapPost("/api/sentinel/clip", async (
    GwsBusinessSuite.Application.Wiki.SentinelClipRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelWebClipService clips,
    CancellationToken cancellationToken) =>
{
    var username = await ClipUserAsync(httpContext, clips, cancellationToken);
    if (username is null)
        return Results.Json(new { error = "That clip token isn't valid. Create a new one in Sentinel > Web clipper." }, statusCode: StatusCodes.Status401Unauthorized);
    try
    {
        var result = await clips.ClipAsync(username, request, cancellationToken);
        var origin = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";
        return Results.Json(new { id = result.PageId, title = result.Title, target = result.Target, url = $"{origin}/admin/sentinel?page={result.PageId}" });
    }
    catch (Exception ex) when (ex is GwsBusinessSuite.Application.Wiki.SentinelClipException or GwsBusinessSuite.Application.Wiki.SentinelPageLockedException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .AllowAnonymous()
    .RequireRateLimiting("sentinel-clip");

// Offline reading (Sentinel item 12): read-only copies of the pages this person keeps offline,
// for the Mac app to store and show when the server can't be reached.
// World News summaries written on the Mac (29-10-26): the Mac app's local model (gemma4) is
// accurate where the droplet's small one mixes up who did what, and costs the droplet nothing.
// The app asks for due events with the Workspace tab's session, then sends back each answer.
app.MapGet("/admin/api/native/world-news/summary-jobs", (HttpContext httpContext, GwsBusinessSuite.Infrastructure.Services.WorldNewsService news, int? limit) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    return Results.Json(news.SummaryJobsForRelay(limit ?? 5).Select(job => new
    {
        eventId = job.EventId, title = job.Title, articleCount = job.ArticleCount, system = job.SystemPrompt, prompt = job.Prompt
    }));
})
    .RequireAuthorization("AdminOnly");

app.MapPost("/admin/api/native/world-news/summaries", (NativeWorldNewsSummary request, HttpContext httpContext, GwsBusinessSuite.Infrastructure.Services.WorldNewsService news) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (string.IsNullOrWhiteSpace(request.EventId) || string.IsNullOrWhiteSpace(request.Model) || request.Model.Length > 80
        || string.IsNullOrWhiteSpace(request.Answer) || request.Answer.Length > 8000)
        return Results.BadRequest(new { error = "Send the event, the model and its answer." });
    return news.SaveRelaySummary(request.EventId, request.Answer, request.Model, request.ArticleCount) is { } error
        ? Results.BadRequest(new { error })
        : Results.Json(new { saved = true });
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

// World News headlines embedded on the Mac (30-10-26): the droplet's steadiest Ollama load. The app
// says which models it has; only with the server's own embedding model does it get headlines (and
// the server stand aside), then it sends each one's vector back to be grouped.
app.MapGet("/admin/api/native/world-news/embed-jobs", (HttpContext httpContext, GwsBusinessSuite.Infrastructure.Services.WorldNewsService news, string? models, int? limit) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var installed = (models ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    // The kinds' example headlines first while they've no vectors, then headlines to fill the batch.
    var kinds = news.KindExampleJobsForRelay(installed);
    var (model, jobs) = news.EmbedJobsForRelay(installed, Math.Max(1, (limit ?? 64) - kinds.Count));
    return Results.Json(new
    {
        model,
        jobs = kinds.Select(kind => new { id = kind.Id, title = kind.Text }).Concat(jobs.Select(job => new { id = job.Id, title = job.Title }))
    });
})
    .RequireAuthorization("AdminOnly");

app.MapPost("/admin/api/native/world-news/embeddings", async (NativeWorldNewsEmbeddings request, HttpContext httpContext, GwsBusinessSuite.Infrastructure.Services.WorldNewsService news) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (string.IsNullOrWhiteSpace(request.Model) || request.Items is not { Count: > 0 } items
        || items.Count > GwsBusinessSuite.Infrastructure.Services.WorldNewsService.MaxEmbedJobs || items.Any(item => string.IsNullOrWhiteSpace(item.Id)))
        return Results.BadRequest(new { error = "Send the model and up to 128 headline embeddings." });
    var error = await Task.Run(() => news.SaveRelayEmbeddings(request.Model, items.Select(item => (item.Id, item.Vector)).ToList()));
    return error is null ? Results.Json(new { saved = true }) : Results.BadRequest(new { error });
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

// SentinelGPT's agent on the person's Mac (30-10-26): the Mac app's relay long-polls here for model
// calls from turns started in a browser with no local model, answers each with its own Ollama and
// posts the reply. Only calls for the signed-in person are handed out (SentinelAgentRelay).
app.MapGet("/admin/api/native/agent/chat-jobs", async (HttpContext httpContext, GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRelay relay,
    string? models, string? tools, CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (httpContext.User.Identity?.Name is not { Length: > 0 } username) return Results.Unauthorized();
    static IEnumerable<string> Names(string? list) => (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(model => model.Length <= 80);
    // An Admin's Mac also takes shared work (MacRelayScope), after the person's own steps. "tools"
    // (29-11-26) names the models that can use tools; an older Mac app leaves it out.
    var call = await relay.TakeAsync(username, Names(models), cancellationToken, takesSharedWork: httpContext.User.IsInRole(AppRoles.Admin),
        toolModels: tools is null ? null : Names(tools));
    return call is { } next ? Results.Json(new { id = next.Id, payload = next.PayloadJson }) : Results.NoContent();
})
    .RequireAuthorization("ContentAccess");

// A miss from the Mac app (30-11-26, unit 9): Try another model on an answer. Kept for the person only.
app.MapPost("/admin/api/native/agent/misses", async (NativeAgentMissRequest request, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner runner, CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > 8000 || request.Answer?.Length > 40_000)
        return Results.BadRequest(new { error = "Send the question and the answer." });
    await runner.RecordMissAsync(user, request.ConversationId, request.Question, request.Answer ?? string.Empty, request.Model,
        GwsBusinessSuite.Application.SentinelAgent.SentinelMisses.TriedAnother, cancellationToken);
    return Results.Json(new { recorded = true });
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

// The Mac's model scorecard (30-11-26, Auto on the server): kept only from an Admin's Mac at the
// server's own primary-Mac address (MacModelScores), since it steers the model everyone's turns use.
app.MapPost("/admin/api/native/agent/model-scores", (NativeModelScoresRequest request, HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.MacModelScores scores) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (httpContext.User.Identity?.Name is not { Length: > 0 } username) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(request.Ollama) || request.Models is null || request.Scores is null
        || request.Models.Length > 60 || request.Scores.Length > 60)
        return Results.BadRequest(new { error = "Send the Mac's Ollama address, models and scores." });
    var refusal = scores.Accept(username, httpContext.User.IsInRole(AppRoles.Admin), request.Ollama, request.Models, request.Scores,
        request.MemoryBudgetBytes);
    return Results.Json(new { used = refusal is null, reason = refusal });
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapPost("/admin/api/native/agent/chat-jobs/{id:guid}", (Guid id, NativeAgentChatReply reply, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRelay relay) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (httpContext.User.Identity?.Name is not { Length: > 0 } username) return Results.Unauthorized();
    if (reply.Body is null == reply.Error is null || reply.Body?.Length > 2_000_000 || reply.Error?.Length > 2_000)
        return Results.BadRequest(new { error = "Send the model's reply or what went wrong." });
    return relay.Complete(username, id, reply.Body, reply.Error)
        ? Results.Json(new { delivered = true })
        : Results.NotFound(new { error = "Nothing is waiting for that any more." });
})
    .RequireAuthorization("ContentAccess");

// The Mac app's own SentinelGPT tab (30-10-26): it starts agent turns here and follows them; the
// agent runs on the server as for the side panel and thinks on that Mac through the relay above.
static GwsBusinessSuite.Application.SentinelAgent.SentinelAgentUser? NativeAgentUser(HttpContext httpContext) =>
    httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) && marker == "1" && httpContext.User.Identity?.Name is { Length: > 0 } name
        ? new GwsBusinessSuite.Application.SentinelAgent.SentinelAgentUser(name, AppRoles.Portal.Where(httpContext.User.IsInRole).ToList())
        : null;

app.MapPost("/admin/api/native/agent/turns", (NativeAgentTurnRequest request, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentTurns turns) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (request.ConversationId == Guid.Empty || string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 8000
        || request.Advice?.Length > 40_000 || request.Attachments?.Length > 200_000)
        return Results.BadRequest(new { error = "Send the chat and the message." });
    var (id, problem) = turns.Start(user, request.ConversationId, request.Message, request.Model, advice: request.Advice, attachments: request.Attachments,
        think: request.Think);
    return id is { } turnId ? Results.Json(new { id = turnId }) : Results.Conflict(new { error = problem });
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/api/native/agent/turns/{id:guid}", (Guid id, HttpContext httpContext, GwsBusinessSuite.Application.SentinelAgent.SentinelAgentTurns turns) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    return turns.Get(id, user.Username) is { } snapshot ? Results.Json(snapshot) : Results.NotFound(new { error = "That turn is gone." });
})
    .RequireAuthorization("ContentAccess");

app.MapPost("/admin/api/native/agent/turns/{id:guid}/stop", (Guid id, HttpContext httpContext, GwsBusinessSuite.Application.SentinelAgent.SentinelAgentTurns turns) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    return turns.Stop(id, user.Username) ? Results.Json(new { stopped = true }) : Results.NotFound(new { error = "That turn is gone." });
})
    .RequireAuthorization("ContentAccess");

app.MapPost("/admin/api/native/agent/actions/{id:guid}/{verb}", async (Guid id, string verb, NativeAgentActionRequest? request, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner runner, CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        var view = verb switch
        {
            "confirm" => await runner.ConfirmAsync(id, user, request?.Approve ?? false, cancellationToken),
            "undo" => await runner.UndoAsync(id, user, cancellationToken),
            _ => null
        };
        return view is null ? Results.NotFound(new { error = "Use confirm or undo." }) : Results.Json(view);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

// The Mac tab's Memory sheet, new-chat screen and "/" menu (29-11-26): what SentinelGPT remembers about
// this person and its two switches, a search of their earlier chats, and the commands they can run.
static string NativeGreetingName(string username)
{
    var name = username.Split('@')[0].Split('.', '_', '-')[0];
    return name.Length == 0 ? username : char.ToUpperInvariant(name[0]) + name[1..];
}

app.MapGet("/admin/api/native/agent/memory", async (HttpContext httpContext, GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner runner,
    CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var settings = await runner.GetMemorySettingsAsync(user, cancellationToken);
    var facts = await runner.ListMemoriesAsync(user, cancellationToken);
    return Results.Json(new { name = NativeGreetingName(user.Username), settings.RememberFacts, settings.RecallChats, facts });
})
    .RequireAuthorization("ContentAccess");

app.MapPost("/admin/api/native/agent/memory", async (NativeMemoryFact request, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner runner, CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (string.IsNullOrWhiteSpace(request.Fact) || request.Fact.Trim().Length > 300)
        return Results.BadRequest(new { error = "Write the fact in a sentence of up to 300 characters." });
    return Results.Json(await runner.RememberAsync(user, request.Fact, cancellationToken));
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapPost("/admin/api/native/agent/memory/{id:guid}/forget", async (Guid id, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner runner, CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        await runner.ForgetAsync(user, id, cancellationToken);
        return Results.Json(new { forgotten = true });
    }
    catch (InvalidOperationException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapPost("/admin/api/native/agent/memory/settings", async (NativeMemorySettings request, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner runner, CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var saved = await runner.SaveMemorySettingsAsync(user, request.RememberFacts, request.RecallChats, cancellationToken);
    return Results.Json(new { saved.RememberFacts, saved.RecallChats });
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/api/native/agent/past-chats", async (string? q, HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelAgentRunner runner, CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (string.IsNullOrWhiteSpace(q) || q.Length > 200) return Results.BadRequest(new { error = "Search for a word or two." });
    return Results.Json(await runner.SearchPastChatsAsync(user, q, cancellationToken));
})
    .RequireAuthorization("ContentAccess");

app.MapGet("/admin/api/native/agent/commands", async (HttpContext httpContext,
    GwsBusinessSuite.Application.SentinelAgent.SentinelCommandLibrary library, CancellationToken cancellationToken) =>
{
    if (NativeAgentUser(httpContext) is not { } user) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var custom = await library.ListAsync(user.Username, cancellationToken);
    return Results.Json(GwsBusinessSuite.Application.SentinelAgent.SentinelCommands.BuiltIn.Concat(custom)
        .Select(command => new { command.Name, command.Usage, command.Description, command.Custom }));
})
    .RequireAuthorization("ContentAccess");

static object OfflinePageJson(GwsBusinessSuite.Application.Wiki.SentinelOfflinePageCopy copy) =>
    new { id = copy.Id, title = copy.Title, icon = copy.Icon, updatedAtUnix = copy.UpdatedAtUnix, html = copy.Html, unchanged = copy.Unchanged };

app.MapGet("/admin/api/native/offline-pages", async (
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelOfflineService offline,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var username = httpContext.User.Identity?.Name;
    if (string.IsNullOrEmpty(username)) return Results.Unauthorized();
    var copies = await offline.GetCopiesAsync(username, cancellationToken: cancellationToken);
    return Results.Json(copies.Select(OfflinePageJson));
})
    .RequireAuthorization("ContentAccess");

// Incremental sync: the app says which page versions it already holds, and pages still at that
// version come back without their HTML. The list is still complete, so removals reach the device.
app.MapPost("/admin/api/native/offline-pages", async (
    NativeOfflinePagesRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelOfflineService offline,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var username = httpContext.User.Identity?.Name;
    if (string.IsNullOrEmpty(username)) return Results.Unauthorized();
    var known = (request.Known ?? [])
        .Take(GwsBusinessSuite.Application.Wiki.SentinelOffline.MaxPagesPerUser)
        .GroupBy(item => item.Id)
        .ToDictionary(group => group.Key, group => group.First().UpdatedAtUnix);
    var copies = await offline.GetCopiesAsync(username, known, cancellationToken);
    return Results.Json(copies.Select(OfflinePageJson));
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

static string? NativeLockSession(HttpContext httpContext) =>
    httpContext.User.FindFirst(GwsBusinessSuite.Application.Wiki.SentinelPageLock.SessionClaim)?.Value;

static bool IsNativeCall(HttpContext httpContext) =>
    httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) && marker == "1";

// Page-lock credentials are separate from sign-in and use the current authorized session.
app.MapPost("/admin/api/native/lock-device", async (
    NativeLockDeviceRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelDeviceKeyService deviceKeys,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        var view = await deviceKeys.RegisterAsync(httpContext.User.Identity!.Name!, NativeLockSession(httpContext),
            request.Name ?? "Mac", request.PublicKey ?? string.Empty, request.Storage ?? string.Empty, cancellationToken);
        return Results.Json(new { id = view.Id, name = view.Name, storage = view.Storage, username = httpContext.User.Identity!.Name });
    }
    catch (GwsBusinessSuite.Application.Wiki.SentinelLockException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapPost("/admin/api/native/lock-challenge", async (
    NativeLockChallengeRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelDeviceKeyService deviceKeys,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        var challenge = await deviceKeys.CreateChallengeAsync(httpContext.User.Identity!.Name!, NativeLockSession(httpContext), request.KeyId, cancellationToken);
        return Results.Json(new { challenge });
    }
    catch (GwsBusinessSuite.Application.Wiki.SentinelLockException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapPost("/admin/api/native/lock-unlock", async (
    NativeLockUnlockRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelDeviceKeyService deviceKeys,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        var expires = await deviceKeys.UnlockAsync(httpContext.User.Identity!.Name!, NativeLockSession(httpContext), request.KeyId, request.Signature ?? string.Empty, cancellationToken);
        return Results.Json(new { expiresAtUnix = expires });
    }
    catch (GwsBusinessSuite.Application.Wiki.SentinelLockException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

// The Mac app's "Set Up Touch ID..." when a PIN already exists: the PIN confirms it's the owner
// (an unlock in this session) before another way to unlock can be added.
app.MapPost("/admin/api/native/lock-unlock-pin", async (
    NativeLockPinRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelPageLockService pageLocks,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        var expires = await pageLocks.UnlockWithPinAsync(httpContext.User.Identity!.Name!, NativeLockSession(httpContext),
            request.Pin ?? string.Empty, httpContext.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        return Results.Json(new { expiresAtUnix = expires });
    }
    catch (GwsBusinessSuite.Application.Wiki.SentinelLockException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("login-code");

// The same, with the code from the sign-in authenticator app instead (31-10-26): the way back when
// there's no PIN and this Mac's old Touch ID key is gone (ISentinelLockRecoveryService).
app.MapPost("/admin/api/native/lock-unlock-authenticator", async (
    NativeLockAuthenticatorRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelLockRecoveryService recovery,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        var expires = await recovery.UnlockWithAuthenticatorAsync(httpContext.User.Identity!.Name!, NativeLockSession(httpContext),
            request.Code ?? string.Empty, cancellationToken);
        return Results.Json(new { expiresAtUnix = expires });
    }
    catch (GwsBusinessSuite.Application.Wiki.SentinelLockException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("login-code");

// Which ways to unlock this person has, so the app asks for the right one (a PIN, or the
// authenticator code when there's no PIN).
app.MapGet("/admin/api/native/lock-methods", async (
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelPageLockService pageLocks,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var methods = await pageLocks.GetMethodsAsync(httpContext.User.Identity!.Name!, cancellationToken);
    return Results.Json(new { hasPin = methods.HasPin, passkeys = methods.Passkeys, deviceKeys = methods.DeviceKeys });
})
    .RequireAuthorization("ContentAccess");

// The Mac app was hidden: lock this session's pages again.
app.MapPost("/admin/api/native/lock-session", async (
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelPageLockService pageLocks,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    await pageLocks.LockSessionNowAsync(httpContext.User.Identity!.Name!, NativeLockSession(httpContext), cancellationToken);
    return Results.Json(new { locked = true });
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

// Mac-only device attestation (15-12-26): an ALREADY password/MFA-authenticated staff session inside
// the native Mac app proves possession of this Mac's registered ECDSA P-256 key (SentinelDeviceKeys)
// to receive a one-time handoff upgrading its cookie with amr=device-secret for Mac-only AI Studio.
// Never bypasses password login (requires ContentAccess) and cannot be forged by a browser.
app.MapPost("/admin/api/native/device-attest/challenge", async (
    NativeLockChallengeRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelDeviceKeyService deviceKeys,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    try
    {
        var challenge = await deviceKeys.CreateAttestationChallengeAsync(httpContext.User.Identity!.Name!, request.KeyId, cancellationToken);
        return Results.Json(new { challenge });
    }
    catch (GwsBusinessSuite.Application.Wiki.SentinelLockException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("login-key");

app.MapPost("/admin/api/native/device-attest/verify", async (
    NativeLockUnlockRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelDeviceKeyService deviceKeys,
    GwsBusinessSuite.Web.Security.NativeSignInHandoff handoff,
    ISecurityAuditService audit,
    CancellationToken cancellationToken) =>
{
    if (!IsNativeCall(httpContext)) return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var username = httpContext.User.Identity!.Name!;
    var verified = await deviceKeys.VerifyAttestationAsync(username, request.KeyId, request.Signature ?? string.Empty, cancellationToken);
    if (!verified)
    {
        await audit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "DeviceKeyAttestation", SecurityAuditOutcomes.Failed,
            SecurityAuditSeverities.Warning, "SentinelDeviceKey", request.KeyId.ToString(),
            NetworkAddress: httpContext.Connection.RemoteIpAddress?.ToString(), ActorUsername: username), cancellationToken);
        return Results.Json(new { error = "This Mac's device key could not be verified." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    await audit.RecordAsync(new SecurityAuditInput(
        SecurityAuditCategories.Authentication, "DeviceKeyAttestation", SecurityAuditOutcomes.Succeeded,
        SecurityAuditSeverities.Information, "SentinelDeviceKey", request.KeyId.ToString(),
        NetworkAddress: httpContext.Connection.RemoteIpAddress?.ToString(), ActorUsername: username), cancellationToken);
    return Results.Json(new { handoff = handoff.Issue(username) });
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("login-key");

// Meeting notes (Sentinel item 28): the bookings and contacts a Mac note can be linked to.
app.MapGet("/admin/api/native/meeting-targets", async (
    string? q,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelMeetingNotesService meetingNotes,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var targets = await meetingNotes.ListTargetsAsync(q, cancellationToken);
    return Results.Json(targets.Select(t => new { kind = t.Kind, id = t.Id, label = t.Label, detail = t.Detail }));
})
    .RequireAuthorization("AdminOnly");

// Camera watch (CameraWatchService): the Mac app asks which cameras to watch, fetches each
// snapshot through here (only cameras on the signed-in user's own list), reads it with its local
// vision model and posts the model's answer back. Same session + X-GWS-Native rules as above.
app.MapGet("/admin/api/native/overwatch/watch-list", async (
    HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.CameraWatchService cameraWatch,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    var cameras = await cameraWatch.GetWatchListAsync(username, cancellationToken);
    return Results.Json(new
    {
        intervalMinutes = GwsBusinessSuite.Infrastructure.Services.CameraWatchService.IntervalMinutes,
        systemPrompt = GwsBusinessSuite.Application.RouteWatch.CameraConditions.SystemPrompt,
        userPrompt = GwsBusinessSuite.Application.RouteWatch.CameraConditions.UserPrompt(null),
        cameras = cameras.Select(camera => new { id = camera.Id, name = camera.Name })
    });
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/api/native/overwatch/watch-snapshot", async (
    string id,
    HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.CameraWatchService cameraWatch,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var image = await cameraWatch.GetSnapshotAsync(httpContext.User.Identity?.Name ?? string.Empty, id, cancellationToken);
    return image is { Length: > 0 } ? Results.File(image, "image/jpeg") : Results.NotFound();
})
    .RequireAuthorization("AdminOnly");

app.MapPost("/admin/api/native/overwatch/watch-reading", async (
    NativeCameraWatchReading request,
    HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.CameraWatchService cameraWatch,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    if (string.IsNullOrWhiteSpace(request.CameraId) || (request.ModelOutput?.Length ?? 0) > 4_000)
        return Results.BadRequest(new { error = "Send a camera id and the model's answer." });
    byte[]? frame = null;
    if (!string.IsNullOrEmpty(request.ImageBase64))
    {
        if (request.ImageBase64.Length > 3_000_000) return Results.BadRequest(new { error = "The image is too large." });
        try { frame = Convert.FromBase64String(request.ImageBase64); }
        catch (FormatException) { return Results.BadRequest(new { error = "The image isn't valid base64." }); }
    }
    var result = await cameraWatch.RecordReadingAsync(httpContext.User.Identity?.Name ?? string.Empty, request.CameraId, request.ModelOutput, frame, cancellationToken);
    return result is null
        ? Results.NotFound(new { error = "That camera isn't on your watch list." })
        : Results.Json(new { level = result.Level, summary = result.Summary, alerted = result.Alerted });
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/api/overwatch/camera-keyframes", (
    string camera, long captured, HttpContext context,
    GwsBusinessSuite.Infrastructure.Services.CameraWatchFrameStore frames, TimeProvider time) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var username = context.User.Identity?.Name;
    var image = username is null ? null : frames.ReadKeyframe(username, camera, captured, time.GetUtcNow());
    return image is not null && GwsBusinessSuite.Infrastructure.Services.CameraWatchFrameStore.KeyframeContentType(image) is { } contentType
        ? Results.Bytes(image, contentType) : Results.NotFound();
}).RequireAuthorization("IntelligenceAccess");

// Country outlines for Overwatch's World News shading (Natural Earth 1:110m, embedded). Static, so
// the browser keeps it for a day.
app.MapGet("/admin/api/world-news/countries.geojson", (HttpContext httpContext) =>
{
    httpContext.Response.Headers.CacheControl = "private, max-age=86400";
    return Results.Text(GwsBusinessSuite.Infrastructure.Services.WorldNewsPlaces.OutlinesJson, "application/geo+json");
})
    .RequireAuthorization("IntelligenceAccess");

// The before/after frames of a camera-watch detection (the owner's own alerts only).
// Overwatch incident report PDF: ?source=&id=&lat=&lon= for an incident on the map, or
// ?capture={id} for one of the user's incident captures.
app.MapGet("/admin/api/overwatch/incident-report", async (
    string? source,
    string? id,
    double? lat,
    double? lon,
    Guid? capture,
    HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.IncidentReportService reports,
    CancellationToken cancellationToken) =>
{
    var username = httpContext.User.Identity?.Name ?? string.Empty;
    GwsBusinessSuite.Infrastructure.Services.IncidentReportData? data;
    if (capture is { } captureId)
    {
        data = await reports.ForCaptureAsync(username, captureId, cancellationToken);
    }
    else if (!string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(id) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180)
    {
        data = await reports.ForIncidentAsync(username, source, id, lat.Value, lon.Value, cancellationToken);
    }
    else
    {
        return Results.BadRequest("Say which incident or capture to report on.");
    }
    if (data is null) return Results.NotFound("That incident isn't listed any more and Overwatch has no history of it.");
    var pdf = GwsBusinessSuite.Infrastructure.Services.IncidentReportService.Render(data);
    return Results.File(pdf, "application/pdf", GwsBusinessSuite.Infrastructure.Services.IncidentReportService.FileName(data));
})
    .RequireAuthorization("IntelligenceAccess");

app.MapGet("/admin/api/overwatch/detections/{alertId:guid}/{which}", async (
    Guid alertId,
    string which,
    HttpContext httpContext,
    GwsBusinessSuite.Infrastructure.Services.CameraWatchService cameraWatch,
    GwsBusinessSuite.Infrastructure.Services.CameraWatchFrameStore frames,
    CancellationToken cancellationToken) =>
{
    if (await cameraWatch.GetDetectionAsync(httpContext.User.Identity?.Name ?? string.Empty, alertId, cancellationToken) is null)
        return Results.NotFound();
    var frame = frames.ReadAlertFrame(alertId, which);
    return frame is null ? Results.NotFound() : Results.File(frame, "image/jpeg");
})
    .RequireAuthorization("IntelligenceAccess");

// The Mac app's screen capture: a contact read from captured text (e.g. an email signature).
// Matched by email first, so capturing someone already in the CRM opens them instead of
// duplicating them. Same session/header rules as quick-notes above.
app.MapPost("/admin/api/native/contacts", async (
    NativeContactRequest request,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Crm.ICrmService crm,
    CancellationToken cancellationToken) =>
{
    if (!httpContext.Request.Headers.TryGetValue("X-GWS-Native", out var marker) || marker != "1")
        return Results.BadRequest(new { error = "Missing X-GWS-Native header." });
    var email = (request.Email ?? string.Empty).Trim();
    if (email.Length is 0 or > 320 || !email.Contains('@')) return Results.BadRequest(new { error = "A contact needs a valid email address." });
    var name = (request.FullName ?? string.Empty).Trim();
    var company = (request.Company ?? string.Empty).Trim();
    var contact = await crm.FindOrCreateContactAsync(email, name.Length is > 0 and <= 200 ? name : null,
        company.Length is > 0 and <= 200 ? company : null, "mac-app-capture", cancellationToken);
    return Results.Json(new { id = contact.Id, url = $"/admin/crm/contacts/{contact.Id}", fullName = contact.FullName });
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/admin/api/mobile/approvals/pending", async (
    IMobileApprovalService approvalService,
    CancellationToken cancellationToken) =>
    Results.Json(await approvalService.ListPendingApprovalsAsync(cancellationToken)))
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

app.MapPost("/admin/api/mobile/approvals/{executionId:guid}/resolve", async (
    Guid executionId,
    MobileApprovalResolutionRequest request,
    IAutomationExecutionService executionService,
    CancellationToken cancellationToken) =>
{
    var execution = await executionService.ResolveApprovalAsync(executionId, request.Approved, request.Comment, cancellationToken);
    return Results.Json(execution);
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

// AllowAnonymous at the connection level - unauthenticated viewers must be able to open
// this connection to call JoinAsViewer(inviteToken); JoinAsBroadcaster separately checks
// Context.User's role itself (see LiveShowHub) since the two roles share one hub.
app.MapHub<LiveShowHub>("/hubs/live-show").AllowAnonymous();

app.MapPost("/auth/login", async (
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IUserManagementService userManagementService,
    ISecurityAuditService securityAudit) =>
{
    try
    {
        await antiforgery.ValidateRequestAsync(httpContext);
    }
    catch (AntiforgeryValidationException)
    {
        return Results.LocalRedirect("/admin/login?error=invalid");
    }

    var form      = await httpContext.Request.ReadFormAsync();
    var username  = form["username"].ToString().Trim();
    var password  = form["password"].ToString();
    var returnUrl = form["returnUrl"].ToString();
    var safeReturn = PortalNavigation.ResolvePostLoginPath(
        returnUrl, StandaloneWorkspaceRequest.GetWorkspace(httpContext));

    // Per-account lockout (LoginLockoutPolicy) lives behind AttemptLoginAsync, on top of
    // the "login" rate-limit policy's per-IP window - the global limiter alone doesn't
    // stop a distributed attempt targeting one specific account.
    var attempt = await userManagementService.AttemptLoginAsync(username, password);

    if (attempt.IsLockedOut)
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "PasswordLogin", SecurityAuditOutcomes.Denied,
            SecurityAuditSeverities.High, "AppUser", username,
            new Dictionary<string, string?> { ["reason"] = "AccountLocked" },
            httpContext.Connection.RemoteIpAddress?.ToString(), username));
        var minutes = Math.Max(1, (int)Math.Ceiling((attempt.LockoutRemaining ?? TimeSpan.Zero).TotalMinutes));
        return Results.LocalRedirect(
            $"/admin/login?error=locked&minutes={minutes}&returnUrl={Uri.EscapeDataString(safeReturn)}");
    }

    if (!attempt.Succeeded || attempt.User is null)
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "PasswordLogin", SecurityAuditOutcomes.Failed,
            SecurityAuditSeverities.Warning, "AppUser", username,
            new Dictionary<string, string?> { ["reason"] = "InvalidCredentials" },
            httpContext.Connection.RemoteIpAddress?.ToString(), username));
        if (httpContext.RequestServices.GetService<IAccountNotifications>() is { } accountNotices)
            await accountNotices.SignInFailedAsync(username, httpContext.Connection.RemoteIpAddress?.ToString());
        return Results.LocalRedirect($"/admin/login?error=invalid&returnUrl={Uri.EscapeDataString(safeReturn)}");
    }

    var user = attempt.User;

    // F-370 / F-364 (15-12-26): opt-in two-step verification. Accounts without MFA keep
    // password-only sign-in unchanged; accounts with MFA enabled verify their 6-digit TOTP code.
    var signInAmr = "password";
    if (user.MfaEnabled)
    {
        var totpCode = form["totpCode"].ToString().Trim();
        if (string.IsNullOrWhiteSpace(totpCode))
        {
            return Results.LocalRedirect(
                $"/admin/login?error=mfa_required&username={Uri.EscapeDataString(user.Username)}&returnUrl={Uri.EscapeDataString(safeReturn)}");
        }

        var mfaResult = await userManagementService.VerifyMfaAsync(user.Id, totpCode);
        if (!mfaResult.Succeeded)
        {
            await securityAudit.RecordAsync(new SecurityAuditInput(
                SecurityAuditCategories.Authentication, "MfaLogin", SecurityAuditOutcomes.Failed,
                SecurityAuditSeverities.Warning, "AppUser", user.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = mfaResult.FailureReason ?? "InvalidTotpCode" },
                httpContext.Connection.RemoteIpAddress?.ToString(), user.Username));
            return Results.LocalRedirect(
                $"/admin/login?error=mfa_invalid&username={Uri.EscapeDataString(user.Username)}&returnUrl={Uri.EscapeDataString(safeReturn)}");
        }

        signInAmr = "mfa";
    }

    await SignInPortalAsync(httpContext, user, amr: signInAmr);
    await securityAudit.RecordAsync(new SecurityAuditInput(
        SecurityAuditCategories.Authentication, user.MfaEnabled ? "MfaLogin" : "PasswordLogin", SecurityAuditOutcomes.Succeeded,
        TargetType: "AppUser", TargetId: user.Id.ToString(),
        NetworkAddress: httpContext.Connection.RemoteIpAddress?.ToString(), ActorUsername: user.Username));
    var postLoginReturn = PortalNavigation.ResolvePostLoginPath(
        returnUrl, StandaloneWorkspaceRequest.GetWorkspace(httpContext), user.Role);
    return Results.LocalRedirect(postLoginReturn);
}).AllowAnonymous().RequireRateLimiting("login");

// The emailed set-your-password link (12-12-26): the owner never chooses or sees a password. Like
// sign-in, a static page posts here. Setting it signs out every other session (new SecurityStamp).
app.MapPost("/auth/set-password", async (
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IUserManagementService userManagementService) =>
{
    var form = await httpContext.Request.ReadFormAsync();
    var token = form["token"].ToString().Trim();
    string Back(string error) => $"/admin/set-password?token={Uri.EscapeDataString(token)}&error={Uri.EscapeDataString(error)}";
    try { await antiforgery.ValidateRequestAsync(httpContext); }
    catch (AntiforgeryValidationException) { return Results.LocalRedirect(Back("invalid")); }

    var password = form["password"].ToString();
    if (!string.Equals(password, form["confirm"].ToString(), StringComparison.Ordinal)) return Results.LocalRedirect(Back("mismatch"));
    var result = await userManagementService.SetPasswordWithLinkAsync(token, password);
    if (!result.Succeeded) return Results.LocalRedirect(Back(result.FailureReason ?? "That password can't be used."));
    GwsBusinessSuite.Web.Services.PortalSessionCookie.Forget();
    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("/admin/login?setup=done");
}).AllowAnonymous().RequireRateLimiting("login");

// A provisioned Mac presents its device credential alongside the same username and password.
// That separate proof controls access to tools that run on this Mac.
app.MapPost("/auth/device-login", async (
    HttpContext httpContext,
    IConfiguration configuration,
    IUserManagementService userManagementService,
    ISecurityAuditService securityAudit,
    GwsBusinessSuite.Web.Security.NativeSignInHandoff handoff) =>
{
    var form = await httpContext.Request.ReadFormAsync();
    var username = form["username"].ToString().Trim();
    var configuredSecret = configuration["NativeApp:DeviceSecret"] ?? string.Empty;

    var attempt = await userManagementService.AttemptDeviceLoginAsync(
        form["deviceSecret"].ToString(), configuredSecret, username, form["password"].ToString());

    if (attempt is null)
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "DeviceSecretLogin", SecurityAuditOutcomes.Denied,
            SecurityAuditSeverities.High, "AppUser", username,
            new Dictionary<string, string?> { ["reason"] = "InvalidDeviceSecret" },
            httpContext.Connection.RemoteIpAddress?.ToString(), username));
        return Results.Json(new { error = "invalid_credentials" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    if (attempt.IsLockedOut)
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "DeviceSecretLogin", SecurityAuditOutcomes.Denied,
            SecurityAuditSeverities.High, "AppUser", username,
            new Dictionary<string, string?> { ["reason"] = "AccountLocked" },
            httpContext.Connection.RemoteIpAddress?.ToString(), username));
        return Results.Json(new { error = "locked" }, statusCode: StatusCodes.Status423Locked);
    }

    if (!attempt.Succeeded || attempt.User is null)
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "DeviceSecretLogin", SecurityAuditOutcomes.Failed,
            SecurityAuditSeverities.High, "AppUser", username,
            new Dictionary<string, string?> { ["reason"] = "InvalidCredentials" },
            httpContext.Connection.RemoteIpAddress?.ToString(), username));
        if (httpContext.RequestServices.GetService<IAccountNotifications>() is { } accountNotices)
            await accountNotices.SignInFailedAsync(username, httpContext.Connection.RemoteIpAddress?.ToString());
        return Results.Json(new { error = "invalid_credentials" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    // The Mac app asks for a one-time code to open in its web view (see NativeSignInHandoff) -
    // signing in this HTTP client would leave the web view itself signed out.
    if (form["handoff"] == "1")
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "DeviceSecretLogin", SecurityAuditOutcomes.Succeeded,
            SecurityAuditSeverities.High, "AppUser", attempt.User.Id.ToString(),
            new Dictionary<string, string?> { ["step"] = "handoff-issued" },
            httpContext.Connection.RemoteIpAddress?.ToString(), attempt.User.Username));
        return Results.Json(new { handoff = handoff.Issue(attempt.User.Username) });
    }

    await SignInPortalAsync(httpContext, attempt.User, amr: "device-secret");
    await securityAudit.RecordAsync(new SecurityAuditInput(
        SecurityAuditCategories.Authentication, "DeviceSecretLogin", SecurityAuditOutcomes.Succeeded,
        Severity: SecurityAuditSeverities.High, TargetType: "AppUser", TargetId: attempt.User.Id.ToString(),
        NetworkAddress: httpContext.Connection.RemoteIpAddress?.ToString(), ActorUsername: attempt.User.Username));
    return Results.Ok();
}).AllowAnonymous().RequireRateLimiting("login");

// Opened in the Mac app's web view with the code from /auth/device-login above, so the session
// cookie is set in the web view's own store. The account is checked again here (still active,
// not locked out) since the code was issued up to a minute earlier.
app.MapGet("/auth/device-login/web", async (string? code, string? returnUrl, HttpContext httpContext,
    GwsBusinessSuite.Web.Security.NativeSignInHandoff handoff, IUserManagementService users, ISecurityAuditService audit) =>
{
    var username = handoff.Redeem(code);
    var now = DateTimeOffset.UtcNow;
    var user = username is null ? null : (await users.ListUsersAsync()).FirstOrDefault(item =>
        string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase) && item.IsActive
        && (item.LockoutEndAt is null || item.LockoutEndAt <= now));
    if (user is null)
    {
        await audit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "DeviceSecretLogin", SecurityAuditOutcomes.Failed,
            SecurityAuditSeverities.High, "AppUser", username ?? "unknown",
            new Dictionary<string, string?> { ["step"] = "handoff-redeem" },
            httpContext.Connection.RemoteIpAddress?.ToString(), username));
        return Results.LocalRedirect("/admin/login?error=device");
    }
    await SignInPortalAsync(httpContext, user, amr: "device-secret");
    await audit.RecordAsync(new SecurityAuditInput(
        SecurityAuditCategories.Authentication, "DeviceSecretLogin", SecurityAuditOutcomes.Succeeded,
        SecurityAuditSeverities.High, "AppUser", user.Id.ToString(),
        new Dictionary<string, string?> { ["step"] = "handoff-redeemed" },
        httpContext.Connection.RemoteIpAddress?.ToString(), user.Username));
    var safeReturn = PortalNavigation.IsSafeLocalPath(returnUrl) ? returnUrl : null;
    return Results.LocalRedirect(PortalNavigation.ResolvePostLoginPath(
        safeReturn, StandaloneWorkspaceRequest.GetWorkspace(httpContext), user.Role));
}).AllowAnonymous().RequireRateLimiting("login-key");

// Sign in with Touch ID / Face ID (back 18-12-26, Grant; first built 17-10-26, retired 04-12-26).
// A user-verified key is possession plus biometric, so it stands in for password + 2FA: the Mac
// app's own Touch ID key (SentinelDeviceKeys), or a passkey in a browser or the PWA, which uses
// whatever the device has (SentinelPasskeys). Same keys as page lock. Only the app's owner may sign
// in this way for now (Grant: "only open this up to my account"); everyone else uses the password.
// Unknown keys, other accounts and failures all get the same answer, and every attempt is audited.
async Task<string?> CompleteBiometricSignInAsync(HttpContext httpContext, string? username, string method, string amr,
    IUserManagementService users, ISecurityAuditService audit,
    GwsBusinessSuite.Application.Wiki.ISentinelPageLockService pageLocks)
{
    var now = DateTimeOffset.UtcNow;
    var owner = await users.GetAccountOwnerAsync();
    var user = username is null || !BiometricSignIn.IsAllowed(username, owner)
        ? null
        : (await users.ListUsersAsync()).FirstOrDefault(item =>
            string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase) && item.IsActive
            && (item.LockoutEndAt is null || item.LockoutEndAt <= now));
    if (user is null)
    {
        await audit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "TouchIdSignIn", SecurityAuditOutcomes.Failed,
            SecurityAuditSeverities.High, "AppUser", username ?? "unknown",
            new Dictionary<string, string?> { ["method"] = method },
            httpContext.Connection.RemoteIpAddress?.ToString(), username));
        return null;
    }
    var sessionId = await SignInPortalAsync(httpContext, user, amr);
    // Touch ID was just given, so this new session's locked pages open too.
    await pageLocks.GrantAsync(user.Username, sessionId, method);
    await audit.RecordAsync(new SecurityAuditInput(
        SecurityAuditCategories.Authentication, "TouchIdSignIn", SecurityAuditOutcomes.Succeeded,
        SecurityAuditSeverities.High, "AppUser", user.Id.ToString(),
        new Dictionary<string, string?> { ["method"] = method },
        httpContext.Connection.RemoteIpAddress?.ToString(), user.Username));
    return user.Role;
}

// The Mac app: a one-time challenge for its Touch ID key to sign.
app.MapPost("/auth/touchid/challenge", async (NativeLockChallengeRequest request,
    GwsBusinessSuite.Application.Wiki.ISentinelDeviceKeyService deviceKeys) =>
    Results.Json(new { challenge = await deviceKeys.CreateSignInChallengeAsync(request.KeyId) }))
    .AllowAnonymous().RequireRateLimiting("login-key");

// The Mac app's web view opens this with the signed challenge, so the cookie lands in the web
// view's own store (an HTTP client's cookie can't be handed to it on macOS). The challenge is used
// up here, so the address is worthless afterwards. The key proves this Mac, so the session gets
// the Mac-only tools (AI Studio) straight away, like the device attestation does.
app.MapGet("/auth/touchid/web-login", async (Guid keyId, string? signature, string? returnUrl, HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelDeviceKeyService deviceKeys, IUserManagementService users,
    ISecurityAuditService audit, GwsBusinessSuite.Application.Wiki.ISentinelPageLockService pageLocks) =>
{
    var username = await deviceKeys.CompleteSignInAsync(keyId, signature ?? string.Empty);
    var role = await CompleteBiometricSignInAsync(httpContext, username, "device", "device-secret", users, audit, pageLocks);
    if (role is null) return Results.LocalRedirect("/admin/login?error=touchid");
    var safeReturn = PortalNavigation.IsSafeLocalPath(returnUrl) ? returnUrl : null;
    return Results.LocalRedirect(PortalNavigation.ResolvePostLoginPath(
        safeReturn, StandaloneWorkspaceRequest.GetWorkspace(httpContext), role));
})
    .AllowAnonymous().RequireRateLimiting("login-key");

// A browser or the PWA: a discoverable passkey on this device (Touch ID, Face ID, Windows Hello).
app.MapPost("/auth/passkey/options", async (HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelPasskeyService passkeys) =>
{
    var (ceremonyId, options) = await passkeys.BeginSignInAsync($"{httpContext.Request.Scheme}://{httpContext.Request.Host}");
    return Results.Json(new { ceremonyId, options });
})
    .AllowAnonymous().RequireRateLimiting("login-key");

app.MapPost("/auth/passkey/login", async (PasskeyLoginRequest request, HttpContext httpContext,
    GwsBusinessSuite.Application.Wiki.ISentinelPasskeyService passkeys, IUserManagementService users,
    ISecurityAuditService audit, GwsBusinessSuite.Application.Wiki.ISentinelPageLockService pageLocks) =>
{
    string? username;
    try
    {
        username = await passkeys.CompleteSignInAsync(request.CeremonyId ?? string.Empty,
            $"{httpContext.Request.Scheme}://{httpContext.Request.Host}", request.Assertion ?? string.Empty);
    }
    catch (Exception ex) when (ex is GwsBusinessSuite.Application.Wiki.SentinelLockException or System.Text.Json.JsonException)
    {
        username = null;
    }
    var role = await CompleteBiometricSignInAsync(httpContext, username, "passkey", "passkey", users, audit, pageLocks);
    if (role is null)
        return Results.Json(new { error = BiometricSignIn.Refused }, statusCode: StatusCodes.Status401Unauthorized);
    var safeReturn = PortalNavigation.IsSafeLocalPath(request.ReturnUrl) ? request.ReturnUrl : null;
    return Results.Json(new { redirect = PortalNavigation.ResolvePostLoginPath(
        safeReturn, StandaloneWorkspaceRequest.GetWorkspace(httpContext), role) });
})
    .AllowAnonymous().RequireRateLimiting("login-key");

app.MapGet("/auth/logout", async (HttpContext httpContext, ISecurityAuditService securityAudit) =>
{
    var username = httpContext.User.Identity?.Name;
    if (!string.IsNullOrWhiteSpace(username))
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "Logout", SecurityAuditOutcomes.Succeeded,
            NetworkAddress: httpContext.Connection.RemoteIpAddress?.ToString(), ActorUsername: username));
    }
    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("/admin/login");
}).AllowAnonymous().RequireRateLimiting("public-read");

// Client portal passwordless login. Like the staff login, the
// SignInAsync call has to happen from a minimal-API endpoint, not an interactive Razor
// component, because interactive Blazor Server components run over a SignalR circuit that
// can't set HTTP response cookies directly.
app.MapPost("/client-portal/auth/request-link", async (
    HttpContext httpContext,
    IAntiforgery antiforgery,
    GwsBusinessSuite.Application.ClientPortal.IClientPortalAuthService clientPortalAuth) =>
{
    if (await ValidateAntiforgeryAsync(httpContext, antiforgery) is not null)
        return Results.LocalRedirect("/client-portal/login?error=invalid");

    var form = await httpContext.Request.ReadFormAsync();
    var email = form["email"].ToString().Trim();
    var consumeUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/client-portal/auth/consume";

    if (!string.IsNullOrWhiteSpace(email))
    {
        await clientPortalAuth.RequestLoginLinkAsync(
            email, consumeUrl, httpContext.Connection.RemoteIpAddress?.ToString());
    }

    // Always the same redirect whether or not the email matched a real contact - never
    // reveal which addresses are registered.
    return Results.LocalRedirect("/client-portal/login?sent=1");
}).AllowAnonymous().RequireRateLimiting("login");

app.MapGet("/client-portal/auth/consume", async (
    HttpContext httpContext,
    string? token,
    GwsBusinessSuite.Application.ClientPortal.IClientPortalAuthService clientPortalAuth,
    ISecurityAuditService securityAudit) =>
{
    var contact = string.IsNullOrWhiteSpace(token)
        ? null
        : await clientPortalAuth.ConsumeLoginLinkAsync(token);

    if (contact is null)
    {
        await securityAudit.RecordAsync(new SecurityAuditInput(
            SecurityAuditCategories.Authentication, "ClientPortalLogin", SecurityAuditOutcomes.Failed,
            SecurityAuditSeverities.Warning, "Contact",
            NetworkAddress: httpContext.Connection.RemoteIpAddress?.ToString()));
        return Results.LocalRedirect("/client-portal/login?error=invalid");
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.Name, contact.FullName),
        new(ClientPortalAuthenticationDefaults.ContactIdClaim, contact.ContactId.ToString())
    };
    var identity = new ClaimsIdentity(claims, ClientPortalAuthenticationDefaults.Scheme);
    await httpContext.SignInAsync(
        ClientPortalAuthenticationDefaults.Scheme,
        new ClaimsPrincipal(identity),
        new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(14) });

    await securityAudit.RecordAsync(new SecurityAuditInput(
        SecurityAuditCategories.Authentication, "ClientPortalLogin", SecurityAuditOutcomes.Succeeded,
        TargetType: "Contact", TargetId: contact.ContactId.ToString(),
        NetworkAddress: httpContext.Connection.RemoteIpAddress?.ToString(), ActorUsername: contact.FullName));

    return Results.LocalRedirect("/client-portal");
}).AllowAnonymous().RequireRateLimiting("login");

app.MapGet("/client-portal/auth/logout", async (HttpContext httpContext) =>
{
    await httpContext.SignOutAsync(ClientPortalAuthenticationDefaults.Scheme);
    return Results.LocalRedirect("/client-portal/login");
}).AllowAnonymous().RequireRateLimiting("public-read");

// Slack/Google automation connector OAuth - signed state bound to the signed-in admin, landing
// back on the credentials page.
app.MapGet("/auth/slack/connect", (
    HttpContext httpContext,
    ISlackOAuthService slackOAuth,
    IDataProtectionProvider dataProtectionProvider) =>
{
    if (!slackOAuth.IsConfigured)
    {
        return Results.LocalRedirect("/admin/automation/credentials?slackOAuth=not-configured");
    }

    var username = httpContext.User.Identity?.Name ?? string.Empty;
    var statePayload = System.Text.Json.JsonSerializer.Serialize(new
    {
        username,
        issuedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    });
    var state = dataProtectionProvider
        .CreateProtector("GwsBusinessSuite.SlackOAuth.State.v1")
        .Protect(statePayload);
    return Results.Redirect(slackOAuth.CreateAuthorizationUrl(state));
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/auth/slack/callback", async (
    HttpContext httpContext,
    string? code,
    string? state,
    string? error,
    ISlackOAuthService slackOAuth,
    IDataProtectionProvider dataProtectionProvider,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(state))
    {
        return Results.LocalRedirect("/admin/automation/credentials?slackOAuth=invalid-state");
    }

    try
    {
        var stateJson = dataProtectionProvider
            .CreateProtector("GwsBusinessSuite.SlackOAuth.State.v1")
            .Unprotect(state);
        using var stateDocument = System.Text.Json.JsonDocument.Parse(stateJson);
        var root = stateDocument.RootElement;
        var stateUsername = root.TryGetProperty("username", out var usernameElement) ? usernameElement.GetString() : null;
        var issuedAt = root.TryGetProperty("issuedAtUnixSeconds", out var issuedElement)
            && issuedElement.TryGetInt64(out var issuedAtUnixSeconds)
                ? DateTimeOffset.FromUnixTimeSeconds(issuedAtUnixSeconds)
                : DateTimeOffset.MinValue;
        var currentUsername = httpContext.User.Identity?.Name;
        if (!string.Equals(stateUsername, currentUsername, StringComparison.Ordinal)
            || issuedAt < DateTimeOffset.UtcNow.AddMinutes(-10)
            || issuedAt > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return Results.LocalRedirect("/admin/automation/credentials?slackOAuth=invalid-state");
        }
    }
    catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException
                                   or System.Text.Json.JsonException
                                   or ArgumentOutOfRangeException)
    {
        return Results.LocalRedirect("/admin/automation/credentials?slackOAuth=invalid-state");
    }

    if (!string.IsNullOrWhiteSpace(error))
    {
        return Results.LocalRedirect("/admin/automation/credentials?slackOAuth=denied");
    }

    var result = await slackOAuth.CompleteAuthorizationAsync(code ?? string.Empty, cancellationToken, httpContext.User.Identity?.Name);
    return Results.LocalRedirect(
        result.IsSuccess ? "/admin/automation/credentials?slackOAuth=connected" : "/admin/automation/credentials?slackOAuth=failed");
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("admin-mutation");

// purpose=mail (31-10-26): the same consent, saved as the person's own Mail connection and back
// to /admin/mail instead of the app-wide Google credential.
app.MapGet("/auth/google/connect", (
    HttpContext httpContext,
    string? purpose,
    IGoogleOAuthService googleOAuth,
    IDataProtectionProvider dataProtectionProvider) =>
{
    var forMail = string.Equals(purpose, "mail", StringComparison.Ordinal);
    // Anyone with Mail connects their own Gmail; the app-wide connection is an admin's to make.
    if (!forMail && !httpContext.User.IsInRole(AppRoles.Admin)) return Results.Forbid();
    if (!googleOAuth.IsConfigured)
    {
        return Results.LocalRedirect(forMail ? "/admin/mail?google=not-configured" : "/admin/automation/credentials?googleOAuth=not-configured");
    }

    var username = httpContext.User.Identity?.Name ?? string.Empty;
    var statePayload = System.Text.Json.JsonSerializer.Serialize(new
    {
        username,
        issuedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        purpose = forMail ? "mail" : "automation"
    });
    var state = dataProtectionProvider
        .CreateProtector("GwsBusinessSuite.GoogleOAuth.State.v1")
        .Protect(statePayload);
    return Results.Redirect(googleOAuth.CreateAuthorizationUrl(state));
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/auth/google/callback", async (
    HttpContext httpContext,
    string? code,
    string? state,
    string? error,
    IGoogleOAuthService googleOAuth,
    IDataProtectionProvider dataProtectionProvider,
    GwsBusinessSuite.Application.Mail.IMailService mail,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(state))
    {
        return Results.LocalRedirect("/admin/automation/credentials?googleOAuth=invalid-state");
    }

    var forMail = false;
    try
    {
        var stateJson = dataProtectionProvider
            .CreateProtector("GwsBusinessSuite.GoogleOAuth.State.v1")
            .Unprotect(state);
        using var stateDocument = System.Text.Json.JsonDocument.Parse(stateJson);
        var root = stateDocument.RootElement;
        var stateUsername = root.TryGetProperty("username", out var usernameElement) ? usernameElement.GetString() : null;
        var issuedAt = root.TryGetProperty("issuedAtUnixSeconds", out var issuedElement)
            && issuedElement.TryGetInt64(out var issuedAtUnixSeconds)
                ? DateTimeOffset.FromUnixTimeSeconds(issuedAtUnixSeconds)
                : DateTimeOffset.MinValue;
        var currentUsername = httpContext.User.Identity?.Name;
        forMail = root.TryGetProperty("purpose", out var purposeElement) && purposeElement.GetString() == "mail";
        if (!forMail && !httpContext.User.IsInRole(AppRoles.Admin)) return Results.Forbid();
        if (!string.Equals(stateUsername, currentUsername, StringComparison.Ordinal)
            || issuedAt < DateTimeOffset.UtcNow.AddMinutes(-10)
            || issuedAt > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return Results.LocalRedirect("/admin/automation/credentials?googleOAuth=invalid-state");
        }
    }
    catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException
                                   or System.Text.Json.JsonException
                                   or ArgumentOutOfRangeException)
    {
        return Results.LocalRedirect("/admin/automation/credentials?googleOAuth=invalid-state");
    }

    if (!string.IsNullOrWhiteSpace(error))
    {
        return Results.LocalRedirect(forMail ? "/admin/mail?google=denied" : "/admin/automation/credentials?googleOAuth=denied");
    }

    if (forMail)
    {
        var connection = await googleOAuth.CompleteMailAuthorizationAsync(code ?? string.Empty, cancellationToken);
        if (connection is not { IsSuccess: true, TokenJson: { } tokenJson, Address: { } address })
            return Results.LocalRedirect("/admin/mail?google=failed");
        var connected = await mail.SaveGoogleAccountAsync(httpContext.User.Identity!.Name!, tokenJson, address, cancellationToken);
        return Results.LocalRedirect($"/admin/mail?google=connected&account={connected.Id}");
    }

    var result = await googleOAuth.CompleteAuthorizationAsync(code ?? string.Empty, cancellationToken, httpContext.User.Identity?.Name);
    return Results.LocalRedirect(
        result.IsSuccess ? "/admin/automation/credentials?googleOAuth=connected" : "/admin/automation/credentials?googleOAuth=failed");
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

// Growth Studio Social Phase 2: OAuth 2.0 connect flows for Facebook, X, and LinkedIn.
app.MapGet("/auth/social/{network}/start", (
    string network,
    HttpContext httpContext,
    ISocialOAuthService socialOAuth,
    IDataProtectionProvider dataProtectionProvider) =>
{
    var canonical = SocialNetworks.All.FirstOrDefault(n => n.Equals(network, StringComparison.OrdinalIgnoreCase));
    if (canonical is null || !socialOAuth.IsConfigured(canonical))
        return Results.LocalRedirect("/admin/growth?socialOAuth=not-configured");

    var username = httpContext.User.Identity?.Name ?? string.Empty;
    string? codeVerifier = null;
    string? codeChallenge = null;
    if (canonical == SocialNetworks.X)
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        codeVerifier = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(codeVerifier));
        codeChallenge = Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    var statePayload = System.Text.Json.JsonSerializer.Serialize(new
    {
        username,
        network = canonical,
        codeVerifier,
        issuedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    });
    var state = dataProtectionProvider
        .CreateProtector("GwsBusinessSuite.SocialOAuth.State.v1")
        .Protect(statePayload);
    return Results.Redirect(socialOAuth.CreateAuthorizationUrl(canonical, state, codeChallenge));
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

app.MapGet("/auth/social/{network}/callback", async (
    string network,
    HttpContext httpContext,
    string? code,
    string? state,
    string? error,
    ISocialOAuthService socialOAuth,
    IDataProtectionProvider dataProtectionProvider,
    CancellationToken cancellationToken) =>
{
    var canonical = SocialNetworks.All.FirstOrDefault(n => n.Equals(network, StringComparison.OrdinalIgnoreCase));
    if (canonical is null || string.IsNullOrWhiteSpace(state) || !string.IsNullOrWhiteSpace(error))
        return Results.LocalRedirect("/admin/growth?socialOAuth=failed");

    string? codeVerifier = null;
    try
    {
        var stateJson = dataProtectionProvider
            .CreateProtector("GwsBusinessSuite.SocialOAuth.State.v1")
            .Unprotect(state);
        using var doc = System.Text.Json.JsonDocument.Parse(stateJson);
        var root = doc.RootElement;
        var stateUser = root.TryGetProperty("username", out var u) ? u.GetString() : null;
        var stateNetwork = root.TryGetProperty("network", out var n) ? n.GetString() : null;
        var issuedAt = root.TryGetProperty("issuedAtUnixSeconds", out var ts) && ts.TryGetInt64(out var secs)
            ? DateTimeOffset.FromUnixTimeSeconds(secs)
            : DateTimeOffset.MinValue;
        if (!string.Equals(stateUser, httpContext.User.Identity?.Name, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(stateNetwork, canonical, StringComparison.Ordinal)
            || DateTimeOffset.UtcNow - issuedAt > TimeSpan.FromMinutes(10))
        {
            return Results.LocalRedirect("/admin/growth?socialOAuth=invalid-state");
        }
        codeVerifier = root.TryGetProperty("codeVerifier", out var cv) ? cv.GetString() : null;
    }
    catch (Exception)
    {
        return Results.LocalRedirect("/admin/growth?socialOAuth=invalid-state");
    }

    var result = await socialOAuth.CompleteAuthorizationAsync(canonical, code ?? string.Empty, codeVerifier, cancellationToken);
    return Results.LocalRedirect(result.IsSuccess ? "/admin/growth?socialOAuth=connected" : "/admin/growth?socialOAuth=failed");
})
    .RequireAuthorization("ContentAccess")
    .RequireRateLimiting("admin-mutation");

// Mail: an attachment of one of the signed-in person's own messages, as a download.
app.MapGet("/admin/api/mail/{accountId:guid}/messages/{id}/attachments/{index:int}", async (
    Guid accountId,
    string id,
    int index,
    HttpContext httpContext,
    GwsBusinessSuite.Application.Mail.IMailService mail,
    CancellationToken cancellationToken) =>
{
    try
    {
        var attachment = await mail.GetAttachmentAsync(httpContext.User.Identity!.Name!, accountId, id, index, cancellationToken);
        // Anyone can email anything: an HTML or SVG attachment served as itself from this origin
        // could run script with the session, so only plainly inert types keep their type.
        string[] inert = ["image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf", "text/plain", "text/csv"];
        var contentType = inert.Contains(attachment.ContentType.ToLowerInvariant()) ? attachment.ContentType : "application/octet-stream";
        httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(attachment.Content, contentType, attachment.FileName);
    }
    catch (GwsBusinessSuite.Application.Mail.MailException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status404NotFound);
    }
})
    .RequireAuthorization("ContentAccess");

// Serve hero images stored as base64 data URIs as real image responses
// so og:image tags have a cacheable URL that social crawlers can fetch.
// Checks the Article table first (published articles), then falls back to SeoArticleDraft.
app.MapGet("/og-image/{slug}", async (
    string slug,
    IDbContextFactory<ApplicationDbContext> dbFactory) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();

    var dataUri = await db.Articles
        .Where(a => a.Slug == slug && a.HeroImageDataUri != "")
        .Select(a => a.HeroImageDataUri)
        .FirstOrDefaultAsync()
        ?? await db.SeoArticleDrafts
            .Where(a => a.Slug == slug && a.HeroImageDataUri != "")
            .Select(a => a.HeroImageDataUri)
            .FirstOrDefaultAsync();

    if (string.IsNullOrWhiteSpace(dataUri)) return Results.NotFound();

    var commaIdx = dataUri.IndexOf(',');
    if (commaIdx < 0) return Results.NotFound();

    var header = dataUri[..commaIdx];
    var base64  = dataUri[(commaIdx + 1)..];

    var mime = "image/png";
    var headerParts = header.Split(':');
    if (headerParts.Length > 1)
    {
        var typePart = headerParts[1].Split(';')[0];
        if (!string.IsNullOrWhiteSpace(typePart)) mime = typePart;
    }

    byte[] bytes;
    try { bytes = Convert.FromBase64String(base64); }
    catch { return Results.NotFound(); }

    return Results.Bytes(bytes, mime);
}).AllowAnonymous().RequireRateLimiting("public-read")
    .CacheOutput(OutputCachePublicContentInvalidator.Tag);

// Auto-generated 1200x630 OpenGraph / Twitter social cover cards (SkiaSharp, 18-12-26).
app.MapGet("/og-card/blog/{slug}", async (
    string slug,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICmsBuilderService cmsBuilderService,
    IConfiguration configuration) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var article = await db.Articles.AsNoTracking()
        .Where(a => a.Slug == slug && a.TrashedAt == null)
        .Select(a => new { a.Title, a.MetaDescription, a.Author, a.EstimatedReadingTime, a.CategoryId })
        .FirstOrDefaultAsync();
    if (article is null) return Results.NotFound();

    var category = article.CategoryId.HasValue
        ? await db.ArticleCategories.AsNoTracking().Where(c => c.Id == article.CategoryId.Value).Select(c => c.Name).FirstOrDefaultAsync()
        : null;
    var defaultSlug = configuration["Canvas:SiteSlug"] ?? "grantwatson-dev";
    var site = await cmsBuilderService.GetSiteBySlugAsync(defaultSlug);
    var png = PublicOgCardGenerator.RenderPng(new PublicOgCardGenerator.OgCardInput(
        Title: article.Title,
        Subtitle: article.MetaDescription,
        Category: category,
        Author: article.Author,
        ReadingTime: article.EstimatedReadingTime,
        SiteName: site?.Name ?? "grantwatson.dev",
        AccentHex: site?.AccentColorHex ?? "#4f7299"));
    return Results.Bytes(png, "image/png");
}).AllowAnonymous().RequireRateLimiting("public-read")
    .CacheOutput(OutputCachePublicContentInvalidator.Tag);

app.MapGet("/og-card/page/{siteSlug}/{**pageSlug}", async (
    string siteSlug,
    string pageSlug,
    ICmsBuilderService cmsBuilderService) =>
{
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
    if (site is null) return Results.NotFound();
    var page = await cmsBuilderService.GetPageByFullPathAsync(site.Id, pageSlug);
    if (page is null) return Results.NotFound();

    var png = PublicOgCardGenerator.RenderPng(new PublicOgCardGenerator.OgCardInput(
        Title: string.IsNullOrWhiteSpace(page.MetaTitle) ? page.Title : page.MetaTitle,
        Subtitle: page.MetaDescription,
        Category: site.Name,
        Author: null,
        ReadingTime: null,
        SiteName: site.Name,
        AccentHex: site.AccentColorHex ?? "#4f7299"));
    return Results.Bytes(png, "image/png");
}).AllowAnonymous().RequireRateLimiting("public-read")
    .CacheOutput(OutputCachePublicContentInvalidator.Tag);

// Serves a CmsSite/CmsPage built via the admin Pages screens ("/admin/pages") as a
// standalone public HTML page. These pages are independent of the apps/public-site React
// app — the structured builder targets sites that don't have a hand-written frontend.
// Catch-all so nested pages resolve (see GetPageByFullPathAsync) — a bare {pageSlug} segment
// could only ever look up by slug, which is ambiguous now that slugs are unique per-parent,
// not per-site. Authenticated requests (the Studio's same-origin preview iframe carries the
// admin session cookie) can see Draft pages; anonymous ones can't — this is also what lets
// this route double as the Studio's live preview without a separate draft-preview mechanism.
// The CMS widget runtimes (interactions, TOC, tabs, gallery, carousel, ...), served from their one
// C# source so pages can load them as same-origin scripts - see CmsBlockHtmlRenderer.RuntimeScripts.
app.MapGet("/js/cms-runtime/{name}.js", (string name, HttpContext context) =>
{
    var source = CmsBlockHtmlRenderer.RuntimeScriptSource(name);
    if (source is null) return Results.NotFound();
    // The ?v= content hash on every tag makes long caching safe.
    context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    return Results.Text(source, "text/javascript; charset=utf-8");
}).AllowAnonymous();

app.MapGet("/cms/{siteSlug}/{**pageSlug}", async (
    string siteSlug,
    string pageSlug,
    HttpContext httpContext,
    ICmsBuilderService cmsBuilderService,
    IContentLocalizationService contentLocalizationService,
    IConfiguration configuration,
    GlobalBlockResolver globalBlockResolver,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    IRelatedArticlesService relatedArticlesService) =>
{
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
    if (site is null) return Results.NotFound();

    var includeUnpublished = httpContext.User.Identity?.IsAuthenticated == true;
    var page = await cmsBuilderService.GetPageByFullPathAsync(site.Id, pageSlug, includeUnpublished);
    // The header/footer regions are hidden pages: only Studio users can open them here (the
    // editor canvas and its Preview), never visitors.
    if (page is null
        && (httpContext.User.IsInRole(AppRoles.Admin) || httpContext.User.IsInRole(AppRoles.Contributor)))
    {
        page = await httpContext.RequestServices.GetRequiredService<ICmsSiteRegionService>().GetBySlugAsync(site.Id, pageSlug);
    }
    if (page is null) return Results.NotFound();

    var languageCode = httpContext.Request.Query["lang"].ToString();
    if (!string.IsNullOrWhiteSpace(languageCode))
    {
        var localized = await contentLocalizationService.GetPublishedAsync(
            ContentLocalizationContentTypes.CmsPage, page.Id, languageCode, httpContext.RequestAborted);
        if (localized is not null)
        {
            page.Title = localized.Title;
            page.BlocksJson = localized.Body;
            page.MetaDescription = localized.MetaDescription ?? page.MetaDescription;
        }
    }

    // Edit-mode markup/script (Canvas Studio's live-preview click-to-select) must never
    // reach a real visitor - gated on BOTH an explicit query flag AND the same role check
    // as the Studio page itself ([Authorize(Policy = "ContributorAccess")]), not just
    // "authenticated", so a Contributor casually browsing their own live page in another
    // tab doesn't silently render editable overlays.
    var isStudioUser = httpContext.User.Identity?.IsAuthenticated == true
        && (httpContext.User.IsInRole(AppRoles.Admin) || httpContext.User.IsInRole(AppRoles.Contributor));
    var editMode = isStudioUser && httpContext.Request.Query["edit"] == "1";

    // Unpublished draft content (CmsPage.DraftBlocksJson) is visible only to a Studio user who
    // explicitly asked for it - the live-preview iframe (edit=1) or a "Preview" tab (preview=1).
    // A real visitor always gets BlocksJson, the last thing actually published, which is the
    // whole point of keeping the two apart.
    var showDraftContent = isStudioUser
        && (editMode || httpContext.Request.Query["preview"] == "1")
        && !string.IsNullOrWhiteSpace(page.DraftBlocksJson);

    var layout = CmsBuilderJson.ParseLayout(showDraftContent ? page.DraftBlocksJson! : page.BlocksJson);
    if (layout is not null)
    {
        await globalBlockResolver.ResolveAsync(site.Id, layout);
    }
    // Only queries Articles when the page actually has a posts-grid widget - this route is
    // hit on every public page view, so skipping the full-table load for the common case of
    // no posts-grid widget matters here in a way it doesn't for the one-off export below.
    var articles = CmsBlockHtmlRenderer.LayoutContainsPostsGrid(layout)
        ? await LoadPublicArticleSummariesAsync(dbFactory)
        : [];
    var relatedPosts = CmsBlockHtmlRenderer.LayoutContainsRelatedPosts(layout)
        ? await LoadRelatedPostsByAnchorSlugAsync(layout, dbFactory, relatedArticlesService)
        : null;
    var bodyHtml = CmsBlockHtmlRenderer.Render(layout, siteSlug, pageSlug, editMode, articles, isLoggedIn: includeUnpublished, tokens: DesignTokenJson.ParseOrEmpty(site.DesignTokensJson), relatedPostsByAnchorSlug: relatedPosts, turnstileSiteKey: ContactFormProtection.SiteKeyFor(site, page, configuration));
    var pageTitle = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(page.MetaTitle) ? page.Title : page.MetaTitle);
    var metaDescription = System.Net.WebUtility.HtmlEncode(page.MetaDescription);
    var resolvedOgImage = !string.IsNullOrWhiteSpace(page.OgImageUrl)
        ? page.OgImageUrl
        : $"/og-card/page/{Uri.EscapeDataString(siteSlug)}/{pageSlug}";
    var ogImageTag = $"""<meta property="og:image" content="{System.Net.WebUtility.HtmlEncode(resolvedOgImage)}" /><meta name="twitter:card" content="summary_large_image" /><meta name="twitter:image" content="{System.Net.WebUtility.HtmlEncode(resolvedOgImage)}" />""";

    // Site CSS first so page-level CSS can override it for this one page. Custom CSS is
    // never HTML-encoded (that would break the CSS itself), so the only defense needed
    // against breaking out of the <style> tag is stripping any literal "</style" sequence.
    var customCss = string.Join('\n', new[] { site.CustomCss, page.CustomCss }.Where(css => !string.IsNullOrWhiteSpace(css)));
    var customStyleTag = string.IsNullOrWhiteSpace(customCss)
        ? string.Empty
        : $"<style>{SanitizeInlineCss(customCss)}</style>";
    var editModeTag = editMode ? CmsBlockHtmlRenderer.BuildEditModeScript() : string.Empty;
    // Site logo / nav menu widgets (header & footer builder) get the site's real logo and menus.
    bodyHtml = PublicSiteHtmlRenderer.FillSiteChrome(bodyHtml, PublicSiteHtmlRenderer.ParseNavItems(site.NavMenuJson),
        PublicSiteHtmlRenderer.ParseFooterNavItems(site.FooterNavMenuJson), site.Name, site.LogoUrl);
    // External runtimes only - an inline <script> can't run under this app's CSP.
    var runtimeScriptTags = CmsBlockHtmlRenderer.BuildRuntimeScriptTags(layout, bodyHtml);
    bodyHtml = MediaSrcset.Apply(bodyHtml);

    var html = $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
          <title>{pageTitle}</title>
          <meta name="description" content="{metaDescription}" />
          {ogImageTag}
          <link rel="stylesheet" href="/cms-public.css" />
          <link rel="stylesheet" href="/css/gws-responsive.css" />
          <style>{CmsThemeCss.Build(DesignTokenJson.ParseOrEmpty(site.DesignTokensJson))}</style>
          {customStyleTag}
        </head>
        <body>
          {bodyHtml}
          {editModeTag}
          {runtimeScriptTags}
        </body>
        </html>
        """;

    return Results.Content(html, "text/html");
}).AllowAnonymous().RequireRateLimiting("public-read")
    // NOT the shared OutputCachePublicContentInvalidator.Tag policy - this route (uniquely
    // among the ones using that policy) renders different HTML depending on
    // httpContext.User.Identity.IsAuthenticated (draft visibility, edit-mode overlay), but
    // the output cache middleware keys purely on URL with no auth-awareness. Caching this
    // route under the shared policy meant a Contributor merely previewing an unpublished
    // draft at its real URL could get that draft's content cached and served to the next
    // anonymous visitor who happened to hit the same URL within the 2-minute window - a real
    // confidentiality leak, not a hypothetical one. Skipping caching entirely for any
    // authenticated request closes that; anonymous traffic (the vast majority, and the only
    // case caching actually helps) is unaffected.
    .CacheOutput(policy => policy
        .Expire(TimeSpan.FromMinutes(2))
        .Tag(OutputCachePublicContentInvalidator.Tag)
        .With(ctx => ctx.HttpContext.User.Identity?.IsAuthenticated != true));

// A read-only, authenticated rendering of an existing page with temporary theme tokens.
app.MapGet("/admin/api/cms/{siteSlug}/theme-preview/{presetKey}/{**pageSlug}", async (
    string siteSlug, string presetKey, string? pageSlug, HttpContext context,
    ICmsBuilderService cmsBuilderService, GlobalBlockResolver globalBlockResolver,
    IConfiguration configuration, IDbContextFactory<ApplicationDbContext> dbFactory,
    IRelatedArticlesService relatedArticlesService) =>
{
    context.Response.Headers.CacheControl = "no-store, private";
    context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    var preset = CmsThemePresets.Find(presetKey);
    if (preset is null) return Results.NotFound();
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
    if (site is null) return Results.NotFound();
    return await RenderPublicCanvasPageAsync(pageSlug ?? "home", context.Request, false,
        cmsBuilderService, globalBlockResolver, configuration, dbFactory, relatedArticlesService,
        previewSite: site, previewTheme: preset);
}).RequireAuthorization("ContributorAccess").RequireRateLimiting("public-read");

// "Create new page > From a pre-built page" gallery thumbnails: a read-only rendering of a
// CmsPageTemplates entry with the site's own theme, nav and footer, so each card shows what the
// page will look like on this site. Nothing is saved.
app.MapGet("/admin/api/cms/{siteSlug}/page-template-preview/{templateKey}", async (
    string siteSlug, string templateKey, HttpContext context,
    ICmsBuilderService cmsBuilderService, GlobalBlockResolver globalBlockResolver,
    IConfiguration configuration, IDbContextFactory<ApplicationDbContext> dbFactory,
    IRelatedArticlesService relatedArticlesService) =>
{
    context.Response.Headers.CacheControl = "no-store, private";
    context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    var template = CmsPageTemplates.Find(templateKey);
    if (template is null) return Results.NotFound();
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
    if (site is null) return Results.NotFound();
    return await RenderPublicCanvasPageAsync(template.Key, context.Request, false,
        cmsBuilderService, globalBlockResolver, configuration, dbFactory, relatedArticlesService,
        previewSite: site, previewPageTemplate: template);
}).RequireAuthorization("ContributorAccess").RequireRateLimiting("public-read");

// Drip-campaign one-click unsubscribe (RFC 8058 List-Unsubscribe-Post from mail clients). The GET
// of the same URL is the CampaignUnsubscribe page, which asks before doing anything.
app.MapPost("/campaigns/unsubscribe/{token}", async (string token, GwsBusinessSuite.Application.Campaigns.IEmailCampaignService campaigns, CancellationToken cancellationToken) =>
    await campaigns.UnsubscribeFromCampaignByTokenAsync(token, cancellationToken) ? Results.Ok() : Results.NotFound())
    .AllowAnonymous().DisableAntiforgery().RequireRateLimiting("public-write");

// "Email signup" widget + article-alert emails: subscribe / confirm / unsubscribe.
ArticleAlertEndpoints.Map(app);
SentinelShareEndpoints.Map(app);
RoadmapEndpoints.Map(app);
BookingCalendarEndpoints.Map(app);
CivicCalendarEndpoints.Map(app);

// Handles "form" widget submissions (see CmsBlockHtmlRenderer's "form" case). Fixed URL
// per site rather than per page — the submitted page's (possibly nested) full path travels
// as a hidden "_path" field instead, since it can't appear in the URL before a fixed
// "/submit" segment once the live site's page route is a catch-all (see RenderForm in
// CmsBlockHtmlRenderer.cs). Tightly rate-limited since it's an unauthenticated POST that
// writes to the database — a much smaller budget than ordinary page views.
app.MapPost("/cms/{siteSlug}/submit", (
    string siteSlug, HttpRequest request, HttpContext httpContext,
    ICmsBuilderService cmsBuilderService, IFormSubmissionService formSubmissionService,
    TurnstileService turnstile, IConfiguration configuration) =>
    CmsFormSubmissionEndpoint.HandleAsync(siteSlug, request, httpContext, cmsBuilderService,
        formSubmissionService, turnstile, configuration, IsPublicHost(httpContext)))
    .AllowAnonymous().RequireRateLimiting("public-write");

// ── grantwatson.dev — the real public site ──────────────────────────────────────────
// Same app/process as admin.gwsapp.net, gated to only activate for the public host (see
// IsPublicHost above) so admin.gwsapp.net's existing routes are completely unaffected.
// See PublicSiteHtmlRenderer.cs for why this reuses the /cms/ rendering path
// (CmsBlockHtmlRenderer) instead of a separate frontend app.
//
// "/" is handled by the single MapGet("/", ...) further down (it branches on IsPublicHost
// internally) rather than a second RequireHost-gated one here — two endpoints on the exact
// same template, one host-restricted and one not, both stay "valid" candidates for a
// matching host under ASP.NET Core's host matching, which throws AmbiguousMatchException.
//
// {**pageSlug} is a catch-all (binds "services/web-dev", not just one segment) so nested
// Canvas pages resolve — see ICmsBuilderService.GetPageByFullPathAsync. A catch-all must be
// the last route segment, which is why there's no separate "/{pageSlug}/thanks" route
// anymore (a fixed segment can't follow it) — form submissions redirect back to the page
// itself with ?submitted=1 instead, handled inline by RenderPublicCanvasPageAsync.

// Public automation webhook boundary. The workflow must be active and published; a
// Webhook Trigger can optionally reference a protected credential containing a "secret"
// property, supplied by callers through X-GWS-Webhook-Secret.
app.MapMethods("/hooks/{path}", ["GET", "POST"], async (
    string path,
    HttpRequest request,
    IAutomationTriggerService triggerService) =>
{
    const long maxBodyBytes = 1024 * 1024;
    if (request.ContentLength > maxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    string inputJson;
    if (HttpMethods.IsGet(request.Method))
    {
        inputJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            query = request.Query.ToDictionary(item => item.Key, item => item.Value.ToString())
        });
    }
    else
    {
        using var reader = new StreamReader(request.Body);
        inputJson = await reader.ReadToEndAsync();
        if (Encoding.UTF8.GetByteCount(inputJson) > maxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (string.IsNullOrWhiteSpace(inputJson)) inputJson = "{}";
    }

    try
    {
        var execution = await triggerService.TriggerWebhookAsync(
            path,
            inputJson,
            request.Headers["X-GWS-Webhook-Secret"].FirstOrDefault(),
            request.HttpContext.RequestAborted);
        return execution is null
            ? Results.NotFound(new { error = "Webhook not found." })
            : Results.Ok(new { execution.Id, execution.Status, execution.OutputJson, execution.ErrorMessage });
    }
    catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
}).AllowAnonymous().RequireRateLimiting("public-write");

// Resumes an execution paused at a Wait node in webhook mode. The token is a per-execution
// opaque secret minted when the Wait node pauses (see AutomationExecutionService.PauseAsync),
// not a guessable path like the trigger webhook above, so no separate credential check is needed.
app.MapPost("/hooks/resume/{token}", async (
    string token,
    HttpRequest request,
    IAutomationTriggerService triggerService) =>
{
    const long maxBodyBytes = 1024 * 1024;
    if (request.ContentLength > maxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    using var reader = new StreamReader(request.Body);
    var bodyJson = await reader.ReadToEndAsync();
    if (Encoding.UTF8.GetByteCount(bodyJson) > maxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    if (string.IsNullOrWhiteSpace(bodyJson)) bodyJson = "{}";

    try
    {
        var execution = await triggerService.ResumeViaWebhookAsync(token, bodyJson, request.HttpContext.RequestAborted);
        return execution is null
            ? Results.NotFound(new { error = "No execution is waiting on this resume token." })
            : Results.Ok(new { execution.Id, execution.Status, execution.OutputJson, execution.ErrorMessage });
    }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
}).AllowAnonymous().RequireRateLimiting("public-write");

app.MapGet("/contact/thank-you", (HttpContext context, ICmsBuilderService cms, IConfiguration configuration) =>
    RenderContactThankYouAsync(context, cms, configuration))
    .RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");
app.MapGet("/cms/{siteSlug}/contact/thank-you", (string siteSlug, HttpContext context,
    ICmsBuilderService cms, IConfiguration configuration) =>
    RenderContactThankYouAsync(context, cms, configuration, siteSlug))
    .AllowAnonymous().RequireRateLimiting("public-read");

app.MapGet("/{**pageSlug}", (
        string pageSlug,
        HttpRequest request,
        ICmsBuilderService cmsBuilderService,
        GlobalBlockResolver globalBlockResolver,
        IConfiguration configuration,
        IDbContextFactory<ApplicationDbContext> dbFactory,
        IRelatedArticlesService relatedArticlesService) =>
        RenderPublicCanvasPageAsync(pageSlug, request, request.Query["submitted"] == "1", cmsBuilderService, globalBlockResolver, configuration, dbFactory, relatedArticlesService))
    .RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read")
    .CacheOutput(OutputCachePublicContentInvalidator.Tag);

app.MapGet("/blog", async (
        HttpRequest request,
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ICmsBuilderService cmsBuilderService,
        ISiteSettingsService siteSettingsService,
        IConfiguration configuration,
        string? keyword,
        string? category,
        string? tag,
        int page = 1,
        int? pageSize = null) =>
    {
        page = page < 1 ? 1 : page;
        // A missing ?pageSize= falls back to the site's configured default (Settings >
        // Reading) rather than a hardcoded 10 - an explicit query param still overrides it.
        var effectivePageSize = pageSize ?? (await siteSettingsService.GetSettingsAsync()).PostsPerPage;
        effectivePageSize = effectivePageSize is 10 or 12 or 25 or 50 ? effectivePageSize : 12;

        await using var db = await dbFactory.CreateDbContextAsync();
        var nowUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var articles = await db.Articles
            .AsNoTracking()
            .Where(a => a.TrashedAt == null
                && a.Status == ArticleStatuses.Published
                && a.PublishedAtUnixSeconds != null
                && a.PublishedAtUnixSeconds <= nowUnixSeconds)
            .OrderByDescending(a => a.PublishedAtUnixSeconds)
            .ToListAsync();

        var categoryLookup = await db.ArticleCategories.AsNoTracking().ToDictionaryAsync(c => c.Id);
        var categories = categoryLookup.Values
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new PublicSiteHtmlRenderer.CategorySummary(c.Name, c.Slug))
            .ToList();
        var categoryIdBySlug = categoryLookup.Values.ToDictionary(c => c.Slug, c => c.Id);

        var keywords = articles
            .Select(a => a.PrimaryKeyword)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct()
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var filtered = articles;
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            filtered = filtered.Where(a => a.PrimaryKeyword == keyword).ToList();
        }
        if (!string.IsNullOrWhiteSpace(category) && categoryIdBySlug.TryGetValue(category, out var categoryId))
        {
            filtered = filtered.Where(a => a.CategoryId == categoryId).ToList();
        }
        if (!string.IsNullOrWhiteSpace(tag))
        {
            filtered = filtered.Where(a => ParseTags(a.Tags).Contains(tag, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        var totalPages = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)effectivePageSize));
        page = Math.Min(page, totalPages);

        var pageItems = filtered
            .Skip((page - 1) * effectivePageSize)
            .Take(effectivePageSize)
            .Select(a =>
            {
                var articleCategory = a.CategoryId.HasValue && categoryLookup.TryGetValue(a.CategoryId.Value, out var c) ? c : null;
                return new PublicSiteHtmlRenderer.ArticleSummary(
                    a.Slug, a.Title, a.MetaDescription, a.PrimaryKeyword, a.EstimatedReadingTime, a.PublishedAt,
                    a.HeroImageUrl ?? (a.HeroImageDataUri != "" ? $"/og-image/{a.Slug}" : null),
                    articleCategory?.Name, articleCategory?.Slug, ParseTags(a.Tags));
            })
            .ToList();

        var navMenus = await GetPublicNavMenusAsync(cmsBuilderService, configuration, request.HttpContext.RequestServices);
        var bodyHtml = PublicSiteHtmlRenderer.BlogListBody(pageItems, keywords, keyword, categories, category, tag, page, effectivePageSize, filtered.Count, totalPages);
        var html = PublicSiteHtmlRenderer.Layout(
            "Blog — Grant Watson",
            "Thoughts on software, building products, and the web.",
            null,
            bodyHtml,
            navMenus.Primary,
            navMenus.Footer,
            navMenus.AccentColorHex,
            navMenus.FontPairingKey,
            canonicalUrl: CombineAbsoluteUrl(GetPublicBaseUrl(configuration, request), $"{request.Path}{request.QueryString}"),
            siteName: navMenus.SiteName,
            logoUrl: navMenus.LogoUrl,
            faviconUrl: navMenus.FaviconUrl, tokens: navMenus.Tokens, headerHtml: navMenus.HeaderHtml, footerHtml: navMenus.FooterHtml);
        return Results.Content(html, "text/html");
    })
    .RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");

app.MapGet("/blog/{slug}", async (
        string slug,
        HttpRequest request,
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ICmsBuilderService cmsBuilderService,
        ICommentService commentService,
        IAffiliateRotationService affiliateRotationService,
        IContentLocalizationService contentLocalizationService,
        IRelatedArticlesService relatedArticlesService,
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService worldNews,
        ILogger<GwsBusinessSuite.Infrastructure.Services.WorldNewsService> newsLogger,
        IConfiguration configuration) =>
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var a = await db.Articles
            .Include(x => x.AffiliatePlacements)
            .Where(x => x.Slug == slug && x.TrashedAt == null)
            .FirstOrDefaultAsync();

        var navMenus = await GetPublicNavMenusAsync(cmsBuilderService, configuration, request.HttpContext.RequestServices);

        if (a is null || !IsArticlePubliclyVisible(a, DateTimeOffset.UtcNow))
        {
            return Results.Content(
                PublicSiteHtmlRenderer.Layout(
                    "404 — Not Found",
                    string.Empty,
                    null,
                    PublicSiteHtmlRenderer.NotFoundBody("Article not found.", "/blog", "Back to Blog"),
                    navMenus.Primary,
                    navMenus.Footer,
                    navMenus.AccentColorHex,
                    navMenus.FontPairingKey,
                    siteName: navMenus.SiteName,
                    logoUrl: navMenus.LogoUrl,
                    faviconUrl: navMenus.FaviconUrl, tokens: navMenus.Tokens, headerHtml: navMenus.HeaderHtml, footerHtml: navMenus.FooterHtml),
                "text/html", statusCode: StatusCodes.Status404NotFound);
        }

        var postPath = $"/blog/{a.Slug}";
        var languages = PageLanguages.Create(
            CombineAbsoluteUrl(GetPublicBaseUrl(configuration, request), postPath), postPath,
            await contentLocalizationService.ListPublishedLanguagesAsync(ContentLocalizationContentTypes.Article, a.Id, request.HttpContext.RequestAborted),
            request.Query["lang"].ToString());
        if (languages is { IsTranslated: true })
        {
            var localized = await contentLocalizationService.GetPublishedAsync(
                ContentLocalizationContentTypes.Article, a.Id, languages.Current, request.HttpContext.RequestAborted);
            if (localized is not null)
            {
                a.Title = localized.Title;
                a.BodyMarkdown = localized.Body;
                a.MetaDescription = localized.MetaDescription ?? a.MetaDescription;
            }
        }

        var heroImageUrl = a.HeroImageUrl ?? (a.HeroImageDataUri != "" ? $"/og-image/{a.Slug}" : null);
        var rotatingPlacement = await affiliateRotationService.GetActivePlacementAsync(a.Id);
        var renderedMarkdown = ArticleMarkdownRenderer.Render(
            a.BodyMarkdown,
            a.AffiliatePlacements.OrderBy(p => p.SortOrder).ToList(),
            rotatingPlacement);
        var articleCategory = a.CategoryId.HasValue
            ? await db.ArticleCategories.AsNoTracking().FirstOrDefaultAsync(c => c.Id == a.CategoryId.Value)
            : null;
        var approvedComments = await commentService.ListApprovedForArticleAsync(a.Id);
        var replyToCommentId = Guid.TryParse(request.Query["replyTo"], out var parsedReplyToId) ? parsedReplyToId : (Guid?)null;
        var replyComment = replyToCommentId.HasValue ? FindCommentById(approvedComments, replyToCommentId.Value) : null;
        var relatedArticles = await relatedArticlesService.GetRelatedArticlesAsync(a);
        ArticleSeriesNavigationView? seriesNavigation = null;
        if (a.SourceDraftId is { } sourceDraftId)
        {
            var draftSeries = await db.SeoArticleDrafts
                .AsNoTracking()
                .Where(d => d.Id == sourceDraftId && d.SeriesId != null)
                .Select(d => new { SeriesId = d.SeriesId!.Value, d.SeriesOrder, SeriesTitle = d.Series!.Title })
                .FirstOrDefaultAsync();

            if (draftSeries is not null)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var seriesDrafts = await db.SeoArticleDrafts
                    .AsNoTracking()
                    .Where(d => d.SeriesId == draftSeries.SeriesId)
                    .OrderBy(d => d.SeriesOrder)
                    .Select(d => new { d.Id, d.SeriesOrder })
                    .ToListAsync();
                var draftOrderMap = seriesDrafts.ToDictionary(d => d.Id, d => d.SeriesOrder ?? 0);
                var seriesDraftIds = seriesDrafts.Select(d => d.Id).ToList();

                var candidateArticles = await db.Articles
                    .AsNoTracking()
                    .Where(x => x.SourceDraftId != null && seriesDraftIds.Contains(x.SourceDraftId.Value) && x.TrashedAt == null)
                    .OrderBy(x => x.Id)
                    .Select(x => new { x.Title, x.Slug, x.Status, x.PublishedAt, x.TrashedAt, SourceDraftId = x.SourceDraftId!.Value })
                    .ToListAsync();

                var liveParts = candidateArticles
                    .Where(x => string.Equals(x.Status, ArticleStatuses.Published, StringComparison.OrdinalIgnoreCase) &&
                                x.PublishedAt.HasValue && x.PublishedAt.Value <= nowUtc)
                    .Select(x => new ArticleSeriesNavigationItem(
                        draftOrderMap.TryGetValue(x.SourceDraftId, out var ord) && ord > 0 ? ord : 1,
                        x.Title,
                        x.Slug))
                    .OrderBy(x => x.PartOrder)
                    .ToList();

                var currentIdx = liveParts.FindIndex(p => string.Equals(p.Slug, a.Slug, StringComparison.OrdinalIgnoreCase));
                if (currentIdx >= 0)
                {
                    seriesNavigation = new ArticleSeriesNavigationView(
                        SeriesTitle: draftSeries.SeriesTitle,
                        CurrentPart: liveParts[currentIdx].PartOrder,
                        TotalPublishedParts: liveParts.Count,
                        TotalPlannedParts: Math.Max(liveParts.Count, seriesDrafts.Count),
                        Previous: currentIdx > 0 ? liveParts[currentIdx - 1] : null,
                        Next: currentIdx + 1 < liveParts.Count ? liveParts[currentIdx + 1] : null,
                        PublishedParts: liveParts);
                }
            }
        }

        request.HttpContext.Response.Headers["Cache-Control"] = "no-store";
        IReadOnlyList<ArticleCorrectionView> corrections;
        try
        {
            var notices = await Task.Run(() => worldNews.PublicCorrections(articleId: a.Id), request.HttpContext.RequestAborted);
            corrections = notices.Take(GwsBusinessSuite.WorldNewsKit.Corrections.PageSize)
                .Select(c => new ArticleCorrectionView(c.Id, c.Title, c.Text, c.At)).ToList();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            newsLogger.LogWarning(ex, "World News: article correction notices could not be loaded for {ArticleId}", a.Id);
            return Results.Content("Article corrections could not be loaded. Please try again later.", "text/plain", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        var bodyHtml = PublicSiteHtmlRenderer.BlogPostBody(
            a.Title, a.MetaDescription, a.Author, a.PublishedAt, a.EstimatedReadingTime, a.PrimaryKeyword,
            heroImageUrl, a.HeroImageAltText, a.HeroImageCaption, renderedMarkdown,
            articleCategory?.Name, articleCategory?.Slug, ParseTags(a.Tags), a.Slug, approvedComments,
            replyToCommentId: replyComment?.Id,
            replyToAuthorName: replyComment?.AuthorName,
            relatedArticles: relatedArticles,
            corrections: corrections,
            correctionsArticleId: a.Id,
            seriesNavigation: seriesNavigation);

        if (request.Query["comment"] == "1")
        {
            bodyHtml = PublicSiteHtmlRenderer.CommentPendingBanner() + bodyHtml;
        }

        var ogSocialImageUrl = heroImageUrl
            ?? CombineAbsoluteUrl(GetPublicBaseUrl(configuration, request), $"/og-card/blog/{Uri.EscapeDataString(a.Slug)}");
        var html = PublicSiteHtmlRenderer.Layout(
            a.Title,
            a.MetaDescription,
            ogSocialImageUrl,
            bodyHtml,
            navMenus.Primary,
            navMenus.Footer,
            navMenus.AccentColorHex,
            navMenus.FontPairingKey,
            canonicalUrl: languages is { IsTranslated: true }
                ? languages.AbsoluteUrlFor(languages.Current)
                : CombineAbsoluteUrl(GetPublicBaseUrl(configuration, request), postPath),
            siteName: navMenus.SiteName,
            logoUrl: navMenus.LogoUrl,
            faviconUrl: navMenus.FaviconUrl, tokens: navMenus.Tokens, headerHtml: navMenus.HeaderHtml, footerHtml: navMenus.FooterHtml,
            languages: languages);
        return Results.Content(html, "text/html");
    })
    .RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");

// Handles the public comment form's POST from BlogPostBody. Looks the article up by slug
// (not a client-supplied id) so a forged/stale id can't attach a comment to the wrong
// article, matching the read route's own lookup. Honeypot + rate limit mirror the CMS
// "form" widget's submission endpoint above.
app.MapPost("/blog/{slug}/comments", async (
    string slug,
    HttpRequest request,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICommentService commentService) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var article = await db.Articles
        .Where(x => x.Slug == slug && x.TrashedAt == null)
        .FirstOrDefaultAsync();
    if (article is null || !IsArticlePubliclyVisible(article, DateTimeOffset.UtcNow)) return Results.NotFound();

    var form = await request.ReadFormAsync();
    var thanksUrl = $"/blog/{slug}?comment=1";

    // Honeypot: a hidden field real visitors never see or fill. A non-empty value means a
    // bot filled every field it found — accept silently so the bot doesn't learn it failed.
    if (!string.IsNullOrWhiteSpace(form["website"]))
    {
        return Results.Redirect(thanksUrl);
    }

    try
    {
        await commentService.SubmitAsync(
            article.Id,
            form["authorName"].ToString(),
            form["authorEmail"].ToString(),
            form["body"].ToString(),
            Guid.TryParse(form["parentCommentId"], out var parentCommentId) ? parentCommentId : null);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    return Results.Redirect(thanksUrl);
}).RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-write");

// First-party, cookieless public-site analytics. The collector deliberately receives no
// authentication cookie and the service persists neither IP addresses nor raw user agents.
// Whether this visitor's region needs an opt-in before the public site stores a visitor id or
// loads the affiliate script (js/consent.js). Unknown location asks.
app.MapGet("/api/consent/region", (HttpContext context, IAnalyticsGeoLocationResolver geo) =>
{
    var country = geo.Resolve(context.Connection.RemoteIpAddress)?.CountryCode;
    context.Response.Headers.CacheControl = "private, max-age=3600";
    return Results.Json(new { required = GwsBusinessSuite.Application.Growth.ConsentRegions.RequiresOptIn(country) });
})
    .AllowAnonymous()
    .RequireRateLimiting("public-read");

app.MapPost("/api/analytics/events", async (
    HttpContext context,
    IGrowthAnalyticsService analyticsService) =>
{
    // A real beacon payload here is a handful of short strings - Kestrel's ~28MB default
    // request body size (meant for uploads) has no business being reachable from this
    // anonymous, unauthenticated endpoint. Must be set before the body is read, so this has
    // to happen ahead of - not inside - model binding, which is why the parameter below is
    // HttpContext rather than an implicitly-bound WebAnalyticsEventInput.
    var maxBodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (maxBodySizeFeature is { IsReadOnly: false })
    {
        maxBodySizeFeature.MaxRequestBodySize = 16 * 1024;
    }

    WebAnalyticsEventInput? input;
    try
    {
        input = await context.Request.ReadFromJsonAsync<WebAnalyticsEventInput>(context.RequestAborted);
    }
    catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
    {
        // Covers both malformed JSON and a body that exceeded MaxRequestBodySize above
        // (Kestrel throws BadHttpRequestException for the latter).
        return Results.BadRequest();
    }

    if (input is null)
    {
        return Results.BadRequest();
    }

    try
    {
        await analyticsService.RecordAsync(
            input,
            context.Request.Headers.UserAgent.ToString(),
            context.Connection.RemoteIpAddress,
            context.RequestAborted);
        return Results.NoContent();
    }
    catch (ArgumentException)
    {
        return Results.BadRequest();
    }
}).RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("analytics-ingest");

// Public-facing affiliate click-tracking redirect: records a click against the
// placement, then forwards to its real CJ tracking URL. Rendered article markup links
// here (see ArticleMarkdownRenderer.BuildCardMarkup) instead of the raw CJ URL directly.
app.MapGet("/go/{placementId:guid}", async (
    Guid placementId,
    HttpRequest request,
    IAffiliateAnalyticsService affiliateAnalyticsService) =>
{
    var prefetchHeader = request.Headers["Purpose"].FirstOrDefault() ?? request.Headers["Sec-Purpose"].FirstOrDefault();
    var destinationUrl = await affiliateAnalyticsService.RecordClickAsync(
        placementId,
        request.Headers.UserAgent.ToString(),
        prefetchHeader);
    if (destinationUrl is null)
    {
        // Redirecting to "/" here silently looked like the ad worked while actually
        // sending visitors to the homepage - not honest, and impossible to notice without
        // digging through rendered article HTML. A missing/expired placement or a blank
        // tracking URL is a real data problem worth surfacing, not swallowing.
        app.Logger.LogWarning("Affiliate click redirect had no destination URL for placement {PlacementId}.", placementId);
        return Results.NotFound();
    }
    return Results.Redirect(destinationUrl, permanent: false);
}).RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");

// "/cv" and "/my-cv" are the other addresses people type for a resume (the seeded menu labels it
// "My CV") - send them to the same place instead of a 404.
foreach (var resumeAlias in new[] { "/resume", "/cv", "/my-cv" })
{
    app.MapGet(resumeAlias, () => Results.Redirect("/about#resume", permanent: true))
        .RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");
}

app.MapGet("/resume.pdf", (IResumePdfService resumePdfService) =>
        Results.File(resumePdfService.GenerateResumePdf(), "application/pdf", "Grant-Watson-Resume.pdf"))
    .RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");

app.MapGet("/sitemap.xml", async (
    HttpRequest request,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICmsBuilderService cmsBuilderService,
    IConfiguration configuration) =>
{
    var site = await GetConfiguredCanvasSiteAsync(cmsBuilderService, configuration);
    if (site is null)
    {
        return Results.NotFound();
    }

    var baseUrl = GetPublicBaseUrl(configuration, request);
    var allPages = (await cmsBuilderService.ListPagesAsync(site.Id)).ToList();
    var visiblePages = allPages
        .Where(page => IsCmsPagePubliclyVisible(page, DateTimeOffset.UtcNow))
        .Select(page =>
        {
            var fullPath = cmsBuilderService.BuildFullPath(page, allPages);
            var routePath = GetPublicCanvasRoutePath(page, fullPath);
            return new PublicSiteHtmlRenderer.SitemapEntry(
                ResolvePublicUrl(baseUrl, page.CanonicalUrl, routePath),
                page.UpdatedAt ?? page.PublishedAt ?? page.CreatedAt);
        });

    await using var db = await dbFactory.CreateDbContextAsync();
    var nowUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var visibleArticles = (await db.Articles
            .AsNoTracking()
            .Where(article => article.TrashedAt == null
                && article.Status == ArticleStatuses.Published
                && article.PublishedAtUnixSeconds != null
                && article.PublishedAtUnixSeconds <= nowUnixSeconds)
            .ToListAsync())
        .Select(article => new PublicSiteHtmlRenderer.SitemapEntry(
            ResolvePublicUrl(baseUrl, null, $"/blog/{article.Slug}"),
            article.UpdatedAt ?? article.PublishedAt ?? article.CreatedAt));

    var xml = PublicSiteHtmlRenderer.SitemapXml(
        visiblePages.Concat(visibleArticles)
            .OrderByDescending(entry => entry.LastModified)
            .ToList());

    return Results.Text(xml, "application/xml", Encoding.UTF8);
}).RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");

app.MapGet("/robots.txt", (
    HttpRequest request,
    IConfiguration configuration) =>
{
    var sitemapUrl = CombineAbsoluteUrl(GetPublicBaseUrl(configuration, request), "/sitemap.xml");
    return Results.Text(PublicSiteHtmlRenderer.RobotsTxt(sitemapUrl), "text/plain", Encoding.UTF8);
}).RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");

app.MapGet("/rss.xml", async (
    HttpRequest request,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICmsBuilderService cmsBuilderService,
    IConfiguration configuration) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var baseUrl = GetPublicBaseUrl(configuration, request);
    var site = await GetConfiguredCanvasSiteAsync(cmsBuilderService, configuration);
    var siteName = site?.Name ?? configuration["Canvas:SiteName"] ?? "Site";

    var nowUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var items = (await db.Articles
            .AsNoTracking()
            .Where(article => article.TrashedAt == null
                && article.Status == ArticleStatuses.Published
                && article.PublishedAtUnixSeconds != null
                && article.PublishedAtUnixSeconds <= nowUnixSeconds)
            .OrderByDescending(article => article.PublishedAtUnixSeconds)
            .Take(20)
            .ToListAsync())
        .Select(article => new PublicSiteHtmlRenderer.RssItem(
            article.Title,
            CombineAbsoluteUrl(baseUrl, $"/blog/{article.Slug}"),
            article.MetaDescription,
            article.PublishedAt,
            CombineAbsoluteUrl(baseUrl, $"/blog/{article.Slug}")))
        .ToList();

    var xml = PublicSiteHtmlRenderer.RssXml(
        $"{siteName} Blog",
        "Thoughts on software, building products, and the web.",
        CombineAbsoluteUrl(baseUrl, "/blog"),
        items);

    return Results.Text(xml, "application/rss+xml", Encoding.UTF8);
}).RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");
app.MapGet("/feed", (
    HttpRequest request,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICmsBuilderService cmsBuilderService,
    IConfiguration configuration) =>
    Results.Redirect("/rss.xml"))
    .RequireHost(publicHosts).AllowAnonymous().RequireRateLimiting("public-read");

// One re-execute target for every 404 in the app, branching internally on IsPublicHost —
// not two UseWhen-branched re-execute targets (see the note above
// UseStatusCodePagesWithReExecute for why that broke admin-side auth) and not the Blazor
// NotFound.razor component (its own <AuthorizeRouteView> in Routes.razor does a second,
// separate authorization check that doesn't reliably see [AllowAnonymous] on a re-executed
// request either).
app.MapGet("/__not-found", async (HttpContext httpContext, ICmsBuilderService cmsBuilderService, IConfiguration configuration) =>
    {
        if (IsPublicHost(httpContext))
        {
            var navMenus = await GetPublicNavMenusAsync(cmsBuilderService, configuration, httpContext.RequestServices);
            var html = PublicSiteHtmlRenderer.Layout(
                "404 — Not Found",
                string.Empty,
                null,
                PublicSiteHtmlRenderer.NotFoundBody("Sorry, the content you are looking for does not exist.", "/", "Back to Home"),
                navMenus.Primary,
                navMenus.Footer,
                navMenus.AccentColorHex,
                navMenus.FontPairingKey,
                siteName: navMenus.SiteName,
                logoUrl: navMenus.LogoUrl,
                faviconUrl: navMenus.FaviconUrl, tokens: navMenus.Tokens, headerHtml: navMenus.HeaderHtml, footerHtml: navMenus.FooterHtml);
            return Results.Content(html, "text/html");
        }

        return Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
              <title>Not Found</title>
              <link rel="stylesheet" href="/lib/bootstrap/dist/css/bootstrap.min.css" />
            </head>
            <body class="d-flex align-items-center justify-content-center" style="min-height:100vh">
              <div class="text-center">
                <h3>Not Found</h3>
                <p class="text-secondary">Sorry, the content you are looking for does not exist.</p>
                <a href="/admin" class="btn btn-primary btn-sm">Back to Dashboard</a>
              </div>
            </body>
            </html>
            """, "text/html");
    })
    .AllowAnonymous().RequireRateLimiting("public-read");

// Part 6.2 - a portable structured recipe of a CmsSite (pages, categories, custom field
// definitions, global blocks, design settings), distinct from export.zip below: that endpoint
// renders publicly-visible pages to static HTML for deployment elsewhere, this one captures the
// site's *editable structure* so ImportSiteRecipeAsync can recreate it (with fresh identities) as
// a new site in this same app or another GWS instance - same portable-graph shape as the
// Automation workflow export/import endpoint.
app.MapGet("/admin/api/cms/{siteSlug}/recipe.json", async (
    string siteSlug,
    ICmsBuilderService cmsBuilderService,
    CancellationToken cancellationToken) =>
{
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug, cancellationToken);
    if (site is null) return Results.NotFound();

    var package = await cmsBuilderService.ExportSiteRecipeAsync(site.Id, cancellationToken);
    var envelope = new CmsSiteRecipeEnvelope(1, DateTimeOffset.UtcNow, package);
    var json = JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
    return Results.File(Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", $"{SlugForFileName(site.Name)}.site-recipe.json");
})
    .RequireAuthorization("AdminOnly")
    .RequireRateLimiting("public-read");

// Admin: exports a full CmsSite as a self-contained static ZIP so the output can be
// deployed to any host that serves static files. Each page becomes its own HTML file
// with all CSS inlined (no external links), making the archive fully portable.
app.MapGet("/admin/api/cms/{siteSlug}/export.zip", async (
    string siteSlug,
    HttpRequest request,
    ICmsBuilderService cmsBuilderService,
    IWebHostEnvironment env,
    GlobalBlockResolver globalBlockResolver,
    IMediaLibraryService mediaLibraryService,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    IRelatedArticlesService relatedArticlesService) =>
{
    // The posts-grid widget always pulls from this app's own blog (not the exported
    // CmsSite), so a static export can't bundle those articles - they still live on the
    // running app. Rewrite the widget's /blog/{slug} links and /og-image/{slug} thumbnails
    // to absolute URLs back here instead of leaving them as root-relative paths that 404
    // once the export is deployed to a different static host.
    var liveSiteBaseUrl = $"{request.Scheme}://{request.Host}";
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
    if (site is null) return Results.NotFound();

    // allPages (unfiltered beyond trashed) is needed so BuildFullPath can resolve
    // ancestor slugs even for a page whose parent itself isn't publicly visible.
    var allPages = await cmsBuilderService.ListPagesAsync(site.Id);
    var pages = allPages.Where(p => IsCmsPagePubliclyVisible(p, DateTimeOffset.UtcNow)).ToList();
    // Snapshotted once for the whole export, same posture as everything else in a static
    // export being a point-in-time copy (e.g. form widgets still post back to the live site).
    var articles = await LoadPublicArticleSummariesAsync(dbFactory);

    // Read the base stylesheet once — it gets embedded in every page.
    var cssFilePath = Path.Combine(env.WebRootPath, "cms-public.css");
    var baseStylesheet = File.Exists(cssFilePath) ? await File.ReadAllTextAsync(cssFilePath) : string.Empty;

    var mediaReferencePattern = new Regex(
        "/media/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.Compiled);
    var referencedMediaIds = new HashSet<Guid>();
    var renderedPages = new List<(string EntryPath, string Html)>();

    foreach (var page in pages)
    {
        var layout = CmsBuilderJson.ParseLayout(page.BlocksJson);
        if (layout is not null)
        {
            await globalBlockResolver.ResolveAsync(site.Id, layout);
        }
        // Resolved after global-block resolution (above), since a related-posts widget could
        // live inside a Global Block whose real sourceArticleSlug prop only exists post-resolve.
        var relatedPosts = CmsBlockHtmlRenderer.LayoutContainsRelatedPosts(layout)
            ? await LoadRelatedPostsByAnchorSlugAsync(layout, dbFactory, relatedArticlesService)
            : null;
        // The full nested path (not just the leaf slug) so a form widget's hidden "_path"
        // field matches what the live /cms/{siteSlug}/{**pageSlug} route would have passed.
        var fullPath = cmsBuilderService.BuildFullPath(page, allPages);
        var bodySections = CmsBlockHtmlRenderer.Render(layout, site.Slug, fullPath, articles: articles, tokens: DesignTokenJson.ParseOrEmpty(site.DesignTokensJson), relatedPostsByAnchorSlug: relatedPosts);
        bodySections = PublicSiteHtmlRenderer.FillSiteChrome(bodySections, PublicSiteHtmlRenderer.ParseNavItems(site.NavMenuJson), PublicSiteHtmlRenderer.ParseFooterNavItems(site.FooterNavMenuJson), site.Name, site.LogoUrl);
        var pageTitle = System.Net.WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(page.MetaTitle) ? page.Title : page.MetaTitle);
        var metaDescription = System.Net.WebUtility.HtmlEncode(page.MetaDescription);
        var ogImageTag = string.IsNullOrWhiteSpace(page.OgImageUrl)
            ? string.Empty
            : $"""<meta property="og:image" content="{System.Net.WebUtility.HtmlEncode(page.OgImageUrl)}" />""";

        // Combine base + site + page CSS inline so the HTML file is self-contained.
        var combinedCss = string.Join('\n', new[] { baseStylesheet, CmsThemeCss.Build(DesignTokenJson.ParseOrEmpty(site.DesignTokensJson)), site.CustomCss, page.CustomCss }
            .Where(css => !string.IsNullOrWhiteSpace(css)));

        var pageHtml = $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
              <title>{pageTitle}</title>
              <meta name="description" content="{metaDescription}" />
              {ogImageTag}
              <style>{SanitizeInlineCss(combinedCss)}</style>
            </head>
            <body>
              {bodySections}
              {CmsBlockHtmlRenderer.BuildInteractionRuntimeScript()}
              {(CmsBlockHtmlRenderer.LayoutContainsTableOfContents(layout) ? CmsBlockHtmlRenderer.BuildTableOfContentsRuntimeScript() : "")}
              {(CmsBlockHtmlRenderer.LayoutContainsReadingProgress(layout) ? CmsBlockHtmlRenderer.BuildReadingProgressRuntimeScript() : "")}
              {(CmsBlockHtmlRenderer.LayoutContainsStats(layout) ? CmsBlockHtmlRenderer.BuildStatsCounterRuntimeScript() : "")}
              {(CmsBlockHtmlRenderer.LayoutContainsTabs(layout) ? CmsBlockHtmlRenderer.BuildTabsRuntimeScript() : "")}
              {(CmsBlockHtmlRenderer.LayoutContainsPricingTable(layout) ? CmsBlockHtmlRenderer.BuildPricingTableRuntimeScript() : "")}
              {(CmsBlockHtmlRenderer.LayoutContainsGallery(layout) ? CmsBlockHtmlRenderer.BuildGalleryRuntimeScript() : "")}
              {(CmsBlockHtmlRenderer.LayoutContainsCarousel(layout) ? CmsBlockHtmlRenderer.BuildCarouselRuntimeScript() : "")}
              {(CmsBlockHtmlRenderer.LayoutContainsPortfolioGrid(layout) ? CmsBlockHtmlRenderer.BuildPortfolioRuntimeScript() : "")}
              {(bodySections.Contains("data-home-blog-grid", StringComparison.Ordinal) ? GrantWatsonHomepageTemplate.BlogGridRuntimeScript : "")}
            </body>
            </html>
            """;

        pageHtml = pageHtml
            .Replace("href=\"/blog/", $"href=\"{liveSiteBaseUrl}/blog/", StringComparison.Ordinal)
            .Replace("src=\"/og-image/", $"src=\"{liveSiteBaseUrl}/og-image/", StringComparison.Ordinal);

        foreach (Match match in mediaReferencePattern.Matches(pageHtml))
        {
            referencedMediaIds.Add(Guid.Parse(match.Groups[1].Value));
        }

        // Each page lives at {fullPath}/index.html so nested pages (e.g. "services/web-dev")
        // resolve correctly on any static host, and the site root gets an index.html that
        // lists all pages.
        var entryPath = string.Equals(fullPath, "index", StringComparison.OrdinalIgnoreCase)
            ? "index.html"
            : $"{fullPath}/index.html";

        renderedPages.Add((entryPath, pageHtml));
    }

    await using var memoryStream = new MemoryStream();
    using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
    {
        // Bundle every referenced media asset into the zip so the export is actually
        // self-contained instead of pointing back at this app's /media/{id} route.
        var mediaExportPaths = new Dictionary<Guid, string>();
        foreach (var mediaId in referencedMediaIds)
        {
            var content = await mediaLibraryService.GetContentAsync(mediaId);
            if (content is null)
            {
                continue;
            }

            var extension = content.Value.ContentType switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                _ => string.Empty
            };
            var mediaEntryPath = $"media/{mediaId}{extension}";
            var mediaEntry = archive.CreateEntry(mediaEntryPath, CompressionLevel.Optimal);
            await using (var mediaEntryStream = mediaEntry.Open())
            {
                await mediaEntryStream.WriteAsync(content.Value.Content);
            }
            mediaExportPaths[mediaId] = $"/{mediaEntryPath}";
        }

        foreach (var (entryPath, html) in renderedPages)
        {
            var rewrittenHtml = mediaExportPaths.Count == 0
                ? html
                : mediaReferencePattern.Replace(html, match =>
                    mediaExportPaths.TryGetValue(Guid.Parse(match.Groups[1].Value), out var exportedPath)
                        ? exportedPath
                        : match.Value);

            var entry = archive.CreateEntry(entryPath, CompressionLevel.SmallestSize);
            await using var entryStream = entry.Open();
            await using var writer = new StreamWriter(entryStream);
            await writer.WriteAsync(rewrittenHtml);
        }

        // Top-level index.html if no page has a slug of "index"
        if (!pages.Any(p => string.Equals(p.Slug, "index", StringComparison.OrdinalIgnoreCase)))
        {
            var pageLinks = string.Concat(pages.Select(p =>
                $"""<li><a href="./{System.Net.WebUtility.HtmlEncode(cmsBuilderService.BuildFullPath(p, allPages))}/">{System.Net.WebUtility.HtmlEncode(p.Title)}</a></li>"""));

            var indexHtml = $"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                  <meta charset="utf-8" />
                  <title>{System.Net.WebUtility.HtmlEncode(site.Name)}</title>
                  <style>{SanitizeInlineCss(string.IsNullOrWhiteSpace(site.CustomCss) ? baseStylesheet : baseStylesheet + '\n' + site.CustomCss)}</style>
                </head>
                <body>
                  <section class="cms-block">
                    <h1>{System.Net.WebUtility.HtmlEncode(site.Name)}</h1>
                    <ul>{pageLinks}</ul>
                  </section>
                </body>
                </html>
                """;

            var rootEntry = archive.CreateEntry("index.html", CompressionLevel.SmallestSize);
            await using var rootStream = rootEntry.Open();
            await using var rootWriter = new StreamWriter(rootStream);
            await rootWriter.WriteAsync(indexHtml);
        }
    }

    memoryStream.Position = 0;
    var fileName = $"{siteSlug}-export.zip";
    return Results.File(memoryStream.ToArray(), "application/zip", fileName);
}).RequireAuthorization("PortalAccess");

// Decodes and serves a base64-stored media library asset, mirroring the /og-image pattern.
// Overwatch time-lapse frames (favorited cameras, captured by the health sweep). AdminOnly like the
// page itself; the store only resolves exact frame file names, and the bytes are served only when
// they really are a raster image (some cameras send PNG under the .jpg name), never as anything a
// browser could execute.
// Overwatch's key-less 3D terrain (13-11-26): one elevation tile from the open Terrain Tiles on AWS
// (Terrarium PNGs, free, no key). Proxied because that bucket sends no CORS headers, so the globe
// couldn't read the pixels otherwise. Only whole tile coordinates up to zoom 14 are passed on.
app.MapGet("/admin/api/overwatch/terrain/{z:int}/{x:int}/{y:int}", async (int z, int x, int y,
    IHttpClientFactory clients, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!GwsBusinessSuite.Web.OverwatchTerrain.IsTile(z, x, y)) return Results.NotFound();
    using var response = await clients.CreateClient("terrain-tiles").GetAsync(GwsBusinessSuite.Web.OverwatchTerrain.TileUrl(z, x, y), cancellationToken);
    if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "image/png") return Results.NotFound();
    context.Response.Headers.CacheControl = "private, max-age=2592000";
    return Results.File(await response.Content.ReadAsByteArrayAsync(cancellationToken), "image/png");
}).RequireAuthorization("IntelligenceAccess");

// Overwatch's own street view: one 360° panorama picture, fetched from Panoramax (or Mapillary, with
// its token) by the server so any token stays here. Same-origin, so the WebGL viewer can use it as a texture.
app.MapGet("/admin/api/overwatch/streetview/{panoramaId}", async (
    string panoramaId,
    GwsBusinessSuite.Application.CameraIntel.StreetLevelImageryService streetView,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (!GwsBusinessSuite.Application.CameraIntel.StreetLevelImageryService.IsPanoramaId(panoramaId)) return Results.NotFound();
    var image = await streetView.GetPanoramaImageAsync(panoramaId, cancellationToken);
    if (image is not { } found) return Results.NotFound();
    context.Response.Headers.CacheControl = "private, max-age=86400";
    return Results.File(found.Content, found.ContentType);
}).RequireAuthorization("IntelligenceAccess");

// Overwatch live flow: TomTom's traffic tiles, fetched by the server so the key stays here, and
// shared for 2 minutes. A tile TomTom can't give (or once today's allowance is spent) comes back
// transparent, so the globe simply shows no flow there.
app.MapGet("/admin/api/overwatch/traffic-flow/{z:int}/{x:int}/{y:int}", async (
    int z, int x, int y,
    GwsBusinessSuite.Application.RoadTraffic.TomTomTrafficService tomTom,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    var tile = await tomTom.GetFlowTileAsync(z, x, y, cancellationToken);
    context.Response.Headers.CacheControl = tile is null ? "no-store" : "private, max-age=120";
    return Results.File(tile ?? GwsBusinessSuite.Application.RoadTraffic.TomTomTrafficService.EmptyTile, "image/png");
}).RequireAuthorization("IntelligenceAccess");

app.MapGet("/admin/api/overwatch/timelapse/{cameraId}/{fileName}", async (
    string cameraId, string fileName, GwsBusinessSuite.Application.CameraIntel.CameraTimelapseStore store, CancellationToken cancellationToken) =>
{
    if (store.FramePath(cameraId, fileName) is not { } path) return Results.NotFound();
    var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
    var contentType = bytes switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        [0x47, 0x49, 0x46, 0x38, ..] => "image/gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
        _ => null
    };
    return contentType is null ? Results.NotFound() : Results.Bytes(bytes, contentType);
}).RequireAuthorization("IntelligenceAccess");

// ?w=640 serves a smaller copy (see MediaImageSizes) and browsers that accept WebP get WebP, so
// public pages can use srcset (MediaSrcset) without shipping full-size originals to phones.
// Revalidated with an ETag: a replaced image keeps its address, so it's cached for an hour, not forever.
app.MapGet("/media/{id:guid}", async (Guid id, int? w, HttpContext context, IMediaLibraryService mediaLibraryService) =>
{
    var acceptsWebp = context.Request.Headers.Accept.ToString().Contains("image/webp", StringComparison.OrdinalIgnoreCase);
    var image = await mediaLibraryService.GetImageAsync(id, w, acceptsWebp, context.RequestAborted);
    if (image is null) return Results.NotFound();
    context.Response.Headers.CacheControl = "public, max-age=3600";
    context.Response.Headers.Vary = "Accept";
    return Results.Bytes(image.Content, image.ContentType,
        lastModified: image.LastModified, entityTag: Microsoft.Net.Http.Headers.EntityTagHeaderValue.Parse(image.ETag));
}).AllowAnonymous().RequireRateLimiting("public-read");

// Falls back to the full-size asset when no thumbnail was generated (pre-thumbnailing
// uploads, or an original already small enough that a copy wasn't worth storing) - see
// MediaLibraryService.GetThumbnailContentAsync.
app.MapGet("/media/{id:guid}/thumb", async (Guid id, IMediaLibraryService mediaLibraryService) =>
{
    var content = await mediaLibraryService.GetThumbnailContentAsync(id);
    return content is null ? Results.NotFound() : Results.Bytes(content.Value.Content, content.Value.ContentType);
}).AllowAnonymous().RequireRateLimiting("public-read");

// Unlike /media/{id}, a ticket attachment is private (either side of the ticket's own
// contact) and unlike MediaAsset content is never validated as an image, so it's always
// served as a forced download (fileDownloadName below sets Content-Disposition: attachment)
// rather than inline - a malicious HTML/SVG upload can never render in a browser this way,
// regardless of its actual ContentType. AllowAnonymous because the caller may be authenticated
// under either the admin cookie scheme or the separate ClientPortalAccess scheme - the
// FallbackPolicy (AdminOnly) would reject a contact outright before this handler ever got to
// check ownership, so both cases are resolved manually below instead.
// Chat attachments: only participants of the message's conversation can download. Anything that
// isn't a plain raster image is served as a download (never rendered inline) so an uploaded
// HTML/SVG file can't run script on this origin.
app.MapGet("/admin/api/community/attachments/{id:guid}", async (Guid id, HttpContext context, GwsBusinessSuite.Application.Community.IChatService chat, CancellationToken cancellationToken) =>
{
    try
    {
        var file = await chat.GetAttachmentAsync(id, context.User.Identity?.Name ?? string.Empty, cancellationToken);
        if (file is null) return Results.NotFound();
        context.Response.Headers.CacheControl = "private, max-age=3600";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var inlineImage = file.ContentType is "image/png" or "image/jpeg" or "image/gif" or "image/webp";
        return inlineImage
            ? Results.File(file.Content, file.ContentType)
            : Results.File(file.Content, "application/octet-stream", file.FileName);
    }
    catch (UnauthorizedAccessException)
    {
        return Results.NotFound();
    }
}).RequireAuthorization("PortalAccess").RequireRateLimiting("public-read");

app.MapGet("/support/attachments/{id:guid}", async (
    Guid id, HttpContext httpContext, ISupportTicketService ticketService) =>
{
    var isAdmin = httpContext.User.IsInRole(AppRoles.Admin);
    Guid? requestingContactId = null;
    if (!isAdmin)
    {
        var portalAuth = await httpContext.AuthenticateAsync(ClientPortalAuthenticationDefaults.Scheme);
        var claim = portalAuth.Succeeded
            ? portalAuth.Principal?.FindFirst(ClientPortalAuthenticationDefaults.ContactIdClaim)?.Value
            : null;
        if (claim is not null && Guid.TryParse(claim, out var parsedContactId))
        {
            requestingContactId = parsedContactId;
        }
    }
    if (!isAdmin && requestingContactId is null)
    {
        return Results.Unauthorized();
    }

    var ownerContactId = await ticketService.GetAttachmentOwnerContactIdAsync(id);
    if (ownerContactId is null)
    {
        return Results.NotFound();
    }
    if (!isAdmin && ownerContactId != requestingContactId)
    {
        return Results.Forbid();
    }

    var content = await ticketService.GetAttachmentContentAsync(id);
    return content is null
        ? Results.NotFound()
        : Results.File(content.Value.Content, content.Value.ContentType, content.Value.FileName);
}).AllowAnonymous().RequireRateLimiting("public-read");

// Raw request body is one MediaRecorder chunk (see liveShow.js's upload queue), appended to
// the session's on-disk recording file in the order this endpoint receives them - the
// browser's own queue uploads strictly one chunk at a time (never starts the next until the
// current one settles), so there's no need to buffer/reorder here. `sequence` is that queue's
// position for the chunk, used only to detect (not correct) a gap - see
// LiveShowService.AppendRecordingChunkAsync.
app.MapPost("/admin/api/live-show/{sessionId:guid}/recording-chunk", async (
    Guid sessionId,
    int sequence,
    HttpRequest request,
    ILiveShowService liveShowService) =>
{
    await liveShowService.AppendRecordingChunkAsync(sessionId, request.Body, sequence);
    return Results.Ok();
}).RequireAuthorization("AdminOnly").RequireRateLimiting("live-show-chunk");

app.MapPost("/admin/api/live-show/{sessionId:guid}/finalize-recording", async (
    Guid sessionId,
    int durationSeconds,
    ILiveShowService liveShowService) =>
{
    await liveShowService.FinalizeRecordingAsync(sessionId, durationSeconds);
    return Results.Ok();
}).RequireAuthorization("AdminOnly").RequireRateLimiting("admin-mutation");

// enableRangeProcessing lets the <video> player seek/scrub instead of only playing linearly.
app.MapGet("/admin/api/live-show/recordings/{recordingId:guid}/file", async (
    Guid recordingId,
    ILiveShowService liveShowService) =>
{
    var filePath = await liveShowService.GetRecordingFilePathAsync(recordingId);
    return filePath is null
        ? Results.NotFound()
        : Results.File(filePath, "video/webm", enableRangeProcessing: true);
}).RequireAuthorization("AdminOnly");

// ── CMS Pages JSON API ────────────────────────────────────────────────────
// Used by the React frontend (apps/public-site) to fetch page content for
// dynamic routes. The React app reads the VITE_CMS_SITE_SLUG env var to know
// which site's pages to load, so Canvas becomes the single
// tool for managing what appears on grantwatson.dev.

app.MapGet("/api/cms/{siteSlug}/pages", async (
    string siteSlug,
    ICmsBuilderService cmsBuilderService) =>
{
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
    if (site is null) return Results.NotFound();

    var pages = (await cmsBuilderService.ListPagesAsync(site.Id))
        .Where(page => IsCmsPagePubliclyVisible(page, DateTimeOffset.UtcNow))
        .ToList();

    return Results.Ok(pages.Select(page => new
    {
        page.Slug,
        page.Title,
        MetaTitle = string.IsNullOrWhiteSpace(page.MetaTitle) ? page.Title : page.MetaTitle,
        page.MetaDescription,
        page.OgImageUrl
    }));
}).AllowAnonymous().RequireRateLimiting("public-read");

app.MapGet("/api/cms/{siteSlug}/pages/{pageSlug}", async (
    string siteSlug,
    string pageSlug,
    ICmsBuilderService cmsBuilderService) =>
{
    var site = await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
    if (site is null) return Results.NotFound();

    var page = await cmsBuilderService.GetPageBySlugAsync(site.Id, pageSlug);
    // Likely unused now that the React frontend is retired (AllowAnonymous JSON API), but
    // still shouldn't leak draft content if anything still calls it.
    if (page is null || !IsCmsPagePubliclyVisible(page, DateTimeOffset.UtcNow)) return Results.NotFound();

    // Parse blocks from JSON so the React app gets a proper array, not a raw
    // JSON string — it can iterate blocks directly without a second parse.
    var blocks = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
        string.IsNullOrWhiteSpace(page.BlocksJson) ? "[]" : page.BlocksJson);

    return Results.Ok(new
    {
        page.Slug,
        page.Title,
        MetaTitle = string.IsNullOrWhiteSpace(page.MetaTitle) ? page.Title : page.MetaTitle,
        page.MetaDescription,
        page.OgImageUrl,
        SiteCustomCss = site.CustomCss,
        PageCustomCss = page.CustomCss,
        Blocks = blocks
    });
}).AllowAnonymous().RequireRateLimiting("public-read");

// Public JSON API — hydrated from the Article table (SQLite is the source of truth).
app.MapGet("/api/blog", async (IDbContextFactory<ApplicationDbContext> dbFactory) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var nowUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var articles = await db.Articles
        .AsNoTracking()
        .Where(a => a.TrashedAt == null
            && a.Status == ArticleStatuses.Published
            && a.PublishedAtUnixSeconds != null
            && a.PublishedAtUnixSeconds <= nowUnixSeconds)
        .OrderByDescending(a => a.PublishedAtUnixSeconds)
        .ToListAsync();

    var result = articles
        .Select(a => new
        {
            a.Slug,
            a.Title,
            a.MetaDescription,
            a.PrimaryKeyword,
            a.EstimatedReadingTime,
            a.PublishedAt,
            HasHeroImage = a.HeroImageUrl != null || a.HeroImageDataUri != "",
            HeroImageUrl = a.HeroImageUrl != null
                ? a.HeroImageUrl
                : a.HeroImageDataUri != "" ? $"/og-image/{a.Slug}" : null
        })
        .ToList();

    return Results.Ok(result);
}).AllowAnonymous().RequireRateLimiting("public-read");

app.MapGet("/api/blog/{slug}", async (
    string slug,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    IAffiliateRotationService affiliateRotationService) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var a = await db.Articles
        .Include(x => x.AffiliatePlacements)
        .Where(x => x.Slug == slug && x.TrashedAt == null)
        .FirstOrDefaultAsync();

    if (a is null || !IsArticlePubliclyVisible(a, DateTimeOffset.UtcNow)) return Results.NotFound();

    var heroImageUrl = a.HeroImageUrl
        ?? (a.HeroImageDataUri != "" ? $"/og-image/{a.Slug}" : null);

    var rotatingPlacement = await affiliateRotationService.GetActivePlacementAsync(a.Id);
    var renderedMarkdown = ArticleMarkdownRenderer.Render(
        a.BodyMarkdown,
        a.AffiliatePlacements.OrderBy(p => p.SortOrder).ToList(),
        rotatingPlacement);

    return Results.Ok(new
    {
        a.Slug,
        a.Title,
        a.Topic,
        a.MetaDescription,
        ArticleMarkdown      = renderedMarkdown,
        a.EstimatedReadingTime,
        a.PrimaryKeyword,
        a.SecondaryKeywords,
        a.PublishedAt,
        a.Author,
        HasHeroImage         = heroImageUrl is not null,
        HeroImageUrl         = heroImageUrl,
        a.HeroImageAltText,
        a.HeroImageCaption
    });
}).AllowAnonymous().RequireRateLimiting("public-read");

// Admin: publish an approved SeoArticleDraft to the live blog as an Article.
app.MapPost("/admin/api/articles/publish-draft/{draftId:guid}", async (
    Guid draftId,
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IContentStudioService contentStudioService) =>
{
    if (await ValidateAntiforgeryAsync(httpContext, antiforgery) is { } rejection) return rejection;

    try
    {
        var published = await contentStudioService.PublishDraftToSiteAsync(new DraftPublishRequest
        {
            DraftId = draftId,
            PerformedBy = "content-studio-api"
        });

        return published is null
            ? Results.NotFound()
            : Results.Ok(new { slug = published.Slug });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization("ContentAccess").RequireRateLimiting("admin-mutation");

// Admin: issue a CSRF token for the mutation endpoints below. Callers must fetch this
// first and echo the returned token back via the X-CSRF-TOKEN header.
app.MapGet("/admin/api/antiforgery-token", (HttpContext httpContext, IAntiforgery antiforgery) =>
{
    var tokens = antiforgery.GetAndStoreTokens(httpContext);
    return Results.Ok(new { token = tokens.RequestToken });
}).RequireAuthorization("ContentAccess").RequireRateLimiting("public-read");

// Admin: list all articles (any status)
app.MapGet("/admin/api/articles", async (IDbContextFactory<ApplicationDbContext> dbFactory) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var rows = await db.Articles.ToListAsync();
    var articles = rows
        .OrderByDescending(a => a.UpdatedAt ?? a.CreatedAt)
        .Select(a => new
        {
            a.Id, a.Slug, a.Title, a.Status, a.Source, a.PublishedAt,
            UpdatedAt = a.UpdatedAt ?? a.CreatedAt
        })
        .ToList();
    return Results.Ok(articles);
}).RequireAuthorization("ContentAccess").RequireRateLimiting("public-read");

// Admin: get a single article for editing
app.MapGet("/admin/api/articles/{id:guid}", async (Guid id, IDbContextFactory<ApplicationDbContext> dbFactory) =>
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var article = await db.Articles.FindAsync(id);
    return article is null ? Results.NotFound() : Results.Ok(article);
}).RequireAuthorization("ContentAccess").RequireRateLimiting("public-read");

// Admin: create a new manual article draft
app.MapPost("/admin/api/articles", async (
    ArticleUpsertRequest req,
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICurrentUserAccessor currentUserAccessor) =>
{
    if (await ValidateAntiforgeryAsync(httpContext, antiforgery) is { } rejection) return rejection;

    var performedBy = await currentUserAccessor.GetCurrentUsernameAsync();
    await using var db = await dbFactory.CreateDbContextAsync();
    var article = new Article
    {
        Slug              = req.Slug,
        Title             = req.Title,
        Topic             = req.Topic,
        Author            = string.IsNullOrWhiteSpace(req.Author) ? "Grant Watson" : req.Author,
        PrimaryKeyword    = req.PrimaryKeyword,
        SecondaryKeywords = req.SecondaryKeywords,
        MetaDescription   = req.MetaDescription,
        EstimatedReadingTime = req.EstimatedReadingTime,
        HeroImageUrl      = string.IsNullOrWhiteSpace(req.HeroImageUrl) ? null : req.HeroImageUrl,
        HeroImageAltText  = req.HeroImageAltText,
        HeroImageCaption  = req.HeroImageCaption,
        BodyMarkdown      = req.BodyMarkdown,
        Status            = ArticleStatuses.Draft,
        Source            = ArticleSource.Manual,
        CreatedBy         = performedBy
    };
    db.Articles.Add(article);
    await db.SaveChangesAsync();
    return Results.Created($"/admin/api/articles/{article.Id}", new { article.Id, article.Slug });
}).RequireAuthorization("ContentAccess").RequireRateLimiting("admin-mutation");

// Admin: update an existing article
app.MapPut("/admin/api/articles/{id:guid}", async (
    Guid id,
    ArticleUpsertRequest req,
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICurrentUserAccessor currentUserAccessor) =>
{
    if (await ValidateAntiforgeryAsync(httpContext, antiforgery) is { } rejection) return rejection;

    var performedBy = await currentUserAccessor.GetCurrentUsernameAsync();
    await using var db = await dbFactory.CreateDbContextAsync();
    var article = await db.Articles.FindAsync(id);
    if (article is null) return Results.NotFound();

    article.Slug              = req.Slug;
    article.Title             = req.Title;
    article.Topic             = req.Topic;
    article.Author            = string.IsNullOrWhiteSpace(req.Author) ? "Grant Watson" : req.Author;
    article.PrimaryKeyword    = req.PrimaryKeyword;
    article.SecondaryKeywords = req.SecondaryKeywords;
    article.MetaDescription   = req.MetaDescription;
    article.EstimatedReadingTime = req.EstimatedReadingTime;
    article.HeroImageUrl      = string.IsNullOrWhiteSpace(req.HeroImageUrl) ? null : req.HeroImageUrl;
    article.HeroImageAltText  = req.HeroImageAltText;
    article.HeroImageCaption  = req.HeroImageCaption;
    article.BodyMarkdown      = req.BodyMarkdown;
    article.UpdatedBy         = performedBy;
    article.UpdatedAt         = DateTimeOffset.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(new { article.Id, article.Slug, article.Status });
}).RequireAuthorization("ContentAccess").RequireRateLimiting("admin-mutation");

// Admin: publish an article (sets Status=Published, stamps PublishedAt if not already set)
app.MapPost("/admin/api/articles/{id:guid}/publish", async (
    Guid id,
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICurrentUserAccessor currentUserAccessor) =>
{
    if (await ValidateAntiforgeryAsync(httpContext, antiforgery) is { } rejection) return rejection;

    var performedBy = await currentUserAccessor.GetCurrentUsernameAsync();
    await using var db = await dbFactory.CreateDbContextAsync();
    var article = await db.Articles.FindAsync(id);
    if (article is null) return Results.NotFound();

    article.Status      = ArticleStatuses.Published;
    article.PublishedAt ??= DateTimeOffset.UtcNow;
    article.UpdatedAt   = DateTimeOffset.UtcNow;
    article.UpdatedBy   = performedBy;
    await db.SaveChangesAsync();
    return Results.Ok(new { article.Id, article.Slug, article.Status, article.PublishedAt });
}).RequireAuthorization("ContentAccess").RequireRateLimiting("admin-mutation");

// Admin: unpublish an article (back to Draft)
app.MapPost("/admin/api/articles/{id:guid}/unpublish", async (
    Guid id,
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICurrentUserAccessor currentUserAccessor) =>
{
    if (await ValidateAntiforgeryAsync(httpContext, antiforgery) is { } rejection) return rejection;

    var performedBy = await currentUserAccessor.GetCurrentUsernameAsync();
    await using var db = await dbFactory.CreateDbContextAsync();
    var article = await db.Articles.FindAsync(id);
    if (article is null) return Results.NotFound();

    article.Status    = ArticleStatuses.Draft;
    article.UpdatedAt = DateTimeOffset.UtcNow;
    article.UpdatedBy = performedBy;
    await db.SaveChangesAsync();
    return Results.Ok(new { article.Id, article.Slug, article.Status });
}).RequireAuthorization("ContentAccess").RequireRateLimiting("admin-mutation");

// Admin: delete a draft article (published articles must be unpublished first)
app.MapDelete("/admin/api/articles/{id:guid}", async (
    Guid id,
    HttpContext httpContext,
    IAntiforgery antiforgery,
    IDbContextFactory<ApplicationDbContext> dbFactory) =>
{
    if (await ValidateAntiforgeryAsync(httpContext, antiforgery) is { } rejection) return rejection;

    await using var db = await dbFactory.CreateDbContextAsync();
    var article = await db.Articles.FindAsync(id);
    if (article is null) return Results.NotFound();
    if (article.Status == ArticleStatuses.Published)
        return Results.BadRequest(new { error = "Unpublish the article before deleting it." });

    db.Articles.Remove(article);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization("ContentAccess").RequireRateLimiting("admin-mutation");

app.MapStaticAssets().AllowAnonymous();
// See BlazorCircuitAuthorizationBypassHandler for why the shared /_blazor circuit endpoint needs
// special handling instead of a blanket .AllowAnonymous() here - that approach broke the normal
// early login redirect for every page.
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// "/" on the public host renders the Canvas "home" page; anywhere else (admin.gwsapp.net,
// localhost, direct IP) redirects to /admin as before. One endpoint, not two — see the note
// above the /{**pageSlug} route for why a second RequireHost-gated "/" registration breaks.
app.MapGet("/", (
    HttpContext httpContext,
    HttpRequest request,
    ICmsBuilderService cmsBuilderService,
    GlobalBlockResolver globalBlockResolver,
    IConfiguration configuration,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    IRelatedArticlesService relatedArticlesService) =>
    IsPublicHost(httpContext)
        ? RenderPublicCanvasPageAsync("home", request, request.Query["submitted"] == "1", cmsBuilderService, globalBlockResolver, configuration, dbFactory, relatedArticlesService)
        : Task.FromResult(Results.Redirect("/admin")))
    .AllowAnonymous().RequireRateLimiting("public-read")
    .CacheOutput(OutputCachePublicContentInvalidator.Tag);

app.Run();

// Fetches the configured Canvas site and returns its Primary + Footer nav menus plus its
// global design tokens (accent color + font pairing) — shared by every public-host handler
// that renders a full page shell, not just Canvas pages (blog list/post, 404), since all of
// them funnel through PublicSiteHtmlRenderer.Layout.
static async Task<PublicNavMenus> GetPublicNavMenusAsync(ICmsBuilderService cmsBuilderService, IConfiguration configuration, IServiceProvider? services = null)
{
    var site = await GetConfiguredCanvasSiteAsync(cmsBuilderService, configuration);
    var (headerHtml, footerHtml) = site is not null && services is not null
        ? await RenderSiteRegionsAsync(services, site)
        : (null, null);
    return new PublicNavMenus(
        PublicSiteHtmlRenderer.ParseNavItems(site?.NavMenuJson),
        PublicSiteHtmlRenderer.ParseFooterNavItems(site?.FooterNavMenuJson),
        site?.AccentColorHex,
        site?.FontPairingKey,
        site?.Name,
        site?.LogoUrl,
        site?.FaviconUrl,
        DesignTokenJson.ParseOrEmpty(site?.DesignTokensJson),
        headerHtml,
        footerHtml);
}

// The site's custom header/footer (Appearance > Header & Footer) as HTML, or null for a region
// that still uses the built-in one. Global blocks are resolved, the logo/menu placeholders are
// filled from the site, and any widget runtimes a region needs (e.g. an email signup) come along.
static async Task<(string? Header, string? Footer)> RenderSiteRegionsAsync(IServiceProvider services, CmsSite site)
{
    var regions = services.GetRequiredService<ICmsSiteRegionService>();
    var resolver = services.GetRequiredService<GlobalBlockResolver>();
    var (header, footer) = await regions.GetLiveLayoutsAsync(site.Id);
    var tokens = DesignTokenJson.ParseOrEmpty(site.DesignTokensJson);
    var primary = PublicSiteHtmlRenderer.ParseNavItems(site.NavMenuJson);
    var footerItems = PublicSiteHtmlRenderer.ParseFooterNavItems(site.FooterNavMenuJson);

    async Task<string?> RenderAsync(PageLayout? layout)
    {
        if (layout is null) return null;
        await resolver.ResolveAsync(site.Id, layout);
        var html = CmsBlockHtmlRenderer.Render(layout, site.Slug, string.Empty, tokens: tokens);
        html += CmsBlockHtmlRenderer.BuildRuntimeScriptTags(layout, html);
        return PublicSiteHtmlRenderer.FillSiteChrome(html, primary, footerItems, site.Name, site.LogoUrl);
    }

    return (await RenderAsync(header), await RenderAsync(footer));
}

// Renders a Canvas page (by full path, under the Canvas:SiteSlug-configured site) as a full
// grantwatson.dev document — shared by GET "/" (path "home") and GET "/{**pageSlug}".
// fullPath supports nested pages ("services/web-dev") via GetPageByFullPathAsync.
static async Task<IResult> RenderContactThankYouAsync(HttpContext context,
    ICmsBuilderService cms, IConfiguration configuration, string? siteSlug = null)
{
    var site = await GetConfiguredCanvasSiteAsync(cms, configuration);
    if (site is null || siteSlug is not null && !string.Equals(siteSlug, site.Slug, StringComparison.OrdinalIgnoreCase))
        return Results.NotFound();

    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    var homeUrl = siteSlug is null ? "/" : $"/cms/{Uri.EscapeDataString(site.Slug)}/home";
    var (thanksHeaderHtml, thanksFooterHtml) = await RenderSiteRegionsAsync(context.RequestServices, site);
    return Results.Content(PublicSiteHtmlRenderer.Layout(
        "Thank you for reaching out", "Your message has been received.", null,
        PublicSiteHtmlRenderer.ContactThankYouBody(homeUrl),
        PublicSiteHtmlRenderer.ParseNavItems(site.NavMenuJson),
        PublicSiteHtmlRenderer.ParseFooterNavItems(site.FooterNavMenuJson),
        site.AccentColorHex, site.FontPairingKey, siteName: site.Name,
        logoUrl: site.LogoUrl, faviconUrl: site.FaviconUrl,
        tokens: DesignTokenJson.ParseOrEmpty(site.DesignTokensJson),
        headerHtml: thanksHeaderHtml, footerHtml: thanksFooterHtml), "text/html");
}

static async Task<IResult> RenderPublicCanvasPageAsync(
    string fullPath,
    HttpRequest request,
    bool showSubmittedBanner,
    ICmsBuilderService cmsBuilderService,
    GlobalBlockResolver globalBlockResolver,
    IConfiguration configuration,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    IRelatedArticlesService relatedArticlesService,
    CmsSite? previewSite = null, CmsThemePreset? previewTheme = null, CmsPageTemplate? previewPageTemplate = null)
{
    var siteSlug = configuration["Canvas:SiteSlug"] ?? string.Empty;
    var site = previewSite ?? await GetConfiguredCanvasSiteAsync(cmsBuilderService, configuration);
    if (site is null)
    {
        return Results.Content(
            PublicSiteHtmlRenderer.Layout("404 — Not Found", string.Empty, null, PublicSiteHtmlRenderer.NotFoundBody("Page not found.", "/", "Back to Home")),
            "text/html", statusCode: StatusCodes.Status404NotFound);
    }

    siteSlug = site.Slug;
    var renderTokens = previewTheme?.Tokens ?? DesignTokenJson.ParseOrEmpty(site.DesignTokensJson);
    var navItems = PublicSiteHtmlRenderer.ParseNavItems(site.NavMenuJson);
    var footerNavItems = PublicSiteHtmlRenderer.ParseFooterNavItems(site.FooterNavMenuJson);
    var normalizedPath = fullPath.Trim('/');
    // Only the authenticated theme preview may include unpublished pages. A pre-built page
    // template preview renders an unsaved, in-memory page - nothing is read from or written to
    // the database for it.
    var page = previewPageTemplate is not null
        ? new CmsPage
        {
            SiteId = site.Id,
            Title = previewPageTemplate.DefaultTitle,
            Slug = previewPageTemplate.Key,
            BlocksJson = CmsBuilderJson.Serialize(previewPageTemplate.Build()),
            Status = CmsPageStatuses.Published
        }
        : await cmsBuilderService.GetPageByFullPathAsync(site.Id, normalizedPath, includeUnpublished: previewTheme is not null);
    var isReadOnlyPreview = previewTheme is not null || previewPageTemplate is not null;
    if (page is null)
    {
        // Inside the browsable theme preview, a link can lead somewhere that isn't a page-builder
        // page (the blog index, a post) - say so instead of a bare 404, and keep the previewed
        // theme and the preview's link handling so the visitor can click straight back.
        var notFoundBody = previewTheme is null
            ? PublicSiteHtmlRenderer.NotFoundBody("Page not found.", "/", "Back to Home")
            : PublicSiteHtmlRenderer.NotFoundBody(
                  "This page isn't built in the page editor (for example the blog or a post), so the preview can't show it. It will still use this theme once you apply it.",
                  "/", "Back to the preview's home page")
              + "<script src=\"/js/cms-theme-preview.js\"></script>";
        return Results.Content(
            PublicSiteHtmlRenderer.Layout(
                "404 — Not Found",
                string.Empty,
                null,
                notFoundBody,
                navItems,
                footerNavItems,
                site.AccentColorHex,
                site.FontPairingKey,
                siteName: site.Name,
                logoUrl: site.LogoUrl,
                faviconUrl: site.FaviconUrl,
                tokens: renderTokens),
            "text/html", statusCode: StatusCodes.Status404NotFound);
    }

    // Published translations: ?lang={code} shows one (same address), and every language gets
    // hreflang links and the language switcher. Not in the theme/template previews.
    PageLanguages? languages = null;
    if (!isReadOnlyPreview)
    {
        var localization = request.HttpContext.RequestServices.GetRequiredService<IContentLocalizationService>();
        var routePath = GetPublicCanvasRoutePath(page, normalizedPath);
        languages = PageLanguages.Create(
            CombineAbsoluteUrl(GetPublicBaseUrl(configuration, request), routePath), routePath,
            await localization.ListPublishedLanguagesAsync(ContentLocalizationContentTypes.CmsPage, page.Id, request.HttpContext.RequestAborted),
            request.Query["lang"].ToString());
        if (languages is { IsTranslated: true }
            && await localization.GetPublishedAsync(ContentLocalizationContentTypes.CmsPage, page.Id, languages.Current, request.HttpContext.RequestAborted) is { } localized)
        {
            page.Title = localized.Title;
            page.BlocksJson = localized.Body;
            page.MetaDescription = localized.MetaDescription ?? page.MetaDescription;
            // The SEO title is in the original language; the translated title stands in for it.
            page.MetaTitle = string.Empty;
        }
    }

    var layout = CmsBuilderJson.ParseLayout(page.BlocksJson);
    if (layout is not null)
    {
        await globalBlockResolver.ResolveAsync(site.Id, layout);
    }
    var articles = CmsBlockHtmlRenderer.LayoutContainsPostsGrid(layout)
        ? await LoadPublicArticleSummariesAsync(dbFactory)
        : [];
    var relatedPosts = CmsBlockHtmlRenderer.LayoutContainsRelatedPosts(layout)
        ? await LoadRelatedPostsByAnchorSlugAsync(layout, dbFactory, relatedArticlesService)
        : null;
    var bodyHtml = CmsBlockHtmlRenderer.Render(layout, siteSlug, fullPath, articles: articles, tokens: renderTokens, relatedPostsByAnchorSlug: relatedPosts, turnstileSiteKey: ContactFormProtection.SiteKeyFor(site, page, configuration));
    bodyHtml = PublicSiteHtmlRenderer.FillSiteChrome(bodyHtml, navItems, footerNavItems, site.Name, site.LogoUrl);
    if (showSubmittedBanner)
    {
        bodyHtml = PublicSiteHtmlRenderer.SubmittedModal() + bodyHtml;
    }

    var customCss = string.Join('\n', new[] { site.CustomCss, page.CustomCss }.Where(css => !string.IsNullOrWhiteSpace(css)));
    // PublicSiteHtmlRenderer.Layout() has no widget runtimes of its own - append the external
    // ones this page needs (inline scripts can't run under the CSP).
    bodyHtml += CmsBlockHtmlRenderer.BuildRuntimeScriptTags(layout, bodyHtml);
    if (isReadOnlyPreview)
        bodyHtml += "<script src=\"/js/cms-theme-preview.js\"></script>";
    var wrappedBody = string.IsNullOrWhiteSpace(customCss)
        ? bodyHtml
        : $"<style>{SanitizeInlineCss(customCss)}</style>{bodyHtml}";

    var pageTitle = string.IsNullOrWhiteSpace(page.MetaTitle) ? page.Title : page.MetaTitle;
    // A translation is its own page to search engines: it points at itself, not the original.
    var canonicalUrl = languages is { IsTranslated: true }
        ? languages.AbsoluteUrlFor(languages.Current)
        : ResolvePublicUrl(
            GetPublicBaseUrl(configuration, request),
            page.CanonicalUrl,
            GetPublicCanvasRoutePath(page, normalizedPath));
    var (regionHeaderHtml, regionFooterHtml) = await RenderSiteRegionsAsync(request.HttpContext.RequestServices, site);
    var html = PublicSiteHtmlRenderer.Layout(
        pageTitle,
        page.MetaDescription,
        page.OgImageUrl,
        wrappedBody,
        navItems,
        footerNavItems,
        site.AccentColorHex,
        site.FontPairingKey,
        canonicalUrl: canonicalUrl,
        siteName: site.Name,
        logoUrl: site.LogoUrl,
        faviconUrl: site.FaviconUrl, tokens: renderTokens,
        headerHtml: regionHeaderHtml, footerHtml: regionFooterHtml, languages: languages);
    return Results.Content(html, "text/html");
}

static async Task<CmsSite?> GetConfiguredCanvasSiteAsync(ICmsBuilderService cmsBuilderService, IConfiguration configuration)
{
    var siteSlug = configuration["Canvas:SiteSlug"] ?? string.Empty;
    return string.IsNullOrWhiteSpace(siteSlug)
        ? null
        : await cmsBuilderService.GetSiteBySlugAsync(siteSlug);
}

static string GetPublicBaseUrl(IConfiguration configuration, HttpRequest? request = null)
{
    var configured = configuration["Canvas:PublicBaseUrl"]?.Trim();
    if (!string.IsNullOrWhiteSpace(configured))
    {
        return configured.TrimEnd('/');
    }

    if (request is not null && request.Host.HasValue)
    {
        return $"{request.Scheme}://{request.Host.Value}".TrimEnd('/');
    }

    return string.Empty;
}

static string ResolvePublicUrl(string baseUrl, string? overrideUrl, string fallbackPath)
{
    if (!string.IsNullOrWhiteSpace(overrideUrl))
    {
        if (Uri.TryCreate(overrideUrl, UriKind.Absolute, out var absolute))
        {
            return absolute.AbsoluteUri;
        }

        return CombineAbsoluteUrl(baseUrl, overrideUrl);
    }

    return CombineAbsoluteUrl(baseUrl, fallbackPath);
}

static string CombineAbsoluteUrl(string baseUrl, string path)
{
    if (string.IsNullOrWhiteSpace(path) || path == "/")
    {
        return string.IsNullOrWhiteSpace(baseUrl) ? "/" : baseUrl;
    }

    if (string.IsNullOrWhiteSpace(baseUrl))
    {
        return path.StartsWith('/') ? path : $"/{path}";
    }

    return $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
}

static string GetPublicCanvasRoutePath(CmsPage page, string fullPath)
{
    var normalized = fullPath.Trim('/');
    if (page.ParentPageId is null
        && (string.Equals(page.Slug, "home", StringComparison.OrdinalIgnoreCase)
            || string.Equals(page.Slug, "index", StringComparison.OrdinalIgnoreCase)))
    {
        return "/";
    }

    return $"/{normalized}";
}

static bool IsCmsPagePubliclyVisible(CmsPage page, DateTimeOffset now) =>
    page.TrashedAt is null && PublicationWindows.IsVisible(page.Status, CmsPageStatuses.Published, page.PublishedAt, now);

static bool IsArticlePubliclyVisible(Article article, DateTimeOffset now) =>
    article.TrashedAt is null && PublicationWindows.IsVisible(article.Status, ArticleStatuses.Published, article.PublishedAt, now);

// Feeds the CMS builder's "posts-grid" widget (see CmsBlockHtmlRenderer.RenderPostsGrid) -
// a small, bounded, newest-first slice of published articles, computed once per request
// and reused by every posts-grid widget on the page regardless of each one's own "count".
static async Task<IReadOnlyList<PublicArticleSummary>> LoadPublicArticleSummariesAsync(
    IDbContextFactory<ApplicationDbContext> dbFactory, int take = 12)
{
    await using var db = await dbFactory.CreateDbContextAsync();
    var nowUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    return await db.Articles
        .AsNoTracking()
        .Where(a => a.TrashedAt == null
            && a.Status == ArticleStatuses.Published
            && a.PublishedAtUnixSeconds != null
            && a.PublishedAtUnixSeconds <= nowUnixSeconds)
        .OrderByDescending(a => a.PublishedAtUnixSeconds)
        .Take(take)
        .Select(a => new PublicArticleSummary(
            a.Slug,
            a.Title,
            a.MetaDescription,
            a.HeroImageUrl ?? (a.HeroImageDataUri != "" ? $"/og-image/{a.Slug}" : null),
            a.PublishedAt))
        .ToListAsync();
}

// Feeds the CMS builder's "related-posts" widget (see CmsBlockHtmlRenderer.RenderRelatedPosts).
// A page can carry more than one related-posts block pointed at different anchor articles (e.g.
// a landing page built around two different cornerstone pieces), so this resolves every distinct
// anchor slug on the page - one query per anchor, not one global query like posts-grid, since
// each anchor's own scored recommendations are genuinely different.
static async Task<IReadOnlyDictionary<string, IReadOnlyList<RelatedArticleView>>> LoadRelatedPostsByAnchorSlugAsync(
    PageLayout? layout, IDbContextFactory<ApplicationDbContext> dbFactory, IRelatedArticlesService relatedArticlesService)
{
    var anchorSlugs = CmsBlockHtmlRenderer.GetRelatedPostsAnchorSlugs(layout);
    var result = new Dictionary<string, IReadOnlyList<RelatedArticleView>>(StringComparer.OrdinalIgnoreCase);
    if (anchorSlugs.Count == 0) return result;

    await using var db = await dbFactory.CreateDbContextAsync();
    foreach (var slug in anchorSlugs)
    {
        var article = await db.Articles.AsNoTracking().FirstOrDefaultAsync(a => a.Slug == slug && a.TrashedAt == null);
        if (article is null) continue;
        // Always fetch the widget's own maximum possible count (6), not the service's own
        // default of 3 - more than one related-posts block on a page can point at the same
        // anchor with different "count" props, and RenderRelatedPosts slices this shared,
        // per-anchor list down to each individual widget's own configured count.
        result[slug] = await relatedArticlesService.GetRelatedArticlesAsync(article, take: 6);
    }
    return result;
}

static CommentView? FindCommentById(IEnumerable<CommentView> comments, Guid commentId)
{
    foreach (var comment in comments)
    {
        if (comment.Id == commentId)
        {
            return comment;
        }

        var reply = FindCommentById(comment.Replies, commentId);
        if (reply is not null)
        {
            return reply;
        }
    }

    return null;
}

// CSS isn't HTML-encoded before going into a <style> tag (encoding it would break the
// CSS), so the only injection vector worth closing is a literal "</style" that would let
// the custom CSS escape into raw HTML/script. This isn't a general HTML sanitizer.
static string SanitizeInlineCss(string css) =>
    css.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);

// Article.Tags is a comma-separated free-form string (same convention as SecondaryKeywords /
// WatchedTopic.Keywords) - parsed on read rather than normalized into a join table.
static List<string> ParseTags(string tags) =>
    tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

// A misconfigured deploy that ships a blank/trivial AdminAuth:Password previously seeded
// it without any complaint — the admin login would then be guessable on day one. This is
// a floor (length + a denylist of obviously common values), not full entropy scoring.
static bool IsWeakSeedPassword(string password, string username, out string reason) =>
    GwsBusinessSuite.Application.Users.PasswordPolicy.IsWeak(password, username, out reason);

static async Task EnsureGrantWatsonHomepageAsync(ApplicationDbContext dbContext, IConfiguration configuration, ILogger logger)
{
    var siteName = configuration["Canvas:SiteName"] ?? "grantwatson.dev";
    var site = await dbContext.CmsSites.FirstOrDefaultAsync(s => s.Slug == GrantWatsonHomepageTemplate.SiteSlug);
    if (site is null)
    {
        site = new CmsSite
        {
            Name = siteName,
            Slug = GrantWatsonHomepageTemplate.SiteSlug,
            Theme = "Default",
            AccentColorHex = "#4f72a8",
            FontPairingKey = CmsFontPairings.Elegant,
            CreatedBy = "system"
        };
        dbContext.CmsSites.Add(site);
        await dbContext.SaveChangesAsync();
        logger.LogInformation("Created the default public CMS site for {SiteSlug}.", GrantWatsonHomepageTemplate.SiteSlug);
    }

    var homePage = await dbContext.CmsPages
        .FirstOrDefaultAsync(page => page.SiteId == site.Id && page.ParentPageId == null && page.Slug == "home");

    if (homePage is not null)
    {
        // One-time cleanup: the recent-posts block used to carry its script inline, where the
        // CSP blocked it; the served home-blog-grid runtime replaces it.
        var cleaned = false;
        if (GrantWatsonHomepageTemplate.TryRemoveLegacyInlineScript(homePage.BlocksJson, out var liveJson))
        {
            homePage.BlocksJson = liveJson;
            cleaned = true;
        }
        if (GrantWatsonHomepageTemplate.TryRemoveLegacyInlineScript(homePage.DraftBlocksJson, out var draftJson))
        {
            homePage.DraftBlocksJson = draftJson;
            cleaned = true;
        }
        if (cleaned)
        {
            await dbContext.SaveChangesAsync();
            logger.LogInformation("Removed the CSP-blocked inline recent-posts script from the {SiteSlug} home page.", GrantWatsonHomepageTemplate.SiteSlug);
        }
    }

    if (!GrantWatsonHomepageTemplate.ShouldApplyTemplate(homePage))
    {
        return;
    }

    var now = DateTimeOffset.UtcNow;
    var blocksJson = GrantWatsonHomepageTemplate.CreateBlocksJson();

    if (homePage is null)
    {
        homePage = new CmsPage
        {
            SiteId = site.Id,
            Title = "Home",
            Slug = "home",
            BlocksJson = blocksJson,
            MetaTitle = GrantWatsonHomepageTemplate.MetaTitle,
            MetaDescription = GrantWatsonHomepageTemplate.MetaDescription,
            Status = CmsPageStatuses.Published,
            PublishedAt = now,
            CreatedAt = now,
            CreatedBy = "system",
            UpdatedAt = now,
            UpdatedBy = "system"
        };
        dbContext.CmsPages.Add(homePage);
        logger.LogInformation("Created the public home page for {SiteSlug}.", GrantWatsonHomepageTemplate.SiteSlug);
    }
    else
    {
        homePage.Title = "Home";
        homePage.Slug = "home";
        homePage.ParentPageId = null;
        homePage.BlocksJson = blocksJson;
        homePage.MetaTitle = GrantWatsonHomepageTemplate.MetaTitle;
        homePage.MetaDescription = GrantWatsonHomepageTemplate.MetaDescription;
        homePage.Status = CmsPageStatuses.Published;
        homePage.PublishedAt ??= now;
        homePage.TrashedAt = null;
        homePage.UpdatedAt = now;
        homePage.UpdatedBy = "system";
        logger.LogInformation("Updated the legacy public home page for {SiteSlug}.", GrantWatsonHomepageTemplate.SiteSlug);
    }

    await dbContext.SaveChangesAsync();
}

// Seeds the Portfolio page once. Unlike EnsureGrantWatsonHomepageAsync (which re-applies its
// template on every restart until real content replaces a detected "still legacy" state), this
// only ever creates the page if the slug doesn't exist yet - it's a genuine one-time seed, not
// a reapply-until-customized migration, since a portfolio is exactly the kind of content meant
// to be hand-curated afterward (reordered, reworded, added to) without a restart discarding it.
static async Task EnsurePortfolioPageAsync(ApplicationDbContext dbContext, ILogger logger)
{
    var site = await dbContext.CmsSites.FirstOrDefaultAsync(s => s.Slug == GrantWatsonHomepageTemplate.SiteSlug);
    if (site is null)
    {
        // The homepage seed step (run immediately before this one) creates the site; if that
        // step didn't run or failed, there's nothing to attach a Portfolio page to yet - the
        // next restart retries both steps.
        return;
    }

    var existing = await dbContext.CmsPages
        .FirstOrDefaultAsync(page => page.SiteId == site.Id && page.ParentPageId == null && page.Slug == GrantWatsonPortfolioPageTemplate.Slug);
    if (existing is not null)
    {
        return;
    }

    var now = DateTimeOffset.UtcNow;
    var page = new CmsPage
    {
        SiteId = site.Id,
        Title = "Portfolio",
        Slug = GrantWatsonPortfolioPageTemplate.Slug,
        BlocksJson = GrantWatsonPortfolioPageTemplate.CreateBlocksJson(),
        MetaTitle = GrantWatsonPortfolioPageTemplate.MetaTitle,
        MetaDescription = GrantWatsonPortfolioPageTemplate.MetaDescription,
        Status = CmsPageStatuses.Published,
        PublishedAt = now,
        CreatedAt = now,
        CreatedBy = "system",
        UpdatedAt = now,
        UpdatedBy = "system"
    };
    dbContext.CmsPages.Add(page);
    await dbContext.SaveChangesAsync();
    logger.LogInformation("Created the Portfolio page for {SiteSlug}.", GrantWatsonHomepageTemplate.SiteSlug);
}

// Seeds the primary nav menu once, and ONLY if it's still genuinely unset ("[]"/blank) - never
// overwrites real curated content, whether that was set by hand via /admin/appearance/menus or
// by an earlier run of this same step. PublicSiteHtmlRenderer.DefaultNavItems is the fallback
// used while NavMenuJson is empty (About/Blog/Contact, no Home/My CV/Portfolio) - this replaces
// that fallback with a real, explicit, permanently-editable menu the first time it's missing.
static async Task EnsurePrimaryNavMenuAsync(ApplicationDbContext dbContext, ILogger logger)
{
    var site = await dbContext.CmsSites.FirstOrDefaultAsync(s => s.Slug == GrantWatsonHomepageTemplate.SiteSlug);
    if (site is null)
    {
        return;
    }

    if (!string.IsNullOrWhiteSpace(site.NavMenuJson) && site.NavMenuJson != "[]")
    {
        return;
    }

    var navItems = new List<NavMenuItem>
    {
        new(Guid.NewGuid().ToString("N")[..8], "Home", "/", false),
        new(Guid.NewGuid().ToString("N")[..8], "About", "/about", false),
        new(Guid.NewGuid().ToString("N")[..8], "My CV", "/about#resume", false),
        new(Guid.NewGuid().ToString("N")[..8], "Portfolio", "/" + GrantWatsonPortfolioPageTemplate.Slug, false),
        new(Guid.NewGuid().ToString("N")[..8], "Blog", "/blog", false),
        new(Guid.NewGuid().ToString("N")[..8], "Contact", "/contact", false)
    };
    site.NavMenuJson = JsonSerializer.Serialize(navItems, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    site.UpdatedAt = DateTimeOffset.UtcNow;
    site.UpdatedBy = "system";
    await dbContext.SaveChangesAsync();
    logger.LogInformation("Seeded the primary nav menu for {SiteSlug}.", GrantWatsonHomepageTemplate.SiteSlug);
}

// One-time content migration: the "contact" page's original form widget only had
// name/email/message. Replaces it with the fuller intake form (idempotent - checks for the
// "hasBusiness" field as the marker that this has already run) so a submission actually
// carries what's needed to follow up: who they are, whether there's a business behind the
// inquiry, contact details, how they'd like to be reached, and what they want to discuss.
static async Task EnsureGrantWatsonContactFormFieldsAsync(ApplicationDbContext dbContext, ILogger logger)
{
    var site = await dbContext.CmsSites.FirstOrDefaultAsync(s => s.Slug == GrantWatsonHomepageTemplate.SiteSlug);
    if (site is null) return;

    var page = await dbContext.CmsPages
        .FirstOrDefaultAsync(p => p.SiteId == site.Id && p.ParentPageId == null && p.Slug == "contact");
    if (page is null) return;

    var layout = CmsBuilderJson.ParseLayout(page.BlocksJson);
    if (layout is null) return;

    var formWidget = layout.Sections.SelectMany(s => s.Columns).SelectMany(c => c.Widgets)
        .FirstOrDefault(w => w.WidgetType == "form");
    if (formWidget is null || formWidget.Props.GetValueOrDefault("fieldsJson", "").Contains("hasBusiness"))
    {
        return;
    }

    var fields = new[]
    {
        new { key = "fullName", label = "Full Name", type = "text", required = true, optionsJson = "" },
        new { key = "hasBusiness", label = "Do you have a business?", type = "select", required = true, optionsJson = JsonSerializer.Serialize(new[] { "Yes", "No" }) },
        new { key = "businessName", label = "Business Name (if applicable)", type = "text", required = false, optionsJson = "" },
        new { key = "phone", label = "Phone Number", type = "tel", required = true, optionsJson = "" },
        new { key = "email", label = "Email Address", type = "email", required = true, optionsJson = "" },
        new { key = "followUpMethod", label = "Preferred Follow-Up Method", type = "select", required = true, optionsJson = JsonSerializer.Serialize(new[] { "Email", "Text", "Phone Call" }) },
        new { key = "preferredTimes", label = "Best Time(s) to Discuss", type = "text", required = false, optionsJson = "" },
        new { key = "projectDetails", label = "Tell me about your project, idea, or question", type = "textarea", required = true, optionsJson = "" }
    };
    formWidget.Props["fieldsJson"] = JsonSerializer.Serialize(fields);
    formWidget.Props["submitLabel"] = "Send Message";

    page.BlocksJson = CmsBuilderJson.Serialize(layout);
    page.UpdatedAt = DateTimeOffset.UtcNow;
    page.UpdatedBy = "system";
    await dbContext.SaveChangesAsync();
    logger.LogInformation("Updated the contact form fields for {SiteSlug}.", GrantWatsonHomepageTemplate.SiteSlug);
}

// General data-hygiene fix, not grantwatson.dev-specific: PublicationWindows.IsVisible (see
// CoreEntities.cs) requires BOTH Status == Published AND a non-null PublishedAt in the past -
// a page whose Status is Published but PublishedAt is null (however that happened - a row
// inserted outside the normal SavePageAsync "publish" flow, e.g. a manual DB edit or an early
// import) is invisible to every real visitor and to GetPageByFullPathAsync's own
// includeUnpublished:false callers, yet looks completely normal ("Published") in the page
// list. Found this while verifying the contact-form work: grantwatson.dev/contact had exactly
// this problem and was returning 404 to real visitors, unrelated to anything about its form
// widget. Backfills PublishedAt from CreatedAt (the closest available approximation of when it
// actually went live) so the page becomes reachable; never touches a page that already has a
// PublishedAt or isn't marked Published.
static async Task EnsurePublishedPagesHavePublishedAtAsync(ApplicationDbContext dbContext, ILogger logger)
{
    var affected = await dbContext.CmsPages
        .Where(page => page.Status == CmsPageStatuses.Published && page.PublishedAt == null)
        .ToListAsync();
    if (affected.Count == 0) return;

    foreach (var page in affected)
    {
        page.PublishedAt = page.CreatedAt;
    }
    await dbContext.SaveChangesAsync();
    logger.LogWarning(
        "Backfilled PublishedAt for {Count} page(s) that were marked Published but unreachable by visitors: {Slugs}.",
        affected.Count, string.Join(", ", affected.Select(p => p.Slug)));
}

// One-time backfill, only if genuinely unset - never overwrites a value set by hand through
// /admin/appearance/customize (once that field exists there) or by an earlier run of this step.
static async Task EnsureGrantWatsonFormNotificationEmailAsync(ApplicationDbContext dbContext, ILogger logger)
{
    var site = await dbContext.CmsSites.FirstOrDefaultAsync(s => s.Slug == GrantWatsonHomepageTemplate.SiteSlug);
    if (site is null || !string.IsNullOrWhiteSpace(site.FormNotificationEmail))
    {
        return;
    }

    site.FormNotificationEmail = "grant@gwsapp.net";
    site.UpdatedAt = DateTimeOffset.UtcNow;
    site.UpdatedBy = "system";
    await dbContext.SaveChangesAsync();
    logger.LogInformation("Set the form submission notification email for {SiteSlug}.", GrantWatsonHomepageTemplate.SiteSlug);
}

// One-time content migration: folds the resume/CV content into the "about" Canvas page
// (see GrantWatsonAboutPageResumeSection) instead of it living on its own /resume page,
// and repoints the homepage's "See my Resumè" button at the new #resume anchor. Only
// touches what it's explicitly checking for — never re-applies the whole about-page
// layout — so any other edits made through the admin CMS builder UI are left alone.
static async Task EnsureAboutPageResumeSectionAsync(ApplicationDbContext dbContext, ILogger logger)
{
    var site = await dbContext.CmsSites.FirstOrDefaultAsync(s => s.Slug == GrantWatsonHomepageTemplate.SiteSlug);
    if (site is null)
    {
        return;
    }

    var now = DateTimeOffset.UtcNow;

    var homePage = await dbContext.CmsPages
        .FirstOrDefaultAsync(page => page.SiteId == site.Id && page.ParentPageId == null && page.Slug == "home");
    var homeLayout = homePage is null ? null : CmsBuilderJson.ParseLayout(homePage.BlocksJson);
    var resumeButton = homeLayout?.Sections
        .SelectMany(section => section.Columns)
        .SelectMany(column => column.Widgets)
        .FirstOrDefault(widget =>
            widget.WidgetType == "button"
            && widget.Props.TryGetValue("href", out var href)
            && (href == "/resume" || href == "/about#resume"));
    if (resumeButton is not null && homePage is not null)
    {
        var hrefNeedsFix = resumeButton.Props["href"] != "/about#resume";
        var opensInNewTab = resumeButton.Props.TryGetValue("openInNewTab", out var openInNewTab) && openInNewTab == "true";
        if (hrefNeedsFix || opensInNewTab)
        {
            resumeButton.Props["href"] = "/about#resume";
            // It's now an in-page anchor, not a separate page, so it shouldn't pop a new tab.
            resumeButton.Props["openInNewTab"] = "false";
            homePage.BlocksJson = CmsBuilderJson.Serialize(homeLayout!);
            homePage.UpdatedAt = now;
            homePage.UpdatedBy = "system";
            logger.LogInformation("Repointed the homepage's resume button at /about#resume (same tab).");
        }
    }

    var aboutPage = await dbContext.CmsPages
        .FirstOrDefaultAsync(page => page.SiteId == site.Id && page.Slug == "about");
    if (aboutPage is not null)
    {
        var aboutLayout = CmsBuilderJson.ParseLayout(aboutPage.BlocksJson);
        if (!GrantWatsonAboutPageResumeSection.HasResumeSection(aboutLayout))
        {
            aboutLayout ??= new PageLayout();
            aboutLayout.Sections.Add(GrantWatsonAboutPageResumeSection.Build());
            aboutPage.BlocksJson = CmsBuilderJson.Serialize(aboutLayout);
            aboutPage.UpdatedAt = now;
            aboutPage.UpdatedBy = "system";
            logger.LogInformation("Added the resume section to the public about page.");
        }
    }

    await dbContext.SaveChangesAsync();
}

// One-time content migration: the Wiki moved from a single Markdown-string page body
// (WikiPage.Markdown) to structured blocks (WikiPage.BlocksJson) as part of the block
// editor rebuild. Any page whose BlocksJson is still the empty-array default but whose old
// Markdown column has content gets that content wrapped into a single legacy "markdown"
// block (rendered through the existing Markdig pipeline unchanged) so nothing is lost -
// idempotent, since a page that already has blocks is left alone on every subsequent run.
// Model-advisor role prompt shared between a brand-new seed and an in-place upgrade of an
// already-seeded workflow, so the two paths can't drift apart.
const string SentinelLearningAdvisorRole =
    "Review the request as a senior Microsoft .NET, C#, Blazor, security, testing, and software architecture specialist. Correct invalid APIs or assumptions.";

static string SentinelLearningAdvisorParametersJson() => JsonSerializer.Serialize(new
{
    role = SentinelLearningAdvisorRole,
    promptPath = "prompt",
    excludeModel = "sentinelgpt",
    maxModels = 3
});

static async Task EnsureSentinelLearningWorkflowAsync(IServiceProvider services, ILogger logger)
{
    const string workflowName = "SentinelGPT Teacher Panel";
    var workflows = services.GetRequiredService<IAutomationWorkflowService>();
    var existing = (await workflows.ListAsync()).FirstOrDefault(item => item.Name.Equals(workflowName, StringComparison.OrdinalIgnoreCase));
    if (existing is not null)
    {
        // The workflow was already seeded by an earlier version of this app that hardcoded two
        // specific models (Qwen/DeepSeek) behind a manual-only trigger. Bring it up to today's
        // shape - dynamic model discovery plus an automatic chat-prompt trigger - in place,
        // rather than leaving every already-deployed instance stuck on the old graph forever.
        await UpgradeSentinelLearningWorkflowToDynamicAdvisorAsync(workflows, existing.Id, logger);
        return;
    }

    var workflow = await workflows.CreateAsync(
        workflowName,
        "Every installed Ollama model (besides SentinelGPT itself) reviews the request, SentinelGPT synthesizes their advice, and only a human-approved result becomes reusable SentinelGPT memory. Fires automatically in the background whenever a chat prompt is submitted, or on demand via Run workflow.");
    await workflows.UpdateMetadataAsync(
        workflow.Id,
        workflowName,
        workflow.Description,
        "sentinelgpt,ai,teacher-panel,supervised-learning");
    var manualTrigger = workflow.Nodes.Single(node => node.TypeKey == "core.manualTrigger");
    var chatTrigger = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "SentinelGPT prompt submitted",
        TypeKey = "sentinel.chatPromptSubmittedTrigger",
        PositionX = 80,
        PositionY = 280,
        ParametersJson = "{}"
    });
    var advisor = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "All installed models review",
        TypeKey = "ai.allInstalledModelsAdvisor",
        PositionX = 380,
        PositionY = 180,
        TimeoutMs = 900_000,
        ParametersJson = SentinelLearningAdvisorParametersJson()
    });
    var synthesize = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "SentinelGPT final synthesis",
        TypeKey = "ai.sentinelSynthesize",
        PositionX = 650,
        PositionY = 180,
        TimeoutMs = 300_000,
        ParametersJson = "{\"model\":\"sentinelgpt\",\"promptPath\":\"prompt\",\"answerField\":\"sentinelAnswer\"}"
    });
    var approval = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "Approve as learning memory",
        TypeKey = "core.approval",
        PositionX = 900,
        PositionY = 180,
        ParametersJson = "{\"message\":\"Review the SentinelGPT synthesis in the execution output. Save it as reusable learning memory?\",\"timeoutHours\":0}"
    });
    var save = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "Save approved lesson",
        TypeKey = "ai.saveApprovedLesson",
        PositionX = 1160,
        PositionY = 100,
        ParametersJson = "{\"promptPath\":\"prompt\",\"answerPath\":\"sentinelAnswer\"}"
    });
    var reject = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "Discard rejected lesson",
        TypeKey = "core.noOp",
        PositionX = 1160,
        PositionY = 280,
        ParametersJson = "{}"
    });

    await workflows.AddConnectionAsync(workflow.Id, manualTrigger.Id, "main", advisor.Id);
    await workflows.AddConnectionAsync(workflow.Id, chatTrigger.Id, "main", advisor.Id);
    await workflows.AddConnectionAsync(workflow.Id, advisor.Id, "main", synthesize.Id);
    await workflows.AddConnectionAsync(workflow.Id, synthesize.Id, "main", approval.Id);
    await workflows.AddConnectionAsync(workflow.Id, approval.Id, "approved", save.Id);
    await workflows.AddConnectionAsync(workflow.Id, approval.Id, "rejected", reject.Id);
    await workflows.PublishAsync(workflow.Id, "Initial supervised teacher-panel workflow with dynamic model discovery and an automatic chat-prompt trigger");
    await workflows.SetActiveAsync(workflow.Id, true);
    logger.LogInformation("Seeded the {WorkflowName} automation workflow.", workflowName);
}

// Mirrors every docs/*_USER_GUIDE.md onboarding guide into a real, browsable Sentinel page
// under a "User Guides" folder - re-applied on every boot (same "re-apply, don't seed once"
// convention as EnsureGrantWatsonHomepageAsync) so the in-app copy never drifts from its
// git-tracked source. A guide edited directly inside Sentinel would just be overwritten on
// the next deploy - the repository Markdown is the only real source of truth, same posture as
// AutomationHelp.razor's own doc comment on why it reads from disk instead of duplicating.
static async Task EnsureUserGuidesInSentinelAsync(IServiceProvider services, IHostEnvironment environment, ILogger logger)
{
    var wikiService = services.GetRequiredService<IWikiService>();
    var dbFactory = services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
    await using var dbContext = await dbFactory.CreateDbContextAsync();

    // Mirrors AutomationHelp.razor's own path resolution - ContentRootPath is
    // src/GwsBusinessSuite.Web, docs/ sits two levels up at the repo root.
    var docsDirectory = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "..", "..", "docs"));
    if (!Directory.Exists(docsDirectory))
    {
        logger.LogWarning("Skipping Sentinel user-guide sync: {DocsDirectory} was not found in this deployment.", docsDirectory);
        return;
    }

    var guides = new (string FileName, string Title, string Icon)[]
    {
        ("CONTENT_CREATION_USER_GUIDE.md", "Content Creation", "📝"),
        ("SITE_BUILDING_USER_GUIDE.md", "Site Building", "🏗️"),
        ("CRM_USER_GUIDE.md", "CRM & Relationships", "🤝"),
        ("SUPPORT_USER_GUIDE.md", "Support", "🛟"),
        ("MAIL_USER_GUIDE.md", "Mail", "✉️"),
        ("COMMUNITY_USER_GUIDE.md", "Community", "🧑‍🤝‍🧑"),
        ("SENTINEL_USER_GUIDE.md", "Sentinel & SentinelGPT", "📚"),
        ("INTELLIGENCE_USER_GUIDE.md", "Intelligence & BI", "🛰️"),
        ("OVERWATCH_USER_GUIDE.md", "Overwatch", "🌍"),
        ("THREAT_INTELLIGENCE_USER_GUIDE.md", "Threat Intelligence", "🛡️"),
        ("AUTOMATION_USER_GUIDE.md", "Workflow Automation", "🔀"),
        ("AFFILIATE_OPERATIONS_USER_GUIDE.md", "Affiliate Operations", "🔗"),
        ("PLATFORM_OPERATIONS_USER_GUIDE.md", "Platform Operations", "🛠️"),
        ("CLIENT_PORTAL_USER_GUIDE.md", "Client Portal & Public Site", "🌐"),
    };

    const string folderSystemKey = "user-guides-folder";
    var folderEntity = await dbContext.WikiPages.FirstOrDefaultAsync(page => page.SystemKey == folderSystemKey);
    if (folderEntity is null)
    {
        var createdFolder = await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            Title = "User Guides",
            Icon = "📖",
            BlocksJson = "[]"
        }, "system", createRevisionCheckpoint: false);
        folderEntity = await dbContext.WikiPages.FirstAsync(page => page.Id == createdFolder.Id);
        folderEntity.SystemKey = folderSystemKey;
        await dbContext.SaveChangesAsync();
    }
    else if (folderEntity.TrashedAt is not null)
    {
        await wikiService.RestorePageAsync(folderEntity.Id, "system");
        folderEntity.TrashedAt = null;
    }

    // First pass: ensure every guide has a real page id before rewriting any cross-guide
    // links, so a link from one guide to another always resolves even on the very first boot.
    var pageIdsByFileName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
    foreach (var guide in guides)
    {
        var systemKey = $"user-guide:{guide.FileName}";
        var existing = await dbContext.WikiPages.FirstOrDefaultAsync(page => page.SystemKey == systemKey);
        if (existing is null)
        {
            var created = await wikiService.SavePageAsync(new WikiPageEditorModel
            {
                Title = guide.Title,
                Icon = guide.Icon,
                ParentWikiPageId = folderEntity.Id,
                BlocksJson = "[]"
            }, "system", createRevisionCheckpoint: false);
            var entity = await dbContext.WikiPages.FirstAsync(page => page.Id == created.Id);
            entity.SystemKey = systemKey;
            await dbContext.SaveChangesAsync();
            pageIdsByFileName[guide.FileName] = entity.Id;
        }
        else
        {
            if (existing.TrashedAt is not null)
            {
                await wikiService.RestorePageAsync(existing.Id, "system");
            }
            pageIdsByFileName[guide.FileName] = existing.Id;
        }
    }

    // Second pass: read each guide's current Markdown, rewrite its relative cross-guide links
    // into real Sentinel wikilinks now that every target id is known, parse, and save.
    foreach (var guide in guides)
    {
        var filePath = Path.Combine(docsDirectory, guide.FileName);
        if (!File.Exists(filePath))
        {
            logger.LogWarning("Skipping Sentinel sync for {FileName}: file not found.", guide.FileName);
            continue;
        }

        var markdown = RewriteGuideCrossLinks(await File.ReadAllTextAsync(filePath), pageIdsByFileName);
        var blocks = NotionMarkdownBlockParser.Parse(markdown, guide.Title);

        var systemKey = $"user-guide:{guide.FileName}";
        var pageEntity = await dbContext.WikiPages.FirstAsync(page => page.SystemKey == systemKey);
        await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            WikiPageId = pageEntity.Id,
            ExpectedContentVersion = pageEntity.ContentVersion,
            Title = guide.Title,
            Icon = guide.Icon,
            ParentWikiPageId = folderEntity.Id,
            BlocksJson = WikiBlockJson.Serialize(blocks)
        }, "system", createRevisionCheckpoint: false);
    }

    // Rebuild the folder's own index body as a visual linked-page index of every guide.
    // The folder can be renamed in the UI (its SystemKey remains stable), so this also keeps
    // a user-named "GWS Documentations and Tutorials" landing page complete on every boot.
    var indexBlocks = new List<WikiBlock>
    {
        new(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0,
            [new WikiRichTextSpan(
                "The complete onboarding knowledge base for GWS Business Suite - kept in sync "
                + "automatically from the docs/ folder in the repository on every deploy. Edits "
                + "made directly on these pages will be overwritten on the next deploy - edit "
                + "the source Markdown in the repository instead.")],
            new Dictionary<string, string>())
    };
    indexBlocks.AddRange(guides.Select(guide => WikiBlockJson.CreatePageLink(
        pageIdsByFileName[guide.FileName],
        guide.Title,
        guide.Icon)));

    var freshFolderEntity = await dbContext.WikiPages.FirstAsync(page => page.Id == folderEntity.Id);
    await wikiService.SavePageAsync(new WikiPageEditorModel
    {
        WikiPageId = freshFolderEntity.Id,
        ExpectedContentVersion = freshFolderEntity.ContentVersion,
        Title = freshFolderEntity.Title,
        Icon = freshFolderEntity.Icon,
        BlocksJson = WikiBlockJson.Serialize(indexBlocks)
    }, "system", createRevisionCheckpoint: false);

    logger.LogInformation("Synced {Count} user guide(s) into Sentinel under the User Guides folder.", guides.Length);
}

// Seeds a real example Mind Maps document (github.com/MoienTajik/AspNetCore-Developer-Roadmap's
// 21 top-level topics, hand-transcribed with a curated subset of each topic's real resources -
// not the full nested resource tree, since a mind map is meant to stay a condensed overview
// rather than a link dump). Owned by the real configured admin username, not "system" -
// MindMapService.NormalizeOwner scopes every list/get call by owner, so a "system"-owned map
// would be permanently invisible to the one real admin account that can log in.
static async Task EnsureAspNetCoreRoadmapMindMapAsync(IServiceProvider services, IConfiguration configuration, ILogger logger)
{
    var seedUsername = configuration["AdminAuth:Username"]?.Trim();
    if (string.IsNullOrWhiteSpace(seedUsername))
    {
        logger.LogInformation("Skipping ASP.NET Core roadmap mind map seed: AdminAuth:Username is not configured.");
        return;
    }

    var mindMapService = services.GetRequiredService<IMindMapService>();
    const string title = "ASP.NET Core Developer Roadmap";
    var existing = await mindMapService.ListForOwnerAsync(seedUsername);
    if (existing.Any(item => item.Title == title))
    {
        return;
    }

    var id = await mindMapService.CreateAsync(seedUsername, title);
    var detail = await mindMapService.GetByIdAsync(seedUsername, id)
        ?? throw new InvalidOperationException("Mind map was not found immediately after being created.");
    await mindMapService.SaveTreeAsync(seedUsername, id, detail.Root with { Children = RoadmapTopics() });
    logger.LogInformation("Seeded the ASP.NET Core Developer Roadmap mind map for {Owner}.", seedUsername);
}

static List<MindMapNode> RoadmapTopics() =>
[
    RoadmapTopic("General Development Skills", "Git", "HTTP(S) protocol", "TLS / SSL", "AI / LLMs (ChatGPT, Claude, Copilot)"),
    RoadmapTopic("C#", "C# language", ".NET 10", ".NET CLI", "StyleCop rules"),
    RoadmapTopic("SQL Fundamentals", "Querying data with T-SQL"),
    RoadmapTopic("ASP.NET Core Basics", "MVC", "Minimal APIs", "Middlewares", "Authentication", "Authorization", "Razor Components"),
    RoadmapTopic("SOLID", "Single Responsibility", "Open-Closed", "Liskov Substitution", "Interface Segregation", "Dependency Inversion"),
    RoadmapTopic("ORM", "Entity Framework Core", "Dapper"),
    RoadmapTopic("Dependency Injection", "Microsoft.Extensions.DependencyInjection", "AutoFac", "Scrutor"),
    RoadmapTopic("Databases", "SQL Server / PostgreSQL / MySQL", "Elasticsearch", "Redis / MongoDB", "CosmosDB / DynamoDB"),
    RoadmapTopic("Caching", "Memory cache", "Distributed cache (Redis)", "Output caching"),
    RoadmapTopic("Log Frameworks", "Serilog", "NLog"),
    RoadmapTopic("API Clients & Communications", "REST", "gRPC", "GraphQL"),
    RoadmapTopic("Real-Time Communication", "SignalR", "WebSockets"),
    RoadmapTopic("Object Mapping", "Manual mapping", "Mapperly", "AutoMapper"),
    RoadmapTopic("Background Task Scheduler", "Native BackgroundService", "Hangfire", "Quartz", "Coravel"),
    RoadmapTopic("Testing", "Unit testing (xUnit)", "Integration testing", "E2E testing", "Performance testing"),
    RoadmapTopic("Microservices", "Message brokers (RabbitMQ, Kafka)", "API gateway (YARP)", "Containerization (Docker)", "Orchestration (Kubernetes)"),
    RoadmapTopic("Continuous Integration & Delivery", "GitHub Actions", "Azure Pipelines", "GitLab CI/CD"),
    RoadmapTopic("Design Patterns", "Creational", "Structural", "Behavioral"),
    RoadmapTopic("Monitoring / Logging / Tracing / Alerting", "Prometheus / Grafana", "OpenTelemetry", "Seq"),
    RoadmapTopic("Client-Side .NET", "Blazor", ".NET MAUI", "Razor"),
    RoadmapTopic("Good to Know", "MediatR", "FluentValidation", "Polly", "Scalar")
];

static MindMapNode RoadmapTopic(string title, params string[] children) =>
    new(Guid.NewGuid(), title, children.Select(child => new MindMapNode(Guid.NewGuid(), child, [])).ToList());

// Rewrites a relative link to another guide file (e.g. "[Support](SUPPORT_USER_GUIDE.md)")
// into a real Sentinel wikilink once that guide's page id is known, so cross-guide navigation
// works natively inside Sentinel instead of pointing at a dead relative .md path. A trailing
// "#anchor" fragment (used for same-page Contents-table links) is dropped along with it - this
// only rewrites links to a DIFFERENT file, an in-page "#core-concepts"-style anchor with no
// filename is left untouched. A link to a filename not in the map (an external URL, an image,
// or a doc outside this guide set) is left untouched too.
static string RewriteGuideCrossLinks(string markdown, IReadOnlyDictionary<string, Guid> pageIdsByFileName) =>
    System.Text.RegularExpressions.Regex.Replace(markdown, @"\]\(([A-Za-z0-9_]+\.md)(#[a-z0-9-]+)?\)", match =>
    {
        var fileName = match.Groups[1].Value;
        return pageIdsByFileName.TryGetValue(fileName, out var pageId)
            ? $"](wikilink:{pageId})"
            : match.Value;
    });

// Upgrades an already-seeded "SentinelGPT Teacher Panel" workflow (from a version of this app
// that hardcoded two specific advisor models behind a manual-only trigger) to the current
// dynamic-discovery shape, in place, preserving the workflow's id/history/approved-lesson
// linkage. Idempotent - a workflow that already has the new trigger node is left untouched.
static async Task UpgradeSentinelLearningWorkflowToDynamicAdvisorAsync(
    IAutomationWorkflowService workflows, Guid workflowId, ILogger logger)
{
    var workflow = await workflows.GetAsync(workflowId);
    if (workflow is null || workflow.Nodes.Any(node => node.TypeKey == "sentinel.chatPromptSubmittedTrigger"))
    {
        return;
    }

    var synthesizeNode = workflow.Nodes.FirstOrDefault(node => node.TypeKey == "ai.sentinelSynthesize");
    if (synthesizeNode is null)
    {
        // Graph no longer matches what this upgrade expects (hand-edited, or an unrecognized
        // shape) - leave it alone rather than guess and risk corrupting a user's own edits.
        logger.LogWarning(
            "Skipped upgrading the {WorkflowName} automation workflow to dynamic model discovery - its graph doesn't match the expected shape.",
            workflow.Name);
        return;
    }

    var chatTrigger = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "SentinelGPT prompt submitted",
        TypeKey = "sentinel.chatPromptSubmittedTrigger",
        PositionX = 80,
        PositionY = 280,
        ParametersJson = "{}"
    });
    var advisor = await workflows.SaveNodeAsync(workflow.Id, new AutomationNodeEditor
    {
        Name = "All installed models review",
        TypeKey = "ai.allInstalledModelsAdvisor",
        PositionX = 380,
        PositionY = 180,
        TimeoutMs = 900_000,
        ParametersJson = SentinelLearningAdvisorParametersJson()
    });

    var manualTrigger = workflow.Nodes.FirstOrDefault(node => node.TypeKey == "core.manualTrigger");
    if (manualTrigger is not null)
    {
        await workflows.AddConnectionAsync(workflow.Id, manualTrigger.Id, "main", advisor.Id);
    }
    await workflows.AddConnectionAsync(workflow.Id, chatTrigger.Id, "main", advisor.Id);
    await workflows.AddConnectionAsync(workflow.Id, advisor.Id, "main", synthesizeNode.Id);

    // DeleteNodeAsync also removes every connection referencing the node being deleted, so the
    // old trigger->qwen/deepseek->merge wiring is cleaned up as a side effect of these calls -
    // no separate connection cleanup needed.
    foreach (var oldAdvisor in workflow.Nodes.Where(node => node.TypeKey == "ai.modelAdvisor"))
    {
        await workflows.DeleteNodeAsync(workflow.Id, oldAdvisor.Id);
    }
    var mergeNode = workflow.Nodes.FirstOrDefault(node => node.TypeKey == "core.merge");
    if (mergeNode is not null)
    {
        await workflows.DeleteNodeAsync(workflow.Id, mergeNode.Id);
    }

    await workflows.PublishAsync(workflow.Id, "Upgraded to dynamic all-installed-models discovery and an automatic chat-prompt trigger");
    logger.LogInformation(
        "Upgraded the {WorkflowName} automation workflow to dynamic model discovery with an automatic chat-prompt trigger.",
        workflow.Name);
}

static async Task EnsureWikiPagesHaveBlocksAsync(ApplicationDbContext dbContext, ILogger logger)
{
    // The AddWikiBlockEditor migration defaulted every existing row's new BlocksJson column
    // to "" (EF's AddColumn default for a non-nullable string with no fluent HasDefaultValue),
    // not the "[]" the WikiPage.BlocksJson property initializer normally gives a fresh
    // in-memory entity - both count as "no blocks yet" here.
    var pagesNeedingBackfill = await dbContext.WikiPages
        .Where(page => (page.BlocksJson == "" || page.BlocksJson == "[]") && page.Markdown != "")
        .ToListAsync();
    if (pagesNeedingBackfill.Count == 0)
    {
        return;
    }

    var now = DateTimeOffset.UtcNow;
    foreach (var page in pagesNeedingBackfill)
    {
        page.BlocksJson = WikiBlockJson.Serialize(WikiBlockJson.FromLegacyMarkdown(page.Markdown));
        page.ContentVersion++;
        page.UpdatedAt = now;
        page.UpdatedBy = "system";
    }

    await dbContext.SaveChangesAsync();
    logger.LogInformation("Backfilled {Count} wiki page(s) from Markdown into a legacy block.", pagesNeedingBackfill.Count);
}

// These mutation endpoints are authenticated, but cookie auth alone gives no CSRF
// protection for non-browser-form requests. Callers must fetch a token from
// GET /admin/api/antiforgery-token first and send it back via the X-CSRF-TOKEN header.
static async Task<IResult?> ValidateAntiforgeryAsync(HttpContext httpContext, IAntiforgery antiforgery)
{
    try
    {
        await antiforgery.ValidateRequestAsync(httpContext);
        return null;
    }
    catch (AntiforgeryValidationException)
    {
        return Results.BadRequest(new { error = "Missing or invalid CSRF token." });
    }
}

static async Task<string> SignInPortalAsync(HttpContext httpContext, UserView user, string amr)
{
    var users = httpContext.RequestServices.GetRequiredService<IUserManagementService>();
    var stamp = await users.GetSecurityStampAsync(user.Id);
    var sessionId = Guid.NewGuid().ToString("N");
    var claims = new List<Claim>
    {
        new(ClaimTypes.Name, user.Username),
        new(ClaimTypes.Role, user.Role),
        new("UserId", user.Id.ToString()),
        new("amr", amr),
        // One id per sign-in: Sentinel page unlocks belong to it (SentinelPageLock), so an unlock
        // in this browser or Mac app session doesn't open locked pages anywhere else.
        new(GwsBusinessSuite.Application.Wiki.SentinelPageLock.SessionClaim, sessionId),
        // Ends with the stamp: the owner turning the account off, or a new password (12-12-26).
        new(GwsBusinessSuite.Web.Services.PortalSessionCookie.StampClaim, stamp)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await httpContext.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity));
    await GwsBusinessSuite.Web.Services.PortalSignInDevices.NoteAsync(httpContext, user, users);
    return sessionId;
}

static string Csv(string? value)
{
    var safe = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
    var trimmed = safe.TrimStart();
    if (trimmed.Length > 0 && "=+-@".Contains(trimmed[0])) safe = $"'{safe}";
    return $"\"{safe.Replace("\"", "\"\"")}\"";
}

// WikiDatabase has no Slug column (unlike WikiPage), so its title needs sanitizing into a safe
// download filename here instead.
static string SlugForFileName(string value)
{
    var slug = new string(value.Trim().ToLowerInvariant()
        .Select(character => char.IsLetterOrDigit(character) ? character : '-')
        .ToArray());
    while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-");
    slug = slug.Trim('-');
    return slug.Length == 0 ? "sentinel-database" : slug;
}

static string NormalizePathBase(string? pathBase)
{
    if (string.IsNullOrWhiteSpace(pathBase))
    {
        return string.Empty;
    }

    var normalized = pathBase.Trim();
    if (!normalized.StartsWith('/'))
    {
        normalized = $"/{normalized}";
    }

    return normalized.Length > 1
        ? normalized.TrimEnd('/')
        : normalized;
}

record ArticleUpsertRequest(
    string Title,
    string Slug,
    string? Topic,
    string Author,
    string PrimaryKeyword,
    string SecondaryKeywords,
    string MetaDescription,
    string EstimatedReadingTime,
    string? HeroImageUrl,
    string HeroImageAltText,
    string HeroImageCaption,
    string BodyMarkdown);

record MobileDeviceRegistrationRequest(string Platform, string PushToken, string? DeviceName);
record PushSubscribeRequest(string? Endpoint, PushSubscribeKeys? Keys, string? Device);
record PushSubscribeKeys(string? P256dh, string? Auth);
record PushUnsubscribeRequest(string? Endpoint);
record NativeOfflineKnownPage(Guid Id, long UpdatedAtUnix);
record PasskeyLoginRequest(string? CeremonyId, string? Assertion, string? ReturnUrl);
record NativeLockPinRequest(string? Pin);
record NativeLockAuthenticatorRequest(string? Code);
record NativeLockDeviceRequest(string? Name, string? PublicKey, string? Storage);
record NativeLockChallengeRequest(Guid KeyId);
record NativeLockUnlockRequest(Guid KeyId, string? Signature);
record NativeOfflinePagesRequest(List<NativeOfflineKnownPage>? Known);
record NativeQuickNoteRequest(string? Title, string? Markdown, bool? DailyNote = null, Guid? ContactId = null, Guid? BookingId = null);
record NativeWorldNewsSummary(string? EventId, string? Model, string? Answer, int ArticleCount);
record NativeWorldNewsEmbeddings(string? Model, List<NativeWorldNewsEmbedding>? Items);
record NativeWorldNewsEmbedding(string Id, float[] Vector);
// The Mac's answer to one relayed agent model call: Ollama's /api/chat body, or what went wrong.
record NativeAgentChatReply(string? Body, string? Error);

record NativeAgentMissRequest(Guid ConversationId, string? Question, string? Answer, string? Model);

record NativeModelScoresRequest(string? Ollama, GwsBusinessSuite.OllamaKit.OllamaModelInfo[]? Models,
    GwsBusinessSuite.OllamaKit.ModelScore[]? Scores, long MemoryBudgetBytes);
// Advice: Deep Analysis's specialist opinions, when it's on in the Mac app (06-11-26).
record NativeAgentTurnRequest(Guid ConversationId, string? Message, string? Model, string? Advice = null, string? Attachments = null, bool Think = false);
record NativeMemoryFact(string? Fact);
record NativeMemorySettings(bool RememberFacts, bool RecallChats);
record NativeAgentActionRequest(bool Approve);
record NativeCameraWatchReading(string? CameraId, string? ModelOutput, string? ImageBase64);
record NativeContactRequest(string? FullName, string? Email, string? Company);
record MobileApprovalResolutionRequest(bool Approved, string? Comment);

// Bundles both named theme locations (Primary/header, Footer) so callers that render a full
// page shell only need one site lookup instead of two.
sealed record PublicNavMenus(
    IReadOnlyList<NavMenuItem> Primary,
    IReadOnlyList<NavMenuItem> Footer,
    string? AccentColorHex,
    string? FontPairingKey,
    string? SiteName,
    string? LogoUrl,
    string? FaviconUrl,
    DesignTokenSet Tokens,
    string? HeaderHtml = null,
    string? FooterHtml = null);

// A field-kit note (19-11-26): title, text, and where (the area's middle unless the phone said).
internal sealed record FieldKitNoteRequest(string Title, string? Body, double Latitude, double Longitude);

