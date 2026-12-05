using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using GwsBusinessSuite.Application.Hazards;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.Overwatch;

// Mapped surveillance (04-12-26): CCTV cameras and licence-plate readers volunteers have mapped in
// OpenStreetMap (man_made=surveillance; surveillance:type, operator, camera:direction), from the
// Overpass API, key-less. Only for a metro-sized view or smaller (1.5 degrees since 05-12-26: at
// 0.35 Grant had to zoom in to street level to see any), cached by view, so panning doesn't hammer
// a shared community service.
public sealed class SurveillanceCameraService(HttpClient httpClient, ILogger<SurveillanceCameraService> logger)
{
    public const double MaxSpanDegrees = 1.5;
    private const int MaxNodes = 5000;
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<HazardFeature> Features)> Cache = new();

    // Null when the view is too wide to ask.
    public async Task<IReadOnlyList<HazardFeature>?> InViewAsync(double north, double south, double east, double west, CancellationToken cancellationToken = default)
    {
        if (north - south > MaxSpanDegrees || east - west > MaxSpanDegrees || east < west) return null;
        // Snap to a 0.1-degree grid so small pans reuse the answer.
        double Snap(double v, bool up) => (up ? Math.Ceiling(v / 0.1) : Math.Floor(v / 0.1)) * 0.1;
        var (s, w, n, e) = (Snap(south, false), Snap(west, false), Snap(north, true), Snap(east, true));
        var key = string.Create(CultureInfo.InvariantCulture, $"{s:0.00},{w:0.00},{n:0.00},{e:0.00}");
        if (Cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(30)) return cached.Features;

        var query = string.Create(CultureInfo.InvariantCulture,
            $"[out:json][timeout:40];node[\"man_made\"=\"surveillance\"]({s:0.00},{w:0.00},{n:0.00},{e:0.00});out body {MaxNodes};");
        try
        {
            // Several public Overpass servers in turn (04-12-26: the main one was failing).
            if (await OverpassClient.QueryAsync(httpClient, query, TimeSpan.FromSeconds(45), cancellationToken) is not { } json)
            {
                logger.LogWarning("No Overpass server answered the mapped surveillance query");
                return cached.Features ?? [];
            }
            var features = Parse(json);
            if (Cache.Count > 500) Cache.Clear();
            Cache[key] = (DateTimeOffset.UtcNow, features);
            return features;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "Overpass surveillance query failed");
            return cached.Features ?? [];
        }
    }

    public static IReadOnlyList<HazardFeature> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array) return [];
        var list = new List<HazardFeature>();
        foreach (var node in elements.EnumerateArray())
        {
            if (!node.TryGetProperty("id", out var id) || !node.TryGetProperty("lat", out var lat) || !node.TryGetProperty("lon", out var lon)) continue;
            var tags = node.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
            string? Tag(string name) => tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty(name, out var v) ? v.GetString() : null;
            var type = Tag("surveillance:type");
            var plateReader = string.Equals(type, "ALPR", StringComparison.OrdinalIgnoreCase);
            var title = plateReader ? "Licence-plate reader" : type is "guard" ? "Guard post" : "Surveillance camera";
            var details = new List<string>();
            if (Tag("operator") is { } op) details.Add($"Operated by {op}");
            if (Tag("surveillance") is { } zone) details.Add($"Watches a {zone} area");
            if ((Tag("camera:direction") ?? Tag("direction")) is { } direction) details.Add($"Faces {direction}{(double.TryParse(direction, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? "°" : "")}");
            if (Tag("camera:type") is { } cameraType) details.Add($"{cameraType} camera");
            details.Add("Mapped in OpenStreetMap; may be out of date");
            list.Add(new HazardFeature($"osm-surveillance-{id.GetRawText()}", "surveillance", title, string.Join(" · ", details),
                lat.GetDouble(), lon.GetDouble(), plateReader ? "moderate" : "minor",
                $"https://www.openstreetmap.org/node/{id.GetRawText()}", null));
        }
        return list;
    }
}
