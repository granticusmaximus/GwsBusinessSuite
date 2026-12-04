using System.Globalization;
using System.Net;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 2b of the OSINT expansion (04-12-26). Sources, each confirmed live that day:
//   SANS ISC (isc.sans.edu/api/ip/<ip>?json): count/attacks/mindate/maxdate when DShield sensors
//     saw it (often null), "weblogs" for web attack reports, "threatfeeds" naming the lists it's on.
//   GreyNoise Community (api.greynoise.io/v3/community/<ip>): no key; 404 with noise=false means
//     "not observed scanning", 429 means the daily allowance (about ten) is used up.
//   Onionoo (onionoo.torproject.org/details?search=<ip>): the Tor relays on that address.
public sealed class IpActivityService(
    HttpClient httpClient,
    IMemoryCache cache,
    TimeProvider time,
    ILogger<IpActivityService> logger) : IIpActivityService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);
    private static readonly TimeSpan GreyNoiseCacheDuration = TimeSpan.FromHours(24);
    private const string GreyNoisePausedKey = "greynoise:paused-until";

    public async Task<IpActivityResult> InvestigateAsync(string ipAddress, CancellationToken cancellationToken = default)
    {
        if (!IPAddress.TryParse(ipAddress.Trim(), out var ip))
            return new IpActivityResult(ipAddress, null, null, [], ["Enter an IP address."]);
        var value = ip.ToString();
        var key = "ip-activity:" + value;
        if (cache.TryGetValue(key, out IpActivityResult? cached) && cached is not null) return cached;

        var errors = new List<string>();
        var iscTask = TryAsync(() => GetIscAsync(value, cancellationToken), "SANS ISC", errors);
        var greyNoiseTask = TryAsync(() => GetGreyNoiseAsync(value, errors, cancellationToken), "GreyNoise", errors);
        var torTask = TryAsync(() => GetTorRelaysAsync(value, cancellationToken), "Onionoo", errors);
        await Task.WhenAll(iscTask, greyNoiseTask, torTask);

        var result = new IpActivityResult(value, await iscTask, await greyNoiseTask, await torTask ?? [], errors);
        cache.Set(key, result, CacheDuration);
        return result;
    }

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

    private async Task<IscReport?> GetIscAsync(string ip, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"https://isc.sans.edu/api/ip/{ip}?json", cancellationToken);
        response.EnsureSuccessStatusCode();
        return ParseIsc(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private async Task<GreyNoiseReport?> GetGreyNoiseAsync(string ip, List<string> errors, CancellationToken cancellationToken)
    {
        var key = "greynoise:" + ip;
        if (cache.TryGetValue(key, out GreyNoiseReport? cached)) return cached;
        if (cache.TryGetValue(GreyNoisePausedKey, out DateTimeOffset pausedUntil) && pausedUntil > time.GetUtcNow())
        {
            lock (errors) errors.Add("GreyNoise's free daily lookups are used up; it's back tomorrow.");
            return null;
        }

        using var response = await httpClient.GetAsync($"https://api.greynoise.io/v3/community/{ip}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var tomorrow = time.GetUtcNow().UtcDateTime.Date.AddDays(1);
            cache.Set(GreyNoisePausedKey, new DateTimeOffset(tomorrow, TimeSpan.Zero), new DateTimeOffset(tomorrow, TimeSpan.Zero));
            lock (errors) errors.Add("GreyNoise's free daily lookups are used up; it's back tomorrow.");
            return null;
        }
        if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
        var report = ParseGreyNoise(ip, await response.Content.ReadAsStringAsync(cancellationToken));
        cache.Set(key, report, GreyNoiseCacheDuration);
        return report;
    }

    private async Task<IReadOnlyList<TorRelay>> GetTorRelaysAsync(string ip, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(
            $"https://onionoo.torproject.org/details?search={Uri.EscapeDataString(ip)}&fields=nickname,fingerprint,flags,running,first_seen,last_seen,or_addresses", cancellationToken);
        response.EnsureSuccessStatusCode();
        return ParseOnionoo(await response.Content.ReadAsStringAsync(cancellationToken), ip);
    }

    internal static IscReport? ParseIsc(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("ip", out var ip) || ip.ValueKind != JsonValueKind.Object) return null;
        var weblogs = ip.TryGetProperty("weblogs", out var w) && w.ValueKind == JsonValueKind.Object ? w : default;
        var feeds = ip.TryGetProperty("threatfeeds", out var f) && f.ValueKind == JsonValueKind.Object
            ? f.EnumerateObject().Select(p => p.Name).ToList()
            : [];
        var report = new IscReport(
            Int(ip, "count") ?? Int(weblogs, "count"),
            Int(ip, "attacks"),
            Date(ip, "mindate") ?? Date(weblogs, "firstseen"),
            Date(ip, "maxdate") ?? Date(weblogs, "lastseen"),
            feeds);
        return report;
    }

    internal static GreyNoiseReport ParseGreyNoise(string ip, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        bool B(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        string? S(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        return new GreyNoiseReport(B("noise"), B("riot"), S("classification"), S("name") is "unknown" ? null : S("name"),
            Date(root, "last_seen"), S("link") ?? $"https://viz.greynoise.io/ip/{ip}");
    }

    // Onionoo's search matches address prefixes (185.220.101.4 also finds .40-.49), so only relays
    // listening on exactly this address are kept.
    internal static IReadOnlyList<TorRelay> ParseOnionoo(string json, string ip)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("relays", out var relays) || relays.ValueKind != JsonValueKind.Array) return [];
        var list = new List<TorRelay>();
        foreach (var relay in relays.EnumerateArray())
        {
            var nickname = relay.TryGetProperty("nickname", out var n) ? n.GetString() : null;
            var fingerprint = relay.TryGetProperty("fingerprint", out var fp) ? fp.GetString() : null;
            if (nickname is null || fingerprint is null) continue;
            if (relay.TryGetProperty("or_addresses", out var addresses) && addresses.ValueKind == JsonValueKind.Array
                && !addresses.EnumerateArray().Any(a => AddressOf(a.GetString()) == ip)) continue;
            var flags = relay.TryGetProperty("flags", out var fl) && fl.ValueKind == JsonValueKind.Array
                ? fl.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList()
                : [];
            list.Add(new TorRelay(nickname, fingerprint, flags,
                relay.TryGetProperty("running", out var r) && r.ValueKind == JsonValueKind.True,
                Time(relay, "first_seen"), Time(relay, "last_seen"), flags.Contains("Exit")));
        }
        return list;
    }

    // "185.220.101.4:9003" or "[2a0b:f4c2::4]:9003" -> the address.
    private static string? AddressOf(string? endpoint)
    {
        if (endpoint is null) return null;
        var host = endpoint.StartsWith('[') ? endpoint[1..endpoint.IndexOf(']')] : endpoint[..endpoint.LastIndexOf(':')];
        return IPAddress.TryParse(host, out var parsed) ? parsed.ToString() : host;
    }

    private static int? Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static DateOnly? Date(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    // Onionoo times are "yyyy-MM-dd HH:mm:ss" in UTC.
    private static DateTimeOffset? Time(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParseExact(v.GetString(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
