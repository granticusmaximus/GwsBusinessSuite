using System.Net;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 2b of the OSINT expansion (04-12-26). Lists, each confirmed live that day:
//   FireHOL level 1 netset (~74 KB of CIDRs), IPsum (~3 MB, "ip<TAB>count of lists"), Emerging
//   Threats compromised-ips.txt, blocklist.de all.txt (~340 KB), Phishing.Database
//   phishing-domains-ACTIVE.txt (~11 MB), OpenPhish's public feed (raw.githubusercontent.com, the
//   target of openphish.com/feed.txt's redirect) and phishunt.io/feed.txt (CC0).
// C2-Tracker was the plan too, but its repository was archived on 13-04-26 and its data removed;
// abuse.ch's Feodo and ThreatFox feeds already cover C2 servers.
// Lists load on first use and stay in memory with a sliding expiry, so an idle server lets them go.
public sealed class BlocklistService(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<BlocklistService> logger) : IBlocklistService
{
    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    internal sealed record IpList(string Name, string Url, string ReferenceUrl, string Description, Func<string, IpListData> Parse);
    internal sealed record DomainList(string Name, string Url, string ReferenceUrl, string Description, Func<string, HashSet<string>> Parse);

    // Exact addresses (with an optional count of lists for IPsum) and networks.
    internal sealed record IpListData(Dictionary<string, int> Addresses, List<IPNetwork> Networks);

    private static readonly IpList[] IpLists =
    [
        new("FireHOL level 1", "https://iplists.firehol.org/files/firehol_level1.netset", "https://iplists.firehol.org/?ipset=firehol_level1",
            "on FireHOL's level 1 list of networks safe to block outright (attack sources, hijacked and bogon ranges)", ParsePlainIps),
        new("IPsum", "https://raw.githubusercontent.com/stamparm/ipsum/master/ipsum.txt", "https://github.com/stamparm/ipsum",
            "on IPsum, which counts how many public blocklists name an address", ParseIpsum),
        new("Emerging Threats", "https://rules.emergingthreats.net/blockrules/compromised-ips.txt", "https://rules.emergingthreats.net/blockrules/",
            "on Emerging Threats' list of known compromised hosts", ParsePlainIps),
        new("blocklist.de", "https://lists.blocklist.de/lists/all.txt", "https://www.blocklist.de/en/index.html",
            "on blocklist.de, reported for attacks (SSH, mail, web, FTP brute force) in the last 48 hours", ParsePlainIps),
    ];

    private static readonly DomainList[] DomainLists =
    [
        new("Phishing.Database", "https://raw.githubusercontent.com/Phishing-Database/Phishing.Database/master/phishing-domains-ACTIVE.txt",
            "https://github.com/Phishing-Database/Phishing.Database", "an active phishing domain on Phishing.Database", ParseDomains),
        new("OpenPhish", "https://raw.githubusercontent.com/openphish/public_feed/refs/heads/main/feed.txt",
            "https://openphish.com/", "hosting a live phishing page on OpenPhish's public feed", ParseUrlHosts),
        new("phishunt", "https://phishunt.io/feed.txt", "https://phishunt.io/", "hosting a live phishing page on phishunt's feed", ParseUrlHosts),
    ];

