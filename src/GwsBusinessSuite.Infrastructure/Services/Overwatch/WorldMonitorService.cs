using GwsBusinessSuite.Application.CameraIntel;
using GwsBusinessSuite.Application.Hazards;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.LiveLayers;
using GwsBusinessSuite.Application.Overwatch;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Overwatch;

// WorldMonitor analytics aggregator (18-12-26): correlates Overwatch's own cached live layers
// (Conflict, World News, IODA Internet Outages, Sanctions programmes, Humanitarian alerts,
// Travel advisories, and 28 Maritime Chokepoints) into a live 0-100 Country Instability Index (CII)
// and Multi-Domain Focal Point Convergence feed with zero new external API keys.
public sealed class WorldMonitorService(
    ConflictEventService conflict,
    InternetOutageService internet,
    TravelAdvisoryService travel,
    HumanitarianService humanitarian,
    ChokepointService chokepoints,
    ISanctionsCountryTally sanctions,
    IMemoryCache cache,
    TimeProvider time,
    ILogger<WorldMonitorService> logger,
    WorldNewsMapService? worldNews = null) : IWorldMonitorService
{
    private const string CacheKey = "overwatch:world-monitor:v1";
    private static readonly BoundingBox World = new(90, -90, 180, -180);

    public async Task<WorldMonitorSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue(CacheKey, out WorldMonitorSnapshot? cached) && cached is not null)
            return cached;

        var now = time.GetUtcNow();
        var since = now.AddDays(-7);

        var conflictTask = Safe(() => conflict.GetAsync(cancellationToken),
            new ConflictLayer([], [], TimeSpan.Zero, null), "conflict");
        var internetTask = Safe(() => internet.GetAsync(cancellationToken), Array.Empty<HazardFeature>(), "internet outages");
        var travelTask = Safe(() => travel.GetAsync(cancellationToken), Array.Empty<TravelAdvisory>(), "travel advisories");
        var humTask = Safe(() => humanitarian.GetAsync(cancellationToken), Array.Empty<HazardFeature>(), "humanitarian");
        var cpTask = Safe(() => chokepoints.GetAsync(cancellationToken), Array.Empty<HazardFeature>(), "chokepoints");
        var sanctionsTask = Safe(() => sanctions.PeopleByProgrammeCountryAsync(cancellationToken),
            (IReadOnlyDictionary<string, int>)new Dictionary<string, int>(), "sanctions");
        var newsTask = worldNews is null
            ? Task.FromResult<IReadOnlyList<WorldNewsMapSignal>>([])
            : Safe(() => Task.Run(() => worldNews.Signals(World, since, SituationKinds.Operational), cancellationToken),
                Array.Empty<WorldNewsMapSignal>(), "world news");

        await Task.WhenAll(conflictTask, internetTask, travelTask, humTask, cpTask, sanctionsTask, newsTask);

        var places = WorldNewsPlaces.Instance;
        var conflictByCountry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in conflictTask.Result.Reported.Concat(conflictTask.Result.Confirmed))
        {
            var cc = WorldNewsPlaces.CountryAt(h.Latitude, h.Longitude);
            if (!string.IsNullOrWhiteSpace(cc)) conflictByCountry[cc] = conflictByCountry.GetValueOrDefault(cc) + 1;
        }

        var newsByCountry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in newsTask.Result)
        {
            var cc = s.Location.CountryCode ?? WorldNewsPlaces.CountryAt(s.Location.Latitude, s.Location.Longitude);
            if (!string.IsNullOrWhiteSpace(cc)) newsByCountry[cc] = newsByCountry.GetValueOrDefault(cc) + 1;
        }

        var outagesByCountry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in internetTask.Result.Where(x => x.Severity != "minor"))
        {
            var cc = o.Id.StartsWith("ioda-", StringComparison.OrdinalIgnoreCase) && o.Id.Length >= 7
                ? o.Id[5..7].ToUpperInvariant()
                : WorldNewsPlaces.CountryAt(o.Latitude, o.Longitude);
            if (!string.IsNullOrWhiteSpace(cc)) outagesByCountry[cc] = outagesByCountry.GetValueOrDefault(cc) + 1;
        }

        var humByCountry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in humTask.Result)
        {
            var cc = WorldNewsPlaces.CountryAt(h.Latitude, h.Longitude);
            if (!string.IsNullOrWhiteSpace(cc)) humByCountry[cc] = humByCountry.GetValueOrDefault(cc) + 1;
        }

        var travelByCountry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in travelTask.Result)
        {
            if (string.IsNullOrWhiteSpace(t.Code)) continue;
            travelByCountry[t.Code] = Math.Max(travelByCountry.GetValueOrDefault(t.Code), t.Level);
        }

        var sanctionsByCountry = sanctionsTask.Result;
        var allCodes = conflictByCountry.Keys
            .Concat(newsByCountry.Keys)
            .Concat(outagesByCountry.Keys)
            .Concat(humByCountry.Keys)
            .Concat(travelByCountry.Keys)
            .Concat(sanctionsByCountry.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var scored = new List<CountryInstabilityScore>();
        foreach (var code in allCodes)
        {
            var place = places.Country(code.ToUpperInvariant());
            if (place is null) continue;
            var conflicts = conflictByCountry.GetValueOrDefault(code);
            var stories = newsByCountry.GetValueOrDefault(code);
            var outages = outagesByCountry.GetValueOrDefault(code);
            var blackout = outages > 0 && stories == 0 && conflicts > 0;
            var score = WorldMonitorEngine.ScoreCountry(new CountryInstabilityInput(
                place.Code, place.Name, place.Latitude, place.Longitude,
                conflicts, stories, outages,
                sanctionsByCountry.TryGetValue(place.Code, out var sc) ? sc : 0,
                humByCountry.GetValueOrDefault(code),
                travelByCountry.GetValueOrDefault(code),
                blackout));
            if (score.Score > 0) scored.Add(score);
        }

        var orderedScores = scored.OrderByDescending(s => s.Score).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();

        var stressedChokepoints = cpTask.Result
            .Where(c => c.Severity is "major" or "moderate")
            .Select(c => (c.Title, WorldNewsPlaces.CountryAt(c.Latitude, c.Longitude) ?? "INTL", c.Latitude, c.Longitude,
                c.Detail))
            .ToList();

        var focalPoints = WorldMonitorEngine.DetectFocalPoints(orderedScores, stressedChokepoints);
        var snapshot = new WorldMonitorSnapshot(orderedScores, focalPoints, now);
        cache.Set(CacheKey, snapshot, TimeSpan.FromMinutes(5));
        return snapshot;
    }

    private async Task<T> Safe<T>(Func<Task<T>> run, T fallback, string label)
    {
        try { return await run().WaitAsync(TimeSpan.FromSeconds(12)); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or InvalidOperationException)
        {
            logger.LogInformation(ex, "WorldMonitor: {Label} layer skipped", label);
            return fallback;
        }
    }
}
