using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// www.circl.lu/doc/misp/feed-osint/ (confirmed live 04-12-26): manifest.json maps event UUIDs to
// {info, timestamp (last change), threat_level_id, Tag: [{name}]}, about 1.4 MB, cached 6 hours.
// <uuid>.json is one event, {Event: {Attribute: [...], Object: [{Attribute: [...]}]}}; some carry
// samples and run to megabytes, so reads stop at MaxEventBytes. The feed changes slowly (a few
// events a quarter), so the stream shows the last 180 days.
public sealed partial class MispFeedService(HttpClient httpClient, IMemoryCache cache, ILogger<MispFeedService> logger) : IMispFeedService
{
    private const string Base = "https://www.circl.lu/doc/misp/feed-osint/";
    private const long MaxEventBytes = 20 * 1024 * 1024;
    internal const int MaxEvents = 25;
    internal static readonly TimeSpan Window = TimeSpan.FromDays(180);

    public async Task<IReadOnlyList<MispEvent>> RecentAsync(CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue("misp-osint:recent", out IReadOnlyList<MispEvent>? cached) && cached is not null) return cached;
        try
        {
            await using var stream = await httpClient.GetStreamAsync(Base + "manifest.json", cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var events = ParseManifest(doc.RootElement, DateTimeOffset.UtcNow);
            cache.Set("misp-osint:recent", events, TimeSpan.FromHours(6));
            return events;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "CIRCL's MISP OSINT feed didn't answer");
            return [];
        }
    }

    public async Task<IReadOnlyList<ClassifiedIndicator>?> IndicatorsAsync(Guid eventId, CancellationToken cancellationToken = default)
    {
        var key = "misp-osint:event:" + eventId;
        if (cache.TryGetValue(key, out IReadOnlyList<ClassifiedIndicator>? cached) && cached is not null) return cached;
        try
        {
            using var response = await httpClient.GetAsync(Base + eventId.ToString("D") + ".json", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxEventBytes) return null;
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > MaxEventBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            using var doc = await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken);
            var indicators = ParseEvent(doc.RootElement);
            cache.Set(key, indicators, TimeSpan.FromHours(6));
            return indicators;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "Couldn't read MISP OSINT event {EventId}", eventId);
            return null;
        }
    }

    internal static IReadOnlyList<MispEvent> ParseManifest(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object) return [];
        var events = new List<MispEvent>();
        foreach (var entry in root.EnumerateObject())
        {
            var e = entry.Value;
            if (!Guid.TryParse(entry.Name, out var id) || e.ValueKind != JsonValueKind.Object) continue;
            if (Text(e, "info") is not { } info || Long(e, "timestamp") is not { } stamp) continue;
            var updated = DateTimeOffset.FromUnixTimeSeconds(stamp);
            if (now - updated > Window) continue;
            var tags = e.TryGetProperty("Tag", out var tagList) && tagList.ValueKind == JsonValueKind.Array
                ? tagList.EnumerateArray().Select(t => Text(t, "name")).OfType<string>().ToList()
                : [];
            events.Add(new MispEvent(id, info, updated, (int)(Long(e, "threat_level_id") ?? 4),
                GalaxyValues(tags, "threat-actor"), GalaxyValues(tags, "mitre-malware", "mitre-tool", "malpedia", "tool", "ransomware"),
                Techniques(tags)));
        }
        return events.OrderByDescending(e => e.Updated).Take(MaxEvents).ToList();
    }

    // Attributes flagged to_ids (meant for detection), from the event and its objects. Composite
    // values ("1.2.3.4|443", "file.exe|<md5>") are split; each part goes through the classifier.
    internal static IReadOnlyList<ClassifiedIndicator> ParseEvent(JsonElement root)
    {
        if (!root.TryGetProperty("Event", out var ev)) return [];
        var attributes = new List<JsonElement>();
        if (ev.TryGetProperty("Attribute", out var direct) && direct.ValueKind == JsonValueKind.Array) attributes.AddRange(direct.EnumerateArray());
        if (ev.TryGetProperty("Object", out var objects) && objects.ValueKind == JsonValueKind.Array)
            foreach (var obj in objects.EnumerateArray())
                if (obj.TryGetProperty("Attribute", out var inner) && inner.ValueKind == JsonValueKind.Array) attributes.AddRange(inner.EnumerateArray());

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<ClassifiedIndicator>();
        foreach (var attribute in attributes)
        {
            if (!attribute.TryGetProperty("to_ids", out var ids) || ids.ValueKind != JsonValueKind.True) continue;
            if (Text(attribute, "value") is not { } value) continue;
            foreach (var part in value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var indicator = ThreatIndicatorClassifier.Classify(part);
                if (indicator.Kind == IndicatorKind.Unknown || !seen.Add(indicator.Kind + ":" + indicator.Value)) continue;
                found.Add(indicator);
                if (found.Count == ThreatIndicatorExtractor.MaxIndicators) return found;
            }
        }
        return found;
    }

    // misp-galaxy:<galaxy>="Name - S0001" -> "Name", distinct, in order.
    private static List<string> GalaxyValues(IEnumerable<string> tags, params string[] galaxies) =>
        tags.Select(t => GalaxyTag().Match(t))
            .Where(m => m.Success && galaxies.Contains(m.Groups["galaxy"].Value, StringComparer.OrdinalIgnoreCase))
            .Select(m => MitreId().Replace(m.Groups["value"].Value, string.Empty).Trim())
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // ATT&CK techniques from any *attack-pattern galaxy, "Name (T1234)" when an id is given, one per name.
    private static List<string> Techniques(IEnumerable<string> tags)
    {
        var byName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in tags.Select(t => GalaxyTag().Match(t)).Where(m => m.Success && m.Groups["galaxy"].Value.EndsWith("attack-pattern", StringComparison.OrdinalIgnoreCase)))
        {
            var technique = TechniqueValue().Match(match.Groups["value"].Value);
            var name = technique.Groups["name"].Value.Trim();
            if (name.Length == 0) continue;
            var id = technique.Groups["id"].Success ? technique.Groups["id"].Value : null;
            if (!byName.TryGetValue(name, out var known) || known is null) byName[name] = id;
        }
        return byName.Select(p => p.Value is null ? p.Key : $"{p.Key} ({p.Value})").ToList();
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;

    private static long? Long(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) ? null
        : v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n
        : v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s) ? s
        : null;

    [GeneratedRegex(@"^misp-galaxy:(?<galaxy>[a-z0-9-]+)=""(?<value>[^""]+)""$", RegexOptions.IgnoreCase)]
    private static partial Regex GalaxyTag();

    [GeneratedRegex(@"\s+-\s+[ST]\d{4}(?:\.\d{3})?$")]
    private static partial Regex MitreId();

    [GeneratedRegex(@"^(?<name>.*?)(?:\s+-\s+(?<id>T\d{4}(?:\.\d{3})?))?$")]
    private static partial Regex TechniqueValue();
}
