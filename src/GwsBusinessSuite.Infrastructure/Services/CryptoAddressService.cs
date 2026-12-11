using System.Globalization;
using System.Net;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 2c of the OSINT expansion (04-12-26). Sources, each confirmed live that day:
//   mempool.space /api/address/<a>: chain_stats funded/spent sums in satoshis and tx_count.
//   Blockscout eth.blockscout.com /api/v2/addresses/<a> (coin_balance in wei, ens_domain_name,
//     name for contracts) and /counters (transactions_count).
// Plus the sanctions lists' digital currency addresses.
public sealed class CryptoAddressService(
    HttpClient httpClient,
    ISanctionsService sanctions,
    IMemoryCache cache,
    ILogger<CryptoAddressService> logger) : ICryptoAddressService
{
    public async Task<CryptoAddressInfo> LookupAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default)
    {
        var key = "crypto-address:" + indicator.Value;
        if (cache.TryGetValue(key, out CryptoAddressInfo? cached) && cached is not null) return cached;
        var errors = new List<string>();
        var sanctionsTask = SafeAsync(() => sanctions.FindAddressAsync(indicator.Value, cancellationToken), "Sanctions lists", errors);

        CryptoAddressInfo info;
        if (indicator.Kind == IndicatorKind.BitcoinAddress)
        {
            var json = await SafeAsync(() => GetAsync($"https://mempool.space/api/address/{indicator.Value}", cancellationToken), "mempool.space", errors);
            var (balance, received, txs) = json is null ? (null, null, null) : ParseMempool(json);
            info = new CryptoAddressInfo("Bitcoin", indicator.Value, balance, "BTC", received, txs, null,
                $"https://mempool.space/address/{indicator.Value}", [], errors);
            if (json is not null && txs > 0)
            {
                var history = await SafeAsync(() => GetAsync($"https://mempool.space/api/address/{indicator.Value}/txs", cancellationToken), "mempool.space", errors);
                if (history is not null)
                {
                    var counterparties = ParseCounterparties(history, indicator.Value);
                    var listed = new List<CryptoCounterparty>();
                    foreach (var (address, direction, txId) in counterparties)
                    {
                        var matches = await SafeAsync(() => sanctions.FindAddressAsync(address, cancellationToken), "Sanctions lists", errors);
                        if (matches is { Count: > 0 }) listed.Add(new CryptoCounterparty(address, direction, txId, matches[0]));
                    }
                    info = info with { SanctionedCounterparties = listed, CounterpartiesChecked = counterparties.Select(c => c.Address).Distinct().Count() };
                }
            }
        }
        else if (indicator.Kind == IndicatorKind.EthereumAddress)
        {
            var addressTask = SafeAsync(() => GetAsync($"https://eth.blockscout.com/api/v2/addresses/{indicator.Value}", cancellationToken), "Blockscout", errors);
            var countersTask = SafeAsync(() => GetAsync($"https://eth.blockscout.com/api/v2/addresses/{indicator.Value}/counters", cancellationToken), "Blockscout", errors);
            await Task.WhenAll(addressTask, countersTask);
            var (balance, label) = await addressTask is { } a ? ParseBlockscoutAddress(a) : (null, null);
            var txs = await countersTask is { } c ? ParseBlockscoutCounters(c) : null;
            info = new CryptoAddressInfo("Ethereum", indicator.Value, balance, "ETH", null, txs, label,
                $"https://eth.blockscout.com/address/{indicator.Value}", [], errors);
        }
        else
        {
            return new CryptoAddressInfo("Unknown", indicator.Value, null, "", null, null, null, "", [], ["Not a Bitcoin or Ethereum address."]);
        }

        info = info with { Sanctions = await sanctionsTask ?? [] };
        cache.Set(key, info, TimeSpan.FromMinutes(30));
        return info;
    }

    private async Task<string?> GetAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(url, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private async Task<T?> SafeAsync<T>(Func<Task<T>> load, string source, List<string> errors)
    {
        try { return await load(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "{Source} lookup failed", source);
            lock (errors) errors.Add($"{source} didn't answer.");
            return default;
        }
    }

    internal static (decimal? Balance, decimal? Received, int? Transactions) ParseMempool(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("chain_stats", out var stats)) return (null, null, null);
        long L(string name) => stats.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
        var funded = L("funded_txo_sum");
        return ((funded - L("spent_txo_sum")) / 100_000_000m, funded / 100_000_000m,
            stats.TryGetProperty("tx_count", out var t) && t.TryGetInt32(out var tx) ? tx : null);
    }

    // Every other address in the address's recent transactions, once per address and direction:
    // inputs of a transaction this address paid into are "received from"; outputs of one it spent
    // from are "sent to".
    internal static IReadOnlyList<(string Address, string Direction, string TxId)> ParseCounterparties(string json, string self)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var seen = new HashSet<(string, string)>();
        var result = new List<(string, string, string)>();
        static string? Address(JsonElement e) => e.TryGetProperty("scriptpubkey_address", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        foreach (var tx in doc.RootElement.EnumerateArray())
        {
            var txId = tx.TryGetProperty("txid", out var id) ? id.GetString() ?? "" : "";
            var inputs = tx.TryGetProperty("vin", out var vin) && vin.ValueKind == JsonValueKind.Array
                ? vin.EnumerateArray().Select(i => i.TryGetProperty("prevout", out var p) && p.ValueKind == JsonValueKind.Object ? Address(p) : null).OfType<string>().ToList()
                : [];
            var outputs = tx.TryGetProperty("vout", out var vout) && vout.ValueKind == JsonValueKind.Array
                ? vout.EnumerateArray().Select(Address).OfType<string>().ToList()
                : [];
            var spent = inputs.Contains(self, StringComparer.Ordinal);
            var (others, direction) = spent ? (outputs, "sent to") : (inputs, "received from");
            foreach (var other in others.Where(a => !string.Equals(a, self, StringComparison.Ordinal)))
                if (seen.Add((other, direction))) result.Add((other, direction, txId));
        }
        return result;
    }

    internal static (decimal? Balance, string? Label) ParseBlockscoutAddress(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        decimal? balance = root.TryGetProperty("coin_balance", out var b) && b.ValueKind == JsonValueKind.String
            && decimal.TryParse(b.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var wei) ? wei / 1_000_000_000_000_000_000m : null;
        string? S(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        return (balance, S("ens_domain_name") ?? S("name"));
    }

    internal static int? ParseBlockscoutCounters(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("transactions_count", out var v) && int.TryParse(v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText(), out var n) ? n : null;
    }
}
