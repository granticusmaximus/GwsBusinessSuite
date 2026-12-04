using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// F-579 / F-617..F-619 (03-12-26): what belongs to one day, for the panel on that day's note.
// Pages and rows go through Sentinel access (no admin bypass); events are the person's own
// bookings and the calendars synced in their name, never anyone else's.
public sealed class DailyNoteContextService(IAppDbContext db, ISentinelAccessService access) : IDailyNoteContextService
{
    private const int MaxScan = 2000;
    private const int MaxPerList = 30;

    public async Task<DailyNoteContext> GetContextAsync(DateOnly date, string username, TimeZoneInfo zone, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
            return new DailyNoteContext(date, [], [], [], [], []);
        DateOnly Local(DateTimeOffset value) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(value, zone).DateTime);

        // SQLite can't compare DateTimeOffset, so the bounded scan is filtered in memory.
        var pages = await db.WikiPages.AsNoTracking()
            .Where(page => page.TrashedAt == null && page.ArchivedAt == null)
            .OrderBy(page => page.Id).Take(MaxScan)
            .ToListAsync(cancellationToken);
        var visiblePages = await access.GetAccessibleTargetsAsync(
            pages.Select(page => new SentinelAccessTarget(page.Id, IsDatabase: false)).ToList(), username, SentinelAccessLevels.View, cancellationToken);
        pages = pages.Where(page => visiblePages.Contains(new SentinelAccessTarget(page.Id, IsDatabase: false))).ToList();

        // The note pages themselves are the frame, not content of the day.
        var notePages = pages.Where(page => DailyNotes.PeriodFromSystemKey(page.SystemKey) is not null).ToList();
        var content = pages.Where(page => DailyNotes.PeriodFromSystemKey(page.SystemKey) is null && page.SystemKey != SentinelPersonalPages.KeyFor(DailyNotes.FolderSystemKey, username)).ToList();

        var created = content.Where(page => Local(page.CreatedAt) == date)
            .OrderByDescending(page => page.CreatedAt).Take(MaxPerList)
            .Select(page => new DailyNoteItem(page.Id, false, Title(page.Title), "Created"))
            .ToList();
        var edited = content.Where(page => page.UpdatedAt is { } updated && Local(updated) == date && Local(page.CreatedAt) != date)
            .OrderByDescending(page => page.UpdatedAt).Take(MaxPerList)
            .Select(page => new DailyNoteItem(page.Id, false, Title(page.Title), "Edited"))
            .ToList();

        // To-dos dated this day, wherever they are.
        var scheduled = new List<DailyNoteItem>();
        foreach (var page in pages)
        {
            foreach (var block in WikiBlockJson.ParseBlocks(page.BlocksJson))
            {
                if (block.Type != WikiBlockTypes.ToDo) continue;
                if (!block.RichText.Any(span => DailyNotes.DateFromChip(span.Link, zone) == date)) continue;
                scheduled.Add(new DailyNoteItem(page.Id, false, block.PlainText.Trim(), Title(page.Title), BlockId: block.Id,
                    Done: block.Props.GetValueOrDefault("checked") == "true"));
            }
        }

