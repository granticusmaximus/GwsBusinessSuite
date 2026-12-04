using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.ThreatIntel;

// Pulls every indicator out of pasted text (04-12-26, OSINT expansion phase 2c): a report, an
// email, a log or a plain list, defanged or not. Each candidate goes through the classifier, so
// what comes out is exactly what the search box would accept. Distinct, in order of appearance.
public static partial class ThreatIndicatorExtractor
{
    public const int MaxIndicators = 200;

    public static IReadOnlyList<ClassifiedIndicator> Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var refanged = ThreatIndicatorClassifier.Refang(text);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<ClassifiedIndicator>();
        var urlHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in CandidatePattern().Matches(refanged))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', ':', ')', ']', '>', '"', '\'');
            var indicator = ThreatIndicatorClassifier.Classify(candidate);
            if (indicator.Kind == IndicatorKind.Unknown) continue;
            // A bare filename ("report.pdf", "setup.exe") reads as a domain; skip common file types.
            if (indicator.Kind == IndicatorKind.Domain && FileExtension().IsMatch(indicator.Value)) continue;
            if (indicator.Kind == IndicatorKind.Url && indicator.Host is { } host) urlHosts.Add(host);
            // The host of a URL already found isn't repeated as its own domain.
            if (indicator.Kind == IndicatorKind.Domain && urlHosts.Contains(indicator.Value)) continue;
            if (!seen.Add(indicator.Kind + ":" + indicator.Value)) continue;
            found.Add(indicator);
            if (found.Count == MaxIndicators) break;
        }
        return found;
    }

    // URLs first (so their hosts aren't cut out of them), then emails, CIDRs, CVEs, ASNs (upper case
    // only, so "such as 3" isn't AS3), hashes,
    // crypto addresses, IPv4/IPv6 and domains.
    [GeneratedRegex(@"https?://[^\s""'<>]+|[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}|\b\d{1,3}(?:\.\d{1,3}){3}/\d{1,2}\b|\bCVE-\d{4}-\d{4,}\b|(?-i:\bASN?\s?\d{1,10}\b)|\b0x[0-9a-fA-F]{40}\b|\b[0-9a-fA-F]{64}\b|\b[0-9a-fA-F]{40}\b|\b[0-9a-fA-F]{32}\b|\bbc1[ac-hj-np-z02-9]{11,71}\b|\b[13][a-km-zA-HJ-NP-Z1-9]{25,34}\b|\b\d{1,3}(?:\.\d{1,3}){3}\b|\b(?:[0-9a-fA-F]{1,4}:){2,7}[0-9a-fA-F]{1,4}\b|\b(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z][A-Za-z0-9-]{0,61}[A-Za-z0-9]\b", RegexOptions.IgnoreCase)]
    private static partial Regex CandidatePattern();

    [GeneratedRegex(@"\.(?:pdf|docx?|xlsx?|pptx?|exe|dll|zip|rar|7z|txt|log|csv|json|xml|png|jpe?g|gif|js|ps1|bat|sh|py|msi|iso|lnk|html?)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileExtension();
}
