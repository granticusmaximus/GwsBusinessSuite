using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// MISP galaxy clusters/threat-actor.json (~1.5 MB, "values": [{value, description, meta: {synonyms,
// country, cfr-suspected-state-sponsor, cfr-suspected-victims, cfr-target-category, refs}}]),
// confirmed live 04-12-26.
public sealed class ThreatActorService(HttpClient httpClient, IMemoryCache cache, ILogger<ThreatActorService> logger) : IThreatActorService
{
    private const string Source = "https://raw.githubusercontent.com/MISP/misp-galaxy/main/clusters/threat-actor.json";
    private const int MaxResults = 10;
    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    public async Task<IReadOnlyList<ThreatActor>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var q = query.Trim();
        if (q.Length < 2) return [];
        var actors = await LoadAsync(cancellationToken);
        return Search(actors, q);
    }

    // An exact name or alias first, then names and aliases containing the query.
    internal static IReadOnlyList<ThreatActor> Search(IReadOnlyList<ThreatActor> actors, string query) =>
        actors
            .Select(a => (Actor: a, Rank: Rank(a, query)))
            .Where(x => x.Rank > 0)
            .OrderByDescending(x => x.Rank).ThenBy(x => x.Actor.Name)
            .Take(MaxResults)
            .Select(x => x.Actor)
            .ToList();

    private static int Rank(ThreatActor actor, string query)
    {
        var names = actor.Aliases.Prepend(actor.Name).ToList();
        if (names.Any(n => n.Equals(query, StringComparison.OrdinalIgnoreCase))) return 3;
        if (names.Any(n => n.Contains(query, StringComparison.OrdinalIgnoreCase))) return 2;
        return 0;
    }

    private async Task<IReadOnlyList<ThreatActor>> LoadAsync(CancellationToken cancellationToken)
    {
        const string key = "misp-threat-actors";
        if (cache.TryGetValue(key, out IReadOnlyList<ThreatActor>? cached) && cached is not null) return cached;
        await LoadGate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(key, out cached) && cached is not null) return cached;
            var actors = Parse(await httpClient.GetStringAsync(Source, cancellationToken));
            cache.Set(key, actors, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24), SlidingExpiration = TimeSpan.FromHours(4) });
            return actors;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "The MISP threat actor list didn't load");
            throw new HttpRequestException("The threat actor list didn't load just now.", ex);
        }
        finally
        {
            LoadGate.Release();
        }
    }

    internal static IReadOnlyList<ThreatActor> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array) return [];
        var actors = new List<ThreatActor>();
        foreach (var value in values.EnumerateArray())
        {
            if (!value.TryGetProperty("value", out var name) || name.GetString() is not { } n) continue;
            var meta = value.TryGetProperty("meta", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
            string? S(string property) => meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            IReadOnlyList<string> L(string property) => meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(property, out var v)
                ? v.ValueKind switch
                {
                    JsonValueKind.Array => v.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList(),
                    JsonValueKind.String => [v.GetString()!],
                    _ => []
                }
                : [];
            actors.Add(new ThreatActor(n, L("synonyms"), S("country"), S("cfr-suspected-state-sponsor"),
                value.TryGetProperty("description", out var d) ? d.GetString() : null,
                L("cfr-target-category"), L("cfr-suspected-victims"),
                L("refs").Where(r => r.StartsWith("https://", StringComparison.OrdinalIgnoreCase)).ToList()));
        }
        return actors;
    }
}
