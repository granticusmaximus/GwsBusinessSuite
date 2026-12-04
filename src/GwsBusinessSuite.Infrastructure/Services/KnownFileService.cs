using System.Net;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// CIRCL hashlookup (hashlookup.circl.lu/lookup/<md5|sha1|sha256>/<hash>), confirmed live
// 04-12-26: 200 with the file's NSRL record for a known file, 404 {"message": "Non existing ..."}
// otherwise. Free; CIRCL asks only for a reference to the service.
public sealed class KnownFileService(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<KnownFileService> logger) : IKnownFileService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);

    public async Task<KnownFile?> LookupAsync(IndicatorKind kind, string hash, CancellationToken cancellationToken = default)
    {
        var algorithm = kind switch
        {
            IndicatorKind.Md5 => "md5",
            IndicatorKind.Sha1 => "sha1",
            IndicatorKind.Sha256 => "sha256",
            _ => null
        };
        if (algorithm is null || string.IsNullOrWhiteSpace(hash)) return null;
        var normalized = hash.Trim().ToUpperInvariant();
        var key = $"known-file:{algorithm}:{normalized}";
        if (cache.TryGetValue(key, out KnownFile? cached)) return cached;

        try
        {
            using var response = await httpClient.GetAsync($"https://hashlookup.circl.lu/lookup/{algorithm}/{normalized}", cancellationToken);
            KnownFile? result = null;
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                result = Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            }
            cache.Set(key, result, CacheDuration);
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "CIRCL hashlookup failed for {Hash}", normalized);
            return null;
        }
    }

    internal static KnownFile? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("message", out _)) return null;
        string? S(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()
                : null;
        var product = root.TryGetProperty("ProductCode", out var p) ? p : default;
        int? trust = root.TryGetProperty("hashlookup:trust", out var t) && t.TryGetInt32(out var tv) ? tv : null;
        return new KnownFile(S(root, "FileName"), S(product, "ProductName"), S(product, "Vendor"),
            S(root, "source") ?? "CIRCL hashlookup", trust);
    }
}
