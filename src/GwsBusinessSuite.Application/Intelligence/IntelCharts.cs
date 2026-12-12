using System.Globalization;

namespace GwsBusinessSuite.Application.Intelligence;

// The numbers behind the people-intelligence charts (unit E, 11-12-26): the profile's timeline
// by year, its source coverage, and a screening's dashboard. Pages draw them as plain SVG.
public sealed record YearBar(int Year, int Events, int Adverse, IReadOnlyList<string> Items);

public sealed record YearChart(IReadOnlyList<YearBar> Bars, int Earlier, int Max);

public sealed record CoverageBar(string Source, char Reliability, int Facts, double Share);

public sealed record ScreeningTotals(int Rows, int Review, int Match, int NotMatch, int Clear);

public sealed record KindCount(string Kind, int Count, double Share);

public sealed record ScreeningWeek(DateTimeOffset Start, int Names, int Matches);

public sealed record DrawnLink(Guid From, string Relation, Guid To, bool Current, IReadOnlyList<string> Sources);

// Every read of a source records its statements again, so one connection can arrive as several
// facts. The graph draws each connection once and names every source that stated it.
public static class GraphLinks
{
    public static IReadOnlyList<DrawnLink> Distinct(IReadOnlyList<IntelGraphEdge> edges) =>
        edges.GroupBy(e => (e.From, e.Relation, e.To))
            .Select(g => new DrawnLink(g.Key.From, g.Key.Relation, g.Key.To, g.Any(e => e.ValidAtMoment),
                g.Select(e => e.Source).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()))
            .ToList();
}

public static class ProfileCharts
{
    public const int MaxYears = 16;
    public const int MaxItemsPerYear = 6;

    // The last MaxYears years up to the newest event, empty years included so gaps show; older
    // events are counted in Earlier. News reports (PeopleSourceNames.AdverseNews) are Adverse.
    public static YearChart Years(IReadOnlyList<ProfileEvent> timeline)
    {
        if (timeline.Count == 0) return new([], 0, 0);
        var last = timeline.Max(e => e.At.Year);
        var first = Math.Max(timeline.Min(e => e.At.Year), last - MaxYears + 1);
        var byYear = timeline.Where(e => e.At.Year >= first).GroupBy(e => e.At.Year).ToDictionary(g => g.Key, g => g.ToList());
        var bars = Enumerable.Range(first, last - first + 1).Select(year =>
        {
            var events = byYear.GetValueOrDefault(year) ?? [];
            return new YearBar(year, events.Count, events.Count(e => e.Source == PeopleSourceNames.AdverseNews),
                events.Take(MaxItemsPerYear).Select(e => e.Text).ToList());
        }).ToList();
        return new(bars, timeline.Count(e => e.At.Year < first), Math.Max(1, bars.Max(b => b.Events)));
    }

    // Sources that hold something, best grade first, each bar against the busiest source.
    public static IReadOnlyList<CoverageBar> Coverage(IReadOnlyList<ProfileCoverage> coverage)
    {
        var held = coverage.Where(c => c.Facts > 0).ToList();
        if (held.Count == 0) return [];
        var max = held.Max(c => c.Facts);
        return held.OrderBy(c => c.Reliability).ThenByDescending(c => c.Facts).ThenBy(c => c.Source, StringComparer.Ordinal)
            .Select(c => new CoverageBar(c.Source, c.Reliability, c.Facts, Math.Round((double)c.Facts / max, 3)))
            .ToList();
    }
}

public static class ScreeningCharts
{
    public const int Weeks = 12;

    public static ScreeningTotals Totals(IReadOnlyCollection<ScreeningRowView> rows) =>
        new(rows.Count, rows.Count(r => r.Status == ScreeningStatus.Review), rows.Count(r => r.Status == ScreeningStatus.Match),
            rows.Count(r => r.Status == ScreeningStatus.NotMatch), rows.Count(r => r.Status == ScreeningStatus.Clear));

    // Possible matches of each kind, every kind listed (zero included), against the largest.
    public static IReadOnlyList<KindCount> Kinds(IReadOnlyCollection<ScreeningRowView> rows)
    {
        string[] kinds = [ScreeningKinds.Sanctions, ScreeningKinds.Wanted, ScreeningKinds.Official, ScreeningKinds.News];
        var counts = kinds.Select(k => (Kind: k, Count: rows.Sum(r => r.Hits.Count(h => h.Kind == k)))).ToList();
        var max = Math.Max(1, counts.Max(c => c.Count));
        return counts.Select(c => new KindCount(c.Kind, c.Count, Math.Round((double)c.Count / max, 3))).ToList();
    }

    // The share of a batch each status takes, for the progress bar, in percent (one decimal).
    public static string Percent(int part, int whole) =>
        whole == 0 ? "0" : Math.Round(100.0 * part / whole, 1).ToString("0.#", CultureInfo.InvariantCulture);

    // Names screened and confirmed matches per week (weeks start on Monday, UTC) for the last Weeks
    // weeks, oldest first, empty weeks included.
    public static IReadOnlyList<ScreeningWeek> Weekly(IReadOnlyCollection<ScreeningBatchView> batches, DateTimeOffset now)
    {
        var thisWeek = WeekStart(now);
        var weeks = Enumerable.Range(0, Weeks).Select(i => thisWeek.AddDays(-7 * (Weeks - 1 - i))).ToList();
        return weeks.Select(start =>
        {
            var inWeek = batches.Where(b => WeekStart(b.CreatedAt) == start).ToList();
            return new ScreeningWeek(start, inWeek.Sum(b => b.Rows), inWeek.Sum(b => b.Matches));
        }).ToList();
    }

    public static DateTimeOffset WeekStart(DateTimeOffset at)
    {
        var day = new DateTimeOffset(at.UtcDateTime.Date, TimeSpan.Zero);
        var offset = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-offset);
    }
}
