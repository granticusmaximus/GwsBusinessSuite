using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The case indicator watch (11-12-26, intelligence unit 18): every open case's IPs, domains, URLs and
// hashes are asked of abuse.ch's feeds and the public blocklists once a day. A new listing becomes a
// note in the case (so the case's history holds it) and an alert for the case's owner.
public sealed class CaseIndicatorWatch(
    IAppDbContext db,
    IMalwareFeedService malwareFeeds,
    IBlocklistService blocklists,
    ThreatAlertNotifier notifier,
    TimeProvider timeProvider,
    ILogger<CaseIndicatorWatch> logger,
    GwsBusinessSuite.Application.Intelligence.IIntelGraphService? graph = null) : ICaseIndicatorWatch
{
    public const string Author = "case-watch";

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var openCases = await db.ThreatCases.AsNoTracking().Where(c => c.Status == ThreatCaseStatuses.Open).ToListAsync(cancellationToken);
        if (openCases.Count == 0) return 0;
        var caseIds = openCases.Select(c => c.Id).ToList();
        var entries = await db.ThreatCaseEntries.AsNoTracking()
            .Where(e => caseIds.Contains(e.CaseId) && (e.Kind == ThreatCaseEntryKinds.Indicator || e.Kind == ThreatCaseEntryKinds.Note))
            .Select(e => new { e.CaseId, e.Kind, e.Title })
            .ToListAsync(cancellationToken);
        var already = entries.Where(e => e.Kind == ThreatCaseEntryKinds.Note && e.Title.StartsWith(CaseIndicatorWatchRules.TitlePrefix, StringComparison.Ordinal))
            .Select(e => (e.CaseId, e.Title)).ToHashSet();
        var indicators = entries.Where(e => e.Kind == ThreatCaseEntryKinds.Indicator)
            .Select(e => (e.CaseId, Indicator: ThreatIndicatorClassifier.Classify(e.Title)))
            .Where(e => CaseIndicatorWatchRules.Watchable(e.Indicator))
            .Take(CaseIndicatorWatchRules.MaxIndicatorsPerRun)
            .ToList();

        var byCase = openCases.ToDictionary(c => c.Id);
        var raised = 0;
        // One lookup per distinct indicator, shared by every case that holds it.
        foreach (var group in indicators.GroupBy(e => e.Indicator.Value, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<IndicatorMatch> matches;
            try { matches = await FindAsync(group.First().Indicator, cancellationToken); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Case watch: the feeds didn't answer for an indicator.");
                continue;
            }

            foreach (var match in matches.GroupBy(m => m.Feed, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                foreach (var caseId in group.Select(e => e.CaseId).Distinct())
                {
                    var title = CaseIndicatorWatchRules.NoteTitle(group.Key, match.Feed);
                    if (title.Length > 500 || !already.Add((caseId, title))) continue;
                    var threatCase = byCase[caseId];
                    var now = timeProvider.GetUtcNow();
                    var note = new ThreatCaseEntry
                    {
                        CaseId = caseId, Kind = ThreatCaseEntryKinds.Note, Title = title,
                        Body = $"{match.Description}{(match.SeenAt is { } seen ? $" Seen {seen.ToLocalTime():dd-MM-yy HH:mm}." : "")}",
                        Url = string.IsNullOrWhiteSpace(match.ReferenceUrl) ? null : match.ReferenceUrl,
                        CreatedBy = Author, CreatedAt = now
                    };
                    db.ThreatCaseEntries.Add(note);
                    await db.SaveChangesAsync(cancellationToken);
                    raised++;
                    var hit = new CaseIndicatorHit(caseId, threatCase.Title, note.Id, group.Key, match.Feed, match.Description, now);
                    notifier.Raise(threatCase.CreatedBy, hit);
                    await RecordAsync(threatCase.CreatedBy, hit, match, cancellationToken);
                }
            }
        }
        return raised;
    }

    public async Task<IReadOnlyList<CaseIndicatorHit>> RecentHitsAsync(string owner, int days = 14, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner)) return [];
        var cases = await db.ThreatCases.AsNoTracking().Where(c => c.CreatedBy == owner).ToListAsync(cancellationToken);
        if (cases.Count == 0) return [];
        var ids = cases.Select(c => c.Id).ToList();
        var since = timeProvider.GetUtcNow().AddDays(-days);
        // Materialised before the date filter: SQLite can't compare DateTimeOffset.
        var notes = (await db.ThreatCaseEntries.AsNoTracking()
                .Where(e => ids.Contains(e.CaseId) && e.Kind == ThreatCaseEntryKinds.Note && e.CreatedBy == Author)
                .ToListAsync(cancellationToken))
            .Where(e => e.CreatedAt >= since)
            .OrderByDescending(e => e.CreatedAt)
            .ToList();
        var titles = cases.ToDictionary(c => c.Id, c => c.Title);
        return notes.Select(note => CaseIndicatorWatchRules.ParseTitle(note.Title) is { } parsed
                ? new CaseIndicatorHit(note.CaseId, titles[note.CaseId], note.Id, parsed.Indicator, parsed.Feed, note.Body ?? string.Empty, note.CreatedAt)
                : null)
            .OfType<CaseIndicatorHit>()
            .ToList();
    }

    // G1 adapter: the listing goes into the case owner's graph, where their tripwires see it.
    private async Task RecordAsync(string owner, CaseIndicatorHit hit, IndicatorMatch match, CancellationToken ct)
    {
        var batch = GwsBusinessSuite.Application.Intelligence.IntelGraphAdapters.FromCaseHit(hit);
        if (graph is null || batch.IsEmpty) return;
        try
        {
            await graph.RecordAsync(owner, new GwsBusinessSuite.Application.Intelligence.IntelReadInput(match.Feed,
                string.IsNullOrWhiteSpace(match.ReferenceUrl) ? null : match.ReferenceUrl, System.Text.Json.JsonSerializer.Serialize(match), hit.FoundAt),
                batch.Entities, batch.Facts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Case watch: a listing couldn't be added to the intelligence graph.");
        }
    }

    private async Task<IReadOnlyList<IndicatorMatch>> FindAsync(ClassifiedIndicator indicator, CancellationToken ct)
    {
        var feeds = malwareFeeds.FindMatchesAsync(indicator, ct);
        var lists = blocklists.FindAsync(indicator, ct);
        await Task.WhenAll(feeds, lists);
        return [.. await feeds, .. await lists];
    }
}
