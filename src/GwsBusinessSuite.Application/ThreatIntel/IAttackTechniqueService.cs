namespace GwsBusinessSuite.Application.ThreatIntel;

// MITRE ATT&CK technique lookup (04-12-26, after osint-terminal): by ID (T1059, T1059.001) or name,
// from the MISP galaxy's ATT&CK cluster (MITRE's data, about 3 MB instead of MITRE's 45 MB STIX
// bundle). Enterprise techniques only; deprecated and revoked ones are left out.
public interface IAttackTechniqueService
{
    Task<IReadOnlyList<AttackTechnique>> SearchAsync(string query, CancellationToken cancellationToken = default);
}

public sealed record AttackTechnique(string Id, string Name, string Description, IReadOnlyList<string> Tactics, string Url, IReadOnlyList<string>? Platforms = null);
