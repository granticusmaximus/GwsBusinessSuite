using System.Net;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 2c of the OSINT expansion (04-12-26). GLEIF's API (api.gleif.org/api/v1, no key, CC0):
// lei-records?filter[fulltext]= for the search, /lei-records/<lei>/direct-parent for the parent
// (404 when none is reported). Confirmed live that day. Sanctions come from ISanctionsService.
public sealed class OrganisationIntelService(
    HttpClient httpClient,
    ISanctionsService sanctions,
    IMemoryCache cache,
    ILogger<OrganisationIntelService> logger) : IOrganisationIntelService
{
    private const int MaxEntities = 8;
    private const int ParentsLooked = 5;

    public async Task<OrganisationSearchResult> SearchAsync(string name, CancellationToken cancellationToken = default)
    {
        var query = name.Trim();
        if (query.Length < 2) return new OrganisationSearchResult(query, [], [], ["Enter at least two letters of a name."]);
        var key = "organisation:" + query.ToUpperInvariant();
        if (cache.TryGetValue(key, out OrganisationSearchResult? cached) && cached is not null) return cached;

        var errors = new List<string>();
        var entitiesTask = SafeAsync(() => SearchGleifAsync(query, cancellationToken), "GLEIF", errors);
        var sanctionsTask = SafeAsync(() => sanctions.SearchAsync(query, cancellationToken), "Sanctions lists", errors);
        await Task.WhenAll(entitiesTask, sanctionsTask);

        var entities = (await entitiesTask ?? []).ToList();
        var parents = await Task.WhenAll(entities.Take(ParentsLooked).Select(e => SafeAsync(() => GetParentAsync(e.Lei, cancellationToken), "GLEIF", errors)));
        for (var i = 0; i < parents.Length; i++)
            if (parents[i] is { } parent) entities[i] = entities[i] with { ParentName = parent.LegalName, ParentLei = parent.Lei };

        var result = new OrganisationSearchResult(query, entities, await sanctionsTask ?? [], errors);
        cache.Set(key, result, TimeSpan.FromHours(6));
        return result;
    }

    private async Task<IReadOnlyList<LegalEntity>> SearchGleifAsync(string query, CancellationToken cancellationToken)
    {
        var url = $"https://api.gleif.org/api/v1/lei-records?filter[fulltext]={Uri.EscapeDataString(query)}&page[size]={MaxEntities}";
        using var response = await httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        return ParseRecords(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private async Task<LegalEntity?> GetParentAsync(string lei, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"https://api.gleif.org/api/v1/lei-records/{lei}/direct-parent", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? ParseRecord(data) : null;
    }

    private async Task<T?> SafeAsync<T>(Func<Task<T>> load, string source, List<string> errors)
    {
        try { return await load(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "{Source} lookup failed", source);
            lock (errors) { if (!errors.Contains($"{source} didn't answer.")) errors.Add($"{source} didn't answer."); }
            return default;
        }
    }

    internal static IReadOnlyList<LegalEntity> ParseRecords(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        return data.EnumerateArray().Select(ParseRecord).OfType<LegalEntity>().ToList();
    }

    internal static LegalEntity? ParseRecord(JsonElement record)
    {
        if (!record.TryGetProperty("attributes", out var a) || !a.TryGetProperty("lei", out var lei) || lei.GetString() is not { } id) return null;
        if (!a.TryGetProperty("entity", out var e)) return null;
        string? S(JsonElement el, string n) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        var legalName = e.TryGetProperty("legalName", out var ln) ? S(ln, "name") : null;
        if (legalName is null) return null;
        var address = e.TryGetProperty("legalAddress", out var addr) ? addr : default;
        return new LegalEntity(id, legalName, S(e, "jurisdiction"), S(e, "status"), S(address, "city"), S(address, "country"), null, null);
    }
}