    public async Task<IReadOnlyList<IndicatorMatch>> FindAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default)
    {
        var matches = new List<IndicatorMatch>();
        if (indicator.Kind == IndicatorKind.IpAddress && IPAddress.TryParse(indicator.Value, out var ip))
        {
            // FireHOL lists the private and reserved ranges too; public lists say nothing about those.
            if (ExposureIntelService.IsNonPublic(ip)) return matches;
            foreach (var list in IpLists)
            {
                var data = await LoadAsync("blocklist-ip:" + list.Name, list.Url, list.Parse, cancellationToken);
                if (data is null) continue;
                if (data.Addresses.TryGetValue(ip.ToString(), out var count))
                    matches.Add(new IndicatorMatch(list.Name, ip.ToString(),
                        count > 1 ? $"Listed {list.Description}: named by {count} lists" : $"Listed {list.Description}", null, list.ReferenceUrl));
                else if (data.Networks.FirstOrDefault(n => n.Contains(ip)) is { } network && network.PrefixLength > 0)
                    matches.Add(new IndicatorMatch(list.Name, network.ToString(), $"Inside {network}, {list.Description}", null, list.ReferenceUrl));
            }
        }
        else if (indicator.Host is { } host && indicator.Kind is IndicatorKind.Domain or IndicatorKind.Url or IndicatorKind.Email)
        {
            var candidates = HostAndParents(host.ToLowerInvariant());
            foreach (var list in DomainLists)
            {
                var domains = await LoadAsync("blocklist-domain:" + list.Name, list.Url, list.Parse, cancellationToken);
                if (domains is null) continue;
                if (candidates.FirstOrDefault(domains.Contains) is { } hit)
                    matches.Add(new IndicatorMatch(list.Name, hit, $"Listed as {list.Description}", null, list.ReferenceUrl));
            }
        }
        return matches;
    }

    // a.b.example.com -> a.b.example.com, b.example.com, example.com (a phishing kit on a subdomain
    // is often listed by its parent, and vice versa), never a bare TLD.
    internal static IReadOnlyList<string> HostAndParents(string host)
    {
        var labels = host.TrimEnd('.').Split('.');
        var list = new List<string>();
        for (var i = 0; i <= labels.Length - 2; i++) list.Add(string.Join('.', labels[i..]));
        return list;
    }

    private async Task<T?> LoadAsync<T>(string key, string url, Func<string, T> parse, CancellationToken cancellationToken) where T : class
    {
        if (cache.TryGetValue(key, out T? cached) && cached is not null) return cached;
        if (cache.TryGetValue(key + ":failed", out _)) return null;
        await LoadGate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(key, out cached) && cached is not null) return cached;
            using var response = await httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            var parsed = parse(await response.Content.ReadAsStringAsync(cancellationToken));
            cache.Set(key, parsed, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6),
                SlidingExpiration = TimeSpan.FromHours(2),
            });
            return parsed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogInformation(ex, "Blocklist {Url} didn't load", url);
            // Don't retry a failing list on every lookup for the next ten minutes.
            cache.Set(key + ":failed", true, TimeSpan.FromMinutes(10));
            return null;
        }
        finally
        {
            LoadGate.Release();
        }
    }

    internal static IpListData ParsePlainIps(string text)
    {
        var data = new IpListData(new Dictionary<string, int>(), []);
        foreach (var raw in Lines(text))
        {
            var entry = raw.Split((char[])[' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries)[0];
            if (entry.Contains('/'))
            {
                if (IPNetwork.TryParse(entry, out var network))
                {
                    if (network.PrefixLength == 32 || network.PrefixLength == 128) data.Addresses[network.BaseAddress.ToString()] = 1;
                    else data.Networks.Add(network);
                }
            }
            else if (IPAddress.TryParse(entry, out var ip)) data.Addresses[ip.ToString()] = 1;
        }
        return data;
    }

    internal static IpListData ParseIpsum(string text)
    {
        var data = new IpListData(new Dictionary<string, int>(), []);
        foreach (var raw in Lines(text))
        {
            var parts = raw.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 1 && IPAddress.TryParse(parts[0], out var ip))
                data.Addresses[ip.ToString()] = parts.Length > 1 && int.TryParse(parts[1], out var count) ? count : 1;
        }
        return data;
    }

    internal static HashSet<string> ParseDomains(string text) =>
        Lines(text).Select(l => l.Trim().TrimEnd('.').ToLowerInvariant()).Where(l => l.Contains('.') && !l.Contains(' ')).ToHashSet(StringComparer.Ordinal);

    internal static HashSet<string> ParseUrlHosts(string text) =>
        Lines(text)
            .Select(l => Uri.TryCreate(l.Trim(), UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : null)
            .OfType<string>()
            .Where(h => h.Contains('.'))
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));
}
