using System.Diagnostics;
using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Infrastructure.Services;

// One small request to each source, all at once, each given 10 seconds. Through the shared
// RefusedHostPauseHandler like every other call, so a site that refuses this server is reported as
// paused, not asked again.
public sealed class SourceHealthService(HttpClient httpClient) : ISourceHealthService
{
    // NotFoundIsAnswer: the source answers 404 for "nothing known about this" (GreyNoise does for an IP it hasn't seen).
    internal sealed record Source(string Name, string Used, string Url, bool NotFoundIsAnswer = false);

    internal static readonly Source[] Sources =
    [
        new("RDAP (rdap.org)", "Domain and IP registration", "https://rdap.org/domain/example.com"),
        new("Shodan InternetDB", "Open ports and CVEs", "https://internetdb.shodan.io/8.8.8.8"),
        new("crt.sh", "Certificate-transparency hostnames", "https://crt.sh/?q=example.com&output=json&exclude=expired"),
        new("Wayback Machine", "Archive history, save now", "https://archive.org/wayback/available?url=example.com"),
        new("abuse.ch Feodo Tracker", "Botnet C2 servers", "https://feodotracker.abuse.ch/downloads/ipblocklist.json"),
        new("FIRST EPSS", "Exploit prediction scores", "https://api.first.org/data/v1/epss?cve=CVE-2021-44228"),
        new("CIRCL CVE", "New CVEs", "https://cve.circl.lu/api/cve/CVE-2021-44228"),
        new("CIRCL hashlookup", "Known-good files", "https://hashlookup.circl.lu/info"),
        new("RIPEstat", "Network, routing, abuse contact", "https://stat.ripe.net/data/abuse-contact-finder/data.json?resource=8.8.8.8"),
        new("PeeringDB", "Who runs an ASN", "https://www.peeringdb.com/api/net?asn=15169"),
        new("Tor Onionoo", "Tor relay details", "https://onionoo.torproject.org/summary?limit=1"),
        new("SANS ISC", "Attack reports for an IP", "https://isc.sans.edu/api/ip/8.8.8.8?json"),
        new("GreyNoise Community", "Mass-scanner check", "https://api.greynoise.io/v3/community/8.8.8.8", NotFoundIsAnswer: true),
        new("XposedOrNot", "Breaches for your addresses", "https://api.xposedornot.com/v1/breaches"),
        new("GLEIF", "Company records", "https://api.gleif.org/api/v1/lei-records?page[size]=1"),
        new("OFAC sanctions", "US sanctions list", "https://sanctionslistservice.ofac.treas.gov/api/PublicationPreview/exports/sdn.csv"),
        new("mempool.space", "Bitcoin addresses", "https://mempool.space/api/blocks/tip/height"),
        new("RansomLook", "Ransomware leak posts", "https://www.ransomlook.io/api/recent"),
        new("MISP galaxy", "Threat actors, ATT&CK", "https://raw.githubusercontent.com/MISP/misp-galaxy/main/clusters/threat-actor.json"),
        new("CIRCL MISP OSINT feed", "Signals: curated reports", "https://www.circl.lu/doc/misp/feed-osint/manifest.json"),
        new("Have I Been Pwned", "Recent data breaches", "https://haveibeenpwned.com/api/v3/latestbreach"),
        new("GitHub API", "Paste watch, footprint", "https://api.github.com/rate_limit"),
        new("paste.gg", "Paste watch", "https://api.paste.gg/v1/pastes"),
    ];

    public async Task<IReadOnlyList<SourceHealth>> CheckAsync(CancellationToken cancellationToken = default) =>
        await Task.WhenAll(Sources.Select(source => CheckOneAsync(source, cancellationToken)));

    private async Task<SourceHealth> CheckOneAsync(Source source, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var started = Stopwatch.GetTimestamp();
        try
        {
            // Headers only: a large file (the OFAC list) needn't download to prove the source is up.
            using var response = await httpClient.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var ms = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return (int)response.StatusCode < 400 || (source.NotFoundIsAnswer && response.StatusCode == System.Net.HttpStatusCode.NotFound)
                ? new SourceHealth(source.Name, source.Used, true, ms, null)
                : new SourceHealth(source.Name, source.Used, false, ms, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new SourceHealth(source.Name, source.Used, false, null,
                ex is TaskCanceledException ? "No answer in 10 seconds" : ex.Message.Contains("not asking", StringComparison.OrdinalIgnoreCase) ? "Paused: it refused this server" : ex.Message);
        }
    }
}
