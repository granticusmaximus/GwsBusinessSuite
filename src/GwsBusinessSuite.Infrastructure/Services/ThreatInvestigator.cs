using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Infrastructure.Services;

// The search box's lookups for one indicator (11-12-26, moved from ThreatIntelligence.razor so the
// playbooks run the same thing): feeds and blocklists, domain and exposure for a host, the CVE and its
// exploits, NSRL for a hash, network and activity for an IP, the AS, a crypto address, a mail domain.
public sealed class ThreatInvestigator(
    IMalwareFeedService malwareFeeds,
    IBlocklistService blocklists,
    IDomainIntelService domains,
    IExposureIntelService exposure,
    IVulnerabilityIntelService vulnerabilities,
    IExploitIntelService exploits,
    IKnownFileService knownFiles,
    INetworkIntelService network,
    IIpActivityService activity,
    ICryptoAddressService crypto,
    IEmailSecurityService emailSecurity) : IThreatInvestigator
{
    public async Task<ThreatInvestigationSnapshot> RunAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var isCve = indicator.Kind == IndicatorKind.Cve;
        var matchesTask = isCve ? Task.FromResult<IReadOnlyList<IndicatorMatch>>([]) : malwareFeeds.FindMatchesAsync(indicator, ct);
        var blocklistTask = isCve ? Task.FromResult<IReadOnlyList<IndicatorMatch>>([]) : blocklists.FindAsync(indicator, ct);
        Task<DomainIntelResult>? domainTask = null;
        Task<ExposureIntelResult>? exposureTask = null;
        if (indicator.Host is { } host)
        {
            domainTask = domains.InvestigateAsync(host, ct);
            exposureTask = exposure.InvestigateAsync(host, ct);
        }
        var cveTask = isCve ? vulnerabilities.GetCveDetailAsync(indicator.Value, ct) : null;
        var exploitsTask = isCve ? exploits.GetAsync(indicator.Value, ct) : null;
        var knownFileTask = indicator.IsHash ? knownFiles.LookupAsync(indicator.Kind, indicator.Value, ct) : null;
        var networkTask = indicator.Kind == IndicatorKind.IpAddress ? network.InvestigateAsync(indicator.Value, ct) : null;
        var activityTask = indicator.Kind == IndicatorKind.IpAddress ? activity.InvestigateAsync(indicator.Value, ct) : null;
        if (indicator.Kind == IndicatorKind.Cidr) networkTask = network.InvestigateAsync(System.Net.IPNetwork.Parse(indicator.Value).BaseAddress.ToString(), ct);
        var asnTask = indicator.Kind == IndicatorKind.Asn && int.TryParse(indicator.Value[2..], out var asnNumber) ? network.InvestigateAsnAsync(asnNumber, ct) : null;
        var cryptoTask = indicator.Kind is IndicatorKind.BitcoinAddress or IndicatorKind.EthereumAddress ? crypto.LookupAsync(indicator, ct) : null;
        var emailTask = indicator.Kind == IndicatorKind.Email && indicator.Host is { } mailDomain ? emailSecurity.CheckAsync(mailDomain, ct) : null;

        await Task.WhenAll(new Task?[] { matchesTask, blocklistTask, domainTask, exposureTask, cveTask }.OfType<Task>());
        var domain = domainTask is null ? null : await domainTask;
        // A domain's network is the one hosting its first address.
        networkTask ??= domain?.DnsRecords.FirstOrDefault(r => r.RecordType == "A") is { } address ? network.InvestigateAsync(address.Value, ct) : null;

        return new ThreatInvestigationSnapshot(
            domain,
            exposureTask is null ? null : await exposureTask,
            cveTask is null ? null : await cveTask,
            [.. await matchesTask, .. await blocklistTask],
            networkTask is null ? null : await networkTask,
            exploitsTask is null ? null : await exploitsTask,
            knownFileTask is null ? null : await knownFileTask,
            activityTask is null ? null : await activityTask,
            asnTask is null ? null : await asnTask,
            cryptoTask is null ? null : await cryptoTask,
            null,
            emailTask is null ? null : await emailTask);
    }
}
