using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.CameraIntel;

// ALERTCalifornia (UC San Diego) wildfire cameras (05-12-26), key-less: its public camera list
// (1,310 cameras that day, mostly California plus Nevada and Oregon) and, per camera,
// public-camera-data/<id>/latest-frame.jpg, which redirects to the newest frame (about a minute
// old). Cameras with no frame in the last day are left out.
public sealed class AlertCaliforniaCameraProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    TimeProvider timeProvider,
    ILogger<AlertCaliforniaCameraProvider> logger) : ICameraFeedProvider
{
    private const string CacheKey = "camera-intel:alertcalifornia:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(3);

    public string SourceName => "ALERTCalifornia";

    public BoundingBox? Coverage { get; } = new(46.3, 32.4, -114.0, -124.6);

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
            return Parse(await httpClient.GetStringAsync("public-camera-data/all_cameras-v3.json", cancellationToken), SourceName, timeProvider.GetUtcNow());
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch ALERTCalifornia cameras.");
            return [];
        }
    }

    public static IReadOnlyList<CameraFeed> Parse(string json, string sourceName, DateTimeOffset now)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root["features"] is not JsonArray features) return [];
        var cameras = new List<CameraFeed>();
        foreach (var feature in features)
        {
            if (feature is not JsonObject item || item["properties"] is not JsonObject props
                || item["geometry"] is not JsonObject geometry || geometry["coordinates"] is not JsonArray { Count: >= 2 } point
                || Number(point[0]) is not { } longitude || Number(point[1]) is not { } latitude
                || latitude is < -90 or > 90 || longitude is < -180 or > 180) continue;
            var id = Text(props["id"]);
            if (id is null || !System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{1,80}$")) continue;
            if (Number(props["last_frame_ts"]) is { } lastFrame && now - DateTimeOffset.FromUnixTimeSeconds((long)lastFrame) > TimeSpan.FromDays(1)) continue;
            var name = Text(props["name"])?.Trim();
            var state = Text(props["state"])?.Trim();
            cameras.Add(new CameraFeed(
                Id: "alertca-" + id,
                Name: $"Wildfire camera: {(string.IsNullOrEmpty(name) ? id : name)}{(string.IsNullOrEmpty(state) ? "" : $" ({state})")}",
                Latitude: latitude,
                Longitude: longitude,
                StreamUrl: $"https://cameras.alertcalifornia.org/public-camera-data/{id}/latest-frame.jpg",
                StreamKind: CameraStreamKind.Snapshot,
                SourceName: sourceName,
                SourceAttributionUrl: "https://alertcalifornia.org/"));
        }
        return cameras.DistinctBy(camera => camera.Id).ToList();
    }

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
