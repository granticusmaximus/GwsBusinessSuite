using System.Globalization;
using System.Text;

namespace GwsBusinessSuite.Infrastructure.Services;

// A small EXIF reader (04-12-26) for the Toolbox's file metadata check: the TIFF structure inside a
// JPEG's APP1 "Exif" segment or a PNG's eXIf chunk, reading only the tags shown. Every offset is
// bounds-checked, so a malformed or hostile file yields fewer fields, never an exception.
internal static class ExifReader
{
    internal sealed record Exif(IReadOnlyList<(string Name, string Value)> Fields, double? Latitude, double? Longitude, string? Taken, string? Modified, string? Software);

    private static readonly Dictionary<int, string> Ifd0Tags = new()
    {
        [0x010F] = "Camera make", [0x0110] = "Camera model", [0x0131] = "Software", [0x0132] = "Modified",
        [0x013B] = "Artist", [0x8298] = "Copyright", [0x010E] = "Description",
    };

    private static readonly Dictionary<int, string> ExifTags = new()
    {
        [0x9003] = "Taken", [0x9004] = "Digitised", [0x9010] = "Time zone (taken)", [0xA430] = "Camera owner",
        [0xA431] = "Camera serial number", [0xA434] = "Lens", [0xA420] = "Image unique ID",
    };

    // The TIFF block of a JPEG's APP1 Exif segment, or null.
    public static ReadOnlySpan<byte> FindInJpeg(ReadOnlySpan<byte> jpeg)
    {
        var i = 2;
        while (i + 4 <= jpeg.Length && jpeg[i] == 0xFF)
        {
            var marker = jpeg[i + 1];
            if (marker is 0xD9 or 0xDA) break;
            var length = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (length < 2 || i + 2 + length > jpeg.Length) break;
            var body = jpeg.Slice(i + 4, length - 2);
            if (marker == 0xE1 && body.Length > 6 && body[..6].SequenceEqual("Exif\0\0"u8)) return body[6..];
            i += 2 + length;
        }
        return [];
    }

    public static Exif? Read(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8) return null;
        bool little;
        if (tiff[0] == 'I' && tiff[1] == 'I') little = true;
        else if (tiff[0] == 'M' && tiff[1] == 'M') little = false;
        else return null;
        var reader = new Tiff(tiff.ToArray(), little);
        if (reader.U16(2) != 42) return null;

        var fields = new List<(string, string)>();
        var values = new Dictionary<string, string>();
        var ifd0 = reader.Entries(reader.U32(4));
        uint? exifPointer = null, gpsPointer = null;
        foreach (var entry in ifd0)
        {
            if (entry.Tag == 0x8769) exifPointer = reader.EntryUInt(entry);
            else if (entry.Tag == 0x8825) gpsPointer = reader.EntryUInt(entry);
            else if (Ifd0Tags.TryGetValue(entry.Tag, out var name) && reader.Ascii(entry) is { } text) values[name] = text;
        }
        if (exifPointer is { } exifAt)
            foreach (var entry in reader.Entries(exifAt))
                if (ExifTags.TryGetValue(entry.Tag, out var name) && reader.Ascii(entry) is { } text) values[name] = text;

        double? lat = null, lon = null;
        if (gpsPointer is { } gpsAt)
        {
            string? latRef = null, lonRef = null;
            double[]? latParts = null, lonParts = null;
            double? altitude = null;
            foreach (var entry in reader.Entries(gpsAt))
            {
                switch (entry.Tag)
                {
                    case 1: latRef = reader.Ascii(entry); break;
                    case 2: latParts = reader.Rationals(entry, 3); break;
                    case 3: lonRef = reader.Ascii(entry); break;
                    case 4: lonParts = reader.Rationals(entry, 3); break;
                    case 6: altitude = reader.Rationals(entry, 1)?[0]; break;
                }
            }
            if (latParts is { } la && lonParts is { } lo)
            {
                var latitude = (la[0] + la[1] / 60 + la[2] / 3600) * (latRef is "S" ? -1 : 1);
                var longitude = (lo[0] + lo[1] / 60 + lo[2] / 3600) * (lonRef is "W" ? -1 : 1);
                if (Math.Abs(latitude) <= 90 && Math.Abs(longitude) <= 180 && !(latitude == 0 && longitude == 0))
                {
                    (lat, lon) = (Math.Round(latitude, 6), Math.Round(longitude, 6));
                    values["GPS position"] = string.Create(CultureInfo.InvariantCulture, $"{lat:0.000000}, {lon:0.000000}");
                    if (altitude is { } alt and >= 0 and < 100000) values["GPS altitude"] = string.Create(CultureInfo.InvariantCulture, $"{alt:0} m");
                }
            }
        }

