namespace GwsBusinessSuite.Application.ThreatIntel;

// Who runs an IP address's network (04-12-26, OSINT expansion phase 2a): the routed prefix and
// origin ASN, the AS holder, the registry, routing history and visibility, and the abuse contact
// to report misuse to (RIPEstat); the operator's own description (PeeringDB); and country and
// allocation date over DNS (Team Cymru). All free and key-less.
public interface INetworkIntelService
{
    Task<NetworkIntelResult> InvestigateAsync(string ipAddress, CancellationToken cancellationToken = default);

    // An autonomous system on its own (phase 2c): holder, registry and country, how many
    // prefixes it announces, and its PeeringDB record.
    Task<AsnIntelResult> InvestigateAsnAsync(int asn, CancellationToken cancellationToken = default);
}

public sealed record AsnIntelResult(
    int Asn,
    string? Holder,
    bool? Announced,
    string? Registry,
    string? Country,
    DateOnly? Allocated,
    int? PrefixesV4,
    int? PrefixesV6,
    PeeringDbNetwork? Operator,
    IReadOnlyList<string> Errors);

public sealed record NetworkIntelResult(
    string IpAddress,
    string? Prefix,
    int? Asn,
    string? AsHolder,
    string? Registry,
    string? Country,
    DateOnly? Allocated,
    IReadOnlyList<string> AbuseContacts,
    RoutingHistory? Routing,
    PeeringDbNetwork? Operator,
    IReadOnlyList<string> Errors);

// Origins: every AS announcing the prefix now, as RIPE's RIS collectors see it (11-12-26, unit 13).
// More than one, or a change from last time, can mean a route hijack.
public sealed record RoutingHistory(DateTimeOffset? FirstSeen, int? FirstOriginAsn, int RisPeersSeeing, int TotalRisPeers, IReadOnlyList<int>? Origins = null);

public sealed record PeeringDbNetwork(string Name, string? AlsoKnownAs, string? Website, string? NetworkType, string? Scope, string? PeeringPolicy);
