using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.CameraIntel;

// OpenTrafficCamMap (05-12-26): a crowdsourced, MIT-licensed list of US DOT cameras on GitHub
// (AidanWelch/OpenTrafficCamMap, cameras/USA.json, updated that day). Used only for states whose
// own camera list needs a key or refuses automated requests: Indiana (INDOT images on
// public.carsprogram.org), Ohio (ODOT's itscameras.dot.state.oh.us) and Tennessee (TDOT SmartWay's
// live HLS on *.skyvdn.com). Every image and stream answered key-less that day; the agencies serve
// them for public viewing. The other states in the list come from their agencies directly.
public sealed class OpenTrafficCamMapProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<OpenTrafficCamMapProvider> logger) : ICameraFeedProvider
{
    private const string CacheKey = "camera-intel:otcm:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);

    // State name in the list -> two-letter code, for the states taken from it.
    public static readonly IReadOnlyDictionary<string, string> States = new Dictionary<string, string>
    {
        ["Indiana"] = "IN",
        ["Ohio"] = "OH",
        ["Tennessee"] = "TN",
    };

    private static readonly string[] AllowedHostSuffixes =
        ["public.carsprogram.org", "itscameras.dot.state.oh.us", "trimarc.org", "skyvdn.com"];

    public string SourceName => "OpenTrafficCamMap";

    public BoundingBox? Coverage { get; } = new(42.4, 34.9, -80.4, -90.4);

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
            return Parse(await httpClient.GetStringAsync("AidanWelch/OpenTrafficCamMap/master/cameras/USA.json", cancellationToken), SourceName);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch OpenTrafficCamMap.");
            return [];
        }
    }

    public static IReadOnlyList<CameraFeed> Parse(string json, string sourceName)
    {
        if (JsonNode.Parse(json) is not JsonObject root) return [];
        var cameras = new List<CameraFeed>();
        foreach (var (state, code) in States)
        {
            if (root[state] is not JsonObject counties) continue;
            foreach (var (_, list) in counties)
            {
                if (list is not JsonArray entries) continue;
                foreach (var entry in entries)
                {
                    if (entry is not JsonObject camera || Number(camera["latitude"]) is not { } latitude || Number(camera["longitude"]) is not { } longitude
                        || latitude is < 24 or > 50 || longitude is < -125 or > -66) continue;
                    if (!Uri.TryCreate(Text(camera["url"]), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0
                        || !AllowedHostSuffixes.Any(suffix => url.Host.Equals(suffix, StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var hls = string.Equals(Text(camera["format"]), "M3U8", StringComparison.OrdinalIgnoreCase) || url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
                    var canonical = new UriBuilder(url) { Port = -1 }.Uri.AbsoluteUri;
                    var description = Text(camera["description"])?.Trim();
                    cameras.Add(new CameraFeed(
                        Id: $"otcm-{code.ToLowerInvariant()}-{Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)))[..12].ToLowerInvariant()}",
                        Name: $"{state}: {(string.IsNullOrEmpty(description) ? "Traffic camera" : description)}",
                        Latitude: latitude,
                        Longitude: longitude,
                        StreamUrl: canonical,
                        StreamKind: hls ? CameraStreamKind.Hls : CameraStreamKind.Snapshot,
                        SourceName: sourceName,
                        SourceAttributionUrl: "https://github.com/AidanWelch/OpenTrafficCamMap"));
                }
            }
        }
        return cameras.DistinctBy(camera => camera.StreamUrl).ToList();
    }

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
