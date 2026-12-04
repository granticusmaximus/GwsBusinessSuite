using System.Net;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.ThreatIntel;

// Security news for the Signals stream (04-12-26), with the indicators each article names pulled
// out so they can be investigated in one click. Key-less RSS from SANS ISC, CISA, BleepingComputer,
// The Record, Unit 42, The Hacker News and ESET WeLiveSecurity.
public interface ISecurityNewsService
{
    Task<IReadOnlyList<SecurityNewsItem>> RecentAsync(CancellationToken cancellationToken = default);
}

public sealed record SecurityNewsItem(
    string Source,
    string Title,
    string Summary,
    string Url,
    DateTimeOffset? Published,
    IReadOnlyList<ClassifiedIndicator> Indicators)
{
    // A CVE is named in most news; an IP, hash, defanged domain or wallet is a lead to act on.
    public bool HasActionableIndicators => Indicators.Any(i => i.Kind != IndicatorKind.Cve);
}

public static partial class SecurityNewsText
{
    public const int MaxIndicatorsPerArticle = 30;
    public const int SummaryLength = 280;

    // Article HTML as plain text: tags (and with them every link's href) removed, entities decoded.
    public static string PlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = WebUtility.HtmlDecode(Tag().Replace(Hidden().Replace(html, " "), " "));
        return Whitespace().Replace(text, " ").Trim();
    }

    // The first SummaryLength characters, cut at a word.
    public static string Summary(string plain)
    {
        if (plain.Length <= SummaryLength) return plain;
        var cut = plain.LastIndexOf(' ', SummaryLength - 1);
        return plain[..(cut > 0 ? cut : SummaryLength)].TrimEnd('.', ',', ';', ' ') + "…";
    }

    // News mentions plenty of harmless hosts and numbers, so only what a writer marks as an
    // indicator is kept: hashes, CVEs and crypto addresses always; domains, URLs and IPs only when the
    // article defangs them (evil[.]com, hxxp://, 1.2.3[.]4). Sources that list indicators plainly
    // (SANS ISC diaries) keep plain public IPs too. Private, loopback and documentation addresses never count.
    public static IReadOnlyList<ClassifiedIndicator> Indicators(string plain, bool plainIpsAreIndicators)
    {
        var kept = new List<ClassifiedIndicator>();
        foreach (var indicator in ThreatIndicatorExtractor.Extract(plain))
        {
            var defanged = plain.IndexOf(indicator.Value, StringComparison.OrdinalIgnoreCase) < 0;
            var keep = indicator.Kind switch
            {
                IndicatorKind.Md5 or IndicatorKind.Sha1 or IndicatorKind.Sha256 or IndicatorKind.Cve
                    or IndicatorKind.BitcoinAddress or IndicatorKind.EthereumAddress => true,
                IndicatorKind.IpAddress => IsPublic(indicator.Value) && (defanged || plainIpsAreIndicators),
                IndicatorKind.Domain or IndicatorKind.Url => defanged,
                _ => false,
            };
            if (!keep) continue;
            kept.Add(indicator);
            if (kept.Count == MaxIndicatorsPerArticle) break;
        }
        return kept;
    }

    public static bool IsPublic(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return false;
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast);
        var b = address.GetAddressBytes();
        return b[0] switch
        {
            0 or 10 or 127 or >= 224 => false,
            100 when b[1] is >= 64 and <= 127 => false,
            169 when b[1] == 254 => false,
            172 when b[1] is >= 16 and <= 31 => false,
            192 when b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2) => false,
            198 when b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100) => false,
            203 when b[1] == 0 && b[2] == 113 => false,
            _ => true,
        };
    }

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
