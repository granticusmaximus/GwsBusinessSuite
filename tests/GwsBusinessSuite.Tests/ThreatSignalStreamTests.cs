using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Tests;

// Threat Intelligence's Signals tab (04-12-26): seven feeds merged into one dated stream.
public sealed class ThreatSignalStreamTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    private static ThreatSignalInputs Empty() => new([], [], [], [], [], [], []);

    private static KnownExploitedVulnerability Kev(string id, DateOnly added, bool ransomware = false) =>
        new(id, "Vendor", "Product", "Name " + id, "", "", added, null, ransomware);

    [Fact]
    public void Build_MergesEverySourceNewestFirst_WithUndatedItemsLast()
    {
        var inputs = Empty() with
        {
            Kev = [Kev("CVE-2026-1", new DateOnly(2026, 12, 2))],
            NewCves = [new NewCve("CVE-2026-2", Now.AddHours(-1), "Acme", null, "Overflow", 9.8, "CRITICAL")],
            Pulses = [new OtxPulse("p1", "Undated pulse", "", "author", null, [], 3)],
            Briefings = [new ThreatBriefing("Briefing", "Text", "https://example.test/b", Now.AddDays(-1), "high", [])],
            Breaches = [new DataBreach("b", "Shop", "shop.test", null, Now.AddDays(-3), 2_000, ["Email addresses"], true, "https://example.test/br")],
            Packages = [new MaliciousPackage("GHSA-1", "npm", "evil-pkg", "Steals tokens", Now.AddHours(-5), "https://example.test/p")],
            Filings = [new CyberDisclosure("Corp", new DateOnly(2026, 11, 30), "https://example.test/f")]
        };

        var signals = ThreatSignalStream.Build(inputs);

        signals.Select(s => s.Source).Should().Equal(
            ThreatSignalSource.NewCve, ThreatSignalSource.MaliciousPackage, ThreatSignalSource.Briefing,
            ThreatSignalSource.Kev, ThreatSignalSource.Breach, ThreatSignalSource.SecFiling, ThreatSignalSource.Otx);
        signals[0].Title.Should().Be("CVE-2026-2 · Acme");
        signals[0].CveId.Should().Be("CVE-2026-2");
    }

    [Fact]
    public void Build_TakesOnlyTheMostRecentKevAdditions()
    {
        var kev = Enumerable.Range(0, 60).Select(i => Kev($"CVE-2026-{i}", new DateOnly(2026, 1, 1).AddDays(i))).ToList();

        var signals = ThreatSignalStream.Build(Empty() with { Kev = kev });

        signals.Should().HaveCount(ThreatSignalStream.KevTaken);
        signals[0].CveId.Should().Be("CVE-2026-59");
    }

    [Theory]
    [InlineData(9.1, ThreatSignalSeverity.High)]
    [InlineData(7.0, ThreatSignalSeverity.Medium)]
    [InlineData(4.3, ThreatSignalSeverity.Info)]
    public void Build_RanksNewCvesByScore(double score, ThreatSignalSeverity expected)
    {
        var signals = ThreatSignalStream.Build(Empty() with { NewCves = [new NewCve("CVE-1", Now, null, null, "", score, null)] });

        signals.Single().Severity.Should().Be(expected);
    }

    [Fact]
    public void Build_MarksRansomwareKevAndPasswordBreachesForAttention()
    {
        var signals = ThreatSignalStream.Build(Empty() with
        {
            Kev = [Kev("CVE-R", new DateOnly(2026, 12, 1), ransomware: true)],
            Breaches = [new DataBreach("b", "Forum", null, null, Now, 500, ["Passwords"], true, "https://example.test")]
        });

        signals.Single(s => s.Source == ThreatSignalSource.Kev).Severity.Should().Be(ThreatSignalSeverity.High);
        signals.Single(s => s.Source == ThreatSignalSource.Breach).Severity.Should().Be(ThreatSignalSeverity.Medium);
    }

    [Fact]
    public void InAll_KeepsOnlyNewCvesScoredSevenOrMore()
    {
        var signals = ThreatSignalStream.Build(Empty() with
        {
            NewCves = [new NewCve("CVE-HIGH", Now, null, null, "", 7.5, null), new NewCve("CVE-LOW", Now, null, null, "", 3.1, null),
                new NewCve("CVE-UNSCORED", Now, null, null, "", null, null)],
            Breaches = [new DataBreach("b", "Shop", null, null, Now, 10, [], true, "https://example.test")]
        });

        signals.Where(ThreatSignalStream.InAll).Select(s => s.CveId ?? s.Title).Should().BeEquivalentTo("CVE-HIGH", "Shop");
    }

    [Fact]
    public void IsNew_ComparesDayOnlySourcesByDay_AndOthersByTime()
    {
        var visit = new DateTimeOffset(2026, 12, 3, 18, 0, 0, TimeSpan.Zero);
        var kevSameDay = new ThreatSignal(ThreatSignalSource.Kev, "", "", new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero), null, ThreatSignalSeverity.Medium);
        var cveEarlierThatDay = new ThreatSignal(ThreatSignalSource.NewCve, "", "", visit.AddHours(-2), null, ThreatSignalSeverity.Info);
        var cveAfter = cveEarlierThatDay with { At = visit.AddMinutes(5) };
        var undated = cveAfter with { At = DateTimeOffset.MinValue };

        ThreatSignalStream.IsNew(kevSameDay, visit).Should().BeTrue();
        ThreatSignalStream.IsNew(cveEarlierThatDay, visit).Should().BeFalse();
        ThreatSignalStream.IsNew(cveAfter, visit).Should().BeTrue();
        ThreatSignalStream.IsNew(undated, visit).Should().BeFalse();
        ThreatSignalStream.IsNew(cveAfter, null).Should().BeFalse("a first visit marks nothing as new");
    }
}
