using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.Overwatch;

public sealed record WaybackRelease(int Id, DateOnly Date, string TileUrlTemplate);

// Historical satellite imagery (04-12-26): Esri's World Imagery Wayback, every published version
// of World Imagery since 20-02-14 (about 200), so a place can be seen as it was on a date and two
// dates compared with the same split slider as the Sentinel-2 scenes. The release list is Esri's
// public waybackconfig.json (no key), confirmed live 04-12-26; tiles load straight from
// wayback.maptiles.arcgis.com. Esri's terms apply to the imagery.
public sealed partial class WaybackImageryService(HttpClient httpClient, ILogger<WaybackImageryService> logger)
{
    private const string Config = "https://s3-us-west-2.amazonaws.com/config.maptiles.arcgis.com/waybackconfig.json";
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(12);
    // Static: the typed HttpClient service is created per use, and the list is the same for everyone.
    private static IReadOnlyList<WaybackRelease>? _cached;
    private static DateTimeOffset _cachedAt;

    public async Task<IReadOnlyList<WaybackRelease>> ReleasesAsync(CancellationToken cancellationToken = default)
    {
        if (_cached is not null && DateTimeOffset.UtcNow - _cachedAt < CacheFor) return _cached;
        try
        {
            var releases = Parse(await httpClient.GetStringAsync(Config, cancellationToken));
            if (releases.Count > 0) (_cached, _cachedAt) = (releases, DateTimeOffset.UtcNow);
            return releases;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "The Wayback release list didn't load");
            return _cached ?? [];
        }
    }

    // {"<release>": {"itemTitle": "World Imagery (Wayback 2023-08-31)", "itemURL": ".../tile/<release>/{level}/{row}/{col}"}}
    public static IReadOnlyList<WaybackRelease> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var releases = new List<WaybackRelease>();
        foreach (var item in doc.RootElement.EnumerateObject())
        {
            if (!int.TryParse(item.Name, out var id)) continue;
            var title = item.Value.TryGetProperty("itemTitle", out var t) ? t.GetString() : null;
            var url = item.Value.TryGetProperty("itemURL", out var u) ? u.GetString() : null;
            if (title is null || url is null || !url.StartsWith("https://", StringComparison.Ordinal)) continue;
            var date = DatePattern().Match(title);
            if (!date.Success || !DateOnly.TryParseExact(date.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            releases.Add(new WaybackRelease(id, day, url.Replace("{level}", "{z}").Replace("{row}", "{y}").Replace("{col}", "{x}")));
        }
        return releases.OrderByDescending(r => r.Date).ToList();
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}")]
    private static partial Regex DatePattern();
}