        foreach (var name in Ifd0Tags.Values.Concat(ExifTags.Values).Concat(["GPS position", "GPS altitude"]))
            if (values.TryGetValue(name, out var value))
                fields.Add((name, name is "Taken" or "Modified" or "Digitised" ? ExifDate(value) : value));
        return new Exif(fields, lat, lon, values.GetValueOrDefault("Taken"), values.GetValueOrDefault("Modified"), values.GetValueOrDefault("Software"));
    }

    // "2026:12:04 14:05:09" -> "04-12-26 14:05" (the camera's own clock; no time zone).
    internal static string ExifDate(string value) =>
        DateTime.TryParseExact(value, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture)
            : value;

    private readonly record struct Entry(int Tag, int Type, uint Count, int ValueOffset);

    private sealed class Tiff(byte[] data, bool little)
    {
        private const int MaxEntries = 512;

        public ushort U16(long at) => at < 0 || at + 2 > data.Length ? (ushort)0
            : little ? (ushort)(data[at] | (data[at + 1] << 8)) : (ushort)((data[at] << 8) | data[at + 1]);

        public uint U32(long at) => at < 0 || at + 4 > data.Length ? 0u
            : little ? (uint)(data[at] | (data[at + 1] << 8) | (data[at + 2] << 16) | (data[at + 3] << 24))
                     : (uint)((data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3]);

        public List<Entry> Entries(uint at)
        {
            var entries = new List<Entry>();
            if (at == 0 || at + 2 > data.Length) return entries;
            var count = Math.Min((int)U16(at), MaxEntries);
            for (var i = 0; i < count; i++)
            {
                var e = at + 2 + i * 12L;
                if (e + 12 > data.Length) break;
                entries.Add(new Entry(U16(e), U16(e + 2), U32(e + 4), (int)(e + 8)));
            }
            return entries;
        }

        private static int Width(int type) => type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 => 4, 5 or 10 => 8, _ => 0 };

        // Where an entry's data starts: inline when it fits in four bytes, else at the offset given.
        private long DataAt(Entry entry)
        {
            var size = (long)Width(entry.Type) * entry.Count;
            if (size == 0 || size > data.Length) return -1;
            long at = size <= 4 ? entry.ValueOffset : U32(entry.ValueOffset);
            return at + size <= data.Length ? at : -1;
        }

        public uint? EntryUInt(Entry entry) => entry.Type switch
        {
            3 => U16(entry.ValueOffset),
            4 => U32(entry.ValueOffset),
            _ => null,
        };

        public string? Ascii(Entry entry)
        {
            if (entry.Type is not (2 or 7) || entry.Count is 0 or > 4096) return null;
            var at = DataAt(entry);
            if (at < 0) return null;
            var text = Encoding.UTF8.GetString(data, (int)at, (int)entry.Count).TrimEnd('\0', ' ');
            if (entry.Type == 7 && text.StartsWith("ASCII\0\0\0", StringComparison.Ordinal)) text = text[8..];
            text = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
            return text.Length > 0 ? text : null;
        }

        public double[]? Rationals(Entry entry, int count)
        {
            if (entry.Type is not (5 or 10) || entry.Count < count) return null;
            var at = DataAt(entry);
            if (at < 0) return null;
            var result = new double[count];
            for (var i = 0; i < count; i++)
            {
                var numerator = U32(at + i * 8);
                var denominator = U32(at + i * 8 + 4);
                result[i] = denominator == 0 ? 0 : (entry.Type == 10 ? (int)numerator / (double)(int)denominator : numerator / (double)denominator);
            }
            return result;
        }
    }
}
