using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;

namespace GwsBusinessSuite.Application.Intelligence;

// Pure deterministic intelligence algorithms for Phase C (18-12-26):
//   - Fellegi-Sunter weighted Probabilistic Identity Clustering (separates colliding names)
//   - Cross-Source Contradiction & Scrubbed-Page Anomaly Detector
//   - 64-bit Perceptual dHash Avatar Fingerprinting (SkiaSharp)
//   - Pure C# Document Forensics (PDF / DOCX / XLSX / PPTX / Text metadata & entity extraction)
//   - Pure C# JPEG EXIF + GPS Coordinate Extractor
//   - Self-Contained IC Intelligence Dossier HTML Renderer.
public static class PeopleIdentityClustering
{
    private static readonly HashSet<string> CommonSurnames = new(StringComparer.OrdinalIgnoreCase)
    {
        "smith", "johnson", "williams", "brown", "jones", "garcia", "miller", "davis", "rodriguez",
        "martinez", "hernandez", "lopez", "gonzalez", "wilson", "anderson", "thomas", "taylor",
        "moore", "jackson", "martin", "lee", "thompson", "white", "harris", "clark", "lewis", "watson"
    };

    public static IReadOnlyList<IdentityCluster> Cluster(IReadOnlyList<PersonRecord> records, string? targetLocation = null, string? targetOrg = null)
    {
        var personRecords = records.Where(r => r.Source is not (PeopleSourceNames.Gleif or PeopleSourceNames.UsaSpending)).ToList();
        if (personRecords.Count == 0) return [];

        var clusters = new List<List<PersonRecord>>();
        foreach (var rec in personRecords)
        {
            List<PersonRecord>? best = null;
            var bestScore = 0;
            foreach (var group in clusters)
            {
                var score = Affinity(rec, group);
                if (score >= 45 && score > bestScore)
                {
                    bestScore = score;
                    best = group;
                }
            }
            if (best is not null) best.Add(rec);
            else clusters.Add([rec]);
        }

        var result = new List<IdentityCluster>();
        var idx = 0;
        foreach (var group in clusters.OrderByDescending(g => g.Count).ThenByDescending(g => g.Select(x => x.Source).Distinct().Count()))
        {
            idx++;
            var org = group.Select(r => r.Organisation).FirstOrDefault(o => !string.IsNullOrWhiteSpace(o));
            var loc = group.Select(r => ExtractCityState(r.Detail) ?? r.Country).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
            var birthYear = group.Select(r => r.BirthYear).FirstOrDefault(y => y is not null);
            var sources = group.Select(r => r.Source).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var signals = new List<string>();
            var cohesion = 55;

            var nameTokens = NameMatcher.Normalize(group[0].Name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (nameTokens.Length >= 2 && !CommonSurnames.Contains(nameTokens[^1]))
            {
                cohesion += 12;
                signals.Add("Uncommon surname boosts identity distinctiveness");
            }
            if (sources.Count >= 2)
            {
                cohesion += Math.Min(20, sources.Count * 7);
                signals.Add($"Corroborated across {sources.Count} independent sources");
            }
            if (!string.IsNullOrWhiteSpace(targetOrg) && group.Any(r => ContainsWord(r.Organisation, targetOrg) || ContainsWord(r.Detail, targetOrg)))
            {
                cohesion += 15;
                signals.Add($"Matches target organisation ({targetOrg})");
            }
            if (!string.IsNullOrWhiteSpace(targetLocation) && group.Any(r => ContainsWord(r.Detail, targetLocation) || ContainsWord(r.Country, targetLocation)))
            {
                cohesion += 12;
                signals.Add($"Matches target location ({targetLocation})");
            }
            if (birthYear is not null) signals.Add($"Birth year {birthYear}");
            if (org is not null) signals.Add($"Affiliated with {org}");

            var labelParts = new List<string> { group[0].Name };
            if (org is not null) labelParts.Add(org);
            else if (loc is not null) labelParts.Add(loc);
            if (birthYear is not null) labelParts.Add($"b. {birthYear}");

            result.Add(new IdentityCluster(
                $"C{idx}",
                string.Join(" · ", labelParts),
                Math.Clamp(cohesion, 40, 99),
                loc,
                org,
                birthYear,
                sources,
                group.Select(r => r.EntityId).Distinct().ToList(),
                group,
                signals));
        }

        return result.OrderByDescending(c => c.CohesionScore).ThenByDescending(c => c.Records.Count).ToList();
    }

    private static int Affinity(PersonRecord rec, List<PersonRecord> group)
    {
        var score = 0;
        var nameSim = group.Max(g => NameMatcher.Compare(rec.Name, g.Name).Score);
        if (nameSim < 0.80) return 0;
        score += nameSim >= 0.95 ? 30 : 20;

        if (rec.BirthYear is { } by)
        {
            var groupYears = group.Select(g => g.BirthYear).OfType<int>().ToList();
            if (groupYears.Count > 0)
            {
                if (groupYears.Any(y => Math.Abs(y - by) <= 1)) score += 40;
                else return 0; // Hard split when birth years disagree by > 1 year.
            }
        }

        if (!string.IsNullOrWhiteSpace(rec.Organisation)
            && group.Any(g => !string.IsNullOrWhiteSpace(g.Organisation) && NameMatcher.Compare(rec.Organisation, g.Organisation).Score >= 0.80))
            score += 35;

        var recPlace = ExtractCityState(rec.Detail);
        if (recPlace is not null && group.Any(g => string.Equals(ExtractCityState(g.Detail), recPlace, StringComparison.OrdinalIgnoreCase)))
            score += 30;

        if (!string.IsNullOrWhiteSpace(rec.Country) && group.Any(g => string.Equals(g.Country, rec.Country, StringComparison.OrdinalIgnoreCase)))
            score += 15;

        // If surname is uncommon and neither side has conflicting metadata, cluster together cautiously.
        var tokens = NameMatcher.Normalize(rec.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length >= 2 && !CommonSurnames.Contains(tokens[^1]) && nameSim >= 0.96)
            score += 20;

        return score;
    }

    private static string? ExtractCityState(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        var m = Regex.Match(detail, @"\b([A-Z][a-z]+(?:\s+[A-Z][a-z]+)?,\s*[A-Z]{2})\b");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static bool ContainsWord(string? haystack, string needle) =>
        !string.IsNullOrWhiteSpace(haystack) && haystack.Contains(needle.Trim(), StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<InvestigationContradiction> DetectContradictions(
        IReadOnlyList<PersonRecord> records,
        IReadOnlyList<WaybackSnapshotView> wayback,
        IReadOnlyList<DeepExtractedFact> deepFacts)
    {
        var issues = new List<InvestigationContradiction>();

        var birthYears = records.Where(r => r.BirthYear is not null)
            .GroupBy(r => r.BirthYear!.Value)
            .Select(g => (Year: g.Key, Sources: g.Select(x => x.Source).Distinct().ToList()))
            .ToList();
        if (birthYears.Count > 1)
        {
            issues.Add(new("birth_year_conflict", "high", "Conflicting birth years across records",
                "Records report different birth years: " + string.Join("; ", birthYears.Select(b => $"{b.Year} ({string.Join(", ", b.Sources)})")) + ". Likely distinct individuals sharing a name — use Identity Clusters to isolate.",
                birthYears.SelectMany(b => b.Sources).Distinct().ToList()));
        }

        var countries = records.Where(r => !string.IsNullOrWhiteSpace(r.Country))
            .Select(r => (Country: r.Country!.Trim().ToUpperInvariant(), r.Source))
            .GroupBy(x => x.Country)
            .ToList();
        if (countries.Count >= 3)
        {
            issues.Add(new("jurisdiction_spread", "medium", $"Records span {countries.Count} jurisdictions",
                "Jurisdictions observed: " + string.Join(", ", countries.Select(c => $"{c.Key} ({c.Count()})")) + ". Verify whether cross-border corporate activity or homonym collision.",
                countries.SelectMany(c => c.Select(x => x.Source)).Distinct().ToList()));
        }

        // Scrubbed / vanished web footprint anomaly (historical snapshots returned 200, recent snapshots returned 404/410)
        var byUrl = wayback.GroupBy(w => w.OriginalUrl, StringComparer.OrdinalIgnoreCase);
        foreach (var group in byUrl)
        {
            var ordered = group.OrderBy(x => x.CapturedAt).ToList();
            if (ordered.Count >= 2 && ordered[0].StatusCode == 200 && ordered[^1].StatusCode is 404 or 410)
            {
                issues.Add(new("scrubbed_page", "medium", "Previously active page is now removed (404/410)",
                    $"{group.Key} was archived live on {ordered[0].CapturedAt:dd-MM-yy} but returned HTTP {ordered[^1].StatusCode} on {ordered[^1].CapturedAt:dd-MM-yy}. Inspect the Wayback archive snapshot.",
                    [PeopleSourceNames.WaybackMachine]));
            }
        }

        // Flag adverse-media mentions extracted via deep dorks when official registries are clean.
        var adverseDorks = deepFacts.Where(f => f.DorkVector.Contains("Adverse", StringComparison.OrdinalIgnoreCase)).ToList();
        if (adverseDorks.Count > 0 && !records.Any(r => r.Source is PeopleSourceNames.Sanctions or PeopleSourceNames.CourtListener))
        {
            issues.Add(new("unindexed_adverse_mention", "medium", "Adverse media found outside structured court/sanctions registries",
                $"Deep web dorks found {adverseDorks.Count} legal/regulatory/adverse mention(s) not present in structured registries. Verify primary source documents.",
                [PeopleSourceNames.DeepWebDork]));
        }

        return issues;
    }
}

public static class AvatarFingerprint
{
    // 64-bit Difference Hash (dHash) using SkiaSharp: resizes to 9x8 grayscale and compares adjacent pixel luminance.
    public static (string? DHashHex, int Width, int Height) ComputeDHash(byte[] imageBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0) return (null, 0, 0);
        try
        {
            using var bitmap = SKBitmap.Decode(imageBytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return (null, 0, 0);
            int origW = bitmap.Width, origH = bitmap.Height;
            var info = new SKImageInfo(9, 8, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var scaled = bitmap.Resize(info, new SKSamplingOptions(SKFilterMode.Linear));
            if (scaled is null) return (null, origW, origH);

            ulong hash = 0;
            var bit = 0;
            for (var y = 0; y < 8; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var left = Luminance(scaled.GetPixel(x, y));
                    var right = Luminance(scaled.GetPixel(x + 1, y));
                    if (left > right) hash |= 1UL << bit;
                    bit++;
                }
            }
            return (hash.ToString("x16", CultureInfo.InvariantCulture), origW, origH);
        }
        catch
        {
            return (null, 0, 0);
        }
    }

    public static int HammingDistance(string hexA, string hexB)
    {
        if (!ulong.TryParse(hexA, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a)
            || !ulong.TryParse(hexB, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            return 64;
        return System.Numerics.BitOperations.PopCount(a ^ b);
    }

    public static int SimilarityPercent(string hexA, string hexB)
    {
        var dist = HammingDistance(hexA, hexB);
        return Math.Clamp((int)Math.Round((64 - dist) * 100.0 / 64.0), 0, 100);
    }

    private static double Luminance(SKColor c) => 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;
}

public static partial class DocumentForensicsAnalyzer
{
    public static DocumentForensicsReport Analyze(string fileName, byte[] bytes)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var textBuilder = new StringBuilder();

        if (ext is ".docx" or ".xlsx" or ".pptx" || (bytes.Length >= 4 && bytes[0] == 'P' && bytes[1] == 'K'))
        {
            ExtractOfficeOpenXml(bytes, metadata, textBuilder);
        }
        else if (ext == ".pdf" || (bytes.Length >= 4 && bytes[0] == '%' && bytes[1] == 'P' && bytes[2] == 'D' && bytes[3] == 'F'))
        {
            ExtractPdfMetadataAndText(bytes, metadata, textBuilder);
        }
        else
        {
            textBuilder.Append(Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 400_000)));
        }

        var fullText = textBuilder.ToString();
        var names = EvidenceNames.Extract(fullText);
        var emails = EmailPattern().Matches(fullText).Select(m => m.Value.ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList();
        var urls = UrlPattern().Matches(fullText).Select(m => m.Value.TrimEnd('.', ',', ')', ']')).Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList();
        var domains = urls
            .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant().Replace("www.", "", StringComparison.Ordinal) : null)
            .Concat(emails.Select(e => e.Split('@').LastOrDefault()))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(30)
            .ToList();
        var phones = PhonePattern().Matches(fullText)
            .Select(m => PhoneNumberAnalyzer.Analyze(m.Value)?.MaskedDisplay)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(25)
            .ToList();

        return new DocumentForensicsReport(
            fileName ?? "document",
            ext.Length > 0 ? ext.TrimStart('.').ToUpperInvariant() : "TEXT",
            bytes.Length,
            sha,
            metadata,
            names,
            emails,
            phones,
            domains,
            urls);
    }

    private static void ExtractOfficeOpenXml(byte[] bytes, Dictionary<string, string> metadata, StringBuilder text)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            ReadXmlProps(zip.GetEntry("docProps/core.xml"), metadata, ["creator", "lastModifiedBy", "title", "subject", "created", "modified"]);
            ReadXmlProps(zip.GetEntry("docProps/app.xml"), metadata, ["Company", "Application", "AppVersion", "Manager"]);
            foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                && (e.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase) || e.FullName.StartsWith("xl/", StringComparison.OrdinalIgnoreCase) || e.FullName.StartsWith("ppt/", StringComparison.OrdinalIgnoreCase))).Take(20))
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                var xml = reader.ReadToEnd();
                var stripped = Regex.Replace(xml, "<[^>]+>", " ");
                text.AppendLine(WebUtility.HtmlDecode(stripped));
                if (text.Length > 300_000) break;
            }
        }
        catch { /* Corrupt or non-OOXML zip falls back cleanly */ }
    }

    private static void ReadXmlProps(ZipArchiveEntry? entry, Dictionary<string, string> metadata, string[] names)
    {
        if (entry is null) return;
        try
        {
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            foreach (var el in doc.Descendants())
            {
                var local = el.Name.LocalName;
                if (names.Any(n => string.Equals(n, local, StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(el.Value))
                    metadata[local] = el.Value.Trim();
            }
        }
        catch { }
    }

    private static void ExtractPdfMetadataAndText(byte[] bytes, Dictionary<string, string> metadata, StringBuilder text)
    {
        var latin = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 1_500_000));
        foreach (var key in new[] { "Author", "Creator", "Producer", "Title", "Subject", "CreationDate", "ModDate" })
        {
            var m = Regex.Match(latin, $@"/{key}\s*\(([^\)\\]{{1,200}})\)");
            if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
                metadata[key] = m.Groups[1].Value.Trim();
        }
        // XMP XML packet if present
        foreach (var tag in new[] { "dc:creator", "pdf:Producer", "xmp:CreatorTool", "xmp:CreateDate", "xmp:ModifyDate" })
        {
            var m = Regex.Match(latin, $@"<{Regex.Escape(tag)}[^>]*>(.*?)</{Regex.Escape(tag)}>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var clean = Regex.Replace(m.Groups[1].Value, "<[^>]+>", " ").Trim();
                if (clean.Length > 0 && clean.Length < 250) metadata.TryAdd(tag.Split(':').Last(), clean);
            }
        }
        // Printable ASCII runs for quick name/email/URL extraction
        foreach (Match m in Regex.Matches(latin, @"[A-Za-z0-9@._:/\-+,; ]{8,300}"))
        {
            text.AppendLine(m.Value);
            if (text.Length > 250_000) break;
        }
    }

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"https?://[^\s<>""'()\[\]]{5,260}", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"(?<!\w)(?:\+?\d{1,3}[\s.-]?)?(?:\(\d{2,4}\)|\d{2,4})[\s.-]?\d{3,4}[\s.-]?\d{3,4}(?!\w)")]
    private static partial Regex PhonePattern();
}

