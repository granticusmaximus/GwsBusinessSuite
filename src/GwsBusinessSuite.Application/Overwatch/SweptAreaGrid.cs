namespace GwsBusinessSuite.Application.Overwatch;

public sealed record SweptAreaCell(string Label, double Latitude, double Longitude, IReadOnlyList<double[][]> SweepMark);

public sealed record SweptAreaGrid(IReadOnlyList<double[][]> Lines, IReadOnlyList<SweptAreaCell> Cells)
{
    public static SweptAreaGrid? Between((double Lat, double Lon) first, (double Lat, double Lon) second, int divisions)
    {
        if (!Valid(first) || !Valid(second) || divisions is < 2 or > 8) return null;
        var north = Math.Max(first.Lat, second.Lat);
        var south = Math.Min(first.Lat, second.Lat);
        var delta = Normalize(second.Lon - first.Lon);
        if (north - south < 0.000001 || Math.Abs(delta) < 0.000001 || Math.Abs(delta) >= 180) return null;

        var west = delta >= 0 ? first.Lon : first.Lon + delta;
        var height = (north - south) / divisions;
        var width = Math.Abs(delta) / divisions;
        var lines = new List<double[][]>();
        var cells = new List<SweptAreaCell>();
        for (var row = 0; row <= divisions; row++)
        {
            var lat = north - row * height;
            lines.Add(Enumerable.Range(0, divisions + 1).Select(col => new[] { lat, Normalize(west + col * width) }).ToArray());
            var lon = Normalize(west + row * width);
            lines.Add([[south, lon], [north, lon]]);
            if (row == divisions) break;
            for (var col = 0; col < divisions; col++)
            {
                var centreLat = lat - height / 2;
                var centreLon = west + (col + 0.5) * width;
                var left = Normalize(centreLon - width * 0.2);
                var right = Normalize(centreLon + width * 0.2);
                var top = centreLat + height * 0.2;
                var bottom = centreLat - height * 0.2;
                cells.Add(new($"{(char)('A' + row)}{col + 1}", centreLat, Normalize(centreLon),
                    [[[top, left], [bottom, right]], [[bottom, left], [top, right]]]));
            }
        }
        return new(lines, cells);
    }

    private static bool Valid((double Lat, double Lon) point) =>
        point.Lat is > -90 and < 90 && point.Lon is >= -180 and <= 180;

    private static double Normalize(double lon) => (lon + 540) % 360 - 180;
}
