using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.CameraIntel;

// Maryland SHA's CHART traffic cameras (05-12-26), key-less: chart.maryland.gov/DataFeeds/
// GetCamerasJson lists every camera (553 that day, Maryland plus the DC area) with its streaming
// server (cctvIp, a *.sha.maryland.gov host). CHART's own public video page plays
// https://<cctvIp>/rtplive/<id>/playlist.m3u8, which answered as live HLS that day.
public sealed class MarylandChartCameraProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<MarylandChartCameraProvider> logger) : ICameraFeedProvider
{
    private const string CacheKey = "camera-intel:md-chart:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);

    public string SourceName => "Maryland CHART";

    public BoundingBox? Coverage { get; } = new(39.8, 37.8, -75.0, -79.6);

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
            return Parse(await httpClient.GetStringAsync("DataFeeds/GetCamerasJson", cancellationToken), SourceName);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch Maryland CHART cameras.");
            return [];
        }
    }

    public static IReadOnlyList<CameraFeed> Parse(string json, string sourceName)
    {
        if (JsonNode.Parse(json) is not JsonArray rows) return [];
        var cameras = new List<CameraFeed>();
        foreach (var row in rows)
        {
            if (row is not JsonObject item) continue;
            var id = Text(item["id"]);
            var host = Text(item["cctvIp"]);
            if (id is null || !System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-f]{16,64}$")
                || host is null || !host.EndsWith(".sha.maryland.gov", StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(host, "^[a-z0-9.-]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                || !string.Equals(Text(item["commMode"]), "ONLINE", StringComparison.OrdinalIgnoreCase)
                || Number(item["lat"]) is not { } latitude || Number(item["lon"]) is not { } longitude
                || latitude is < 37 or > 40.5 || longitude is < -80 or > -74.5) continue;
            var name = Text(item["description"])?.Trim() ?? Text(item["name"])?.Trim() ?? "Traffic camera";
            cameras.Add(new CameraFeed(
                Id: "md-chart-" + id,
                Name: "Maryland: " + name,
                Latitude: latitude,
                Longitude: longitude,
                StreamUrl: $"https://{host.ToLowerInvariant()}/rtplive/{id}/playlist.m3u8",
                StreamKind: CameraStreamKind.Hls,
                SourceName: sourceName,
                SourceAttributionUrl: "https://chart.maryland.gov/"));
        }
        return cameras.DistinctBy(camera => camera.Id).ToList();
    }

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