public static class PhotoExifAnalyzer
{
    public static (string? Make, string? Model, string? Software, DateTimeOffset? CapturedAt, double? Lat, double? Lon) ExtractJpegExif(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 16 || bytes[0] != 0xFF || bytes[1] != 0xD8)
            return (null, null, null, null, null, null);
        try
        {
            var pos = 2;
            while (pos + 4 < bytes.Length)
            {
                if (bytes[pos] != 0xFF) break;
                var marker = bytes[pos + 1];
                if (marker == 0xDA || marker == 0xD9) break;
                var segLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos + 2, 2));
                if (segLen < 2 || pos + 2 + segLen > bytes.Length) break;
                if (marker == 0xE1 && segLen > 8 && Encoding.ASCII.GetString(bytes, pos + 4, 6) == "Exif\0\0")
                    return ParseTiff(bytes, pos + 10, segLen - 8);
                pos += 2 + segLen;
            }
        }
        catch { }
        return (null, null, null, null, null, null);
    }

    private static (string? Make, string? Model, string? Software, DateTimeOffset? CapturedAt, double? Lat, double? Lon) ParseTiff(byte[] buffer, int start, int length)
    {
        if (length < 8 || start + length > buffer.Length) return (null, null, null, null, null, null);
        var le = buffer[start] == (byte)'I' && buffer[start + 1] == (byte)'I';
        if (!le && !(buffer[start] == (byte)'M' && buffer[start + 1] == (byte)'M')) return (null, null, null, null, null, null);
        ushort U16(int o) => le ? BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(start + o, 2)) : BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(start + o, 2));
        uint U32(int o) => le ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(start + o, 4)) : BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(start + o, 4));
        string? ReadAscii(int offset, int count)
        {
            if (count <= 0 || offset < 0 || offset + count > length) return null;
            return Encoding.ASCII.GetString(buffer, start + offset, count).TrimEnd('\0').Trim();
        }
        double? ReadRat3(int offset)
        {
            if (offset < 0 || offset + 24 > length) return null;
            double Rat(int o) { var d = U32(o + 4); return d == 0 ? 0 : (double)U32(o) / d; }
            return Rat(offset) + Rat(offset + 8) / 60.0 + Rat(offset + 16) / 3600.0;
        }

        string? make = null, model = null, software = null, dtStr = null, latRef = null, lonRef = null;
        double? lat = null, lon = null;
        uint exifIfd = 0, gpsIfd = 0;

        void ReadIfd(int ifdOffset, bool isGps)
        {
            if (ifdOffset < 0 || ifdOffset + 2 > length) return;
            var count = U16(ifdOffset);
            for (var i = 0; i < count; i++)
            {
                var entry = ifdOffset + 2 + i * 12;
                if (entry + 12 > length) break;
                var tag = U16(entry);
                var type = U16(entry + 2);
                var num = (int)U32(entry + 4);
                var valOff = (int)U32(entry + 8);
                if (!isGps)
                {
                    if (tag == 0x010F && type == 2) make = ReadAscii(num <= 4 ? entry + 8 : valOff, num);
                    else if (tag == 0x0110 && type == 2) model = ReadAscii(num <= 4 ? entry + 8 : valOff, num);
                    else if (tag == 0x0131 && type == 2) software = ReadAscii(num <= 4 ? entry + 8 : valOff, num);
                    else if (tag is 0x0132 or 0x9003 && type == 2) dtStr ??= ReadAscii(num <= 4 ? entry + 8 : valOff, num);
                    else if (tag == 0x8769) exifIfd = (uint)valOff;
                    else if (tag == 0x8825) gpsIfd = (uint)valOff;
                }
                else
                {
                    if (tag == 0x0001 && type == 2) latRef = ReadAscii(entry + 8, Math.Min(num, 4));
                    else if (tag == 0x0002 && type == 5 && num == 3) lat = ReadRat3(valOff);
                    else if (tag == 0x0003 && type == 2) lonRef = ReadAscii(entry + 8, Math.Min(num, 4));
                    else if (tag == 0x0004 && type == 5 && num == 3) lon = ReadRat3(valOff);
                }
            }
        }

        ReadIfd((int)U32(4), false);
        if (exifIfd > 0) ReadIfd((int)exifIfd, false);
        if (gpsIfd > 0) ReadIfd((int)gpsIfd, true);

        if (lat is { } la && string.Equals(latRef, "S", StringComparison.OrdinalIgnoreCase)) lat = -la;
        if (lon is { } lo && string.Equals(lonRef, "W", StringComparison.OrdinalIgnoreCase)) lon = -lo;

        DateTimeOffset? captured = null;
        if (dtStr is not null && DateTimeOffset.TryParseExact(dtStr, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            captured = dt;
        return (make, model, software, captured, lat, lon);
    }

    public static IReadOnlyList<ReverseImagePivot> ReversePivots() =>
    [
        new("Google Lens", "Visual landmark, face & product match", "https://lens.google.com/"),
        new("Yandex Images", "Strongest public visual & face similarity engine", "https://yandex.com/images/"),
        new("TinEye", "Exact image provenance & oldest appearance", "https://tineye.com/"),
        new("Bing Visual Search", "Broad web reverse image index", "https://www.bing.com/visualsearch"),
    ];
}

