using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// G1's adapters (11-12-26): threat lookups, company searches and case-watch hits go into the
// person's graph, where their tripwires fire on them.
public sealed class IntelGraphAdapterTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    private static readonly ThreatInvestigationSnapshot DomainLookup = new(
        new DomainIntelResult("evil.example", false, new RegistrationInfo("NameCheap, Inc.", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), null, [], []),
            [new DnsRecordInfo("A", "203.0.113.7"), new DnsRecordInfo("MX", "mail.evil.example")], null, null, []),
        null, null,
        [new IndicatorMatch("URLhaus", "evil.example", "Malware distribution", null, "https://urlhaus.abuse.ch/")],
        new NetworkIntelResult("203.0.113.7", "203.0.113.0/24", 64500, "Bad Hosting LLC", "RIPE", "NL", null, [], null, null, []));

    [Fact]
    public void Investigation_BecomesEntitiesAndFacts()
    {
        var batch = IntelGraphAdapters.FromInvestigation(ThreatIndicatorClassifier.Classify("evil.example"), DomainLookup);

        batch.Entities.Should().Contain(e => e.LocalKey == "s" && e.Kind == IntelEntityKinds.Domain && e.Name == "evil.example");
        batch.Entities.Should().Contain(e => e.Kind == IntelEntityKinds.List && e.Name == "URLhaus");
        batch.Entities.Should().Contain(e => e.Kind == IntelEntityKinds.Organisation && e.Name == "Bad Hosting LLC" && e.Attributes!["country"] == "NL");
        batch.Facts.Select(f => f.Relation).Should().BeEquivalentTo(["listed_on", "resolves_to", "registered_with", "announced_by"]);
        IntelGraphAdapters.FromInvestigation(ThreatIndicatorClassifier.Classify("d41d8cd98f00b204e9800998ecf8427e"), DomainLookup).IsEmpty
            .Should().BeTrue("a hash has no entity kind in the graph");
    }

    [Fact]
    public void Organisation_KeepsLeiIdentityOwnershipAndExactListings()
    {
        var batch = IntelGraphAdapters.FromOrganisation(new OrganisationSearchResult("Acme",
            [new LegalEntity("5493001KJTIIGC8Y1R12", "ACME HOLDINGS LIMITED", "GB", "ACTIVE", "London", "GB", "ACME GROUP PLC", "213800ABCDEFGHIJKL12")],
            [new SanctionsMatch("OFAC SDN", "ACME HOLDINGS LIMITED", "Entity", "RUSSIA-EO14024", null, "https://ofac.example", true),
             new SanctionsMatch("UK", "ACME HOLDING", "Entity", null, null, "https://uk.example", false)], []));

        batch.Entities.Should().Contain(e => e.IdentityKey == "gleif:5493001KJTIIGC8Y1R12");
        batch.Facts.Should().Contain(f => f.Relation == "owned_by");
        batch.Facts.Count(f => f.Relation == "listed_on").Should().Be(1, "a close name isn't recorded as a listing");
    }

    [Fact]
    public async Task ALookup_FiresATripwireOnAWatchedDomain()
    {
        await _connection.OpenAsync();
        var factory = new Factory(_connection);
        await using (var db = factory.CreateDbContext()) await db.Database.EnsureCreatedAsync();
        var watches = new IntelWatchService(factory, TimeProvider.System);
        var graph = new IntelGraphService(factory, TimeProvider.System, watches);
        await watches.AddWatchAsync("grant", new IntelWatchInput(IntelWatchKinds.Text, Text: "evil.example"));

        await using var appDb = factory.CreateDbContext();
        var workspace = new ThreatIntelWorkspaceService(appDb, null!, TimeProvider.System, graph);
        await workspace.SaveInvestigationAsync("evil.example", IndicatorKind.Domain, "summary", DomainLookup, "grant");

        (await graph.FindEntitiesAsync("grant", "evil.example")).Should().ContainSingle(e => e.Kind == IntelEntityKinds.Domain);
        (await graph.FindEntitiesAsync("someone-else", "evil.example")).Should().BeEmpty("the graph is the searcher's own");
        (await watches.AlertsAsync("grant")).Should().NotBeEmpty("the watched domain turned up on a feed");
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
