using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;

namespace GwsBusinessSuite.Tests;

// People search unit E: the numbers behind the profile and screening charts.
public sealed class IntelChartsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static ProfileEvent At(int year, string text, string source = PeopleSourceNames.Wikidata) =>
        new(new DateTimeOffset(year, 6, 1, 0, 0, 0, TimeSpan.Zero), text, source);

    [Fact]
    public void GraphLinks_DrawARepeatedConnectionOnce_WithEverySource()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        IntelGraphEdge Edge(Guid from, string relation, Guid to, bool current, string source) =>
            new(Guid.NewGuid(), from, relation, to, current, source, Now);

        var links = GraphLinks.Distinct([
            Edge(a, "employed_by", b, false, "Wikidata"), Edge(a, "employed_by", b, true, "Wikidata"),
            Edge(a, "employed_by", b, true, "SEC EDGAR"), Edge(a, "held_office", c, false, "Wikidata")]);

        links.Should().HaveCount(2);
        links[0].Should().BeEquivalentTo(new DrawnLink(a, "employed_by", b, true, ["SEC EDGAR", "Wikidata"]));
        links[1].Current.Should().BeFalse();
    }

    [Fact]
    public void Years_FillsEmptyYears_CountsAdverseNews_AndFoldsOldYearsIntoEarlier()
    {
        var chart = ProfileCharts.Years([At(1962, "Born"), At(2020, "Took office"), At(2024, "Re-elected"),
            At(2024, "Charged", PeopleSourceNames.AdverseNews), At(2025, "Named in a lawsuit", PeopleSourceNames.AdverseNews)]);

        chart.Bars.Select(b => b.Year).Should().Equal(Enumerable.Range(2010, ProfileCharts.MaxYears));
        chart.Earlier.Should().Be(1, "1962 is more than 16 years before the newest event");
        chart.Bars.Single(b => b.Year == 2024).Should().Match<YearBar>(b => b.Events == 2 && b.Adverse == 1 && b.Items.Contains("Charged"));
        chart.Bars.Single(b => b.Year == 2021).Events.Should().Be(0);
        chart.Max.Should().Be(2);

        ProfileCharts.Years([]).Bars.Should().BeEmpty();
    }

    [Fact]
    public void Coverage_ListsOnlySourcesWithFindings_BestGradeFirst()
    {
        var bars = ProfileCharts.Coverage(
        [
            new ProfileCoverage(PeopleSourceNames.Wikidata, 1, 8, Now, 'C'),
            new ProfileCoverage(PeopleSourceNames.Sanctions, 1, 4, Now, 'A'),
            new ProfileCoverage(PeopleSourceNames.FbiWanted, 1, 0, null, 'A'),
            new ProfileCoverage(PeopleSourceNames.Usernames, 1, 2, Now, 'D')
        ]);

        bars.Select(b => b.Source).Should().Equal(PeopleSourceNames.Sanctions, PeopleSourceNames.Wikidata, PeopleSourceNames.Usernames);
        bars.Single(b => b.Source == PeopleSourceNames.Wikidata).Share.Should().Be(1);
        bars.Single(b => b.Source == PeopleSourceNames.Sanctions).Share.Should().Be(0.5);
    }

    private static ScreeningRowView Row(string status, params string[] kinds) =>
        new(Guid.NewGuid(), 2, "Jane Doe", null, null, status,
            kinds.Select(k => new ScreeningHit(k, "source", "Jane Doe", null, "https://example.org/" + Guid.NewGuid(), 1)).ToList(), null, null, null);

    [Fact]
    public void ScreeningTotalsAndKinds_CountEveryStatusAndEveryKind()
    {
        ScreeningRowView[] rows =
        [
            Row(ScreeningStatus.Review, ScreeningKinds.Sanctions, ScreeningKinds.News),
            Row(ScreeningStatus.Match, ScreeningKinds.Sanctions),
            Row(ScreeningStatus.NotMatch, ScreeningKinds.Official),
            Row(ScreeningStatus.Clear), Row(ScreeningStatus.Clear)
        ];

        ScreeningCharts.Totals(rows).Should().Be(new ScreeningTotals(5, 1, 1, 1, 2));
        ScreeningCharts.Kinds(rows).Select(k => (k.Kind, k.Count)).Should().Equal(
            (ScreeningKinds.Sanctions, 2), (ScreeningKinds.Wanted, 0), (ScreeningKinds.Official, 1), (ScreeningKinds.News, 1));
        ScreeningCharts.Percent(1, 3).Should().Be("33.3");
        ScreeningCharts.Percent(1, 0).Should().Be("0");
    }

    [Fact]
    public void Weekly_GroupsBatchesIntoMondayWeeks_EmptyWeeksIncluded()
    {
        // 11-12-26 is a Friday; its week starts Monday 07-12-26.
        ScreeningCharts.WeekStart(Now).Should().Be(new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero));
        var weeks = ScreeningCharts.Weekly(
        [
            new ScreeningBatchView(Guid.NewGuid(), "a.csv", "p", 40, 0, 1, null, Now.AddDays(-1)),
            new ScreeningBatchView(Guid.NewGuid(), "b.csv", "p", 10, 0, 0, null, Now.AddDays(-2)),
            new ScreeningBatchView(Guid.NewGuid(), "c.csv", "p", 5, 0, 2, null, Now.AddDays(-14)),
            new ScreeningBatchView(Guid.NewGuid(), "old.csv", "p", 99, 0, 0, null, Now.AddDays(-200))
        ], Now);

        weeks.Should().HaveCount(ScreeningCharts.Weeks);
        weeks[^1].Should().Be(new ScreeningWeek(new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero), 50, 1));
        weeks[^3].Should().Match<ScreeningWeek>(w => w.Names == 5 && w.Matches == 2);
        weeks.Sum(w => w.Names).Should().Be(55, "a batch older than the chart's weeks is left out");
    }
}
