namespace GwsBusinessSuite.Application.ThreatIntel;

// A Bitcoin or Ethereum address's on-chain footprint (04-12-26, OSINT expansion phase 2c), from
// mempool.space (Bitcoin) and Blockscout (Ethereum), both key-less, plus whether a sanctions list
// names the address (OFAC lists digital currency addresses).
public interface ICryptoAddressService
{
    Task<CryptoAddressInfo> LookupAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default);
}

public sealed record CryptoAddressInfo(
    string Chain,
    string Address,
    decimal? Balance,
    string Unit,
    decimal? TotalReceived,
    int? TransactionCount,
    string? Label,
    string ExplorerUrl,
    IReadOnlyList<SanctionsMatch> Sanctions,
    IReadOnlyList<string> Errors);
