using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.CameraIntel;

// The City of Seattle's own traffic cameras (05-12-26), key-less, from the map data behind
// seattle.gov/travelers: 314 sites that day. Only SDOT's are taken (Type "sdot"); the state's
// cameras on that map are already shown through WSDOT. Images are seattle.gov/trafficcams/images/<file>.
public sealed class SeattleTrafficCameraProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<SeattleTrafficCameraProvider> logger) : ICameraFeedProvider
{
    private const string CacheKey = "camera-intel:seattle:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);

    public string SourceName => "Seattle DOT";

    public BoundingBox? Coverage { get; } = new(47.8, 47.4, -122.2, -122.5);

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
            return Parse(await httpClient.GetStringAsync("Travelers/api/Map/Data?zoomId=13&type=2", cancellationToken), SourceName);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch Seattle traffic cameras.");
            return [];
        }
    }

    public static IReadOnlyList<CameraFeed> Parse(string json, string sourceName)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root["Features"] is not JsonArray features) return [];
        var cameras = new List<CameraFeed>();
        foreach (var feature in features)
        {
            if (feature is not JsonObject site || site["PointCoordinate"] is not JsonArray { Count: >= 2 } point
                || Number(point[0]) is not { } latitude || Number(point[1]) is not { } longitude
                || latitude is < 47.3 or > 47.9 || longitude is < -122.6 or > -122.1
                || site["Cameras"] is not JsonArray list) continue;
            foreach (var entry in list)
            {
                if (entry is not JsonObject camera || !string.Equals(Text(camera["Type"]), "sdot", StringComparison.OrdinalIgnoreCase)) continue;
                var id = Text(camera["Id"]);
                var file = Text(camera["ImageUrl"]);
                if (id is null || file is null || !System.Text.RegularExpressions.Regex.IsMatch(file, @"^[A-Za-z0-9_.-]{1,120}\.jpg$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                var description = Text(camera["Description"])?.Trim();
                cameras.Add(new CameraFeed(
                    Id: "seattle-" + id,
                    Name: "Seattle: " + (string.IsNullOrEmpty(description) ? id : description),
                    Latitude: latitude,
                    Longitude: longitude,
                    StreamUrl: "https://www.seattle.gov/trafficcams/images/" + file,
                    StreamKind: CameraStreamKind.Snapshot,
                    SourceName: sourceName,
                    SourceAttributionUrl: "https://web.seattle.gov/Travelers/"));
            }
        }
        return cameras.DistinctBy(camera => camera.Id).ToList();
    }

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
