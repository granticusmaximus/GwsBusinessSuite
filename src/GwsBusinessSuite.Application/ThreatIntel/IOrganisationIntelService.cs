namespace GwsBusinessSuite.Application.ThreatIntel;

// Who a company legally is (04-12-26, OSINT expansion phase 2c): its Legal Entity Identifier
// record from GLEIF (name, jurisdiction, status, registered address and direct parent), key-less
// and CC0, alongside sanctions list matches for the same name.
public interface IOrganisationIntelService
{
    Task<OrganisationSearchResult> SearchAsync(string name, CancellationToken cancellationToken = default);
}

public sealed record OrganisationSearchResult(
    string Query,
    IReadOnlyList<LegalEntity> Entities,
    IReadOnlyList<SanctionsMatch> Sanctions,
    IReadOnlyList<string> Errors);

public sealed record LegalEntity(string Lei, string LegalName, string? Jurisdiction, string? Status, string? City, string? Country, string? ParentName, string? ParentLei)
{
    public string Url => $"https://search.gleif.org/#/record/{Lei}";
}
