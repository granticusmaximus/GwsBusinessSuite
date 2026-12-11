using System.Globalization;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// The forecast ledger (G6, 11-12-26): dated probabilities on standing questions, the owner's and
// SentinelGPT's, settled when the question is and scored (Brier, calibration). The model never sees
// the owner's own number, so the two stay independent. Owner-only; every forecast and resolution
// goes in the proof log.
public sealed class IntelForecastService(
    IDbContextFactory<ApplicationDbContext> factory,
    IIntelWatchService watches,
    IServiceScopeFactory scopes,
    OllamaWorkloadScheduler workloads,
    IOptions<ContentStudioOptions> studio,
    TimeProvider time,
    ILogger<IntelForecastService> logger,
    IIntelLedger? ledger = null) : IIntelForecastService
{
    private static readonly TimeSpan ModelTimeout = TimeSpan.FromMinutes(2);

    public async Task<IReadOnlyList<IntelForecastView>> ForecastsAsync(string owner, Guid? requirementId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.IntelForecasts.AsNoTracking().Where(f => f.CreatedBy == owner);
        if (requirementId is { } id) query = query.Where(f => f.RequirementId == id);
        var rows = await query.ToListAsync(cancellationToken);
        var ids = rows.Select(f => f.RequirementId).Distinct().ToList();
        var questions = await db.IntelRequirements.AsNoTracking().Where(r => r.CreatedBy == owner && ids.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Question, cancellationToken);
        return rows
            .OrderByDescending(f => f.CreatedAt.ToUnixTimeMilliseconds())
            .Select(f => View(f, questions.GetValueOrDefault(f.RequirementId, "A question you deleted")))
            .ToList();
    }

    public async Task<IntelForecastView> AddAsync(string owner, Guid requirementId, double probability, DateOnly resolveBy, string? rationale,
        CancellationToken cancellationToken = default)
    {
        if (probability <= 0 || probability >= 1) throw new ArgumentException("A forecast is between 1% and 99%: nothing is certain.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var requirement = await RequirementAsync(db, owner, requirementId, cancellationToken);
        CheckDate(resolveBy);
        var row = await SaveAsync(db, owner, requirement, probability, IntelForecasters.Owner, resolveBy, rationale, cancellationToken);
        return View(row, requirement.Question);
    }

    public async Task<(IntelForecastView? Forecast, string? Note)> AskModelAsync(string owner, Guid requirementId, DateOnly resolveBy, bool background = false,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var requirement = await RequirementAsync(db, owner, requirementId, cancellationToken);
        CheckDate(resolveBy);
        var evidence = (await watches.AlertsAsync(owner, requirementId, limit: 50, cancellationToken: cancellationToken))
            .Select(a => new IntelBriefEvidence(a.Title, a.Explanation, a.Grade, a.Source, a.CreatedAt))
            .ToList();
        var (system, user) = ForecastComposer.Prompt(requirement.Question, resolveBy, evidence);
        string answer;
        try
        {
            using var priority = background ? workloads.UseBackgroundPriority() : null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ModelTimeout);
            await using var scope = scopes.CreateAsyncScope();
            answer = await scope.ServiceProvider.GetRequiredService<IOllamaService>().GenerateAsync(studio.Value.Model, system, user, timeout.Token);
        }
        catch (ServerAiUnavailableException)
        {
            return (null, "No model is available to forecast right now.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Intel forecasts: SentinelGPT couldn't forecast a standing question.");
            return (null, "SentinelGPT didn't answer. Try again in a minute.");
        }
        if (ForecastComposer.Parse(answer) is not { } parsed) return (null, "SentinelGPT's answer had no probability in it, so nothing was recorded.");
        var row = await SaveAsync(db, owner, requirement, parsed.Probability, IntelForecasters.Model, resolveBy, parsed.Why, cancellationToken);
        return (View(row, requirement.Question), null);
    }

    public async Task<int> ResolveAsync(string owner, Guid requirementId, bool happened, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var requirement = await RequirementAsync(db, owner, requirementId, cancellationToken);
        var open = await db.IntelForecasts.Where(f => f.CreatedBy == owner && f.RequirementId == requirementId && f.Outcome == null).ToListAsync(cancellationToken);
        if (open.Count == 0) return 0;
        var now = time.GetUtcNow();
        foreach (var forecast in open)
        {
            forecast.Outcome = happened;
            forecast.ResolvedAt = now;
            forecast.UpdatedAt = now;
            forecast.UpdatedBy = owner;
        }
        await db.SaveChangesAsync(cancellationToken);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Resolution,
                $"“{requirement.Question}” {(happened ? "happened" : "didn't happen")}; {open.Count} forecast(s) settled",
                string.Join('|', open.Select(f => $"{f.Id}:{f.Probability.ToString(CultureInfo.InvariantCulture)}:{happened}")), requirement.Id.ToString(), cancellationToken);
        return open.Count;
    }

    public async Task<IReadOnlyList<ForecasterScore>> ScoresAsync(string owner, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntelForecasts.AsNoTracking().Where(f => f.CreatedBy == owner).ToListAsync(cancellationToken);
        return new[] { IntelForecasters.Owner, IntelForecasters.Model }
            .Select(who =>
            {
                var mine = rows.Where(f => f.Forecaster == who).ToList();
                var resolved = mine.Where(f => f.Outcome is not null).Select(f => (f.Probability, f.Outcome!.Value)).ToList();
                return new ForecasterScore(who, resolved.Count, mine.Count(f => f.Outcome is null),
                    ForecastScoring.MeanBrier(resolved), ForecastScoring.Calibration(resolved));
            })
            .ToList();
    }

    public async Task<int> MatchOpenForecastsAsync(string owner, CancellationToken cancellationToken = default)
    {
        List<(Guid RequirementId, string ResolveBy)> unmatched;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var open = await db.IntelForecasts.AsNoTracking().Where(f => f.CreatedBy == owner && f.Outcome == null).ToListAsync(cancellationToken);
            var live = await db.IntelRequirements.AsNoTracking().Where(r => r.CreatedBy == owner && r.Status != IntelRequirementStatus.Closed)
                .Select(r => r.Id).ToListAsync(cancellationToken);
            unmatched = open
                .GroupBy(f => (f.RequirementId, f.ResolveBy))
                .Where(g => live.Contains(g.Key.RequirementId)
                    && g.Any(f => f.Forecaster == IntelForecasters.Owner)
                    && g.All(f => f.Forecaster != IntelForecasters.Model))
                .Select(g => g.Key)
                .ToList();
        }
        var made = 0;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);
        foreach (var (requirementId, resolveBy) in unmatched)
        {
            if (!DateOnly.TryParseExact(resolveBy, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var by) || by < today) continue;
            var (forecast, _) = await AskModelAsync(owner, requirementId, by, background: true, cancellationToken);
            if (forecast is not null) made++;
        }
        return made;
    }

    private async Task<IntelForecast> SaveAsync(ApplicationDbContext db, string owner, IntelRequirement requirement, double probability, string forecaster,
        DateOnly resolveBy, string? rationale, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var row = new IntelForecast
        {
            RequirementId = requirement.Id, Probability = Math.Round(Math.Clamp(probability, ForecastComposer.Lowest, ForecastComposer.Highest), 4),
            Forecaster = forecaster, ResolveBy = resolveBy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Rationale = string.IsNullOrWhiteSpace(rationale) ? null : rationale.Trim().Length > 1000 ? rationale.Trim()[..1000] : rationale.Trim(),
            CreatedBy = owner, CreatedAt = now
        };
        db.IntelForecasts.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Forecast,
                $"{forecaster}: {Likelihood.Describe(row.Probability)}, {GwsMoney.Percent(row.Probability)} that “{requirement.Question}” by {resolveBy.ToString("dd-MM-yy", CultureInfo.InvariantCulture)}",
                $"{row.Probability.ToString(CultureInfo.InvariantCulture)}|{row.ResolveBy}|{row.Rationale}", row.Id.ToString(), cancellationToken);
        return row;
    }

    private void CheckDate(DateOnly resolveBy)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);
        if (resolveBy < today) throw new ArgumentException("A forecast is about the future: pick today or a later date to settle it by.");
    }

    private static async Task<IntelRequirement> RequirementAsync(ApplicationDbContext db, string owner, Guid id, CancellationToken cancellationToken) =>
        await db.IntelRequirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.CreatedBy == owner, cancellationToken)
            ?? throw new InvalidOperationException("That question isn't one of yours.");

    private static IntelForecastView View(IntelForecast f, string question) =>
        new(f.Id, f.RequirementId, question, f.Probability, f.Forecaster, f.ResolveBy, f.Rationale, f.Outcome, f.ResolvedAt, f.CreatedAt,
            f.Outcome is { } happened ? ForecastScoring.Brier(f.Probability, happened) : null);
}
