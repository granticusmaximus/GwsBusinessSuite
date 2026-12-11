using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.ThreatIntel;

// STIX 2.1 for cases (11-12-26, intelligence unit 12), so a case can go to and come from MISP,
// OpenCTI or a SIEM. Export writes one bundle: an identity for the owner, a report holding
// everything, an indicator with a STIX pattern for each lookup, a vulnerability for each CVE, a
// note for each note, hypothesis (with its verdict and the entries for and against it) and
// snapshot, and a file object with its SHA-256 for each evidence file. Indicators are written
// unmasked: a masked pattern is useless to the tool reading it.
// Import reads a bundle back into a new case: indicators and observables become indicator
// entries, and reports, notes and the other domain objects (malware, threat actors, campaigns)
// become notes. Ids are derived from the case's own ids, so exporting twice gives the same ids.
public static partial class ThreatCaseStix
{
    public const string ContentType = "application/stix+json;version=2.1";
    public const int MaxImportBytes = 10 * 1024 * 1024;
    public const int MaxImportedEntries = 500;
    private static readonly Guid Namespace = new("6f3a2c1e-7a54-4f0b-9d0e-1c2b3a4d5e6f");

    public static string Export(ThreatCaseDetail detail, string owner, DateTimeOffset now)
    {
        var identityId = "identity--" + StableId("identity:" + owner);
        var reportId = "report--" + StableId("report:" + detail.Case.Id);
        var objects = new List<JsonObject>();
        var refs = new JsonArray();
        var entryRefs = new Dictionary<Guid, string>();
        string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        JsonObject Base(string type, string id, DateTimeOffset created)
        {
            var o = new JsonObject { ["type"] = type, ["spec_version"] = "2.1", ["id"] = id };
            if (type is not ("file" or "url")) { o["created"] = Stamp(created); o["modified"] = Stamp(created); o["created_by_ref"] = identityId; }
            return o;
        }

        foreach (var entry in detail.Entries.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id))
        {
            JsonObject? item = null;
            switch (entry.Kind)
            {
                case "indicator" when string.Equals(entry.IndicatorKind, nameof(IndicatorKind.Cve), StringComparison.OrdinalIgnoreCase):
                    item = Base("vulnerability", "vulnerability--" + StableId("entry:" + entry.Id), entry.CreatedAt);
                    item["name"] = entry.Title.Trim().ToUpperInvariant();
                    item["external_references"] = new JsonArray(new JsonObject { ["source_name"] = "cve", ["external_id"] = entry.Title.Trim().ToUpperInvariant() });
                    if (!string.IsNullOrWhiteSpace(entry.Body)) item["description"] = entry.Body;
                    break;
                case "indicator" when Pattern(entry.IndicatorKind, entry.Title) is { } pattern:
                    item = Base("indicator", "indicator--" + StableId("entry:" + entry.Id), entry.CreatedAt);
                    item["name"] = entry.Title;
                    if (!string.IsNullOrWhiteSpace(entry.Body)) item["description"] = entry.Body;
                    item["pattern"] = pattern;
                    item["pattern_type"] = "stix";
                    item["valid_from"] = Stamp(entry.CreatedAt);
                    break;
                case "evidence" when entry.Sha256 is { Length: 64 } sha:
                    item = Base("file", "file--" + StableId("entry:" + entry.Id), entry.CreatedAt);
                    item["name"] = entry.Title;
                    item["hashes"] = new JsonObject { ["SHA-256"] = sha.ToLowerInvariant() };
                    if (entry.SizeBytes is { } size) item["size"] = size;
                    break;
                case "hypothesis":
                    item = Base("note", "note--" + StableId("entry:" + entry.Id), entry.CreatedAt);
                    item["abstract"] = "Hypothesis: " + entry.Title;
                    item["content"] = HypothesisText(entry, detail);
                    item["labels"] = new JsonArray("hypothesis", entry.Verdict ?? ThreatCaseVerdicts.Open);
                    break;
                default:
                    // Notes, snapshots, and indicators with no STIX pattern (public profiles, wallets).
                    item = Base("note", "note--" + StableId("entry:" + entry.Id), entry.CreatedAt);
                    item["abstract"] = entry.Title;
                    item["content"] = string.Join("\n\n", new[] { entry.IndicatorKind is { } k ? $"{k}: {entry.Title}" : null, entry.Body, entry.Url }
                        .Where(s => !string.IsNullOrWhiteSpace(s)).DefaultIfEmpty(entry.Title));
                    break;
            }
            if (item["type"]!.GetValue<string>() == "note") item["object_refs"] = new JsonArray(reportId);
            // The Admiralty grade (unit 15): STIX confidence on objects that carry one, plus a label.
            if (entry.Grade is { } grade && item["type"]!.GetValue<string>() is not ("file" or "url"))
            {
                if (AdmiraltyGrade.StixConfidence(grade) is { } confidence) item["confidence"] = confidence;
                item["labels"] = item["labels"] is JsonArray labels ? labels : new JsonArray();
                ((JsonArray)item["labels"]!).Add("admiralty:" + grade);
            }
            entryRefs[entry.Id] = item["id"]!.GetValue<string>();
            objects.Add(item);
            refs.Add(item["id"]!.GetValue<string>());
        }

