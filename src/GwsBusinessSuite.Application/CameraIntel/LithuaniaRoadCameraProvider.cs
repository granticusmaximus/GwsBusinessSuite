using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.CameraIntel;

// Lithuania's road cameras (05-12-26), from eismoinfo.lt (the Lithuanian Transport Safety
// Administration's traffic site, key-less): 311 cameras that day, each with the newest image at
// image-provider/camera/last?id=<id>. Positions are in the national grid LKS-94 (EPSG:3346), so
// they're converted to latitude/longitude here.
public sealed class LithuaniaRoadCameraProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<LithuaniaRoadCameraProvider> logger) : ICameraFeedProvider
{
    private const string CacheKey = "camera-intel:lithuania:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);

    public string SourceName => "Eismoinfo (Lithuania)";

    public BoundingBox? Coverage { get; } = new(56.5, 53.8, 26.9, 20.9);

    public async Task<IReadOnlyList<CameraFeed>> GetCamerasAsync(BoundingBox bbox, CancellationToken cancellationToken = default)
    {
        if (!cache.TryGetValue(CacheKey, out IReadOnlyList<CameraFeed>? all) || all is null)
        {
            all = await FetchAllAsync(cancellationToken);
            if (all.Count > 0) cache.Set(CacheKey, all, CacheDuration);
        }
        return all.Where(camera => bbox.Contains(camera.Latitude, camera.Longitude)).ToList();
    }

    private async Task<IReadOnlyList<CameraFeed>> FetchAllAsync(CancellationToken cancellationToken)
    {
        try
        {
            return Parse(await httpClient.GetStringAsync("eismoinfo-backend/camera-info-table", cancellationToken), SourceName);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch Lithuanian road cameras.");
            return [];
        }
    }

    public static IReadOnlyList<CameraFeed> Parse(string json, string sourceName)
    {
        if (JsonNode.Parse(json) is not JsonArray rows) return [];
        var cameras = new List<CameraFeed>();
        foreach (var row in rows)
        {
            if (row is not JsonObject item || Number(item["id"]) is not { } idNumber
                || Number(item["x"]) is not { } easting || Number(item["y"]) is not { } northing) continue;
            var (latitude, longitude) = Lks94ToWgs84(easting, northing);
            if (latitude is < 53.5 or > 56.8 || longitude is < 20.5 or > 27.2) continue;
            var id = ((long)idNumber).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var name = Text(item["name"])?.Trim();
            var road = Text(item["roadName"])?.Trim();
            cameras.Add(new CameraFeed(
                Id: "lt-" + id,
                Name: "Lithuania: " + (string.IsNullOrEmpty(name) ? "Road camera " + id : name) + (string.IsNullOrEmpty(road) ? string.Empty : $" ({road})"),
                Latitude: latitude,
                Longitude: longitude,
                StreamUrl: $"https://eismoinfo.lt/eismoinfo-backend/image-provider/camera/last?id={id}",
                StreamKind: CameraStreamKind.Snapshot,
                SourceName: sourceName,
                SourceAttributionUrl: "https://eismoinfo.lt/"));
        }
        return cameras.DistinctBy(camera => camera.Id).ToList();
    }

    // Inverse transverse Mercator on GRS80: central meridian 24 E, scale 0.9998, false easting
    // 500,000 m (the definition of LKS-94). Accurate to well under a metre for Lithuania.
    public static (double Latitude, double Longitude) Lks94ToWgs84(double easting, double northing)
    {
        const double a = 6378137.0, f = 1 / 298.257222101, k0 = 0.9998, lon0 = 24.0 * Math.PI / 180, falseEasting = 500000.0;
        var e2 = f * (2 - f);
        var ep2 = e2 / (1 - e2);
        var m = northing / k0;
        var mu = m / (a * (1 - e2 / 4 - 3 * e2 * e2 / 64 - 5 * e2 * e2 * e2 / 256));
        var e1 = (1 - Math.Sqrt(1 - e2)) / (1 + Math.Sqrt(1 - e2));
        var phi1 = mu + (3 * e1 / 2 - 27 * Math.Pow(e1, 3) / 32) * Math.Sin(2 * mu)
                      + (21 * e1 * e1 / 16 - 55 * Math.Pow(e1, 4) / 32) * Math.Sin(4 * mu)
                      + (151 * Math.Pow(e1, 3) / 96) * Math.Sin(6 * mu)
                      + (1097 * Math.Pow(e1, 4) / 512) * Math.Sin(8 * mu);
        var sin = Math.Sin(phi1);
        var cos = Math.Cos(phi1);
        var tan = Math.Tan(phi1);
        var n1 = a / Math.Sqrt(1 - e2 * sin * sin);
        var t1 = tan * tan;
        var c1 = ep2 * cos * cos;
        var r1 = a * (1 - e2) / Math.Pow(1 - e2 * sin * sin, 1.5);
        var d = (easting - falseEasting) / (n1 * k0);
        var lat = phi1 - n1 * tan / r1 * (d * d / 2 - (5 + 3 * t1 + 10 * c1 - 4 * c1 * c1 - 9 * ep2) * Math.Pow(d, 4) / 24
                  + (61 + 90 * t1 + 298 * c1 + 45 * t1 * t1 - 252 * ep2 - 3 * c1 * c1) * Math.Pow(d, 6) / 720);
        var lon = lon0 + (d - (1 + 2 * t1 + c1) * Math.Pow(d, 3) / 6
                  + (5 - 2 * c1 + 28 * t1 - 3 * c1 * c1 + 8 * ep2 + 24 * t1 * t1) * Math.Pow(d, 5) / 120) / cos;
        return (lat * 180 / Math.PI, lon * 180 / Math.PI);
    }

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
