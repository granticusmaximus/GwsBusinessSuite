using FluentAssertions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// The three intelligence views (11-12-26): the Watch Floor's graph, the Atlas's pins, and the
// remembered choice of view.
public sealed class IntelligenceViewsTests : IAsyncDisposable
{
    private const string Grant = "grant";
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ManualTime _time = new(Now);

    // ---- Watch Floor graph ----

    [Fact]
    public async Task Subgraph_ShouldGoOutRingByRing_WithinTheHopsAndNodeCap()
    {
        var graph = await GraphAsync();
        var r = await ChainAsync(graph);

        var two = await graph.SubgraphAsync(Grant, [r.Entities["p"]], hops: 2);
        two.Nodes.Select(n => (n.Entity.Name, n.Depth)).Should().BeEquivalentTo(new[] { ("John Doe", 0), ("Acme Ltd", 1), ("OFAC SDN", 2) });
        two.Edges.Should().HaveCount(2);
        two.EarliestLearned.Should().Be(Now);

        (await graph.SubgraphAsync(Grant, [r.Entities["p"]], hops: 1)).Nodes.Should().HaveCount(2);
        (await graph.SubgraphAsync(Grant, [r.Entities["p"]], hops: 2, maxNodes: 2)).Nodes.Should().HaveCount(2);
    }

    [Fact]
    public async Task Subgraph_ShouldShowWhatWasKnownThen_AndStayInTheOwnersGraph()
    {
        var graph = await GraphAsync();
        var first = await graph.RecordAsync(Grant, Read("Senate LDA"),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "John Doe", IdentityKey: "lda:1"), new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd")],
            [new IntelFactInput("p", "officer_of", "o")]);
        _time.Advance(TimeSpan.FromDays(3));
        await graph.RecordAsync(Grant, Read("Sanctions lists"),
            [new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd"), new IntelEntityInput("l", IntelEntityKinds.List, "OFAC SDN")],
            [new IntelFactInput("o", "listed_on", "l")]);

        var then = await graph.SubgraphAsync(Grant, [first.Entities["p"]], hops: 2, asOf: Now.AddDays(1));
        then.Nodes.Select(n => n.Entity.Name).Should().BeEquivalentTo(["John Doe", "Acme Ltd"], "the listing was learned later");

        (await graph.SubgraphAsync("someone-else", [first.Entities["p"]])).Nodes.Should().BeEmpty();
    }

