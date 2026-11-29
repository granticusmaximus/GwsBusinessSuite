using System.Collections.Concurrent;
using GwsBusinessSuite.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Tools by meaning as well as by words (29-11-26, Grant: "make SentinelGPT smarter"). An area's tools
// are offered when the request names one of its words; "how much do clients still owe me" names none
// of billing's. Now the request is also embedded with the server's embedding model and compared with
// each area (its name, description and keywords), and the closest area, with a second only as close,
// is offered too. Calibrated on 15 everyday requests that don't name their area (embeddinggemma,
// 29-11-26): the right area came first for 12, and chit-chat ("thanks, that's great", "what is 15% of
// 240") stayed under 0.33 against every area. A slow or missing model never holds the turn up: after
// 2.5 seconds, or a failure, the words decide alone (and the model isn't asked again for 5 minutes).
// Singleton for its area vectors; the turn hands it the server's Ollama (which may be transient).
public sealed class SentinelAreaRouter(ILogger<SentinelAreaRouter> logger)
{
    public const string Model = "embeddinggemma";
    public const double Bar = 0.34;
    public const double Margin = 0.05;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan RestAfterFailure = TimeSpan.FromMinutes(5);
    private const int ShortestRequest = 8;

    private readonly ConcurrentDictionary<string, float[]> _areaVectors = new(StringComparer.Ordinal);
    private DateTimeOffset _restUntil = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<string>> AreasForAsync(string message, IReadOnlyList<SentinelAgentArea> areas, IOllamaService ollama, CancellationToken cancellationToken)
    {
        var routed = areas.Where(area => !area.Always).ToList();
        if (message.Trim().Length < ShortestRequest || routed.Count == 0 || DateTimeOffset.UtcNow < _restUntil) return [];
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(Wait);
        try
        {
            var missing = routed.Where(area => !_areaVectors.ContainsKey(Describe(area))).ToList();
            var vectors = await ollama.EmbedAsync(Model, [message.Trim(), .. missing.Select(Describe)], wait.Token);
            if (vectors.Count != missing.Count + 1) return [];
            for (var i = 0; i < missing.Count; i++) _areaVectors[Describe(missing[i])] = vectors[i + 1];
            return Pick(vectors[0], routed.Select(area => (area.Name, _areaVectors[Describe(area)])));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _restUntil = DateTimeOffset.UtcNow + RestAfterFailure;
            logger.LogDebug(ex, "SentinelGPT: tools chosen by words only (no embeddings for a few minutes)");
            return [];
        }
    }

    // The closest area when it clears the bar, and the next when it's within the margin of it.
    public static IReadOnlyList<string> Pick(float[] request, IEnumerable<(string Name, float[] Vector)> areas)
    {
        var ranked = areas.Select(area => (area.Name, Score: Cosine(request, area.Vector)))
            .OrderByDescending(area => area.Score)
            .Take(2)
            .ToList();
        if (ranked.Count == 0 || ranked[0].Score < Bar) return [];
        return ranked.Count > 1 && ranked[1].Score >= Bar && ranked[0].Score - ranked[1].Score <= Margin
            ? [ranked[0].Name, ranked[1].Name]
            : [ranked[0].Name];
    }

    // What an area is, in the words it's compared with.
    public static string Describe(SentinelAgentArea area) => $"{area.Name}: {area.About}. {string.Join(", ", area.Words)}";

    public static double Cosine(float[] a, float[] b)
    {
        if (a.Length == 0 || a.Length != b.Length) return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}
