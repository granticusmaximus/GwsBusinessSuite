namespace GwsBusinessSuite.Application.ThreatIntel;

// Public blocklists and phishing feeds (04-12-26, OSINT expansion phase 2b), checked on every
// investigation and every watched asset alongside the abuse.ch feeds:
//   IPs:     FireHOL level 1 (networks), IPsum (how many lists name the IP), Emerging Threats
//            compromised hosts, blocklist.de (reported attackers).
//   Domains: Phishing.Database (active phishing domains), plus the hosts of OpenPhish's and
//            phishunt's live phishing URLs.
// All free, key-less files, downloaded on first use and refreshed every few hours.
public interface IBlocklistService
{
    Task<IReadOnlyList<IndicatorMatch>> FindAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default);
}
