using System.Globalization;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// RansomLook /api/recent: the last 100 leak-site posts, [{post_title, discovered, description,
// link, group_name, ...}]. Cached for 30 minutes.
public sealed class RansomwareLeakService(HttpClient httpClient, IMemoryCache cache, ILogger<RansomwareLeakService> logger) : IRansomwareLeakService
{
    private const string Recent = "https://www.ransomlook.io/api/recent";

    public async Task<IReadOnlyList<RansomwareVictim>> RecentAsync(CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue("ransomlook-recent", out IReadOnlyList<RansomwareVictim>? cached) && cached is not null) return cached;
        try
        {
            var victims = Parse(await httpClient.GetStringAsync(Recent, cancellationToken));
            cache.Set("ransomlook-recent", victims, TimeSpan.FromMinutes(30));
            return victims;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "RansomLook didn't answer");
            return [];
        }
    }

    internal static IReadOnlyList<RansomwareVictim> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var list = new List<RansomwareVictim>();
        foreach (var post in doc.RootElement.EnumerateArray())
        {
            string? S(string n) => post.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;
            if (S("post_title") is not { } name || S("group_name") is not { } group) continue;
            if (!DateTimeOffset.TryParse(S("discovered"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var discovered)) continue;
            var link = S("link");
            var url = link is not null && link.StartsWith('/') ? "https://www.ransomlook.io" + link : $"https://www.ransomlook.io/group/{Uri.EscapeDataString(group)}";
            list.Add(new RansomwareVictim(name, group, discovered, S("description"), url));
        }
        return list.OrderByDescending(v => v.Discovered).ToList();
    }
}