    [Fact]
    public async Task Subgraph_ShouldDrawSamePersonDecisionsAsLinks()
    {
        var graph = await GraphAsync();
        var a = await graph.RecordAsync(Grant, Read("Wikidata"), [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Roe", IdentityKey: "wikidata:Q1")], []);
        var b = await graph.RecordAsync(Grant, Read("Senate LDA"), [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Roe", IdentityKey: "lda:9")], []);
        await graph.DecideAsync(Grant, a.Entities["p"], b.Entities["p"], true, ["Same birth year"]);

        var sub = await graph.SubgraphAsync(Grant, [a.Entities["p"]], hops: 1);
        sub.Nodes.Should().HaveCount(2);
        sub.Edges.Should().ContainSingle(e => e.Relation == IntelWatchService.SamePerson && e.Source == "your decision");
    }

    [Fact]
    public async Task Layout_ShouldPutSeedsInTheMiddle_AndEachRingFurtherOut_TheSameEveryTime()
    {
        var graph = await GraphAsync();
        var r = await ChainAsync(graph);
        var sub = await graph.SubgraphAsync(Grant, [r.Entities["p"]], hops: 2);

        var positions = IntelGraphLayout.Radial(sub);

        positions.Should().HaveCount(3);
        double Distance(Guid id) => Math.Sqrt(Math.Pow(positions[id].X - IntelGraphLayout.Width / 2, 2) + Math.Pow(positions[id].Y - IntelGraphLayout.Height / 2, 2));
        Distance(r.Entities["p"]).Should().Be(0);
        Distance(r.Entities["o"]).Should().BeApproximately(140, 0.5);
        Distance(r.Entities["l"]).Should().BeApproximately(280, 0.5);
        IntelGraphLayout.Radial(sub).Should().BeEquivalentTo(positions);
    }

    // ---- Atlas ----

    [Fact]
    public async Task Map_ShouldPlaceEntitiesAtTheirCountry_FanningOutSharedOnes()
    {
        var graph = await GraphAsync();
        await graph.RecordAsync(Grant, Read("Wikidata"),
        [
            new IntelEntityInput("a", IntelEntityKinds.Person, "Ann Lee", Attributes: new Dictionary<string, string> { ["country"] = "France" }, IdentityKey: "wikidata:Q2"),
            new IntelEntityInput("b", IntelEntityKinds.Person, "Bob Ray", Attributes: new Dictionary<string, string> { ["country"] = "France" }, IdentityKey: "wikidata:Q3"),
            new IntelEntityInput("c", IntelEntityKinds.Person, "Cy Nobody", IdentityKey: "wikidata:Q4"),
            new IntelEntityInput("d", IntelEntityKinds.Place, "Japan"),
            new IntelEntityInput("e", IntelEntityKinds.Domain, "example.org")
        ], []);
        await graph.RecordAsync("someone-else", Read("Wikidata"),
            [new IntelEntityInput("x", IntelEntityKinds.Person, "Their Person", Attributes: new Dictionary<string, string> { ["country"] = "Spain" }, IdentityKey: "wikidata:Q5")], []);

        var pins = await graph.MapAsync(Grant);

        pins.Select(p => p.Name).Should().BeEquivalentTo(["Ann Lee", "Bob Ray", "Japan"], "no country, a domain and someone else's graph stay off the map");
        var france = pins.Where(p => p.Country == "France").ToList();
        france.Should().HaveCount(2);
        france.Select(p => (p.Latitude, p.Longitude)).Distinct().Should().HaveCount(2, "two in one country don't sit on top of each other");
    }

    // ---- The remembered view ----

    [Fact]
    public void ViewChoice_ShouldBeAPreference_DefaultingToTheBrief()
    {
        UserPreferenceRules.DefaultFor(UserPreferenceKeys.IntelView).Should().Be(IntelViews.Brief);
        UserPreferenceRules.IsAllowed(UserPreferenceKeys.IntelView, IntelViews.Floor).Should().BeTrue();
        UserPreferenceRules.IsAllowed(UserPreferenceKeys.IntelView, IntelViews.Atlas).Should().BeTrue();
        UserPreferenceRules.IsAllowed(UserPreferenceKeys.IntelView, "globe").Should().BeFalse();
    }

    [Fact]
    public void WatchTab_ShouldOfferAllThreeViews_AndTheMapShowsNamesAsTextOnly()
    {
        var panel = Source("Components/Pages/BusinessSuite/ThreatWatchPanel.razor");
        panel.Should().Contain("<IntelWatchFloor ").And.Contain("<IntelAtlas ").And.Contain("UserPreferenceKeys.IntelView");
        var atlas = Source("wwwroot/js/intelAtlas.js");
        atlas.Should().Contain("tip.textContent").And.Contain("bindTooltip(tip)").And.NotContain("bindPopup(`");
        GwsBusinessSuite.Web.Components.Pages.BusinessSuite.IntelWatchFloor.Css(IntelEntityKinds.List).Should().Be("sanction");
        GwsBusinessSuite.Web.Components.Pages.BusinessSuite.IntelWatchFloor.Css(IntelEntityKinds.Wallet).Should().Be("infrastructure");
    }

    // ---- Helpers ----

    private static Task<IntelRecorded> ChainAsync(IntelGraphService graph) =>
        graph.RecordAsync(Grant, Read("Sanctions lists"),
        [
            new IntelEntityInput("p", IntelEntityKinds.Person, "John Doe", IdentityKey: "lda:1"),
            new IntelEntityInput("o", IntelEntityKinds.Organisation, "Acme Ltd"),
            new IntelEntityInput("l", IntelEntityKinds.List, "OFAC SDN")
        ],
        [new IntelFactInput("p", "officer_of", "o"), new IntelFactInput("o", "listed_on", "l")]);

    private static IntelReadInput Read(string source) => new(source, null, source + Guid.NewGuid(), Now);

    private static string Source(string path) => File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/", path)));

    private async Task<IntelGraphService> GraphAsync()
    {
        if (_connection.State != System.Data.ConnectionState.Open) await _connection.OpenAsync();
        var factory = new Factory(_connection);
        await using (var db = factory.CreateDbContext()) await db.Database.EnsureCreatedAsync();
        return new IntelGraphService(factory, _time);
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