        var report = Base("report", reportId, detail.Case.CreatedAt);
        report["modified"] = Stamp(detail.Case.UpdatedAt ?? detail.Case.CreatedAt);
        report["name"] = detail.Case.Title;
        if (!string.IsNullOrWhiteSpace(detail.Case.Description)) report["description"] = detail.Case.Description;
        report["report_types"] = new JsonArray("threat-report");
        report["published"] = Stamp(detail.Case.CreatedAt);
        report["object_refs"] = refs.Count > 0 ? refs : new JsonArray(identityId);

        var identity = new JsonObject
        {
            ["type"] = "identity", ["spec_version"] = "2.1", ["id"] = identityId,
            ["created"] = Stamp(detail.Case.CreatedAt), ["modified"] = Stamp(detail.Case.CreatedAt),
            ["name"] = owner, ["identity_class"] = "individual",
        };
        var all = new JsonArray { identity, report };
        foreach (var o in objects) all.Add(o);
        var bundle = new JsonObject { ["type"] = "bundle", ["id"] = "bundle--" + StableId($"bundle:{detail.Case.Id}:{now.ToUnixTimeMilliseconds()}"), ["objects"] = all };
        return bundle.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // The STIX pattern for an indicator of a kind the classifier gives, or null when STIX has none.
    public static string? Pattern(string? indicatorKind, string value)
    {
        value = value.Trim();
        if (!Enum.TryParse<IndicatorKind>(indicatorKind, ignoreCase: true, out var kind)) return null;
        var quoted = "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";
        return kind switch
        {
            IndicatorKind.IpAddress or IndicatorKind.Cidr => $"[{(value.Contains(':', StringComparison.Ordinal) ? "ipv6-addr" : "ipv4-addr")}:value = {quoted}]",
            IndicatorKind.Domain => $"[domain-name:value = {quoted}]",
            IndicatorKind.Url => $"[url:value = {quoted}]",
            IndicatorKind.Email => $"[email-addr:value = {quoted}]",
            IndicatorKind.Md5 => $"[file:hashes.MD5 = {quoted}]",
            IndicatorKind.Sha1 => $"[file:hashes.'SHA-1' = {quoted}]",
            IndicatorKind.Sha256 => $"[file:hashes.'SHA-256' = {quoted}]",
            IndicatorKind.Asn when int.TryParse(value.TrimStart('A', 'S', 'a', 's'), NumberStyles.None, CultureInfo.InvariantCulture, out var asn) =>
                $"[autonomous-system:number = {asn}]",
            _ => null,
        };
    }

    private static string HypothesisText(ThreatCaseEntryView hypothesis, ThreatCaseDetail detail)
    {
        var titles = detail.Entries.ToDictionary(e => e.Id, e => e.Title);
        var text = new StringBuilder($"Verdict: {hypothesis.Verdict ?? ThreatCaseVerdicts.Open}");
        foreach (var group in detail.Links.Where(l => l.HypothesisId == hypothesis.Id).GroupBy(l => l.Supports).OrderByDescending(g => g.Key))
        {
            text.Append(group.Key ? "\nFor: " : "\nAgainst: ");
            text.Append(string.Join("; ", group.Select(l => titles.GetValueOrDefault(l.EntryId)).Where(t => t is not null)));
        }
        return text.ToString();
    }

    // A UUID derived from the text (name-based: a SHA-256 of the name in the version 5 layout), so the same case exports the same ids.
    public static string StableId(string name)
    {
        var hash = SHA256.HashData([.. Namespace.ToByteArray(bigEndian: true), .. Encoding.UTF8.GetBytes(name)]);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString();
    }

    // ---- Import --------------------------------------------------------------------------------

    public sealed record ImportedEntry(string Kind, string Title, string? Body, string? IndicatorKind);

    public sealed record ImportedBundle(string Title, string? Description, IReadOnlyList<ImportedEntry> Entries, int Skipped);

