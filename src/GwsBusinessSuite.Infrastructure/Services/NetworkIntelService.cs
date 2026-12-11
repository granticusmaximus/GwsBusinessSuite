using System.Globalization;
using System.Net;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 2a of the OSINT expansion (04-12-26). Sources, each confirmed live that day:
//   RIPEstat (stat.ripe.net/data/*): network-info (prefix + origin ASNs), as-overview (holder),
//     abuse-contact-finder (abuse emails + authoritative RIR), routing-status (first seen,
//     visibility across RIS peers). Free; RIPE asks commercial users to get in touch.
//   PeeringDB (/api/net?asn=): the operator's own name, type, scope and peering policy.
//   Team Cymru over DNS: TXT at <reversed-ip>.origin.asn.cymru.com is
//     "ASN | prefix | CC | registry | allocated", through the existing DNS-over-HTTPS lookup.
// Each part fails on its own; results are cached for six hours per IP.
public sealed class NetworkIntelService(
    HttpClient httpClient,
    IDnsRecordLookup dns,
    IMemoryCache cache,
    ILogger<NetworkIntelService> logger) : INetworkIntelService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);
    private const string Ripe = "https://stat.ripe.net/data/";

    public async Task<NetworkIntelResult> InvestigateAsync(string ipAddress, CancellationToken cancellationToken = default)
    {
        if (!IPAddress.TryParse(ipAddress.Trim(), out var ip))
            return Empty(ipAddress, "Enter an IP address.");
        var key = "network-intel:" + ip;
        if (cache.TryGetValue(key, out NetworkIntelResult? cached) && cached is not null) return cached;

        var errors = new List<string>();
        var resource = Uri.EscapeDataString(ip.ToString());
        var infoTask = TryAsync(() => GetRipeDataAsync($"network-info/data.json?resource={resource}", cancellationToken), "RIPEstat network info", errors);
        var abuseTask = TryAsync(() => GetRipeDataAsync($"abuse-contact-finder/data.json?resource={resource}", cancellationToken), "RIPEstat abuse contact", errors);
        var cymruTask = TryAsync(() => dns.QueryAsync(CymruOriginName(ip), "TXT", cancellationToken), "Team Cymru", errors);
        await Task.WhenAll(infoTask, abuseTask, cymruTask);

        var (prefix, asn) = ParseNetworkInfo(await infoTask);
        var (abuseContacts, rir) = ParseAbuseContacts(await abuseTask);
        var cymru = ParseCymruOrigin(await cymruTask);
        prefix ??= cymru?.Prefix;
        asn ??= cymru?.Asn;

        Task<JsonElement?> overviewTask = Task.FromResult<JsonElement?>(null), routingTask = Task.FromResult<JsonElement?>(null);
        Task<PeeringDbNetwork?> peeringTask = Task.FromResult<PeeringDbNetwork?>(null);
        if (asn is { } a)
        {
            overviewTask = TryAsync(() => GetRipeDataAsync($"as-overview/data.json?resource=AS{a}", cancellationToken), "RIPEstat AS overview", errors);
            peeringTask = TryAsync(() => GetPeeringDbAsync(a, cancellationToken), "PeeringDB", errors);
        }
        if (prefix is not null)
            routingTask = TryAsync(() => GetRipeDataAsync($"routing-status/data.json?resource={Uri.EscapeDataString(prefix)}", cancellationToken), "RIPEstat routing", errors);
        await Task.WhenAll(overviewTask, routingTask, peeringTask);

        var result = new NetworkIntelResult(
            ip.ToString(), prefix, asn, ParseAsHolder(await overviewTask), rir ?? cymru?.Registry, cymru?.Country, cymru?.Allocated,
            abuseContacts, ParseRouting(await routingTask), await peeringTask, errors);
        cache.Set(key, result, CacheDuration);
        return result;
    }

    public async Task<AsnIntelResult> InvestigateAsnAsync(int asn, CancellationToken cancellationToken = default)
    {
        var key = "asn-intel:" + asn;
        if (cache.TryGetValue(key, out AsnIntelResult? cached) && cached is not null) return cached;
        var errors = new List<string>();
        var overviewTask = TryAsync(() => GetRipeDataAsync($"as-overview/data.json?resource=AS{asn}", cancellationToken), "RIPEstat AS overview", errors);
        var routingTask = TryAsync(() => GetRipeDataAsync($"routing-status/data.json?resource=AS{asn}", cancellationToken), "RIPEstat routing", errors);
        var cymruTask = TryAsync(() => dns.QueryAsync($"AS{asn}.asn.cymru.com", "TXT", cancellationToken), "Team Cymru", errors);
        var peeringTask = TryAsync(() => GetPeeringDbAsync(asn, cancellationToken), "PeeringDB", errors);
        await Task.WhenAll(overviewTask, routingTask, cymruTask, peeringTask);

        var overview = await overviewTask;
        bool? announced = overview is { } o && o.TryGetProperty("announced", out var an) && an.ValueKind is JsonValueKind.True or JsonValueKind.False ? an.GetBoolean() : null;
        var (v4, v6) = ParseAnnouncedPrefixes(await routingTask);
        var cymru = ParseCymruAs(await cymruTask);
        var result = new AsnIntelResult(asn, ParseAsHolder(overview) ?? cymru?.Name, announced, cymru?.Registry, cymru?.Country, cymru?.Allocated,
            v4, v6, await peeringTask, errors);
        cache.Set(key, result, CacheDuration);
        return result;
    }

    internal sealed record CymruAs(string? Country, string? Registry, DateOnly? Allocated, string? Name);

    // "15169 | US | arin | 2000-03-30 | GOOGLE - Google LLC, US"
    internal static CymruAs? ParseCymruAs(IReadOnlyList<string>? answers)
    {
        var first = answers?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first)) return null;
        var parts = first.Trim('"', ' ').Split('|').Select(p => p.Trim()).ToArray();
        if (parts.Length < 5) return null;
        DateOnly? allocated = DateOnly.TryParseExact(parts[3], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        return new CymruAs(NullIfEmpty(parts[1]), NullIfEmpty(parts[2]), allocated, NullIfEmpty(parts[4]));
    }

    internal static (int? V4, int? V6) ParseAnnouncedPrefixes(JsonElement? data)
    {
        if (data is not { } d || !d.TryGetProperty("announced_space", out var space) || space.ValueKind != JsonValueKind.Object) return (null, null);
        static int? Count(JsonElement s, string family) =>
            s.TryGetProperty(family, out var f) && f.TryGetProperty("prefixes", out var p) && p.TryGetInt32(out var n) ? n : null;
        return (Count(space, "v4"), Count(space, "v6"));
    }

    private static NetworkIntelResult Empty(string ip, string error) =>
        new(ip, null, null, null, null, null, null, [], null, null, [error]);

    private async Task<T?> TryAsync<T>(Func<Task<T>> load, string source, List<string> errors)
    {
        try { return await load(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "{Source} lookup failed", source);
            lock (errors) errors.Add($"{source} didn't answer.");
            return default;
        }
    }

    private async Task<JsonElement?> GetRipeDataAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(Ripe + path, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.TryGetProperty("data", out var data) ? data.Clone() : null;
    }

    private async Task<PeeringDbNetwork?> GetPeeringDbAsync(int asn, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"https://www.peeringdb.com/api/net?asn={asn}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return ParsePeeringDb(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    // 8.8.4.4 -> 4.4.8.8.origin.asn.cymru.com; IPv6 uses origin6 with reversed nibbles.
    internal static string CymruOriginName(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4) return string.Join('.', bytes.Reverse()) + ".origin.asn.cymru.com";
        var nibbles = Convert.ToHexString(bytes).ToLowerInvariant().Reverse();
        return string.Join('.', nibbles) + ".origin6.asn.cymru.com";
    }

    internal sealed record CymruOrigin(int? Asn, string? Prefix, string? Country, string? Registry, DateOnly? Allocated);

    // "15169 | 8.8.8.0/24 | US | arin | 2023-12-28", possibly quoted, possibly several ASNs ("13335 209242 | ...").
    internal static CymruOrigin? ParseCymruOrigin(IReadOnlyList<string>? answers)
    {
        var first = answers?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first)) return null;
        var parts = first.Trim('"', ' ').Split('|').Select(p => p.Trim()).ToArray();
        if (parts.Length < 4) return null;
        int? asn = int.TryParse(parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var a) ? a : null;
        DateOnly? allocated = parts.Length > 4 && DateOnly.TryParseExact(parts[4], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        return new CymruOrigin(asn, NullIfEmpty(parts[1]), NullIfEmpty(parts[2]), NullIfEmpty(parts[3]), allocated);
    }

    internal static (string? Prefix, int? Asn) ParseNetworkInfo(JsonElement? data)
    {
        if (data is not { } d) return (null, null);
        var prefix = d.TryGetProperty("prefix", out var p) && p.ValueKind == JsonValueKind.String ? NullIfEmpty(p.GetString()) : null;
        int? asn = null;
        if (d.TryGetProperty("asns", out var asns) && asns.ValueKind == JsonValueKind.Array)
            foreach (var item in asns.EnumerateArray())
                if (int.TryParse(item.ValueKind == JsonValueKind.Number ? item.GetRawText() : item.GetString(), out var n)) { asn = n; break; }
        return (prefix, asn);
    }

    internal static (IReadOnlyList<string> Contacts, string? Rir) ParseAbuseContacts(JsonElement? data)
    {
        if (data is not { } d) return ([], null);
        var contacts = d.TryGetProperty("abuse_contacts", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(c => c.GetString()).OfType<string>().Where(c => c.Contains('@')).Distinct().ToList()
            : [];
        var rir = d.TryGetProperty("authoritative_rir", out var r) && r.ValueKind == JsonValueKind.String ? NullIfEmpty(r.GetString()) : null;
        return (contacts, rir);
    }

    internal static string? ParseAsHolder(JsonElement? data) =>
        data is { } d && d.TryGetProperty("holder", out var h) && h.ValueKind == JsonValueKind.String ? NullIfEmpty(h.GetString()) : null;

    internal static RoutingHistory? ParseRouting(JsonElement? data)
    {
        if (data is not { } d) return null;
        DateTimeOffset? firstSeen = null;
        int? firstOrigin = null;
        if (d.TryGetProperty("first_seen", out var first) && first.ValueKind == JsonValueKind.Object)
        {
            if (first.TryGetProperty("time", out var t) && DateTimeOffset.TryParse(t.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                firstSeen = time;
            if (first.TryGetProperty("origin", out var o) && int.TryParse(o.ValueKind == JsonValueKind.Number ? o.GetRawText() : o.GetString(), out var origin))
                firstOrigin = origin;
        }
        int seeing = 0, total = 0;
        if (d.TryGetProperty("visibility", out var visibility) && visibility.ValueKind == JsonValueKind.Object)
            foreach (var family in visibility.EnumerateObject())
            {
                if (family.Value.TryGetProperty("ris_peers_seeing", out var s) && s.TryGetInt32(out var sv)) seeing += sv;
                if (family.Value.TryGetProperty("total_ris_peers", out var tp) && tp.TryGetInt32(out var tv)) total += tv;
            }
        var origins = new List<int>();
        if (d.TryGetProperty("origins", out var originList) && originList.ValueKind == JsonValueKind.Array)
            foreach (var entry in originList.EnumerateArray())
                if (entry.TryGetProperty("origin", out var o) && int.TryParse(o.ValueKind == JsonValueKind.Number ? o.GetRawText() : o.GetString(), out var asn) && !origins.Contains(asn))
                    origins.Add(asn);
        origins.Sort();
        return firstSeen is null && total == 0 ? null : new RoutingHistory(firstSeen, firstOrigin, seeing, total, origins);
    }

    internal static PeeringDbNetwork? ParsePeeringDb(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return null;
        var net = data[0];
        string? S(string name) => net.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? NullIfEmpty(v.GetString()) : null;
        var name = S("name");
        return name is null ? null : new PeeringDbNetwork(name, S("aka"), S("website"), S("info_type"), S("info_scope"), S("policy_general"));
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
