using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// F-579..F-585, F-617..F-621 (03-12-26): week and month notes, tasks and pages made from a day's
// note, and the day's panel (scheduled work, events, what changed, the notes calendar).
public sealed class DailyNoteContextServiceTests
{
    private static readonly DateOnly Day = new(2026, 12, 3);

    [Fact]
    public void PeriodKeys_ShouldRoundTripDaysWeeksAndMonths()
    {
        DailyNotes.SystemKeyFor(DailyNotePeriods.Week, Day).Should().Be("weekly:2026-W49");
        DailyNotes.SystemKeyFor(DailyNotePeriods.Month, Day).Should().Be("monthly:2026-12");
        DailyNotes.TitleFor(DailyNotePeriods.Week, Day).Should().Be("2026-W49 (30-11-26 to 06-12-26)");
        DailyNotes.PeriodFromSystemKey("weekly:2026-W49:grant").Should().Be((DailyNotePeriods.Week, new DateOnly(2026, 11, 30)));
        DailyNotes.PeriodFromSystemKey("monthly:2026-12:grant").Should().Be((DailyNotePeriods.Month, new DateOnly(2026, 12, 1)));
        DailyNotes.PeriodFromSystemKey("daily:2026-12-03:grant").Should().Be((DailyNotePeriods.Day, Day));
        DailyNotes.PeriodFromSystemKey("quick-notes:grant").Should().BeNull();
        DailyNotes.DateFromChip("datemention:2026-12-03", TimeZoneInfo.Utc).Should().Be(Day);
        DailyNotes.DateFromChip("datemention:2026-12-03T23:30:00Z", TimeZoneInfo.Utc).Should().Be(Day);
        DailyNotes.DateFromChip("https://example.com", TimeZoneInfo.Utc).Should().BeNull();
    }