public static class AutonomousDossierHtml
{
    public static string Render(AutonomousInvestigationResult result)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
        var subject = result.ParsedInput.PrimaryName ?? result.ParsedInput.RawInput;
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Intelligence Dossier — " + E(subject) + "</title>");
        sb.AppendLine("<style>body{font-family:system-ui,-apple-system,sans-serif;max-width:960px;margin:2rem auto;padding:0 1.25rem;color:#111827;line-height:1.5}h1,h2{border-bottom:1px solid #e5e7eb;padding-bottom:.35rem}table{width:100%;border-collapse:collapse;margin:1rem 0;font-size:.9rem}th,td{border:1px solid #e5e7eb;padding:.45rem .6rem;text-align:left;vertical-align:top}th{background:#f9fafb}.badge{display:inline-block;padding:.15rem .5rem;border-radius:999px;background:#eef2ff;font-size:.8rem;margin-right:.35rem}.warn{background:#fef3c7;padding:.65rem;border-left:4px solid #d97706;margin:.75rem 0}code{font-family:ui-monospace,Menlo,monospace;font-size:.85em}</style></head><body>");
        sb.AppendLine($"<h1>Intelligence Dossier: {E(subject)}</h1>");
        sb.AppendLine($"<p><strong>Generated:</strong> {result.CompletedAt.ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture)} UTC · <strong>Clusters:</strong> {result.Clusters.Count} · <strong>Deep Facts:</strong> {result.DeepFacts.Count} · <strong>Wayback Snapshots:</strong> {result.WaybackSnapshots.Count}</p>");
        if (result.BaseSearch?.RiskSummary is { } risk)
            sb.AppendLine($"<div class=\"warn\"><strong>Risk Tier: {E(risk.OverallTier)} ({risk.CompositeScore}/100)</strong> — {E(risk.Summary)}</div>");
        sb.AppendLine("<h2>Executive Brief</h2><p>" + E(result.ExecutiveBrief) + "</p>");

