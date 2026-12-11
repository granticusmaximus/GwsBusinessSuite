using System.Text;
using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

// Threat Intelligence cases (04-12-26, OSINT expansion phase 3).
public sealed class ThreatCaseTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private ApplicationDbContext _db = null!;
    private ThreatCaseService _service = null!;
    private readonly string _evidenceDir = Path.Combine(Path.GetTempPath(), "gws-case-tests-" + Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        // The wiki service is only used by the Sentinel export, covered by the Markdown tests below.
        _service = new ThreatCaseService(_db, null!, new HttpClient(), Options.Create(new ThreatIntelOptions { EvidencePath = _evidenceDir }),
            TimeProvider.System, NullLogger<ThreatCaseService>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
        if (Directory.Exists(_evidenceDir)) Directory.Delete(_evidenceDir, recursive: true);
    }

    private async Task<Guid> SaveInvestigationAsync(string query, IndicatorKind kind, ThreatInvestigationSnapshot snapshot)
    {
        var entity = new ThreatInvestigation
        {
            Query = query, Kind = kind.ToString(), Summary = "summary of " + query,
            ResultJson = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        };
        _db.ThreatInvestigations.Add(entity);
        await _db.SaveChangesAsync();
        return entity.Id;
    }

    [Fact]
    public async Task Cases_ArePrivateToTheirOwner()
    {
        var mine = await _service.CreateAsync("Mine", null, "grant");

        (await _service.ListAsync("someone-else")).Should().BeEmpty();
        (await _service.GetAsync(mine.Id, "someone-else")).Should().BeNull();
        (await _service.AddNoteAsync(mine.Id, "sneaky", null, "someone-else")).Should().BeNull();
        (await _service.DeleteAsync(mine.Id, "someone-else")).Should().BeFalse();
        (await _service.ListAsync("grant")).Should().ContainSingle(c => c.Title == "Mine");
    }

    [Fact]
    public async Task PublicProfile_RequiresAnOwnedIdentityAndCaseAndUsesExistingAnalysis()
    {
        var mine = await _service.CreateAsync("Mine", null, "grant");
        var other = await _service.CreateAsync("Other", null, "someone-else");
        var identity = new ThreatWatchIdentity
        {
            Value = "test-handle", Kind = WatchedIdentityKinds.Username, CreatedBy = "grant",
            LastCheckedAt = new DateTimeOffset(2026, 12, 5, 10, 30, 0, TimeSpan.Zero),
        };
        _db.ThreatWatchIdentities.Add(identity);
        await _db.SaveChangesAsync();

        const string url = "https://gitlab.com/test-handle";
        (await _service.AddPublicProfileAsync(other.Id, identity.Id, "GitLab", url, "grant")).Should().BeNull();
        (await _service.AddPublicProfileAsync(other.Id, identity.Id, "GitLab", url, "someone-else")).Should().BeNull();
        (await _service.AddPublicProfileAsync(mine.Id, identity.Id, "GitHub", url, "grant")).Should().BeNull();
        (await _service.AddPublicProfileAsync(mine.Id, identity.Id, "GitLab", "https://gitlab.com/other-handle", "grant")).Should().BeNull();
        (await _service.AddPublicProfileAsync(mine.Id, identity.Id, "GitLab", url + "?token=synthetic", "grant")).Should().BeNull();
        var saved = await _service.AddPublicProfileAsync(mine.Id, identity.Id, "GitLab", url, "grant");
        saved.Should().NotBeNull();
        saved!.Body.Should().Contain("GitLab on 05-12-26 10:30 UTC");
        (await _service.AddPublicProfileAsync(mine.Id, identity.Id, "GitLab", url, "grant")).Should().Be(saved);

        var detail = (await _service.GetAsync(mine.Id, "grant"))!;
        detail.Graph.Nodes.Should().ContainSingle(node => node.Label == url);
        detail.Timeline.Should().ContainSingle(item => item.Title.Contains(url, StringComparison.Ordinal));
        ThreatCaseAnalysis.BuildMarkdown(detail.Case, detail.Entries, detail.Links, detail.Graph, detail.Timeline, mask: true)
            .Should().NotContain(url).And.Contain("IND-1");
    }

    [Fact]
    public async Task CaseCountryPins_CountEachOwnedCaseOnceAndExposeOnlyCountryHints()
    {
        var mine = await _service.CreateAsync("Private case title", null, "grant");
        var second = await _service.CreateAsync("Second private case", null, "grant");
        var other = await _service.CreateAsync("Someone else's case", null, "someone-else");
        var firstIp = await SaveIpWithCountryAsync("192.0.2.1", "US");
        var secondIp = await SaveIpWithCountryAsync("192.0.2.2", "us");
        var unknown = await SaveIpWithCountryAsync("192.0.2.3", "ZZ");
        var otherCountry = await SaveIpWithCountryAsync("192.0.2.4", "CA");

        await _service.AddInvestigationAsync(mine.Id, firstIp, "grant");
        await _service.AddInvestigationAsync(mine.Id, secondIp, "grant");
        await _service.AddInvestigationAsync(mine.Id, unknown, "grant");
        await _service.AddInvestigationAsync(second.Id, firstIp, "grant");
        await _service.AddInvestigationAsync(other.Id, otherCountry, "someone-else");

        var pin = (await _service.ListCountryPinsAsync("grant")).Should().ContainSingle().Subject;
        var country = WorldNewsPlaces.Instance.Country("US")!;
        pin.Id.Should().Be("case-country-US");
        pin.Title.Should().Be(country.Name);
        (pin.Latitude, pin.Longitude).Should().Be((country.Latitude, country.Longitude));
        pin.Detail.Should().StartWith("2 of your cases").And.NotContain("192.0.2.1").And.NotContain(mine.Title);
        pin.Url.Should().BeEmpty();
        (await _service.ListCountryPinsAsync("someone-else")).Should().ContainSingle(p => p.Id == "case-country-CA");
        (await _service.ListCountryPinsAsync("admin")).Should().BeEmpty();
        (await _service.ListCountryPinsAsync("")).Should().BeEmpty();
        var detail = await _service.GetAsync(mine.Id, "grant");
        detail!.Countries.Should().ContainSingle(place => place.Code == "US" && place.IndicatorCount == 2);
        (await _service.GetAsync(mine.Id, "someone-else")).Should().BeNull();
    }

    private Task<Guid> SaveIpWithCountryAsync(string address, string country) =>
        SaveInvestigationAsync(address, IndicatorKind.IpAddress, new ThreatInvestigationSnapshot(null, null, null, [],
            new NetworkIntelResult(address, null, null, null, null, country, null, [], null, null, [])));

    [Fact]
    public async Task Indicators_BuildAGraphAndTimelineFromTheirSavedLookups()
    {
        var c = await _service.CreateAsync("Infra", null, "grant");
        var domainId = await SaveInvestigationAsync("evil.example", IndicatorKind.Domain, new ThreatInvestigationSnapshot(
            new DomainIntelResult("evil.example", false, new RegistrationInfo("Registrar", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), null, [], []),
                [new DnsRecordInfo("A", "203.0.113.7")], null, null, []), null, null, []));
        var ipId = await SaveInvestigationAsync("203.0.113.7", IndicatorKind.IpAddress, new ThreatInvestigationSnapshot(null, null, null, [],
            new NetworkIntelResult("203.0.113.7", "203.0.113.0/24", 64500, "EXAMPLE-AS", null, null, null, [], null, null, [])));
        var neighbourId = await SaveInvestigationAsync("203.0.113.9", IndicatorKind.IpAddress, new ThreatInvestigationSnapshot(null, null, null, [],
            new NetworkIntelResult("203.0.113.9", "203.0.113.0/24", 64500, "EXAMPLE-AS", null, null, null, [], null, null, [])));

        await _service.AddInvestigationAsync(c.Id, domainId, "grant");
        await _service.AddInvestigationAsync(c.Id, ipId, "grant");
        await _service.AddInvestigationAsync(c.Id, ipId, "grant"); // a repeat is a no-op
        await _service.AddInvestigationAsync(c.Id, neighbourId, "grant");

        var detail = await _service.GetAsync(c.Id, "grant");
        detail!.Entries.Should().HaveCount(3);
        detail.Graph.Edges.Select(e => e.Relation).Should().BeEquivalentTo("resolves to", "same network 203.0.113.0/24");
        detail.Graph.Edges.Single(e => e.Relation == "resolves to").Evidence.Should()
            .ContainSingle(e => e.Source == "DNS" && e.Observation.Contains("A record"));
        detail.Graph.Edges.Single(e => e.Relation.StartsWith("same network", StringComparison.Ordinal)).Evidence.Should()
            .HaveCount(2).And.OnlyContain(e => e.Source == "Network lookup");
        detail.Timeline.Should().Contain(e => e.Title == "evil.example registered" && e.DayOnly);
        detail.Timeline.Select(e => e.At).Should().BeInAscendingOrder();
    }

    [Fact]
    public void ShortestPath_UsesVisibleEdgesAndHandlesDisconnectedNodes()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var ab = new ThreatCaseEdge(a, b, "DNS");
        var bc = new ThreatCaseEdge(b, c, "DNS");
        var ac = new ThreatCaseEdge(a, c, "TLS");

        ThreatCaseAnalysis.FindShortestPath([ab, bc, ac], a, c).Should().Equal(ac);
        ThreatCaseAnalysis.FindShortestPath([ab, bc], c, a).Should().Equal(bc, ab);
        ThreatCaseAnalysis.FindShortestPath([ab, bc], a, d).Should().BeEmpty();
        ThreatCaseAnalysis.FindShortestPath([ab], a, a).Should().BeEmpty();
    }

    [Fact]
    public async Task Hypotheses_CollectEvidenceForAndAgainst()
    {
        var c = await _service.CreateAsync("H", null, "grant");
        var hypothesis = await _service.AddHypothesisAsync(c.Id, "Same operator", "grant");
        var note = await _service.AddNoteAsync(c.Id, "Shared registrar", "Both use the same registrar", "grant");
        var other = await _service.AddNoteAsync(c.Id, "Different hosting", null, "grant");

        (await _service.LinkAsync(c.Id, hypothesis!.Id, note!.Id, true, "grant")).Should().BeTrue();
        (await _service.LinkAsync(c.Id, hypothesis.Id, other!.Id, false, "grant")).Should().BeTrue();
        (await _service.LinkAsync(c.Id, note.Id, other.Id, true, "grant")).Should().BeFalse("only a hypothesis collects evidence");
        (await _service.SetVerdictAsync(c.Id, hypothesis.Id, ThreatCaseVerdicts.Supported, "grant")).Should().BeTrue();
        (await _service.SetVerdictAsync(c.Id, hypothesis.Id, "certain", "grant")).Should().BeFalse();

        var detail = await _service.GetAsync(c.Id, "grant");
        detail!.Links.Should().HaveCount(2).And.Contain(l => l.EntryId == note.Id && l.Supports);
        detail.Entries.Single(e => e.Id == hypothesis.Id).Verdict.Should().Be("supported");

        await _service.DeleteEntryAsync(c.Id, note.Id, "grant");
        (await _service.GetAsync(c.Id, "grant"))!.Links.Should().ContainSingle("removing an entry removes its links");
    }

    [Fact]
    public async Task HypothesisQuestionsAndVerdictHistory_ArePrivateAndPersistWithTheCase()
    {
        var c = await _service.CreateAsync("Case", null, "grant");
        var hypothesis = (await _service.AddHypothesisAsync(c.Id, "Explanation", "grant"))!;
        var otherHypothesis = (await _service.AddHypothesisAsync(c.Id, "Alternative", "grant"))!;
        var note = (await _service.AddNoteAsync(c.Id, "Evidence", null, "grant"))!;

        (await _service.SetHypothesisQuestionsAsync(c.Id, hypothesis.Id, "  What changed?  ", "someone-else")).Should().BeFalse();
        (await _service.RecordVerdictAsync(c.Id, hypothesis.Id, "supported", "reason", "someone-else")).Should().BeFalse();
        (await _service.SetHypothesisQuestionsAsync(c.Id, note.Id, "wrong kind", "grant")).Should().BeFalse();
        (await _service.LinkAsync(c.Id, hypothesis.Id, otherHypothesis.Id, true, "grant")).Should().BeFalse();
        (await _service.SetHypothesisQuestionsAsync(c.Id, hypothesis.Id, new string('x', 2001), "grant")).Should().BeFalse();
        (await _service.RecordVerdictAsync(c.Id, hypothesis.Id, "supported", new string('x', 2001), "grant")).Should().BeFalse();
        (await _service.SetHypothesisQuestionsAsync(c.Id, hypothesis.Id, "  What changed?  ", "grant")).Should().BeTrue();
        (await _service.RecordVerdictAsync(c.Id, hypothesis.Id, "supported", "  Reviewed evidence  ", "grant")).Should().BeTrue();
        (await _service.RecordVerdictAsync(c.Id, hypothesis.Id, "supported", "repeat", "grant")).Should().BeTrue();
        (await _service.RecordVerdictAsync(c.Id, hypothesis.Id, "refuted", null, "grant")).Should().BeTrue();

        _db.ChangeTracker.Clear();
        var detail = (await _service.GetAsync(c.Id, "grant"))!;
        detail.Entries.Single(e => e.Id == hypothesis.Id).Body.Should().Be("What changed?");
        detail.VerdictChanges.Should().HaveCount(2);
        detail.VerdictChanges.Select(v => (v.PreviousVerdict, v.Verdict)).Should()
            .Equal(("open", "supported"), ("supported", "refuted"));
        detail.VerdictChanges[0].Rationale.Should().Be("Reviewed evidence");
        detail.VerdictChanges.Should().OnlyContain(v => v.ChangedBy == "grant");
        detail.Timeline.Count(e => e.Source == "verdict").Should().Be(2);
        (await _service.GetAsync(c.Id, "someone-else")).Should().BeNull();

        (await _service.DeleteEntryAsync(c.Id, hypothesis.Id, "grant")).Should().BeTrue();
        (await _db.ThreatCaseVerdictRevisions.CountAsync()).Should().Be(0);
    }

    // G7 (11-12-26): an evidence file joins its owner's proof log with its SHA-256 in the hashed entry.
    [Fact]
    public async Task Evidence_ShouldGoInTheOwnersProofLog()
    {
        var ledger = new GwsBusinessSuite.Infrastructure.Services.Intelligence.IntelLedgerService(new Factory(_connection), TimeProvider.System);
        var service = new ThreatCaseService(_db, null!, new HttpClient(), Options.Create(new ThreatIntelOptions { EvidencePath = _evidenceDir }),
            TimeProvider.System, NullLogger<ThreatCaseService>.Instance, ledger);
        var c = await service.CreateAsync("Proof", null, "grant");

        var added = await service.AddEvidenceAsync(c.Id, "kit.zip", new MemoryStream(Encoding.UTF8.GetBytes("kit")), "grant");

        var entry = (await ledger.ListAsync("grant")).Should().ContainSingle().Subject;
        entry.Kind.Should().Be("evidence");
        entry.Summary.Should().Contain(added!.Sha256!).And.Contain("kit.zip");
        (await ledger.VerifyAsync("grant")).Intact.Should().BeTrue();
        (await ledger.ListAsync("someone-else")).Should().BeEmpty();
    }

    [Fact]
    public async Task Grades_AreOwnerOnly_ValidatedAndCleared_AndImportOpensACase()
    {
        var c = await _service.CreateAsync("Graded", null, "grant");
        var note = await _service.AddNoteAsync(c.Id, "Tip from a contact", null, "grant");
        var hypothesis = await _service.AddHypothesisAsync(c.Id, "It's a botnet", "grant");

        (await _service.SetGradeAsync(c.Id, note!.Id, "b2", "grant")).Should().BeTrue();
        (await _service.GetAsync(c.Id, "grant"))!.Entries.Single(e => e.Id == note.Id).Grade.Should().Be("B2");
        (await _service.SetGradeAsync(c.Id, note.Id, "G7", "grant")).Should().BeFalse("not an Admiralty grade");
        (await _service.SetGradeAsync(c.Id, note.Id, "A1", "someone-else")).Should().BeFalse("only the owner grades");
        (await _service.SetGradeAsync(c.Id, hypothesis!.Id, "A1", "grant")).Should().BeFalse("hypotheses are judged, not graded");
        (await _service.SetGradeAsync(c.Id, note.Id, null, "grant")).Should().BeTrue();
        (await _service.GetAsync(c.Id, "grant"))!.Entries.Single(e => e.Id == note.Id).Grade.Should().BeNull();

        const string bundle = """
            {"type":"bundle","id":"bundle--1","objects":[
              {"type":"report","name":"From MISP","description":"Shared"},
              {"type":"indicator","name":"C2","pattern":"[ipv4-addr:value = '203.0.113.9']","pattern_type":"stix"},
              {"type":"note","abstract":"Context","content":"Seen twice"}]}
            """;
        var imported = await _service.ImportStixAsync(bundle, "grant");
        imported.Should().NotBeNull();
        imported!.Indicators.Should().Be(1);
        imported.Notes.Should().Be(1);
        var opened = (await _service.GetAsync(imported.Case.Id, "grant"))!;
        opened.Case.Title.Should().Be("From MISP");
        opened.Entries.Should().Contain(e => e.Kind == "indicator" && e.Title == "203.0.113.9" && e.IndicatorKind == "IpAddress");
        (await _service.GetAsync(imported.Case.Id, "someone-else")).Should().BeNull();
        (await _service.ImportStixAsync("not a bundle", "grant")).Should().BeNull();
    }

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    [Fact]
    public async Task Evidence_IsHashedStoredAndOnlyOpenedByItsOwner()
    {
        var c = await _service.CreateAsync("E", null, "grant");
        var bytes = Encoding.UTF8.GetBytes("phishing kit contents");

        var added = await _service.AddEvidenceAsync(c.Id, "../../kit.zip", new MemoryStream(bytes), "grant");

        added!.Title.Should().Be("kit.zip", "path parts are stripped from the name");
        added.Sha256.Should().Be(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
        added.SizeBytes.Should().Be(bytes.Length);
        (await _service.OpenEvidenceAsync(c.Id, added.Id, "someone-else")).Should().BeNull();
        var file = await _service.OpenEvidenceAsync(c.Id, added.Id, "grant");
        file!.ContentType.Should().Be("application/octet-stream");
        await file.Content.DisposeAsync();

        await _service.DeleteAsync(c.Id, "grant");
        Directory.GetFiles(_evidenceDir, "*", SearchOption.AllDirectories).Should().BeEmpty("deleting a case deletes its files");
    }

    [Fact]
    public async Task Evidence_OverTheLimitIsRefusedAndNotKept()
    {
        var c = await _service.CreateAsync("Big", null, "grant");
        var act = () => _service.AddEvidenceAsync(c.Id, "huge.bin", new MemoryStream(new byte[ThreatCaseLimits.MaxEvidenceBytes + 1]), "grant");

        await act.Should().ThrowAsync<InvalidOperationException>();
        Directory.GetFiles(_evidenceDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public void Markdown_MaskedExportReplacesEveryIndicatorWithAnAlias()
    {
        var indicator = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", "evil.example", "Resolves to 203.0.113.7", "Domain", null, null, null, null, null, DateTimeOffset.UnixEpoch);
        var ip = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", "203.0.113.7", "On EXAMPLE-AS", "IpAddress", null, null, null, null, null, DateTimeOffset.UnixEpoch);
        var note = new ThreatCaseEntryView(Guid.NewGuid(), "note", "Pivot", "evil.example shares a certificate", null, null, null, null, null, null, DateTimeOffset.UnixEpoch);
        var summary = new ThreatCaseSummary(Guid.NewGuid(), "Case", null, "open", 3, DateTimeOffset.UnixEpoch, null, null);
        var graph = new ThreatCaseGraph([], [new ThreatCaseEdge(indicator.Id, ip.Id, "resolves to")]);

        var masked = ThreatCaseAnalysis.BuildMarkdown(summary, [indicator, ip, note], [], graph, [], mask: true);
        var plain = ThreatCaseAnalysis.BuildMarkdown(summary, [indicator, ip, note], [], graph, [], mask: false);

        masked.Should().NotContain("evil.example").And.NotContain("203.0.113.7").And.Contain("IND-1 resolves to IND-2").And.Contain("IND-1 shares a certificate");
        plain.Should().Contain("evil[.]example").And.NotContain("evil.example");
    }
}

public sealed class ThreatActorTests
{
    [Fact]
    public void Actors_ParseTheMispGalaxyAndMatchNamesBeforeAliases()
    {
        var actors = ThreatActorService.Parse("""
            {"values": [
              {"value": "APT28", "description": "Sofacy.", "meta": {"synonyms": ["Pawn Storm", "FANCY BEAR"], "country": "RU",
                "cfr-suspected-state-sponsor": "Russian Federation", "cfr-target-category": ["Government"], "refs": ["https://attack.mitre.org/groups/G0007/", "not-a-url"]}},
              {"value": "Fancy Bear Imitator", "meta": {}},
              {"value": "Lazarus Group", "meta": {"synonyms": "HIDDEN COBRA"}}
            ]}
            """);

        actors.Should().HaveCount(3);
        actors[0].References.Should().Equal("https://attack.mitre.org/groups/G0007/");
        actors[2].Aliases.Should().Equal("HIDDEN COBRA");
        ThreatActorService.Search(actors, "fancy bear").Select(a => a.Name).Should().Equal("APT28", "Fancy Bear Imitator");
        ThreatActorService.Search(actors, "cobra").Single().Name.Should().Be("Lazarus Group");
    }
}
