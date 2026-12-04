using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed record ImportedMapNote(string Kind, string Title, string Body, string? Color, string? Category, IReadOnlyList<MapNotePoint> Points);

// Map notes in and out of the common map formats (04-12-26, after Urban Explorer): KML and KMZ
// (Google Earth, My Maps) and GeoJSON. Points become pins and polygons become areas; lines and
// other shapes are skipped. Imports are capped like Urban Explorer's (2,000 placemarks).
public static class MapNoteFiles
{
    public const int MaxImported = 2000;
    public const long MaxFileBytes = 25 * 1024 * 1024;
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";

    public static string ToGeoJson(IEnumerable<MapNoteView> notes)
    {
        var features = notes.Select(n => new Dictionary<string, object?>
        {
            ["type"] = "Feature",
            ["properties"] = new Dictionary<string, object?>
            {
                ["title"] = n.Title, ["note"] = n.Body, ["color"] = n.Color, ["status"] = n.Status, ["rating"] = n.Rating, ["category"] = n.Category,
            },
            ["geometry"] = n.Kind == MapNoteKinds.Area
                ? new Dictionary<string, object?> { ["type"] = "Polygon", ["coordinates"] = new[] { Ring(n.Points) } }
                : new Dictionary<string, object?> { ["type"] = "Point", ["coordinates"] = new[] { n.Points[0].Longitude, n.Points[0].Latitude } },
        });
        return JsonSerializer.Serialize(new { type = "FeatureCollection", features }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static double[][] Ring(IReadOnlyList<MapNotePoint> points) =>
        points.Append(points[0]).Select(p => new[] { p.Longitude, p.Latitude }).ToArray();

    public static string ToKml(IEnumerable<MapNoteView> notes, string documentName)
    {
        static string Coordinates(IEnumerable<MapNotePoint> points) =>
            string.Join(' ', points.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Longitude},{p.Latitude},0")));
        var placemarks = notes.Select(n => new XElement(Kml + "Placemark",
            new XElement(Kml + "name", n.Title),
            new XElement(Kml + "description", string.Join("\n", new[] { n.Body, MapNoteStatuses.Label(n.Status), n.Category, n.Rating > 0 ? new string('★', n.Rating) : null }
                .Where(v => !string.IsNullOrWhiteSpace(v)))),
            n.Kind == MapNoteKinds.Area
                ? new XElement(Kml + "Polygon", new XElement(Kml + "outerBoundaryIs", new XElement(Kml + "LinearRing",
                    new XElement(Kml + "coordinates", Coordinates(n.Points.Append(n.Points[0]))))))
                : new XElement(Kml + "Point", new XElement(Kml + "coordinates", Coordinates(n.Points.Take(1))))));
        var doc = new XDocument(new XElement(Kml + "kml", new XElement(Kml + "Document", new XElement(Kml + "name", documentName), placemarks)));
        return doc.Declaration + doc.ToString();
    }

    // By the file's name: .kml, .kmz or .geojson/.json. Throws FormatException for anything else.
    public static IReadOnlyList<ImportedMapNote> Parse(string fileName, byte[] content)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension switch
        {
            ".kml" => ParseKml(Encoding.UTF8.GetString(content)),
            ".kmz" => ParseKmz(content),
            ".geojson" or ".json" => ParseGeoJson(Encoding.UTF8.GetString(content)),
            _ => throw new FormatException("Import a .kml, .kmz or .geojson file."),
        };
    }

    public static IReadOnlyList<ImportedMapNote> ParseKmz(byte[] content)
    {
        using var zip = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        var entry = zip.Entries.FirstOrDefault(e => e.FullName.Equals("doc.kml", StringComparison.OrdinalIgnoreCase))
            ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
            ?? throw new FormatException("That KMZ has no KML inside.");
        if (entry.Length > MaxFileBytes) throw new FormatException("That KMZ's map is too large.");
        using var reader = new StreamReader(entry.Open());
        return ParseKml(reader.ReadToEnd());
    }

    public static IReadOnlyList<ImportedMapNote> ParseKml(string text)
    {
        // No DTDs or external entities: a KML is plain XML.
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var doc = XDocument.Load(reader);
        var notes = new List<ImportedMapNote>();
        foreach (var placemark in doc.Descendants().Where(e => e.Name.LocalName == "Placemark"))
        {
            if (notes.Count >= MaxImported) break;
            string? Child(string name) => placemark.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
            var title = Truncate(Child("name") is { Length: > 0 } n ? n : "Imported pin", 80);
            var body = Truncate(Child("description") ?? string.Empty, 2000);
            var folder = placemark.Ancestors().FirstOrDefault(a => a.Name.LocalName == "Folder")?.Elements().FirstOrDefault(e => e.Name.LocalName == "name")?.Value.Trim();
            var point = placemark.Descendants().FirstOrDefault(e => e.Name.LocalName == "Point");
            var polygon = placemark.Descendants().FirstOrDefault(e => e.Name.LocalName == "Polygon");
            if (point is not null && ParseCoordinates(Coordinates(point)) is { Count: > 0 } pinPoints)
                notes.Add(new ImportedMapNote(MapNoteKinds.Pin, title, body, null, folder, [pinPoints[0]]));
            else if (polygon is not null)
            {
                var outer = polygon.Descendants().FirstOrDefault(e => e.Name.LocalName == "outerBoundaryIs") ?? polygon;
                var ring = DropClosingPoint(ParseCoordinates(Coordinates(outer)));
                if (ring.Count >= 3) notes.Add(new ImportedMapNote(MapNoteKinds.Area, title, body, null, folder, ring.Take(MapNoteService.MaxAreaPoints).ToList()));
            }
        }
        return notes;
    }

    public static IReadOnlyList<ImportedMapNote> ParseGeoJson(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var features = root.TryGetProperty("features", out var f) && f.ValueKind == JsonValueKind.Array ? f.EnumerateArray().ToList()
            : root.TryGetProperty("type", out var t) && t.GetString() == "Feature" ? [root] : [];
        var notes = new List<ImportedMapNote>();
        foreach (var feature in features.Take(MaxImported))
        {
            if (!feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object) continue;
            var props = feature.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            string? Prop(params string[] names) => props.ValueKind != JsonValueKind.Object ? null
                : names.Select(n => props.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            var title = Truncate(Prop("title", "name") ?? "Imported pin", 80);
            var body = Truncate(Prop("note", "description") ?? string.Empty, 2000);
            var type = geometry.TryGetProperty("type", out var gt) ? gt.GetString() : null;
            var coordinates = geometry.TryGetProperty("coordinates", out var c) ? c : default;
            if (type == "Point" && Position(coordinates) is { } pin)
                notes.Add(new ImportedMapNote(MapNoteKinds.Pin, title, body, Prop("color"), Prop("category"), [pin]));
            else if (type == "Polygon" && coordinates.ValueKind == JsonValueKind.Array && coordinates.GetArrayLength() > 0)
            {
                var ring = DropClosingPoint(coordinates[0].EnumerateArray().Select(Position).OfType<MapNotePoint>().ToList());
                if (ring.Count >= 3) notes.Add(new ImportedMapNote(MapNoteKinds.Area, title, body, Prop("color"), Prop("category"), ring.Take(MapNoteService.MaxAreaPoints).ToList()));
            }
        }
        return notes;
    }

    private static MapNotePoint? Position(JsonElement position) =>
        position.ValueKind == JsonValueKind.Array && position.GetArrayLength() >= 2
        && position[0].TryGetDouble(out var lon) && position[1].TryGetDouble(out var lat)
            ? new MapNotePoint(lat, lon) : null;

    private static string Coordinates(XElement element) =>
        element.Descendants().FirstOrDefault(e => e.Name.LocalName == "coordinates")?.Value ?? string.Empty;

    // KML coordinates: "lon,lat[,alt]" tuples separated by whitespace.
    private static List<MapNotePoint> ParseCoordinates(string text) =>
        text.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(tuple => tuple.Split(','))
            .Where(parts => parts.Length >= 2)
            .Select(parts => double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ? new MapNotePoint(lat, lon) : null)
            .OfType<MapNotePoint>()
            .ToList();

    private static List<MapNotePoint> DropClosingPoint(List<MapNotePoint> ring) =>
        ring.Count > 1 && ring[0] == ring[^1] ? ring[..^1] : ring;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
