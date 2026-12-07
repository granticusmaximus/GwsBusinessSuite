using System.Net.Http.Json;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;

namespace GwsBusinessSuite.Infrastructure.Services;

// USAspending.gov recipient search (POST /api/v2/recipient/, key-less; answered 06-12-26), biggest
// totals first, kept 6 hours per name.
public sealed class FederalAwardsService(HttpClient http, IMemoryCache cache) : IFederalAwardsService
{
    private const int Limit = 10;

    public async Task<IReadOnlyList<FederalRecipient>> SearchAsync(string organization, CancellationToken cancellationToken = default)
    {
        var name = (organization ?? string.Empty).Trim();
        if (name.Length < 3) return [];
        if (name.Length > 120) name = name[..120];
        var key = "threat-intel:usaspending:" + name.ToLowerInvariant();
        if (cache.TryGetValue(key, out IReadOnlyList<FederalRecipient>? cached) && cached is not null) return cached;
        using var response = await http.PostAsJsonAsync("https://api.usaspending.gov/api/v2/recipient/",
            new { keyword = name, award_type = "all", limit = Limit, page = 1, order = "desc", sort = "amount" }, cancellationToken);
        response.EnsureSuccessStatusCode();
        var recipients = Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        cache.Set(key, recipients, TimeSpan.FromHours(6));
        return recipients;
    }

    public static IReadOnlyList<FederalRecipient> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var list = new List<FederalRecipient>();
        foreach (var row in results.EnumerateArray())
        {
            string? S(string n) => row.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (S("id") is not { Length: > 0 } id || S("name") is not { Length: > 0 } name) continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9-]{10,80}$")) continue;
            var amount = row.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDecimal(out var d) ? d : 0m;
            list.Add(new FederalRecipient(name.Trim(), S("uei"), S("recipient_level") ?? "R", amount,
                $"https://www.usaspending.gov/recipient/{id}/latest"));
        }
        return list;
    }
}