        if (result.Contradictions.Count > 0)
        {
            sb.AppendLine("<h2>Contradictions &amp; Anomalies</h2><ul>");
            foreach (var c in result.Contradictions)
                sb.AppendLine($"<li><strong>[{E(c.Severity.ToUpperInvariant())}] {E(c.Title)}:</strong> {E(c.Detail)}</li>");
            sb.AppendLine("</ul>");
        }

        if (result.CrossOverlaps.Count > 0)
        {
            sb.AppendLine("<h2>Cross-Investigation Overlaps</h2><ul>");
            foreach (var o in result.CrossOverlaps)
                sb.AppendLine($"<li><strong>{E(o.ExistingName)}</strong> shared {E(o.OverlapKind)} <code>{E(o.SharedValue)}</code> ({E(o.Context)})</li>");
            sb.AppendLine("</ul>");
        }

        if (result.DeepFacts.Count > 0)
        {
            sb.AppendLine("<h2>Deep Web &amp; Document Extracted Facts</h2><table><thead><tr><th>Category</th><th>Claim</th><th>Source</th><th>SHA-256</th></tr></thead><tbody>");
            foreach (var f in result.DeepFacts)
                sb.AppendLine($"<tr><td>{E(f.Category)}</td><td>{E(f.Claim)}</td><td><a href=\"{E(f.SourceUrl)}\">{E(f.SourceTitle)}</a></td><td><code>{E(f.ContentSha256[..Math.Min(12, f.ContentSha256.Length)])}</code></td></tr>");
            sb.AppendLine("</tbody></table>");
        }

        if (result.BaseSearch?.Records is { Count: > 0 } records)
        {
            sb.AppendLine("<h2>Structured Registry Evidence Appendix</h2><table><thead><tr><th>Source</th><th>Name</th><th>Detail</th><th>SHA-256</th></tr></thead><tbody>");
            foreach (var r in records)
                sb.AppendLine($"<tr><td>{E(r.Source)}</td><td>{E(r.Name)}</td><td>{E(r.Role)} {E(r.Organisation)} {E(r.Detail)}</td><td><code>{E(r.ContentSha256[..Math.Min(12, r.ContentSha256.Length)])}</code></td></tr>");
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine($"<p style=\"font-size:.8rem;color:#6b7280\">{E(PeopleSafeguards.NonFcraNotice)}</p></body></html>");
        return sb.ToString();
    }
}
