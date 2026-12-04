namespace GwsBusinessSuite.Application.Overwatch;

// Shadow geolocation (04-12-26), after Bellingcat's ShadowFinder (MIT): an object of height H
// casting a shadow of length L means the sun stood at elevation atan(H / L). At a known moment, every
// place where the sun stands at that elevation lies on one circle around the subsolar point (where
// the sun is straight overhead), so a photo's shadow and time narrow its location to a band. Several
// shadows of the same place at different times overlap to a much smaller area. Only works for a
// shadow on level ground; the tolerance covers measurement error.
public sealed record ShadowObservation(DateTimeOffset TakenAtUtc, double SunElevationDegrees, double ToleranceDegrees);

// One latitude row of the band: longitudes from West to East at latitude Lat (cells of Step degrees).
public sealed record ShadowBandRow(double Lat, double West, double East);

public static class ShadowGeolocation
{
    // Sun elevation in degrees from an object's height and its shadow's length (any one unit).
    public static double ElevationFromShadow(double objectHeight, double shadowLength) =>
        objectHeight <= 0 || shadowLength <= 0 ? double.NaN : Math.Atan(objectHeight / shadowLength) * 180 / Math.PI;

    // The tolerance in elevation for a relative error in the measured ratio (0.05 = 5%).
    public static double ToleranceFor(double objectHeight, double shadowLength, double relativeError)
    {
        var ratio = objectHeight / shadowLength;
        var low = Math.Atan(ratio * (1 - relativeError)) * 180 / Math.PI;
        var high = Math.Atan(ratio * (1 + relativeError)) * 180 / Math.PI;
        return (high - low) / 2;
    }

    // The sun's elevation in degrees at a place and moment, from the SUN & SHADOW tool's own NOAA
    // equations (SunPosition), so both tools agree.
    public static double SunElevation(double lat, double lon, DateTimeOffset utc) => SunPosition.At(lat, lon, utc).ElevationDegrees;

    public static bool Matches(ShadowObservation observation, double lat, double lon) =>
        Math.Abs(SunElevation(lat, lon, observation.TakenAtUtc) - observation.SunElevationDegrees) <= observation.ToleranceDegrees;

    // Where every observation holds, as runs of grid cells per latitude row. With one observation
    // it's the band; with several, where the bands overlap.
    public static IReadOnlyList<ShadowBandRow> Band(IReadOnlyList<ShadowObservation> observations, double step = 0.5)
    {
        var rows = new List<ShadowBandRow>();
        if (observations.Count == 0) return rows;
        for (var lat = -90 + step / 2; lat < 90; lat += step)
        {
            double? runStart = null;
            for (var lon = -180 + step / 2; lon < 180 + step; lon += step)
            {
                var inside = lon < 180 && observations.All(o => Matches(o, lat, lon));
                if (inside && runStart is null) runStart = lon - step / 2;
                else if (!inside && runStart is { } start)
                {
                    rows.Add(new ShadowBandRow(Math.Round(lat, 4), start, Math.Round(lon - step / 2, 4)));
                    runStart = null;
                }
            }
        }
        return rows;
    }
}
