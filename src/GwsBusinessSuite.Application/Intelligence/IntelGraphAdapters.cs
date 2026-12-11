using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Intelligence;

// G1's adapters (11-12-26): what the other intelligence sources read goes into the person's graph,
// not only people search, so tripwires, the Watch Floor, the Atlas and the brief see it too. Each
// returns the entities and facts for one IIntelGraphService.RecordAsync; empty when there's nothing.
public static class IntelGraphAdapters
{
    public sealed record GraphBatch(IReadOnlyList<IntelEntityInput> Entities, IReadOnlyList<IntelFactInput> Facts)
    {
        public static readonly GraphBatch Empty = new([], []);
        public bool IsEmpty => Facts.Count == 0;
    }

    // A search-box lookup: the indicator, the feeds and lists it's on, where a domain points, who
    // announces an IP, who registered a domain, a wallet's sanctioned counterparties.
    public static GraphBatch FromInvestigation(ClassifiedIndicator indicator, ThreatInvestigationSnapshot snapshot)
    {
        var (kind, name) = Subject(indicator);
        if (kind is null) return GraphBatch.Empty;
        var batch = new Builder();
        batch.Entity("s", kind, name);

        foreach (var match in snapshot.Matches.Take(20))
            batch.Fact("s", "listed_on", batch.List(match.Feed), Value: match.Description, ValidFrom: match.SeenAt);

        if (snapshot.Domain is { IsIpAddress: false } domain)
        {
            foreach (var address in domain.DnsRecords.Where(r => r.RecordType is "A" or "AAAA").Select(r => r.Value).Distinct().Take(10))
                batch.Fact("s", "resolves_to", batch.Entity("ip:" + address, IntelEntityKinds.Ip, address));
            if (domain.Registration?.Registrar is { Length: > 0 } registrar)
                batch.Fact("s", "registered_with", batch.Entity("org:" + registrar, IntelEntityKinds.Organisation, registrar), ValidFrom: domain.Registration.Registered);
        }

        if (snapshot.Network is { Asn: { } asn } network)
        {
            var holder = batch.Entity("as:" + asn, IntelEntityKinds.Organisation, network.AsHolder ?? $"AS{asn}",
                new Dictionary<string, string> { ["asn"] = asn.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                    .Concat(network.Country is { } country ? [new KeyValuePair<string, string>("country", country)] : [])
                    .ToDictionary());
            var ipKey = indicator.Kind == IndicatorKind.IpAddress ? "s" : batch.Entity("ip:" + network.IpAddress, IntelEntityKinds.Ip, network.IpAddress);
            batch.Fact(ipKey, "announced_by", holder, Value: network.Prefix);
        }

        if (snapshot.Cve is { KnownExploited: not null })
            batch.Fact("s", "listed_on", batch.List("CISA KEV"), Value: "Known exploited in the wild");

        if (snapshot.Crypto is { } crypto)
        {
            foreach (var match in crypto.Sanctions)
                batch.Fact("s", "listed_on", batch.List(match.List), Value: match.Name);
            foreach (var party in crypto.SanctionedCounterparties ?? [])
            {
                var other = batch.Entity("w:" + party.Address, IntelEntityKinds.Wallet, party.Address);
                batch.Fact(party.Direction == "sent to" ? "s" : other, "paid", party.Direction == "sent to" ? other : "s", Value: party.TxUrl);
                batch.Fact(other, "listed_on", batch.List(party.Match.List), Value: party.Match.Name);
            }
        }
        return batch.Build();
    }

    // A company search: registered entities (by LEI), who owns them, and sanctions listings by name.
    public static GraphBatch FromOrganisation(OrganisationSearchResult result)
    {
        var batch = new Builder();
        foreach (var entity in result.Entities.Take(10))
        {
            var attributes = new Dictionary<string, string> { ["lei"] = entity.Lei };
            if ((entity.Country ?? entity.Jurisdiction) is { } country) attributes["country"] = country;
            var key = batch.Entity("lei:" + entity.Lei, IntelEntityKinds.Organisation, entity.LegalName, attributes, entity.Lei, $"gleif:{entity.Lei}");
            batch.Fact(key, "registered_as", Value: $"LEI {entity.Lei}{(entity.Status is { } status ? $", {status}" : "")}");
            if (entity.ParentName is { Length: > 0 } parent)
            {
                var parentKey = entity.ParentLei is { } parentLei
                    ? batch.Entity("lei:" + parentLei, IntelEntityKinds.Organisation, parent, new Dictionary<string, string> { ["lei"] = parentLei }, parentLei, $"gleif:{parentLei}")
                    : batch.Entity("org:" + parent, IntelEntityKinds.Organisation, parent);
                batch.Fact(key, "owned_by", parentKey);
            }
        }
        foreach (var match in result.Sanctions.Where(m => m.ExactName).Take(10))
            batch.Fact(batch.Entity("org:" + match.Name, IntelEntityKinds.Organisation, match.Name), "listed_on", batch.List(match.List), Value: match.Programme);
        return batch.Build();
    }

    // The case watch found a case's indicator on a feed.
    public static GraphBatch FromCaseHit(CaseIndicatorHit hit)
    {
        var (kind, name) = Subject(ThreatIndicatorClassifier.Classify(hit.Indicator));
        if (kind is null) return GraphBatch.Empty;
        var batch = new Builder();
        batch.Entity("s", kind, name);
        batch.Fact("s", "listed_on", batch.List(hit.Feed), Value: hit.Description, ValidFrom: hit.FoundAt);
        return batch.Build();
    }

    // The graph's kind and name for an indicator; hashes and CIDRs have no entity kind.
    public static (string? Kind, string Name) Subject(ClassifiedIndicator indicator) => indicator.Kind switch
    {
        IndicatorKind.Domain => (IntelEntityKinds.Domain, indicator.Value.ToLowerInvariant()),
        IndicatorKind.Url or IndicatorKind.Email when indicator.Host is { } host => (IntelEntityKinds.Domain, host.ToLowerInvariant()),
        IndicatorKind.IpAddress => (IntelEntityKinds.Ip, indicator.Value),
        IndicatorKind.Cve => (IntelEntityKinds.Cve, indicator.Value.ToUpperInvariant()),
        IndicatorKind.BitcoinAddress or IndicatorKind.EthereumAddress => (IntelEntityKinds.Wallet, indicator.Value),
        _ => (null, indicator.Value)
    };

    private sealed class Builder
    {
        private readonly Dictionary<string, IntelEntityInput> _entities = new(StringComparer.Ordinal);
        private readonly List<IntelFactInput> _facts = [];

        public string Entity(string key, string kind, string name, IReadOnlyDictionary<string, string>? attributes = null, string? sourceKey = null, string? identityKey = null)
        {
            _entities.TryAdd(key, new IntelEntityInput(key, kind, name, sourceKey, attributes, identityKey));
            return key;
        }

        public string List(string name) => Entity("list:" + name, IntelEntityKinds.List, name);

        public void Fact(string subject, string relation, string? Object = null, string? Value = null, DateTimeOffset? ValidFrom = null) =>
            _facts.Add(new IntelFactInput(subject, relation, Object, Value is { Length: > 500 } ? Value[..500] : Value, ValidFrom: ValidFrom));

        public GraphBatch Build() => new(_entities.Values.ToList(), _facts);
    }
}
