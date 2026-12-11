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
    IReadOnlyList<string> Errors,
    // One hop out (11-12-26, intelligence unit 20): addresses this one paid or was paid by in its
    // recent transactions that a sanctions list names (Bitcoin, mempool.space's last 50).
    IReadOnlyList<CryptoCounterparty>? SanctionedCounterparties = null,
    int CounterpartiesChecked = 0);

// Direction: "sent to" (this address paid it) or "received from".
public sealed record CryptoCounterparty(string Address, string Direction, string TxId, SanctionsMatch Match)
{
    public string TxUrl => $"https://mempool.space/tx/{TxId}";
}
