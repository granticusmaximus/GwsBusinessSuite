using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// The counts behind Overwatch's People intelligence layers (people search unit F). Sanctions and
// adverse news are public lists; the footprint and offshore layers read only the owner's graph
// (Sentinel-style privacy: no Admin bypass).
public sealed class PeopleCountryLayerService(
    ISanctionsCountryTally sanctions,
    WorldNewsMapService worldNews,
    IDbContextFactory<ApplicationDbContext> factory,
    TimeProvider time) : IPeopleCountryLayerService
{
    public const int NewsDays = 7;
    public const int MaxEntities = 20000;

    public async Task<IReadOnlyDictionary<string, int>> CountsAsync(string layer, string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        return layer switch
        {
            PeopleCountryLayers.Sanctions => await sanctions.PeopleByProgrammeCountryAsync(cancellationToken),
            PeopleCountryLayers.News => await Task.Run(() => worldNews.AdverseStoriesByCountry(time.GetUtcNow().AddDays(-NewsDays)), cancellationToken),
            PeopleCountryLayers.Footprint => await GraphAsync(owner, offshoreOnly: false, cancellationToken),
            PeopleCountryLayers.Offshore => await GraphAsync(owner, offshoreOnly: true, cancellationToken),
            _ => throw new ArgumentException($"There's no people layer called \"{layer}\".", nameof(layer))
        };
    }

    private async Task<IReadOnlyDictionary<string, int>> GraphAsync(string owner, bool offshoreOnly, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.IntelEntities.AsNoTracking()
            .Where(e => e.CreatedBy == owner && e.Kind == IntelEntityKinds.Person && e.AttributesJson != null);
        if (offshoreOnly) query = query.Where(e => e.SourceKey != null && e.SourceKey.StartsWith("icij:"));
        var rows = await query.OrderBy(e => e.Id).Select(e => new { e.Key, e.AttributesJson }).Take(MaxEntities).ToListAsync(ct);
        return Tally(rows.Select(r => (r.Key, Country(r.AttributesJson))));
    }

    // Each person once per country, however many records name them (the same Key).
    internal static IReadOnlyDictionary<string, int> Tally(IEnumerable<(string Person, string? Country)> people) =>
        people
            .SelectMany(p => PeopleCountryLayers.Codes(p.Country, name => WorldNewsPlaces.Instance.FindCountry(name)?.Code)
                .Where(code => WorldNewsPlaces.Instance.Country(code) is not null)
                .Select(code => (p.Person, Code: code)))
            .Distinct()
            .GroupBy(p => p.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    private static string? Country(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) is { } attributes && attributes.TryGetValue("country", out var country)
                ? country
                : null;
        }
        catch (JsonException) { return null; }
    }
}
