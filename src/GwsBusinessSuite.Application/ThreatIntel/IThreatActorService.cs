namespace GwsBusinessSuite.Application.ThreatIntel;

// Threat actor profiles (04-12-26, OSINT expansion phase 3) from the MISP galaxy's threat-actor
// cluster (github.com/MISP/misp-galaxy, CC0/BSD), about 1,100 groups with their aliases, suspected
// state sponsor, targets and references. Key-less; loaded on first search and kept for a day.
public interface IThreatActorService
{
    Task<IReadOnlyList<ThreatActor>> SearchAsync(string query, CancellationToken cancellationToken = default);
}

public sealed record ThreatActor(
    string Name,
    IReadOnlyList<string> Aliases,
    string? Country,
    string? SuspectedSponsor,
    string? Description,
    IReadOnlyList<string> TargetCategories,
    IReadOnlyList<string> Victims,
    IReadOnlyList<string> References);