    // Null when the text isn't a STIX bundle.
    public static ImportedBundle? Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "type") != "bundle"
                || !root.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array) return null;

            string? title = null, description = null;
            var entries = new List<ImportedEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skipped = 0;
            void Add(ImportedEntry entry)
            {
                if (!seen.Add($"{entry.Kind}|{entry.IndicatorKind}|{entry.Title}")) return;
                if (entries.Count >= MaxImportedEntries) { skipped++; return; }
                entries.Add(entry);
            }

            foreach (var item in objects.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { skipped++; continue; }
                var type = Text(item, "type");
                var name = Text(item, "name");
                var text = Text(item, "description");
                switch (type)
                {
                    case "report":
                        if (title is null) { title = name; description = text; }
                        else if (name is not null) Add(new("note", name, text, null));
                        break;
                    case "indicator":
                        var found = Text(item, "pattern_type") is null or "stix" ? Observables(Text(item, "pattern") ?? "").ToList() : [];
                        if (found.Count == 0) Add(new("note", name ?? "Indicator", Text(item, "pattern") ?? text, null));
                        foreach (var (kind, value) in found) Add(new("indicator", value, text ?? name, kind.ToString()));
                        break;
                    case "vulnerability" when name is not null && CvePattern().IsMatch(name):
                        Add(new("indicator", name.ToUpperInvariant(), text, nameof(IndicatorKind.Cve)));
                        break;
                    case "note":
                        Add(new("note", Text(item, "abstract") ?? "Note", Text(item, "content"), null));
                        break;
                    case "ipv4-addr" or "ipv6-addr" or "domain-name" or "url" or "email-addr" when Text(item, "value") is { } observed:
                        Add(new("indicator", observed, null, KindOf(type).ToString()));
                        break;
                    case "autonomous-system" when item.TryGetProperty("number", out var number) && number.TryGetInt64(out var asn):
                        Add(new("indicator", "AS" + asn.ToString(CultureInfo.InvariantCulture), Text(item, "name"), nameof(IndicatorKind.Asn)));
                        break;
                    case "file" when item.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object:
                        var hash = BestHash(hashes);
                        if (hash is { } h) Add(new("indicator", h.Value, Text(item, "name"), h.Kind.ToString()));
                        else skipped++;
                        break;
                    case "malware" or "threat-actor" or "intrusion-set" or "campaign" or "attack-pattern" or "tool" or "infrastructure" when name is not null:
                        Add(new("note", $"{Label(type)}: {name}", text, null));
                        break;
                    case "identity" or "marking-definition" or "relationship" or "sighting" or "extension-definition":
                        break;
                    default:
                        skipped++;
                        break;
                }
            }
            return new ImportedBundle(string.IsNullOrWhiteSpace(title) ? "Imported STIX bundle" : title.Trim(), description, entries, skipped);
        }
    }

    // Each "object:path = 'value'" comparison in a pattern that names an indicator we know.
    public static IEnumerable<(IndicatorKind Kind, string Value)> Observables(string pattern)
    {
        foreach (Match m in ComparisonPattern().Matches(pattern))
        {
            var obj = m.Groups["obj"].Value.ToLowerInvariant();
            var path = m.Groups["path"].Value.Replace("'", "", StringComparison.Ordinal).ToUpperInvariant();
            var value = m.Groups["str"].Success
                ? m.Groups["str"].Value.Replace("\\'", "'", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal)
                : m.Groups["num"].Value;
            IndicatorKind? kind = (obj, path) switch
            {
                ("file", "HASHES.MD5") => IndicatorKind.Md5,
                ("file", "HASHES.SHA-1" or "HASHES.SHA1") => IndicatorKind.Sha1,
                ("file", "HASHES.SHA-256" or "HASHES.SHA256") => IndicatorKind.Sha256,
                ("autonomous-system", "NUMBER") => IndicatorKind.Asn,
                (_, "VALUE") => KindOf(obj),
                _ => null,
            };
            if (kind is not { } k || k == IndicatorKind.Unknown || string.IsNullOrWhiteSpace(value)) continue;
            yield return (k, k == IndicatorKind.Asn ? "AS" + value : value.Trim());
        }
    }

    private static IndicatorKind KindOf(string? type) => type switch
    {
        "ipv4-addr" or "ipv6-addr" => IndicatorKind.IpAddress,
        "domain-name" => IndicatorKind.Domain,
        "url" => IndicatorKind.Url,
        "email-addr" => IndicatorKind.Email,
        _ => IndicatorKind.Unknown,
    };

    private static (IndicatorKind Kind, string Value)? BestHash(JsonElement hashes)
    {
        foreach (var (name, kind) in new[] { ("SHA-256", IndicatorKind.Sha256), ("SHA-1", IndicatorKind.Sha1), ("MD5", IndicatorKind.Md5) })
            if (hashes.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } hash) return (kind, hash.ToLowerInvariant());
        return null;
    }

    private static string Label(string type) => type switch
    {
        "threat-actor" => "Threat actor",
        "intrusion-set" => "Intrusion set",
        "attack-pattern" => "Technique",
        _ => char.ToUpperInvariant(type[0]) + type[1..],
    };

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    [GeneratedRegex(@"(?<obj>[a-z0-9-]+):(?<path>[A-Za-z0-9_.'-]+)\s*=\s*(?:'(?<str>(?:[^'\\]|\\.)*)'|(?<num>\d+))")]
    private static partial Regex ComparisonPattern();

    [GeneratedRegex(@"^CVE-\d{4}-\d{4,}$", RegexOptions.IgnoreCase)]
    private static partial Regex CvePattern();
}
