namespace GwsBusinessSuite.Application.ThreatIntel;

// One-click pivots from an indicator to other services' own web pages (04-12-26, phase 2a). They
// open in the browser, where the person uses their own account if the site wants one, so the
// app needs no API keys for VirusTotal, Shodan, Censys and the rest.
public sealed record ThreatPivotLink(string Name, string Url);

public static class ThreatPivotLinks
{
    // A value in a result that can be investigated in turn, or null: "10 mx.example.com." -> the
    // mail host, a CNAME/NS target, an address, a certificate name ("*.example.com" -> the base
    // domain). TXT and CAA records are prose, not indicators.
    public static string? PivotTarget(string recordType, string value)
    {
        if (recordType is "TXT" or "CAA" || string.IsNullOrWhiteSpace(value)) return null;
        var candidate = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Last().TrimEnd('.');
        if (candidate.StartsWith("*.", StringComparison.Ordinal)) candidate = candidate[2..];
        var kind = ThreatIndicatorClassifier.Classify(candidate).Kind;
        return kind is IndicatorKind.IpAddress or IndicatorKind.Domain ? candidate.ToLowerInvariant() : null;
    }

    public static IReadOnlyList<ThreatPivotLink> For(ClassifiedIndicator indicator)
    {
        var value = Uri.EscapeDataString(indicator.Value);
        var host = indicator.Host is { } h ? Uri.EscapeDataString(h) : null;
        return indicator.Kind switch
        {
            IndicatorKind.IpAddress =>
            [
                new("VirusTotal", $"https://www.virustotal.com/gui/ip-address/{value}"),
                new("Shodan", $"https://www.shodan.io/host/{value}"),
                new("Censys", $"https://search.censys.io/hosts/{value}"),
                new("AbuseIPDB", $"https://www.abuseipdb.com/check/{value}"),
                new("GreyNoise", $"https://viz.greynoise.io/ip/{value}"),
                new("OTX", $"https://otx.alienvault.com/indicator/ip/{value}"),
                new("Talos", $"https://talosintelligence.com/reputation_center/lookup?search={value}"),
                new("SANS ISC", $"https://isc.sans.edu/ipinfo/{value}"),
                new("urlscan", $"https://urlscan.io/search/#page.ip:{value}"),
            ],
            IndicatorKind.Domain =>
            [
                new("VirusTotal", $"https://www.virustotal.com/gui/domain/{value}"),
                new("urlscan", $"https://urlscan.io/search/#page.domain:{value}"),
                new("crt.sh", $"https://crt.sh/?q={value}"),
                new("Censys", $"https://search.censys.io/search?resource=hosts&q={value}"),
                new("Shodan", $"https://www.shodan.io/search?query=hostname%3A{value}"),
                new("OTX", $"https://otx.alienvault.com/indicator/domain/{value}"),
                new("Talos", $"https://talosintelligence.com/reputation_center/lookup?search={value}"),
                new("Wayback", $"https://web.archive.org/web/*/{value}"),
                new("DNSDumpster", "https://dnsdumpster.com/"),
            ],
            IndicatorKind.Url =>
            [
                new("VirusTotal", $"https://www.virustotal.com/gui/search/{Uri.EscapeDataString(Uri.EscapeDataString(indicator.Value))}"),
                new("urlscan", $"https://urlscan.io/search/#{value}"),
                new("URLhaus", $"https://urlhaus.abuse.ch/browse.php?search={value}"),
                new("Wayback", $"https://web.archive.org/web/*/{value}"),
                .. host is null ? Array.Empty<ThreatPivotLink>() : [new ThreatPivotLink("crt.sh (host)", $"https://crt.sh/?q={host}")],
            ],
            IndicatorKind.Md5 or IndicatorKind.Sha1 or IndicatorKind.Sha256 =>
            [
                new("VirusTotal", $"https://www.virustotal.com/gui/file/{value}"),
                new("MalwareBazaar", $"https://bazaar.abuse.ch/browse.php?search={value}"),
                new("Hybrid Analysis", $"https://www.hybrid-analysis.com/search?query={value}"),
                new("OTX", $"https://otx.alienvault.com/indicator/file/{value}"),
                new("Triage", $"https://tria.ge/s?q={value}"),
            ],
            IndicatorKind.Cve =>
            [
                new("NVD", $"https://nvd.nist.gov/vuln/detail/{value}"),
                new("CVE.org", $"https://www.cve.org/CVERecord?id={value}"),
                new("Exploit-DB", $"https://www.exploit-db.com/search?cve={value}"),
                new("GitHub advisories", $"https://github.com/advisories?query={value}"),
                new("CIRCL", $"https://vulnerability.circl.lu/vuln/{value}"),
            ],
            _ => []
        };
    }
}
