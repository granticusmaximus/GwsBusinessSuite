using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.Overwatch;

// Submarine cables (04-12-26): TeleGeography's Submarine Cable Map, key-less public GeoJSON
// (www.submarinecablemap.com/api/v3/cable/cable-geo.json, about 750 KB; its robots.txt allows all).
// The data is CC BY-NC-SA 3.0, so the globe credits TeleGeography. Cables move rarely, so the
// parsed set is kept for a day, and coordinates are rounded to about 100 m to halve the payload.
public sealed record SubmarineCable(string Id, string Name, string Color, IReadOnlyList<IReadOnlyList<double[]>> Lines);

public sealed class SubmarineCableService(HttpClient httpClient, ILogger<SubmarineCableService> logger)
{
    private const string Url = "https://www.submarinecablemap.com/api/v3/cable/cable-geo.json";
    private static (DateTimeOffset At, IReadOnlyList<SubmarineCable> Cables)? _cache;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<IReadOnlyList<SubmarineCable>> AllAsync(CancellationToken cancellationToken = default)
    {
        if (_cache is { } fresh && DateTimeOffset.UtcNow - fresh.At < TimeSpan.FromDays(1)) return fresh.Cables;
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (_cache is { } again && DateTimeOffset.UtcNow - again.At < TimeSpan.FromDays(1)) return again.Cables;
            var cables = Parse(await httpClient.GetStringAsync(Url, cancellationToken));
            if (cables.Count > 0) _cache = (DateTimeOffset.UtcNow, cables);
            return cables;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "TeleGeography's cable map didn't answer");
            return _cache?.Cables ?? [];
        }
        finally
        {
            Gate.Release();
        }
    }

    // Features with id, name, color and a LineString or MultiLineString. One cable can be split
    // over several features (feature_id "-0", "-1"); they're merged by id.
    public static IReadOnlyList<SubmarineCable> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array) return [];
        var byId = new Dictionary<string, (string Name, string Color, List<IReadOnlyList<double[]>> Lines)>(StringComparer.Ordinal);
        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("properties", out var p) || !feature.TryGetProperty("geometry", out var g) || g.ValueKind != JsonValueKind.Object) continue;
            if (Text(p, "id") is not { } id || Text(p, "name") is not { } name) continue;
            var color = Text(p, "color") is { Length: 7 } c && c[0] == '#' && c.Skip(1).All(Uri.IsHexDigit) ? c : "#7fa3d9";
            if (!g.TryGetProperty("coordinates", out var coordinates)) continue;
            var lines = Text(g, "type") switch
            {
                "LineString" => [Line(coordinates)],
                "MultiLineString" => coordinates.EnumerateArray().Select(Line).ToList(),
                _ => new List<IReadOnlyList<double[]>>(),
            };
            if (!byId.TryGetValue(id, out var cable)) byId[id] = cable = (name, color, []);
            cable.Lines.AddRange(lines.Where(l => l.Count >= 2));
        }
        return byId.Where(kv => kv.Value.Lines.Count > 0)
            .Select(kv => new SubmarineCable(kv.Key, kv.Value.Name, kv.Value.Color, kv.Value.Lines))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<double[]> Line(JsonElement points)
    {
        var line = new List<double[]>();
        if (points.ValueKind != JsonValueKind.Array) return line;
        foreach (var point in points.EnumerateArray())
        {
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() < 2) continue;
            var lon = Math.Round(point[0].GetDouble(), 3);
            var lat = Math.Round(point[1].GetDouble(), 3);
            if (Math.Abs(lat) > 90 || Math.Abs(lon) > 180) continue;
            if (line.Count > 0 && line[^1][0] == lon && line[^1][1] == lat) continue;
            line.Add([lon, lat]);
        }
        return line;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;
}
