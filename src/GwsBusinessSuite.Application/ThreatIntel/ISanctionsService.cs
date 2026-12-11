namespace GwsBusinessSuite.Application.ThreatIntel;

// Official sanctions lists (04-12-26, OSINT expansion phase 2c): the US OFAC SDN list, the UK
// Sanctions List (FCDO, the single UK list since 28-01-26) and the EU consolidated list; since
// 11-12-26 also the UN Security Council, Canada (SEMA) and Switzerland (SECO) lists. All are
// government open data with no key; OpenSanctions was passed over because its data is licensed
// for non-commercial use only. A match is a lead to check against the list itself, never a
// finding on its own: names repeat, and only the list's identifiers settle who is meant.
public interface ISanctionsService
{
    Task<IReadOnlyList<SanctionsMatch>> SearchAsync(string name, CancellationToken cancellationToken = default);

    // Digital currency addresses listed against a designation (OFAC records them).
    Task<IReadOnlyList<SanctionsMatch>> FindAddressAsync(string address, CancellationToken cancellationToken = default);

    // Vessels on the lists (OFAC type "vessel", UK designation type "Ship"), keyed by VesselKey of
    // each name and alias, for Overwatch's ships layer (04-12-26). The first call loads the lists.
    Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedVesselsAsync(CancellationToken cancellationToken = default);

    // Listed vessels by IMO number (OFAC remarks "IMO 9116412", the UK list's "IMO number"), the
    // ship's permanent hull number (11-12-26, intelligence unit 17). An IMO match names the ship
    // itself; a name match is only a lead, since names repeat and get changed.
    Task<IReadOnlyDictionary<long, SanctionsMatch>> ListedVesselImosAsync(CancellationToken cancellationToken = default);

    // Listed aircraft by Mode S transponder code (upper-case hex, SanctionedAircraft.ModeSKey).
    Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedAircraftAsync(CancellationToken cancellationToken = default);
}

// Sanctioned aircraft (11-12-26): OFAC records an aircraft's Mode S transponder code, the same
// 24-bit address (ICAO24 hex) a flight feed carries, so a live plane is matched on the airframe.
public static class SanctionedAircraft
{
    public static string? ModeSKey(string? hex)
    {
        var value = hex?.Trim().ToUpperInvariant();
        return value is { Length: 6 } && value.All(Uri.IsHexDigit) ? value : null;
    }
}

public sealed record SanctionsMatch(string List, string Name, string? Type, string? Programme, string? Reference, string Url, bool ExactName);
