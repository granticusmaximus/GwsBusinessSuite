using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.CameraIntel;

// The City of Austin's traffic cameras (05-12-26), from its open-data portal (Socrata dataset
// b4k4-adkb, key-less): each camera that's switched on has a current JPEG on
// cctv.austinmobility.io (answered that day).
public sealed class AustinTrafficCameraProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<AustinTrafficCameraProvider> logger) : ICameraFeedProvider
{
    private const string CacheKey = "camera-intel:austin:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);

    public string SourceName => "City of Austin";

    public BoundingBox? Coverage { get; } = new(30.7, 29.9, -97.3, -98.2);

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
            return Parse(await httpClient.GetStringAsync("resource/b4k4-adkb.json?$limit=5000&camera_status=TURNED_ON", cancellationToken), SourceName);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch City of Austin traffic cameras.");
            return [];
        }
    }

    public static IReadOnlyList<CameraFeed> Parse(string json, string sourceName)
    {
        if (JsonNode.Parse(json) is not JsonArray rows) return [];
        var cameras = new List<CameraFeed>();
        foreach (var row in rows)
        {
            if (row is not JsonObject item || item["location"] is not JsonObject location
                || location["coordinates"] is not JsonArray { Count: >= 2 } point
                || Number(point[0]) is not { } longitude || Number(point[1]) is not { } latitude
                || latitude is < 29.5 or > 31 || longitude is < -98.5 or > -97) continue;
            if (!string.Equals(Text(item["camera_status"]), "TURNED_ON", StringComparison.OrdinalIgnoreCase)) continue;
            var image = Text(item["screenshot_address"]);
            if (!Uri.TryCreate(image, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;
            var id = Text(item["camera_id"]) ?? Path.GetFileNameWithoutExtension(uri.AbsolutePath);
            var name = Text(item["location_name"])?.Trim();
            cameras.Add(new CameraFeed(
                Id: "austin-" + id,
                Name: "Austin: " + (string.IsNullOrEmpty(name) ? "Traffic camera " + id : name),
                Latitude: latitude,
                Longitude: longitude,
                StreamUrl: uri.AbsoluteUri,
                StreamKind: CameraStreamKind.Snapshot,
                SourceName: sourceName,
                SourceAttributionUrl: "https://data.austintexas.gov/Transportation-and-Mobility/Traffic-Cameras/b4k4-adkb"));
        }
        return cameras.DistinctBy(camera => camera.Id).ToList();
    }

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
