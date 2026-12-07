namespace GwsBusinessSuite.Application.ThreatIntel;

// Threat Intelligence Toolbox: who an organization is to the US government (06-12-26). USAspending.gov's
// recipient search (key-less): the organizations matching a name with the federal contract and grant
// money they've received. Awards to individuals are redacted by USAspending itself.
public interface IFederalAwardsService
{
    Task<IReadOnlyList<FederalRecipient>> SearchAsync(string organization, CancellationToken cancellationToken = default);
}

// Level: "P" a parent company, "C" a subsidiary or child, "R" a recipient on its own.
public sealed record FederalRecipient(string Name, string? Uei, string Level, decimal Amount, string Url);
