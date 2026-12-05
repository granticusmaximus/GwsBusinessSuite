using System.Globalization;

namespace GwsBusinessSuite.Application.Overwatch;

// "Open this spot in" (04-12-26, after ShadowFinder Web and Urban Explorer): the same point in other
// map services, each opened on its own site in the browser (no keys). Satellite views where the
// service has one, zoomed to street level.
public static class ExternalMapLinks
{
    public sealed record Link(string Name, string Url);

    public static IReadOnlyList<Link> For(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) || Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180) return [];
        var lat = latitude.ToString("0.######", CultureInfo.InvariantCulture);
        var lon = longitude.ToString("0.######", CultureInfo.InvariantCulture);
        return
        [
            new("Google Maps", $"https://www.google.com/maps/@?api=1&map_action=map&center={lat},{lon}&zoom=18&basemap=satellite"),
            new("Street View", $"https://www.google.com/maps/@?api=1&map_action=pano&viewpoint={lat},{lon}"),
            new("Google Earth", $"https://earth.google.com/web/@{lat},{lon},300a,800d,35y,0h,0t,0r"),
            new("Bing", $"https://www.bing.com/maps?cp={lat}~{lon}&lvl=18&style=a"),
            new("Apple Maps", $"https://maps.apple.com/?ll={lat},{lon}&z=18&t=k"),
            new("OpenStreetMap", $"https://www.openstreetmap.org/?mlat={lat}&mlon={lon}#map=18/{lat}/{lon}"),
        ];
    }
}
