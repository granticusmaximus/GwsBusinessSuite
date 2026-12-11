using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// The night shift (G5, 11-12-26): each morning SentinelGPT reads what the tripwires caught since the
// last brief against the owner's standing questions and writes the INTSUM (BLUF, estimative words,
// graded sources, what would change it). At background priority, so the AI droplet does it. A
// person's own graph is private: never in MacRelayScope.ForSharedWork. When no model answers, the
// brief is assembled from the evidence alone and says so.
public sealed class IntelBriefService(
    IDbContextFactory<ApplicationDbContext> factory,
    IIntelWatchService watches,
    IServiceScopeFactory scopes,
    OllamaWorkloadScheduler workloads,
    IOptions<ContentStudioOptions> studio,
    TimeProvider time,
    ILogger<IntelBriefService> logger,
    IntelAlertNotifier? notifier = null,
    IIntelLedger? ledger = null,
    IIntelForecastService? forecasts = null) : IIntelBriefService
{
    public const int MorningHour = 6;
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromDays(1);
    private static readonly TimeSpan LongestWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan ModelTimeout = TimeSpan.FromMinutes(3);

    public async Task<IReadOnlyList<IntelBriefSummary>> ListAsync(string owner, int limit = 30, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return (await db.IntelBriefs.AsNoTracking().Where(b => b.CreatedBy == owner).ToListAsync(cancellationToken))
            .OrderByDescending(b => b.Day, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 365))
            .Select(b => new IntelBriefSummary(b.Id, b.Day, b.Bluf, b.Status, b.CreatedAt))
            .ToList();
    }

    public async Task<IntelBriefView?> GetAsync(string owner, Guid? briefId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = briefId is { } id
            ? await db.IntelBriefs.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.CreatedBy == owner, cancellationToken)
            : (await db.IntelBriefs.AsNoTracking().Where(b => b.CreatedBy == owner).ToListAsync(cancellationToken))
                .MaxBy(b => b.Day, StringComparer.Ordinal);
        return row is null ? null : View(row);
    }

    public async Task<IntelBriefView> WriteAsync(string owner, bool background = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var now = time.GetUtcNow();
        var day = Day(now);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var briefs = await db.IntelBriefs.Where(b => b.CreatedBy == owner).ToListAsync(cancellationToken);
        var previous = briefs.Where(b => b.Day != day).MaxBy(b => b.CreatedAt.ToUnixTimeMilliseconds());
        var from = previous?.CreatedAt ?? now - DefaultWindow;
        if (from < now - LongestWindow) from = now - LongestWindow;

        var input = await InputAsync(db, owner, from, now, cancellationToken);
        var (bluf, body, status) = await ComposeAsync(input, background, cancellationToken);

        var row = briefs.FirstOrDefault(b => b.Day == day);
        if (row is null)
        {
            row = new IntelBrief { Day = day, Bluf = bluf, Body = body, CreatedBy = owner, CreatedAt = now };
            db.IntelBriefs.Add(row);
        }
        else
        {
            row.Bluf = bluf;
            row.Body = body;
            row.UpdatedAt = now;
            row.UpdatedBy = owner;
        }
        row.Status = status;
        row.AlertCount = input.Questions.Sum(q => q.NewEvidence.Count) + input.OtherAlerts.Count;
        row.CoversFrom = from;
        await db.SaveChangesAsync(cancellationToken);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Brief, $"Morning brief {row.Day} ({status}): {row.Bluf}", row.Bluf + "\n" + row.Body, row.Id.ToString(), cancellationToken);
        return View(row);
    }

    public async Task<int> RunNightShiftAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        if (TimeZoneInfo.ConvertTime(now, time.LocalTimeZone).Hour < MorningHour) return 0;
        var day = Day(now);
        List<string> owners;
        HashSet<string> done;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            owners = (await db.IntelWatches.AsNoTracking().Select(w => w.CreatedBy).Distinct().ToListAsync(cancellationToken))
                .Concat(await db.IntelRequirements.AsNoTracking().Where(r => r.Status != IntelRequirementStatus.Closed)
                    .Select(r => r.CreatedBy).Distinct().ToListAsync(cancellationToken))
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            done = (await db.IntelBriefs.AsNoTracking().Where(b => b.Day == day).Select(b => b.CreatedBy).ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.Ordinal);
        }

        var written = 0;
        foreach (var owner in owners.Where(o => !done.Contains(o)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var brief = await WriteAsync(owner, background: true, cancellationToken);
            notifier?.Raise(owner, brief);
            written++;
            // G6: SentinelGPT's own forecast beside each open one of yours that has none yet.
            if (forecasts is not null)
            {
                try { await forecasts.MatchOpenForecastsAsync(owner, cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Intel night shift: matching forecasts failed.");
                }
            }
        }
        return written;
    }

    private async Task<IntelBriefInput> InputAsync(ApplicationDbContext db, string owner, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var alerts = (await watches.AlertsAsync(owner, limit: 500, cancellationToken: cancellationToken))
            .Where(a => a.CreatedAt >= from)
            .ToList();
        var requirements = (await watches.RequirementsAsync(owner, cancellationToken))
            .Where(r => r.Status != IntelRequirementStatus.Closed)
            .ToList();
        var questions = requirements.Select(r => new IntelBriefQuestion(r.Question, r.Status, r.Likelihood, r.Assessment,
                alerts.Where(a => a.RequirementId == r.Id).Select(Evidence).ToList(), r.EvidenceCount))
            .ToList();
        var asked = requirements.Select(r => r.Id).ToHashSet();
        var other = alerts.Where(a => a.RequirementId is not { } id || !asked.Contains(id)).Select(Evidence).ToList();
        var facts = (await db.IntelFacts.AsNoTracking().Where(f => f.CreatedBy == owner).Select(f => f.LearnedAt).ToListAsync(cancellationToken))
            .Count(at => at >= from);
        var entities = (await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner).Select(e => e.CreatedAt).ToListAsync(cancellationToken))
            .Count(at => at >= from);
        return new IntelBriefInput(from, to, questions, other, facts, entities);
    }

    private async Task<(string Bluf, string Body, string Status)> ComposeAsync(IntelBriefInput input, bool background, CancellationToken cancellationToken)
    {
        // Nothing to weigh: no reason to wake a model.
        if (input.Questions.Count == 0 && input.OtherAlerts.Count == 0) return Plain(input);
        var (system, user) = IntelBriefComposer.Prompt(input);
        try
        {
            using var priority = background ? workloads.UseBackgroundPriority() : null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ModelTimeout);
            await using var scope = scopes.CreateAsyncScope();
            var ollama = scope.ServiceProvider.GetRequiredService<IOllamaService>();
            var answer = await ollama.GenerateAsync(studio.Value.Model, system, user, timeout.Token);
            if (string.IsNullOrWhiteSpace(answer)) return Plain(input);
            var (bluf, body) = IntelBriefComposer.FromModel(answer, input);
            return (bluf, body, "written");
        }
        catch (ServerAiUnavailableException)
        {
            return Plain(input);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Intel night shift: SentinelGPT couldn't write the brief; writing it from the evidence alone.");
            return Plain(input);
        }
    }

    private static (string, string, string) Plain(IntelBriefInput input)
    {
        var (bluf, body) = IntelBriefComposer.Plain(input);
        return (bluf, body, "plain");
    }

    private static IntelBriefEvidence Evidence(IntelAlertView alert) => new(alert.Title, alert.Explanation, alert.Grade, alert.Source, alert.CreatedAt);

    private string Day(DateTimeOffset now) =>
        TimeZoneInfo.ConvertTime(now, time.LocalTimeZone).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static IntelBriefView View(IntelBrief b) => new(b.Id, b.Day, b.Bluf, b.Body, b.Status, b.AlertCount, b.CoversFrom, b.CreatedAt);
}

// Looks every quarter hour; the brief is written once a day per person, after 06:00.
public sealed class IntelNightShiftBackgroundService(IIntelBriefService briefs, ILogger<IntelNightShiftBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken); }
        catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var written = await briefs.RunNightShiftAsync(stoppingToken);
                if (written > 0) logger.LogInformation("Intel night shift: wrote {Count} morning brief(s).", written);
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Intel night shift: the morning briefs failed.");
                try { await timer.WaitForNextTickAsync(stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
