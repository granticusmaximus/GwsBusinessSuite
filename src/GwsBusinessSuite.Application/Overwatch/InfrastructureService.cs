using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using GwsBusinessSuite.Application.Hazards;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.Overwatch;

// Infrastructure (04-12-26, after OpenInfraMap): power lines, substations, power plants, telecom
// masts and pipelines from OpenStreetMap through Overpass (OverpassClient, key-less, ODbL: credited
// on the globe). OpenInfraMap's own server publishes vector tiles with no terms for other apps, so
// the data is drawn here instead. Like mapped surveillance, only for a city-sized view or smaller,
// cached by view.
public sealed record InfrastructureLine(string Id, string Kind, string Title, IReadOnlyList<double[]> Path);

public sealed record InfrastructureView(IReadOnlyList<HazardFeature> Sites, IReadOnlyList<InfrastructureLine> Lines);

public sealed class InfrastructureService(HttpClient httpClient, ILogger<InfrastructureService> logger)
{
    public const double MaxSpanDegrees = 0.35;
    private const int MaxElements = 2500;
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, InfrastructureView View)> Cache = new();

    // Null when the view is too wide to ask.
    public async Task<InfrastructureView?> InViewAsync(double north, double south, double east, double west, CancellationToken cancellationToken = default)
    {
        if (north - south > MaxSpanDegrees || east - west > MaxSpanDegrees || east < west) return null;
        double Snap(double v, bool up) => (up ? Math.Ceiling(v / 0.05) : Math.Floor(v / 0.05)) * 0.05;
        var (s, w, n, e) = (Snap(south, false), Snap(west, false), Snap(north, true), Snap(east, true));
        var box = string.Create(CultureInfo.InvariantCulture, $"{s:0.00},{w:0.00},{n:0.00},{e:0.00}");
        if (Cache.TryGetValue(box, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromHours(6)) return cached.View;

        var query = $"[out:json][timeout:25];(way[\"power\"~\"^(line|minor_line|cable)$\"]({box});way[\"power\"=\"substation\"]({box});node[\"power\"=\"substation\"]({box});" +
                    $"way[\"power\"=\"plant\"]({box});node[\"power\"=\"plant\"]({box});node[\"man_made\"~\"^(mast|tower)$\"][\"tower:type\"=\"communication\"]({box});" +
                    $"way[\"man_made\"=\"pipeline\"]({box}););out geom {MaxElements};";
        if (await OverpassClient.QueryAsync(httpClient, query, TimeSpan.FromSeconds(25), cancellationToken) is not { } json)
        {
            logger.LogWarning("No Overpass server answered the infrastructure query");
            return cached.View ?? new InfrastructureView([], []);
        }
        var view = Parse(json);
        if (Cache.Count > 300) Cache.Clear();
        Cache[box] = (DateTimeOffset.UtcNow, view);
        return view;
    }

    public static InfrastructureView Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array) return new([], []);
        var sites = new List<HazardFeature>();
        var lines = new List<InfrastructureLine>();
        foreach (var element in elements.EnumerateArray())
        {
            var type = element.TryGetProperty("type", out var t) ? t.GetString() : null;
            var id = element.TryGetProperty("id", out var i) ? i.GetRawText() : null;
            if (type is null || id is null) continue;
            var tags = element.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Object ? tg : default;
            string? Tag(string name) => tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var geometry = new List<double[]>();
            if (element.TryGetProperty("geometry", out var g) && g.ValueKind == JsonValueKind.Array)
                foreach (var point in g.EnumerateArray())
                    if (point.TryGetProperty("lat", out var la) && point.TryGetProperty("lon", out var lo))
                        geometry.Add([Math.Round(lo.GetDouble(), 5), Math.Round(la.GetDouble(), 5)]);

            var power = Tag("power");
            var url = $"https://www.openstreetmap.org/{type}/{id}";
            if (type == "way" && (power is "line" or "minor_line" or "cable" || Tag("man_made") == "pipeline"))
            {
                if (geometry.Count < 2) continue;
                var pipeline = Tag("man_made") == "pipeline";
                var title = pipeline ? $"Pipeline{(Tag("substance") is { } what ? $" ({what})" : "")}"
                    : $"{(power == "cable" ? "Power cable" : "Power line")}{(Voltage(Tag("voltage")) is { } kv ? $", {kv}" : "")}";
                lines.Add(new InfrastructureLine($"osm-{type}-{id}", pipeline ? "pipeline" : "power-line", title, geometry));
                continue;
            }

            double lat, lon;
            if (type == "node" && element.TryGetProperty("lat", out var nlat) && element.TryGetProperty("lon", out var nlon)) (lat, lon) = (nlat.GetDouble(), nlon.GetDouble());
            else if (geometry.Count > 0) (lat, lon) = (geometry.Average(p => p[1]), geometry.Average(p => p[0]));
            else continue;

            var (kind, name) = power switch
            {
                "substation" => ("substation", "Substation"),
                "plant" => ("power-plant", $"Power plant{(Tag("plant:source") is { } source ? $" ({source})" : "")}"),
                _ => ("telecom", "Telecom mast"),
            };
            var details = new List<string>();
            if (Tag("name") is { } n) details.Add(n);
            if (Tag("operator") is { } op) details.Add($"Operated by {op}");
            if (Voltage(Tag("voltage")) is { } volts) details.Add(volts);
            if (Tag("plant:output:electricity") is { } output) details.Add($"Output {output}");
            details.Add("Mapped in OpenStreetMap; may be out of date");
            sites.Add(new HazardFeature($"osm-{type}-{id}", "infrastructure", name, string.Join(" · ", details), lat, lon,
                kind == "power-plant" ? "moderate" : "minor", url, null));
        }
        return new InfrastructureView(sites, lines);
    }

    // "400000;132000" -> "400 kV / 132 kV".
    internal static string? Voltage(string? volts)
    {
        if (string.IsNullOrWhiteSpace(volts)) return null;
        var parts = volts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN)
            .Where(n => !double.IsNaN(n) && n > 0)
            .Select(n => n >= 1000 ? string.Create(CultureInfo.InvariantCulture, $"{n / 1000:0.#} kV") : string.Create(CultureInfo.InvariantCulture, $"{n:0} V"))
            .Distinct()
            .ToList();
        return parts.Count > 0 ? string.Join(" / ", parts) : null;
    }
}
