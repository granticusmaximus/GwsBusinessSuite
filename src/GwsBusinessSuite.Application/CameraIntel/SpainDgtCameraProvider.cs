using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.CameraIntel;

// Spain's DGT national road cameras (05-12-26), from its National Access Point (key-less DATEX II
// device publication): 1,982 cameras that day, each with a point and a JPEG on etraffic.dgt.es
// that DGT refreshes in place. The file is about 4 MB, so it's fetched at most every 12 hours.
public sealed class SpainDgtCameraProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<SpainDgtCameraProvider> logger) : ICameraFeedProvider
{
    private const string CacheKey = "camera-intel:dgt:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(12);

    public string SourceName => "DGT (Spain)";

    // Mainland Spain and the Balearics; the Canaries are outside DGT's network.
    public BoundingBox? Coverage { get; } = new(43.9, 35.9, 4.4, -9.4);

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
            await using var stream = await httpClient.GetStreamAsync("datex2/v3/dgt/DevicePublication/camaras_datex2_v37.xml", cancellationToken);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, Async = true });
            return Parse(await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken), SourceName);
        }
        catch (Exception ex) when (ex is HttpRequestException or XmlException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to fetch DGT cameras.");
            return [];
        }
    }

    public static IReadOnlyList<CameraFeed> Parse(XDocument document, string sourceName)
    {
        var cameras = new List<CameraFeed>();
        foreach (var device in document.Descendants().Where(e => e.Name.LocalName == "device"))
        {
            string? Value(string name) => device.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
            if (!string.Equals(Value("typeOfDevice"), "camera", StringComparison.OrdinalIgnoreCase)) continue;
            var id = (string?)device.Attribute("id");
            if (id is null || !System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{1,40}$")) continue;
            if (!double.TryParse(Value("latitude"), NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
                || !double.TryParse(Value("longitude"), NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
                || latitude is < 27 or > 44.5 || longitude is < -18.5 or > 5) continue;
            if (!Uri.TryCreate(Value("deviceUrl"), UriKind.Absolute, out var image) || image.Scheme != Uri.UriSchemeHttps
                || !image.Host.EndsWith("dgt.es", StringComparison.OrdinalIgnoreCase)) continue;
            var road = Value("roadName");
            var km = Value("kilometerPoint");
            var province = Value("province");
            var name = string.Join(" ", new[] { road, km is null ? null : "km " + km }.Where(p => !string.IsNullOrEmpty(p)));
            cameras.Add(new CameraFeed(
                Id: "dgt-" + id,
                Name: "Spain: " + (name.Length == 0 ? "Road camera " + id : name)
                      + (string.IsNullOrEmpty(province) ? string.Empty : $" ({CultureInfo.GetCultureInfo("es-ES").TextInfo.ToTitleCase(province.ToLowerInvariant())})"),
                Latitude: latitude,
                Longitude: longitude,
                StreamUrl: image.AbsoluteUri,
                StreamKind: CameraStreamKind.Snapshot,
                SourceName: sourceName,
                SourceAttributionUrl: "https://nap.dgt.es/"));
        }
        return cameras.DistinctBy(camera => camera.Id).ToList();
    }
}
