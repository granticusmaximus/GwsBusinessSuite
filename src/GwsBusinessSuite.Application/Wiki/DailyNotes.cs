using System.Globalization;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

// Daily notes, as in Obsidian/Logseq/Tana: one page per day under a "Daily notes" folder page.
// Each day's page is found by its SystemKey ("daily:2026-10-09"), not its title, so renaming
// the page never makes "Today" create a second one.
public static class DailyNotes
{
    public const string FolderSystemKey = "daily-notes";
    private const string DayKeyPrefix = "daily:";
    private const string DateFormat = "yyyy-MM-dd";

    public static string SystemKeyFor(DateOnly date) => DayKeyPrefix + date.ToString(DateFormat, CultureInfo.InvariantCulture);

    // Each person's day page carries their name after the date (private Sentinel, 12-11-26):
    // "daily:2026-10-09:ann". The date is what's read here.
    public static DateOnly? DateFromSystemKey(string? systemKey) =>
        systemKey is not null && systemKey.StartsWith(DayKeyPrefix, StringComparison.Ordinal)
        && DateOnly.TryParseExact(DatePart(systemKey[DayKeyPrefix.Length..]), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static string DatePart(string rest) => rest.IndexOf(':') is var colon and >= 0 ? rest[..colon] : rest;

    // "2026-10-09 Thursday": sorts by date and still reads naturally.
    public static string TitleFor(DateOnly date) =>
        date.ToString(DateFormat, CultureInfo.InvariantCulture) + " " + date.ToString("dddd", CultureInfo.InvariantCulture);

    // F-583..F-585 (03-12-26): week and month notes sit beside the day notes. A week is the ISO
    // week ("weekly:2026-W49"), a month its calendar month ("monthly:2026-12").
    private const string WeekKeyPrefix = "weekly:";
    private const string MonthKeyPrefix = "monthly:";

    public static DateOnly WeekStart(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    public static string SystemKeyFor(string period, DateOnly date) => period switch
    {
        DailyNotePeriods.Week => WeekKeyPrefix + IsoWeekLabel(date),
        DailyNotePeriods.Month => MonthKeyPrefix + date.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        _ => SystemKeyFor(date)
    };

    public static string TitleFor(string period, DateOnly date) => period switch
    {
        DailyNotePeriods.Week => $"{IsoWeekLabel(date)} ({WeekStart(date).ToString("dd-MM-yy", CultureInfo.InvariantCulture)} to {WeekStart(date).AddDays(6).ToString("dd-MM-yy", CultureInfo.InvariantCulture)})",
        DailyNotePeriods.Month => date.ToString("yyyy-MM MMMM", CultureInfo.InvariantCulture),
        _ => TitleFor(date)
    };

    // The period a note page covers, and its first day; null for any other page.
    public static (string Period, DateOnly Start)? PeriodFromSystemKey(string? systemKey)
    {
        if (DateFromSystemKey(systemKey) is { } day) return (DailyNotePeriods.Day, day);
        if (systemKey is null) return null;
        if (systemKey.StartsWith(WeekKeyPrefix, StringComparison.Ordinal))
        {
            var label = DatePart(systemKey[WeekKeyPrefix.Length..]);
            if (label.Length == 8 && label[4] == '-' && label[5] == 'W'
                && int.TryParse(label[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year)
                && int.TryParse(label[6..], NumberStyles.None, CultureInfo.InvariantCulture, out var week)
                && week is >= 1 and <= 53)
                return (DailyNotePeriods.Week, DateOnly.FromDateTime(ISOWeek.ToDateTime(year, week, DayOfWeek.Monday)));
            return null;
        }
        if (systemKey.StartsWith(MonthKeyPrefix, StringComparison.Ordinal)
            && DateOnly.TryParseExact(DatePart(systemKey[MonthKeyPrefix.Length..]) + "-01", DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return (DailyNotePeriods.Month, month);
        return null;
    }

    private static string IsoWeekLabel(DateOnly date)
    {
        var dateTime = date.ToDateTime(TimeOnly.MinValue);
        return $"{ISOWeek.GetYear(dateTime):D4}-W{ISOWeek.GetWeekOfYear(dateTime):D2}";
    }

    // F-620 / F-621: a date chip's saved form, as the editor writes it ("datemention:2026-10-09").
    public static WikiRichTextSpan DateChip(DateOnly date) =>
        new(date.ToString("dd-MM-yy", CultureInfo.InvariantCulture), Link: "datemention:" + date.ToString(DateFormat, CultureInfo.InvariantCulture));

    // The day a date chip points at, read in the person's zone for a timed chip.
    public static DateOnly? DateFromChip(string? link, TimeZoneInfo zone)
    {
        const string prefix = "datemention:";
        if (link is null || !link.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var value = link[prefix.Length..];
        if (DateOnly.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return day;
        return DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime)
            : null;
    }
}

public static class DailyNotePeriods
{
    public const string Day = "day";
    public const string Week = "week";
    public const string Month = "month";
}

// F-579 / F-617..F-619 (03-12-26): what belongs to one day, shown on that day's note. Every list is
// filtered to what the person can open; events are only their own.
public sealed record DailyNoteContext(
    DateOnly Date,
    IReadOnlyList<DailyNoteItem> Created,
    IReadOnlyList<DailyNoteItem> Edited,
    IReadOnlyList<DailyNoteItem> Scheduled,
    IReadOnlyList<DailyNoteEvent> Events,
    IReadOnlyList<DateOnly> DaysWithNotes);

// A page, a database, a database row (RowId) or a to-do line (BlockId).
public sealed record DailyNoteItem(Guid Id, bool IsDatabase, string Title, string Context, Guid? RowId = null, Guid? BlockId = null, bool Done = false);

public sealed record DailyNoteEvent(DateTimeOffset? Start, DateTimeOffset? End, string Title, string Source, bool AllDay = false);

public interface IDailyNoteContextService
{
    Task<DailyNoteContext> GetContextAsync(DateOnly date, string username, TimeZoneInfo zone, CancellationToken cancellationToken = default);
}

public interface IDailyNoteService
{
    // Opens the day's note, creating it (from the daily-note template, if one is chosen) the
    // first time.
    Task<WikiPage> OpenOrCreateAsync(DateOnly date, string performedBy, CancellationToken cancellationToken = default);

    // Adds a titled, timestamped section to the end of the day's note (creating it if needed).
    Task<WikiPage> AppendAsync(DateOnly date, string title, string markdownBody, string performedBy, CancellationToken cancellationToken = default);

    // F-583..F-585: the week or month note holding this date (DailyNotePeriods), made the first time.
    Task<WikiPage> OpenOrCreatePeriodAsync(string period, DateOnly date, string performedBy, CancellationToken cancellationToken = default);

    // F-620 / F-621: a to-do on the day's note, dated with that day.
    Task<WikiPage> AddTaskAsync(DateOnly date, string text, string performedBy, CancellationToken cancellationToken = default);

    // F-582 / F-621: a new page under the day's note, starting with that day's date.
    Task<WikiPage> CreateLinkedPageAsync(DateOnly date, string title, string performedBy, CancellationToken cancellationToken = default);
}