        // Rows whose date falls on this day, in every database the person can open.
        var databases = await db.WikiDatabases.AsNoTracking()
            .Where(database => database.TrashedAt == null)
            .Include(database => database.Properties)
            .Include(database => database.Rows)
            .AsSplitQuery()
            .OrderBy(database => database.Id).Take(MaxScan)
            .ToListAsync(cancellationToken);
        var visibleDatabases = await access.GetAccessibleTargetsAsync(
            databases.Select(database => new SentinelAccessTarget(database.Id, IsDatabase: true)).ToList(), username, SentinelAccessLevels.View, cancellationToken);
        foreach (var database in databases.Where(database => visibleDatabases.Contains(new SentinelAccessTarget(database.Id, IsDatabase: true))))
        {
            var dateProperties = database.Properties.Where(property => property.Type == WikiDatabasePropertyTypes.Date).ToList();
            if (dateProperties.Count == 0) continue;
            var titleProperty = database.Properties.FirstOrDefault(property => property.Type == WikiDatabasePropertyTypes.Title);
            var doneProperty = database.Properties.FirstOrDefault(property => property.Type == WikiDatabasePropertyTypes.Checkbox);
            foreach (var row in database.Rows.Where(row => row.TrashedAt == null))
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                if (!dateProperties.Any(property => WikiPropertyValues.GetDate(values, property.Id) is { } value && Local(value) == date)) continue;
                var title = titleProperty is null ? null : WikiPropertyValues.GetText(values, titleProperty.Id);
                var done = doneProperty is not null && WikiPropertyValues.GetCheckbox(values, doneProperty.Id);
                scheduled.Add(new DailyNoteItem(database.Id, true, Title(title), Title(database.Title), RowId: row.Id, Done: done));
            }
        }

        var events = await EventsAsync(date, username, zone, cancellationToken);

        var month = new DateOnly(date.Year, date.Month, 1);
        var daysWithNotes = notePages
            .Where(page => page.SystemKey!.EndsWith(":" + username.Trim().ToLowerInvariant(), StringComparison.Ordinal) || string.Equals(page.CreatedBy, username, StringComparison.OrdinalIgnoreCase))
            .Select(page => DailyNotes.PeriodFromSystemKey(page.SystemKey))
            .Where(period => period is { Period: DailyNotePeriods.Day } && period.Value.Start.Year == month.Year && period.Value.Start.Month == month.Month)
            .Select(period => period!.Value.Start)
            .Distinct().Order().ToList();

        return new DailyNoteContext(date, created, edited,
            scheduled.OrderBy(item => item.Done).ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase).Take(MaxPerList * 2).ToList(),
            events, daysWithNotes);
    }

    private async Task<IReadOnlyList<DailyNoteEvent>> EventsAsync(DateOnly date, string username, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var dayStart = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(date.ToDateTime(TimeOnly.MinValue)));
        var dayEnd = dayStart.AddDays(1);
        var events = new List<DailyNoteEvent>();

        var types = await db.BookingTypes.AsNoTracking()
            .Where(type => type.OwnerUsername != null)
            .OrderBy(type => type.Id)
            .Select(type => new { type.Id, type.Title, type.OwnerUsername })
            .ToListAsync(cancellationToken);
        var mine = types.Where(type => string.Equals(type.OwnerUsername, username, StringComparison.OrdinalIgnoreCase)).ToDictionary(type => type.Id, type => type.Title);
        if (mine.Count > 0)
        {
            var ids = mine.Keys.ToList();
            var bookings = await db.Bookings.AsNoTracking()
                .Where(booking => ids.Contains(booking.BookingTypeId) && booking.Status == BookingStatuses.Confirmed && booking.CancelledAt == null)
                .OrderBy(booking => booking.Id)
                .ToListAsync(cancellationToken);
            events.AddRange(bookings
                .Where(booking => booking.StartsAt < dayEnd && booking.EndsAt > dayStart)
                .Select(booking => new DailyNoteEvent(booking.StartsAt, booking.EndsAt, $"{mine[booking.BookingTypeId]}: {booking.AttendeeName}", "Booking")));
        }

        // Calendars synced in this person's name (Bookings settings); a shared feed with no owner
        // is not theirs to show.
        var feeds = await db.BookingCalendarFeeds.AsNoTracking()
            .Where(feed => feed.OwnerUsername != null)
            .OrderBy(feed => feed.Id)
            .ToListAsync(cancellationToken);
        foreach (var feed in feeds.Where(feed => string.Equals(feed.OwnerUsername, username, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var busy in BookingCalendarIcs.FromJson(feed.BusyJson))
            {
                if (busy.D is { } from)
                {
                    var until = busy.U ?? from.AddDays(1);
                    if (from <= date && date < until) events.Add(new DailyNoteEvent(null, null, "Busy", feed.Name, AllDay: true));
                }
                else if (busy is { S: { } start, E: { } end } && start < dayEnd && end > dayStart)
                {
                    events.Add(new DailyNoteEvent(start, end, "Busy", feed.Name));
                }
            }
        }

        return events.OrderBy(item => !item.AllDay).ThenBy(item => item.Start).ToList();
    }

    private static string Title(string? title) => string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim();
}
