using System.Text;

namespace GwsBusinessSuite.Application.ThreatIntel;

// The Sentinel page an exported investigation becomes. Malicious values are written defanged
// (hxxp, [.]) so nothing on the page is a live link to attacker infrastructure.
public static class ThreatInvestigationMarkdown
{
    public static string Build(string query, string summary, DateTimeOffset createdAt, string createdBy, ThreatInvestigationSnapshot snapshot)
    {
        var md = new StringBuilder();
        md.AppendLine($"Investigation of `{Defang(query)}` by {createdBy} on {createdAt:dd-MM-yy HH:mm} UTC.");
        md.AppendLine();
        md.AppendLine($"**Summary:** {summary}");
        md.AppendLine();

        if (snapshot.Matches.Count > 0)
        {
            md.AppendLine("## Threat feed matches");
            foreach (var match in snapshot.Matches)
                md.AppendLine($"- **{match.Feed}**: `{Defang(match.MatchedValue)}` - {match.Description}{(match.SeenAt is { } seen ? $" (seen {seen:dd-MM-yy})" : "")} - [report]({match.ReferenceUrl})");
            md.AppendLine();
        }

        if (snapshot.Domain is { } domain)
        {
            if (domain.Registration is { } reg)
            {
                md.AppendLine("## Registration");
                md.AppendLine($"- Registrar / org: {reg.Registrar ?? "Unknown"}");
                if (reg.Registered is { } registered) md.AppendLine($"- Registered: {registered:dd-MM-yy}");
                if (reg.Expires is { } expires) md.AppendLine($"- Expires: {expires:dd-MM-yy}");
                if (reg.Nameservers.Count > 0) md.AppendLine($"- Nameservers: {string.Join(", ", reg.Nameservers)}");
                md.AppendLine();
            }

            if (domain.DnsRecords.Count > 0)
            {
                md.AppendLine("## DNS records");
                foreach (var record in domain.DnsRecords) md.AppendLine($"- {record.RecordType}: `{record.Value}`");
                md.AppendLine();
            }

            if (domain.TlsCertificate is { } tls)
            {
                md.AppendLine("## TLS certificate");
                md.AppendLine($"- Subject: {tls.Subject}");
                md.AppendLine($"- Issuer: {tls.Issuer}");
                md.AppendLine($"- Valid: {tls.NotBefore:dd-MM-yy} to {tls.NotAfter:dd-MM-yy}");
                md.AppendLine();
            }
        }

        if (snapshot.Exposure is { } exposure)
        {
            if (exposure.IpExposure is { } ip)
            {
                md.AppendLine("## Exposure");
                md.AppendLine($"- Open ports: {(ip.Ports.Count == 0 ? "none seen" : string.Join(", ", ip.Ports))}");
                if (ip.Vulnerabilities.Count > 0) md.AppendLine($"- Known CVEs: {string.Join(", ", ip.Vulnerabilities)}");
                if (exposure.IsTorExitNode is { } tor) md.AppendLine($"- Tor exit node: {(tor ? "yes" : "no")}");
                if (exposure.SpamhausDrop is { } drop) md.AppendLine($"- On Spamhaus DROP: {drop.Cidr} ({drop.SblId})");
                md.AppendLine();
            }

            if (exposure.CertificateHostnames.Count > 0)
            {
                md.AppendLine($"## Hostnames in certificate logs ({exposure.CertificateHostnames.Count})");
                md.AppendLine(string.Join(", ", exposure.CertificateHostnames.Take(100).Select(h => $"`{h}`")));
                md.AppendLine();
            }
        }

        if (snapshot.Network is { } network)
        {
            md.AppendLine("## Network");
            if (network.Prefix is not null) md.AppendLine($"- Prefix: {network.Prefix}");
            if (network.Asn is { } asn) md.AppendLine($"- AS{asn}{(network.AsHolder is null ? "" : $" ({network.AsHolder})")}");
            if (network.Operator is { } op) md.AppendLine($"- Operator: {op.Name}{(op.NetworkType is null ? "" : $", {op.NetworkType}")}");
            if (network.Country is not null || network.Registry is not null)
                md.AppendLine($"- Registry: {string.Join(", ", new[] { network.Registry?.ToUpperInvariant(), network.Country }.Where(v => v is not null))}");
            if (network.Routing?.FirstSeen is { } firstSeen) md.AppendLine($"- First routed: {firstSeen:dd-MM-yy}");
            if (network.AbuseContacts.Count > 0) md.AppendLine($"- Abuse contact: {string.Join(", ", network.AbuseContacts)}");
            md.AppendLine();
        }

        if (snapshot.Activity is { } activity)
        {
            md.AppendLine("## Activity");
            if (activity.Isc is { Seen: true } isc)
                md.AppendLine($"- SANS ISC: {isc.Reports ?? 0} reports{(isc.Targets is { } targets ? $" against {targets} targets" : "")}{(isc.LastSeen is { } last ? $", last {last:dd-MM-yy}" : "")}{(isc.ThreatFeeds.Count > 0 ? $"; on {string.Join(", ", isc.ThreatFeeds)}" : "")}");
            if (activity.GreyNoise is { } gn)
                md.AppendLine($"- GreyNoise: {(gn.Riot ? $"known benign service{(gn.Name is null ? "" : $" ({gn.Name})")}" : gn.Noise ? $"scanning the internet, classified {gn.Classification ?? "unknown"}" : "not seen scanning")}");
            foreach (var relay in activity.TorRelays) md.AppendLine($"- Tor relay {relay.Nickname} ({string.Join(", ", relay.Flags)})");
            md.AppendLine();
        }

        if (snapshot.Asn is { } asInfo)
        {
            md.AppendLine($"## AS{asInfo.Asn}");
            if (asInfo.Holder is not null) md.AppendLine($"- Holder: {asInfo.Holder}");
            if (asInfo.Registry is not null || asInfo.Country is not null) md.AppendLine($"- Registry: {string.Join(", ", new[] { asInfo.Registry?.ToUpperInvariant(), asInfo.Country }.Where(v => v is not null))}");
            if (asInfo.PrefixesV4 is not null || asInfo.PrefixesV6 is not null) md.AppendLine($"- Announces {asInfo.PrefixesV4 ?? 0} IPv4 and {asInfo.PrefixesV6 ?? 0} IPv6 prefixes");
            if (asInfo.Operator is { } asOperator) md.AppendLine($"- Operator: {asOperator.Name}{(asOperator.NetworkType is null ? "" : $", {asOperator.NetworkType}")}");
            md.AppendLine();
        }

        if (snapshot.Crypto is { } crypto)
        {
            md.AppendLine($"## {crypto.Chain} address");
            if (crypto.Balance is { } balance) md.AppendLine($"- Balance: {balance:0.########} {crypto.Unit}");
            if (crypto.TransactionCount is { } txs) md.AppendLine($"- Transactions: {txs}");
            if (crypto.Label is not null) md.AppendLine($"- Label: {crypto.Label}");
            foreach (var match in crypto.Sanctions) md.AppendLine($"- **Sanctioned** ({match.List}): {match.Name}{(match.Programme is null ? "" : $", {match.Programme}")}");
            foreach (var party in crypto.SanctionedCounterparties ?? [])
                md.AppendLine($"- **{(party.Direction == "sent to" ? "Paid" : "Was paid by")} a sanctioned address** ({party.Match.List}: {party.Match.Name}): {party.Address}, transaction {party.TxUrl}");
            if (crypto.CounterpartiesChecked > 0 && crypto.SanctionedCounterparties is { Count: 0 })
                md.AppendLine($"- None of the {crypto.CounterpartiesChecked} addresses in its recent transactions is on a sanctions list.");
            md.AppendLine();
        }

        if (snapshot.Website is { } site)
        {
            md.AppendLine("## Website");
            if (site.Observatory is { } grade) md.AppendLine($"- MDN Observatory: {grade.Grade} ({grade.Score}/100)");
            if (site.Redirects.Count > 0) md.AppendLine($"- Redirects: {string.Join(" -> ", site.Redirects.Select(r => $"{Defang(r.Url)} ({r.StatusCode})"))}");
            var missing = site.SecurityHeaders.Where(h => !h.Present).Select(h => h.Header).ToList();
            if (missing.Count > 0) md.AppendLine($"- Missing security headers: {string.Join(", ", missing)}");
            if (site.Technologies.Count > 0) md.AppendLine($"- Technologies: {string.Join(", ", site.Technologies.Select(t => t.Version is null ? t.Name : $"{t.Name} {t.Version}"))}");
            if (site.FaviconHash is { } hash) md.AppendLine($"- Favicon hash: {hash}");
            md.AppendLine();
        }

        if (snapshot.EmailSecurity is { } mail)
        {
            md.AppendLine("## Mail domain");
            md.AppendLine($"- {mail.Domain}: grade {mail.Grade}{(mail.DmarcPolicy is null ? ", no DMARC policy" : $", DMARC {mail.DmarcPolicy}")}");
            md.AppendLine();
        }

        if (snapshot.KnownFile is { } known)
        {
            md.AppendLine("## Known file");
            md.AppendLine($"- {known.FileName ?? "Unnamed"}{(known.ProductName is null ? "" : $" from {known.ProductName}")} ({known.Source})");
            md.AppendLine();
        }

        if (snapshot.Cve is { } cve)
        {
            md.AppendLine($"## {cve.CveId}");
            if (cve.CvssScore is { } score) md.AppendLine($"- CVSS {cve.CvssVersion} {score:0.0} {cve.CvssSeverity}");
            if (cve.EpssScore is { } epss) md.AppendLine($"- EPSS {epss * 100:0.0}%");
            md.AppendLine($"- Known exploited (CISA KEV): {(cve.KnownExploited is null ? "no" : "yes")}");
            if (snapshot.Exploits is { } exploits)
            {
                md.AppendLine($"- Public exploit: {(exploits.HasPublicExploit ? "yes" : "none found")}");
                foreach (var exploit in exploits.ExploitDb.Take(5)) md.AppendLine($"  - Exploit-DB {exploit.Id}: [{exploit.Title}]({exploit.Url})");
                foreach (var poc in exploits.GitHubPocs.Take(5)) md.AppendLine($"  - GitHub: [{poc.FullName}]({poc.Url})");
                if (exploits.Template is { } template) md.AppendLine($"  - Nuclei template: [{template.Name}]({template.Url})");
                if (exploits.Ssvc is { } ssvc)
                    md.AppendLine($"- CISA SSVC: exploitation {ssvc.Exploitation ?? "-"}, automatable {ssvc.Automatable ?? "-"}, technical impact {ssvc.TechnicalImpact ?? "-"}");
                if (exploits.Euvd is { } euvd)
                    md.AppendLine($"- ENISA [{euvd.Id}]({euvd.Url}){(euvd.ExploitedSince is { } since ? $", exploited since {since:dd-MM-yy}" : "")}");
                if (exploits.RedHat is { } advisory)
                    md.AppendLine($"- {advisory.Vendor} [advisory]({advisory.Url}): {advisory.Severity ?? "no severity"}, {advisory.Fixed} fixed, {advisory.Affected} affected, {advisory.NotAffected} not affected");
                foreach (var rule in (exploits.SigmaRules ?? []).Take(5)) md.AppendLine($"  - Sigma rule: [{rule.Name}]({rule.Url})");
            }
            if (!string.IsNullOrWhiteSpace(cve.Description)) { md.AppendLine(); md.AppendLine(cve.Description); }
            md.AppendLine();
        }

        return md.ToString().TrimEnd() + "\n";
    }

    public static string Defang(string value) =>
        value.Replace("http://", "hxxp://", StringComparison.OrdinalIgnoreCase)
             .Replace("https://", "hxxps://", StringComparison.OrdinalIgnoreCase)
             .Replace(".", "[.]");
}
