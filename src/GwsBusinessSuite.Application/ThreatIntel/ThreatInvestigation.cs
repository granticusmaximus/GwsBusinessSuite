namespace GwsBusinessSuite.Application.ThreatIntel;

// One indicator, every lookup that applies (11-12-26, moved out of the Threat Intelligence page so a
// SentinelGPT playbook runs exactly what the search box runs).
public interface IThreatInvestigator
{
    Task<ThreatInvestigationSnapshot> RunAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default);
}

public static class ThreatInvestigationSummary
{
    // One line for the history list: what the lookups found, most telling first.
    public static string Summarize(ClassifiedIndicator indicator, ThreatInvestigationSnapshot snapshot)
    {
        var parts = new List<string>();
        if (snapshot.Matches.Count > 0)
            parts.Add($"in threat feeds: {string.Join(", ", snapshot.Matches.Select(m => m.Feed).Distinct())}");
        else if (indicator.Kind != IndicatorKind.Cve)
            parts.Add("not in threat feeds or blocklists");
        if (snapshot.Exposure?.SpamhausDrop is not null) parts.Add("on Spamhaus DROP");
        if (snapshot.Exposure?.IsTorExitNode == true) parts.Add("Tor exit node");
        if (snapshot.Exposure?.IpExposure is { } ip)
            parts.Add($"{ip.Ports.Count} open port{(ip.Ports.Count == 1 ? "" : "s")}{(ip.Vulnerabilities.Count > 0 ? $", {ip.Vulnerabilities.Count} known CVEs" : "")}");
        if (snapshot.Domain?.Registration?.Registrar is { } registrar) parts.Add(registrar);
        if (snapshot.Network is { Asn: { } asn } network) parts.Add($"AS{asn}{(network.AsHolder is null ? "" : $" {network.AsHolder}")}");
        if (snapshot.KnownFile is not null) parts.Add("a known file (NSRL)");
        if (snapshot.Activity?.GreyNoise is { Noise: true } noise) parts.Add($"GreyNoise: scanning, {noise.Classification ?? "unclassified"}");
        if (snapshot.Activity?.Isc is { Seen: true } isc) parts.Add($"SANS ISC: {isc.Reports ?? 0} reports");
        if (snapshot.Asn is { } asnInfo) parts.Add($"AS{asnInfo.Asn}{(asnInfo.Holder is null ? "" : $" {asnInfo.Holder}")}");
        if (snapshot.Crypto is { } cryptoInfo)
        {
            parts.Add(cryptoInfo.Sanctions.Count > 0 ? $"on the {cryptoInfo.Sanctions[0].List} sanctions list" : $"{cryptoInfo.TransactionCount ?? 0} transactions");
            if (cryptoInfo.SanctionedCounterparties is { Count: > 0 } parties) parts.Add($"{parties.Count} sanctioned counterpart{(parties.Count == 1 ? "y" : "ies")}");
        }
        if (snapshot.EmailSecurity is { } mailInfo) parts.Add($"mail domain grade {mailInfo.Grade}");
        if (snapshot.Website?.Observatory is { } siteGrade) parts.Add($"site security grade {siteGrade.Grade}");
        if (snapshot.Cve is { } cve)
        {
            if (cve.CvssScore is { } score) parts.Add($"CVSS {score:0.0}");
            parts.Add(cve.KnownExploited is null ? "not on KEV" : "exploited in the wild");
        }
        if (snapshot.Exploits?.HasPublicExploit == true) parts.Add("public exploit available");
        return parts.Count == 0 ? "No findings." : char.ToUpperInvariant(parts[0][0]) + string.Join("; ", parts)[1..] + ".";
    }
}