    [Fact]
    public async Task WeekAndMonthNotes_ShouldBeOnePerPersonAndPeriod()
    {
        var (db, notes, _) = await CreateAsync();

        var week = await notes.OpenOrCreatePeriodAsync(DailyNotePeriods.Week, Day, "grant");
        var sameWeek = await notes.OpenOrCreatePeriodAsync(DailyNotePeriods.Week, Day.AddDays(2), "grant");
        var month = await notes.OpenOrCreatePeriodAsync(DailyNotePeriods.Month, Day, "grant");
        var annWeek = await notes.OpenOrCreatePeriodAsync(DailyNotePeriods.Week, Day, "ann");

        sameWeek.Id.Should().Be(week.Id);
        week.SystemKey.Should().Be("weekly:2026-W49:grant");
        month.SystemKey.Should().Be("monthly:2026-12:grant");
        annWeek.Id.Should().NotBe(week.Id);
        var folder = await db.WikiPages.SingleAsync(page => page.SystemKey == "daily-notes:grant");
        week.ParentWikiPageId.Should().Be(folder.Id);
        await notes.Invoking(service => service.OpenOrCreatePeriodAsync("year", Day, "grant")).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task AddTaskAndLinkedPage_ShouldCarryTheDaysDate()
    {
        var (db, notes, context) = await CreateAsync();

        var page = await notes.AddTaskAsync(Day, "Send the invoice", "grant");
        var linked = await notes.CreateLinkedPageAsync(Day, "Meeting notes", "grant");

        var task = WikiBlockJson.ParseBlocks(page.BlocksJson).Single(block => block.Type == WikiBlockTypes.ToDo);
        task.RichText.Should().Contain(span => span.Link == "datemention:2026-12-03");
        task.PlainText.Should().StartWith("Send the invoice");
        linked.ParentWikiPageId.Should().Be(page.Id);
        WikiBlockJson.ParseBlocks(linked.BlocksJson)[0].RichText.Should().Contain(span => span.Link == "datemention:2026-12-03");

        var day = await context.GetContextAsync(Day, "grant", TimeZoneInfo.Utc);
        day.Scheduled.Should().ContainSingle(item => item.BlockId == task.Id && item.Title == "Send the invoice 03-12-26");
        day.DaysWithNotes.Should().Equal(Day);
        (await db.WikiPages.CountAsync(item => item.SystemKey == "daily:2026-12-03:grant")).Should().Be(1);
    }

    [Fact]
    public async Task Context_ShouldListOnlyWhatThePersonCanOpen_AndOnlyTheirOwnEvents()
    {
        var (db, notes, context) = await CreateAsync();
        var wiki = new WikiService(db);
        var dated = new WikiRichTextSpan("03-12-26", Link: "datemention:2026-12-03");
        WikiBlock ToDo(string text) => new(Guid.NewGuid(), WikiBlockTypes.ToDo, 0, [new WikiRichTextSpan(text + " "), dated], new Dictionary<string, string>());

        var mine = await wiki.SavePageAsync(new WikiPageEditorModel { Title = "Mine", BlocksJson = WikiBlockJson.Serialize([ToDo("My dated task")]) }, "grant");
        await wiki.SavePageAsync(new WikiPageEditorModel { Title = "Ann's", BlocksJson = WikiBlockJson.Serialize([ToDo("Ann's secret task")]) }, "ann");
        await notes.OpenOrCreateAsync(Day.AddDays(-1), "grant");
        await notes.OpenOrCreateAsync(Day.AddDays(-2), "ann");
        foreach (var page in await db.WikiPages.ToListAsync())
        {
            page.CreatedAt = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
            page.UpdatedAt = null;
        }

        // A database row dated this day, in grant's database and in ann's.
        foreach (var owner in new[] { "grant", "ann" })
        {
            var database = new WikiDatabase { Title = owner + " tasks", CreatedBy = owner };
            var title = new WikiDatabaseProperty { WikiDatabaseId = database.Id, Name = "Name", Type = WikiDatabasePropertyTypes.Title };
            var due = new WikiDatabaseProperty { WikiDatabaseId = database.Id, Name = "Due", Type = WikiDatabasePropertyTypes.Date, SortOrder = 1 };
            var values = new JsonObject();
            WikiPropertyValues.SetText(values, title.Id, owner + " row");
            WikiPropertyValues.SetDate(values, due.Id, new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.Zero));
            db.WikiDatabases.Add(database);
            db.WikiDatabaseProperties.AddRange(title, due);
            db.WikiDatabaseRows.Add(new WikiDatabaseRow { WikiDatabaseId = database.Id, PropertyValuesJson = WikiPropertyValues.Serialize(values), CreatedBy = owner });
        }

        // Bookings and synced busy times: grant's own, and ann's.
        foreach (var owner in new[] { "grant", "ann" })
        {
            var type = new BookingType { Title = owner + " intro call", Slug = owner + "-intro", OwnerUsername = owner };
            db.BookingTypes.Add(type);
            db.Bookings.Add(new Booking
            {
                BookingTypeId = type.Id, AttendeeName = "Sam", AttendeeEmail = "sam@example.com", ManageTokenHash = owner,
                StartsAt = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero), EndsAt = new DateTimeOffset(2026, 12, 3, 10, 30, 0, TimeSpan.Zero)
            });
            db.BookingCalendarFeeds.Add(new BookingCalendarFeed
            {
                Name = owner + " calendar", UrlProtected = "x", OwnerUsername = owner,
                BusyJson = BookingCalendarIcs.ToJson([new BookingCalendarIcs.BusyEntry(S: new DateTimeOffset(2026, 12, 3, 13, 0, 0, TimeSpan.Zero), E: new DateTimeOffset(2026, 12, 3, 14, 0, 0, TimeSpan.Zero))])
            });
        }
        await db.SaveChangesAsync();

        var day = await context.GetContextAsync(Day, "grant", TimeZoneInfo.Utc);

        day.Scheduled.Select(item => item.Title).Should().BeEquivalentTo(["My dated task 03-12-26", "grant row"]);
        day.Created.Select(item => item.Id).Should().Equal(mine.Id);
        day.Events.Select(item => item.Title).Should().BeEquivalentTo(["grant intro call: Sam", "Busy"]);
        day.Events.Should().OnlyContain(item => !item.Source.StartsWith("ann", StringComparison.Ordinal));
        day.DaysWithNotes.Should().Equal(Day.AddDays(-1));

        (await context.GetContextAsync(Day, "  ", TimeZoneInfo.Utc)).Scheduled.Should().BeEmpty();
    }

    private static async Task<(ApplicationDbContext Db, DailyNoteService Notes, DailyNoteContextService Context)> CreateAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        // Sentinel owners are known people (SentinelOwners.ResolverAsync).
        db.AppUsers.AddRange(
            new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "ann", Role = AppRoles.Author, IsActive = true });
        await db.SaveChangesAsync();
        return (db, new DailyNoteService(db, new WikiService(db), TimeProvider.System), new DailyNoteContextService(db, new SentinelAccessService(db)));
    }
}
