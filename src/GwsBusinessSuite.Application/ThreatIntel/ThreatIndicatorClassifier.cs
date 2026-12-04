using System.Net;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.ThreatIntel;

public enum IndicatorKind
{
    Unknown,
    IpAddress,
    Domain,
    Url,
    Cve,
    Md5,
    Sha1,
    Sha256,
    // Added 04-12-26 (OSINT expansion phase 2c). Appended so stored names keep their meaning.
    Email,
    Asn,
    Cidr,
    BitcoinAddress,
    EthereumAddress
}

public sealed record ClassifiedIndicator(IndicatorKind Kind, string Value, string? Host)
{
    public bool IsHash => Kind is IndicatorKind.Md5 or IndicatorKind.Sha1 or IndicatorKind.Sha256;
}

// Works out what someone typed into the Threat Intelligence search box so it can be routed to the
// right lookups. Also accepts defanged input (hxxp://, example[.]com) since that's how indicators
// are usually pasted from reports.
public static partial class ThreatIndicatorClassifier
{
    public static ClassifiedIndicator Classify(string? input)
    {
        var value = Refang((input ?? string.Empty).Trim());
        if (value.Length == 0) return new(IndicatorKind.Unknown, value, null);

        if (CvePattern().IsMatch(value)) return new(IndicatorKind.Cve, value.ToUpperInvariant(), null);

        if (HexPattern().IsMatch(value))
        {
            var kind = value.Length switch { 32 => IndicatorKind.Md5, 40 => IndicatorKind.Sha1, 64 => IndicatorKind.Sha256, _ => IndicatorKind.Unknown };
            if (kind != IndicatorKind.Unknown) return new(kind, value.ToLowerInvariant(), null);
        }

        // IPAddress.TryParse also takes shorthand IPv4 ("443" is 0.0.1.187, "10.1" is 10.0.0.1), so a
        // port or a number would read as an address; IPv4 needs all four parts (04-12-26).
        var bare = value.Trim('[', ']');
        if ((bare.Contains(':') || bare.Count(c => c == '.') == 3) && IPAddress.TryParse(bare, out var ip))
            return new(IndicatorKind.IpAddress, ip.ToString(), ip.ToString());

        // An address range: its network is investigated through its base address.
        if (value.Contains('/') && !value.Contains("://", StringComparison.Ordinal) && IPNetwork.TryParse(value, out var network))
            return new(IndicatorKind.Cidr, network.ToString(), null);

        if (AsnPattern().Match(value) is { Success: true } asn) return new(IndicatorKind.Asn, "AS" + asn.Groups[1].Value, null);

        if (EthereumPattern().IsMatch(value)) return new(IndicatorKind.EthereumAddress, value.ToLowerInvariant(), null);
        if (BitcoinPattern().IsMatch(value)) return new(IndicatorKind.BitcoinAddress, value, null);

        // An email address: its domain gets the domain lookups.
        if (EmailPattern().Match(value) is { Success: true } email && DomainPattern().IsMatch(email.Groups[1].Value.ToLowerInvariant()))
            return new(IndicatorKind.Email, value.ToLowerInvariant(), email.Groups[1].Value.ToLowerInvariant());

        if (value.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return new(IndicatorKind.Url, value, uri.Host.ToLowerInvariant());
        }

        var host = value.TrimEnd('.').ToLowerInvariant();
        if (DomainPattern().IsMatch(host)) return new(IndicatorKind.Domain, host, host);

        return new(IndicatorKind.Unknown, value, null);
    }

    public static string Refang(string value) => value
        .Replace("hxxps://", "https://", StringComparison.OrdinalIgnoreCase)
        .Replace("hxxp://", "http://", StringComparison.OrdinalIgnoreCase)
        .Replace("[.]", ".", StringComparison.Ordinal)
        .Replace("(.)", ".", StringComparison.Ordinal)
        .Replace("[:]", ":", StringComparison.Ordinal);

    [GeneratedRegex(@"^ASN?\s?(\d{1,10})$", RegexOptions.IgnoreCase)]
    private static partial Regex AsnPattern();

    [GeneratedRegex(@"^0x[0-9a-fA-F]{40}$")]
    private static partial Regex EthereumPattern();

    // Legacy and script addresses (base58, starting 1 or 3) and SegWit/Taproot (bech32, bc1...).
    [GeneratedRegex(@"^([13][a-km-zA-HJ-NP-Z1-9]{25,34}|bc1[ac-hj-np-z02-9]{11,71})$")]
    private static partial Regex BitcoinPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._%+-]{1,64}@([A-Za-z0-9.-]{1,253})$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^CVE-\d{4}-\d{4,}$", RegexOptions.IgnoreCase)]
    private static partial Regex CvePattern();

    [GeneratedRegex(@"^[0-9a-fA-F]+$")]
    private static partial Regex HexPattern();

    [GeneratedRegex(@"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$")]
    private static partial Regex DomainPattern();
}
