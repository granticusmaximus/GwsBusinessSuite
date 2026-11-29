using FluentAssertions;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// Civic Watch's Events desk (28-11-26): every local event in Perry, Warner Robins, Kathleen and Macon,
// read from each source's published format, given a kind, kept, and shown by day, range or kind.
// Samples are trimmed from the live feeds of 28-11-26.
public sealed class LocalEventsTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo Eastern = LocalEventDates.Eastern;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private IDbContextFactory<ApplicationDbContext> _factory = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new Factory(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    // ── Feeds ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParseCalendar_ShouldReadPerrysFeed_WhoseDescriptionsRunOverUnfoldedLines()
    {
        // Perry's export breaks descriptions over plain lines, one of which looks like a property.
        const string ics = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nDTEND:20261205T170000Z\r\nUID:6b0ba0473f6f3\r\n" +
            "SUMMARY:Perry Christmas Parade\r\nDESCRIPTION:\r\n\r\nThe magic of the movies returns to Historic Downtown Perry\\, for the parade!\r\n" +
            "\r\nNOTE: Attendees should avoid parking in private areas.\r\nDTSTART:20261205T150000Z\r\nEND:VEVENT\r\n" +
            "BEGIN:VEVENT\r\nSUMMARY:City Council Meeting\r\nDTSTART:20261201T230000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

        var events = LocalEventFeeds.ParseCalendar(ics, Eastern);

        events.Should().HaveCount(2);
        var parade = events[0];
        parade.Title.Should().Be("Perry Christmas Parade");
        parade.Start.Should().Be(new DateTimeOffset(2026, 12, 5, 15, 0, 0, TimeSpan.Zero), "10:00 in Perry");
        parade.End.Should().Be(new DateTimeOffset(2026, 12, 5, 17, 0, 0, TimeSpan.Zero));
        parade.AllDay.Should().BeFalse();
        parade.Summary.Should().StartWith("The magic of the movies returns to Historic Downtown Perry, for the parade!");
    }

    [Fact]
    public void ParseCalendar_ShouldReadTheMuseumsFeed_WithAllDayDatesFoldedLinesAndCategories()
    {
        const string ics = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:313@museumofaviation.org\r\nDTSTART;VALUE=DATE:20261006\r\nDTEND;VALUE=DATE:20270316\r\n" +
            "URL:https://museumofaviation.org/moaevents/asaa-art-exhibition-2026/\r\nSUMMARY:ASAA 2026 International\r\n  Aerospace Art Exhibition\r\n" +
            "CATEGORIES:Special Education Event\r\nATTACH;FMTTYPE=image/jpeg:https://museumofaviation.org/a.png\r\nEND:VEVENT\r\n" +
            "BEGIN:VEVENT\r\nSUMMARY:Called off\r\nSTATUS:CANCELLED\r\nDTSTART;TZID=America/New_York:20261212T110000\r\nEND:VEVENT\r\n" +
            "BEGIN:VEVENT\r\nSUMMARY:Wright Brothers Day\r\nDTSTART;TZID=America/New_York:20261212T110000\r\nEND:VEVENT\r\nEND:VCALENDAR";

        var events = LocalEventFeeds.ParseCalendar(ics, Eastern);

        events.Select(e => e.Title).Should().Equal(["ASAA 2026 International Aerospace Art Exhibition", "Wright Brothers Day"], "a cancelled event isn't listed");
        var exhibit = events[0];
        exhibit.AllDay.Should().BeTrue();
        exhibit.Start.Should().Be(new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.FromHours(-4)), "midnight in Warner Robins (summer time)");
        exhibit.Url.Should().Be("https://museumofaviation.org/moaevents/asaa-art-exhibition-2026/");
        exhibit.Categories.Should().Equal("Special Education Event");
        exhibit.ImageUrl.Should().Be("https://museumofaviation.org/a.png");
        events[1].Start.Should().Be(new DateTimeOffset(2026, 12, 12, 11, 0, 0, TimeSpan.FromHours(-5)), "a TZID time is that zone's clock");
    }

    [Fact]
    public void ParseEventsCalendarApi_ShouldReadMercersEvents_WithVenueCategoriesAndOnlineSessions()
    {
        const string json = """
            {"events":[
              {"id":33331,"url":"https:\/\/events.mercer.edu\/event\/bears-vs-georgia-southern-east\/","title":"Bears vs. Georgia Southern &#8212; East",
               "excerpt":"","utc_start_date":"2026-11-29 19:00:00","utc_end_date":"2026-11-29 21:00:00","all_day":false,
               "image":{"url":"https:\/\/events.mercer.edu\/p.jpg"},
               "venue":{"venue":"Hawkins Arena","address":"1501 Mercer University Dr","city":"Macon","geo_lat":"32.8302","geo_lng":"-83.6505"},
               "categories":[{"name":"Athletics"}]},
              {"id":2,"url":"https:\/\/events.mercer.edu\/event\/info\/","title":"Ph.D. Information Session","utc_start_date":"2026-12-01 21:00:00",
               "utc_end_date":"2026-12-01 22:00:00","all_day":false,"image":false,"venue":{"venue":"ZOOM"},"categories":[{"name":"Admissions - Graduate\/Professional"}]},
              {"id":3,"title":"","utc_start_date":"2026-12-01 21:00:00"}
            ]}
            """;

        var events = LocalEventFeeds.ParseEventsCalendarApi(json);

        events.Should().HaveCount(2, "an entry without a title is skipped");
        var game = events[0];
        game.Title.Should().Be("Bears vs. Georgia Southern — East");
        game.Start.Should().Be(new DateTimeOffset(2026, 11, 29, 19, 0, 0, TimeSpan.Zero));
        game.Location.Should().Be("Hawkins Arena, 1501 Mercer University Dr");
        game.City.Should().Be("Macon");
        game.Latitude.Should().BeApproximately(32.8302, 0.0001);
        game.Categories.Should().Equal("Athletics");
        game.ImageUrl.Should().Be("https://events.mercer.edu/p.jpg");
        game.Online.Should().BeFalse();
        events[1].Online.Should().BeTrue("a Zoom session isn't something to go to");
    }

    [Fact]
    public void ParseSquarespaceEventList_ShouldReadPerrysSpecialEventsPage_WithTheExactTimesFromItsCalendarLinks()
    {
        // Its robots.txt keeps crawlers off ?format=json, so the page is read.
        const string html = """
            <article class="eventlist-event eventlist-event--upcoming eventlist-event--multiday"><div class="eventlist-column-info">
              <h1 class="eventlist-title"><a href="/events-calendar/perry-buzzard-drop" class="eventlist-title-link">Perry Buzzard Drop</a></h1>
              <ul class="eventlist-meta event-meta"><li class="eventlist-meta-item eventlist-meta-date event-meta-item">
                <time class="event-date" datetime="2026-12-31">Thu, Dec 31, 2026</time></li>
                <li class="eventlist-meta-item eventlist-meta-address event-meta-item"> Historic Downtown Perry <a href="http://maps.google.com?q=808 Carroll Street" class="eventlist-meta-address-maplink" target="_blank">(map)</a> </li>
                <li class="eventlist-meta-item eventlist-meta-export event-meta-item">
                <a href="http://www.google.com/calendar/event?action=TEMPLATE&text=Perry%20Buzzard%20Drop&dates=20270101T010000Z/20270101T050000Z" class="eventlist-meta-export-google">Google Calendar</a></li></ul>
              <div class="eventlist-excerpt"><p>Ring in the New Year, <strong>Perry</strong>-style!</p></div></div></article>
            <article class="eventlist-event eventlist-event--upcoming"><div>
              <h1 class="eventlist-title"><a href="/events-calendar/main-street-mash-up" class="eventlist-title-link">Main Street Mash-Up</a></h1>
              <time class="event-date" datetime="2027-05-14">Friday, May 14, 2027</time></div></article>
            <article class="eventlist-event eventlist-event--past"><div>
              <h1 class="eventlist-title"><a href="/events-calendar/old" class="eventlist-title-link">Last year's parade</a></h1>
              <time class="event-date" datetime="2025-12-06">Saturday</time></div></article>
            """;

        var events = LocalEventFeeds.ParseSquarespaceEventList(html, new Uri("https://www.perrygaspecialevents.com/events-calendar"), Eastern);

        events.Select(e => e.Title).Should().Equal(["Perry Buzzard Drop", "Main Street Mash-Up"], "a past event isn't listed");
        var drop = events[0];
        drop.Start.Should().Be(new DateTimeOffset(2027, 1, 1, 1, 0, 0, TimeSpan.Zero), "20:00 on New Year's Eve in Perry");
        drop.End.Should().Be(new DateTimeOffset(2027, 1, 1, 5, 0, 0, TimeSpan.Zero));
        drop.AllDay.Should().BeFalse();
        drop.Url.Should().Be("https://www.perrygaspecialevents.com/events-calendar/perry-buzzard-drop");
        drop.Location.Should().Be("Historic Downtown Perry");
        drop.Summary.Should().Be("Ring in the New Year, Perry-style!");
        events[1].AllDay.Should().BeTrue("without a calendar link, the page's own date, all day");
        LocalEventDates.LocalDate(events[1].Start, Eastern).Should().Be(new DateOnly(2027, 5, 14));
    }

    [Fact]
    public void ParseModernEventsCalendarList_ShouldReadTheGrandsShows_MovingIntoNextYearInOrder()
    {
        static string Article(int day, string month, string href, string title) =>
            $"""<article class="mec-event-article mec-clear"><div class="mec-event-date"><div class="event-d mec-color">{day:00}</div><div class="event-f">{month}</div></div><h4 class="mec-event-title"><a class="mec-color-hover" href="{href}">{title}</a></h4><div class="mec-event-detail">Piedmont Grand Opera House | 651 Mulberry Street, Macon, GA</div></article>""";
        var html = Article(18, "December", "https://www.thegrandmacon.com/all-events/elf/", "Elf")
            + Article(4, "January", "//www.thegrandmacon.com/all-events/the-wiz/", "Broadway: The Wiz")
            + Article(14, "February", "https://www.thegrandmacon.com/all-events/frog/", "Disney&#8217;s Princess and the Frog");

        var events = LocalEventFeeds.ParseModernEventsCalendarList(html, new Uri("https://www.thegrandmacon.com/all-events/"),
            new DateOnly(2026, 11, 28), Eastern, "The Grand Opera House, Macon");

        events.Select(e => (e.Title, LocalEventDates.LocalDate(e.Start, Eastern))).Should().Equal(
            ("Elf", new DateOnly(2026, 12, 18)), ("Broadway: The Wiz", new DateOnly(2027, 1, 4)), ("Disney’s Princess and the Frog", new DateOnly(2027, 2, 14)));
        events[1].Url.Should().Be("https://www.thegrandmacon.com/all-events/the-wiz/");
        events[0].AllDay.Should().BeTrue();
        events[0].Location.Should().Be("Piedmont Grand Opera House | 651 Mulberry Street, Macon, GA");
    }

    [Fact]
    public void Parsers_ShouldReturnNothing_ForEmptyOrBrokenInput()
    {
        LocalEventFeeds.ParseCalendar("<html>not a calendar</html>", Eastern).Should().BeEmpty();
        LocalEventFeeds.ParseEventsCalendarApi("{not json").Should().BeEmpty();
        LocalEventFeeds.ParseSquarespaceEventList("", new Uri("https://example.com/"), Eastern).Should().BeEmpty();
        LocalEventFeeds.ParseModernEventsCalendarList("", new Uri("https://example.com/"), new DateOnly(2026, 11, 28), Eastern, "x").Should().BeEmpty();
    }

    // ── Kinds and sources ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("City Council Work Session", LocalEventKinds.Meetings)]
    [InlineData("Main Street Advisory Board", LocalEventKinds.Meetings)]
    [InlineData("Macon Mayhem vs. Peoria Rivermen", LocalEventKinds.Sports)]
    [InlineData("Perry Christmas Parade", LocalEventKinds.Holiday)]
    [InlineData("Perry Bites & Beats Festival", LocalEventKinds.Festivals)]
    [InlineData("Nutcracker of Middle Georgia", LocalEventKinds.Arts)]
    [InlineData("Christmas with John Berry 2026", LocalEventKinds.Holiday)]
    [InlineData("Stop the Scam Class", LocalEventKinds.Learning)]
    [InlineData("Downtown Farmers Market", LocalEventKinds.Food)]
    [InlineData("Business After Hours", LocalEventKinds.Business)]
    [InlineData("Spring Job Fair", LocalEventKinds.Business)]
    [InlineData("Planning Commission", LocalEventKinds.Meetings)]
    [InlineData("Downtown Development Authority", LocalEventKinds.Meetings)]
    [InlineData("Main Street Promotions Committee", LocalEventKinds.Meetings)]
    [InlineData("8:00 am - Youth Leadership Robins Region Class", LocalEventKinds.Learning)]
    [InlineData("MACON MACABRE WALKING TOUR", LocalEventKinds.Outdoors)]
    [InlineData("LIGHTS & S'MORE BITES", LocalEventKinds.Holiday)]
    [InlineData("THIRSTY THURSDAYS", LocalEventKinds.Food)]
    [InlineData("Something Unusual", LocalEventKinds.Other)]
    public void Classify_ShouldReadTheTitle(string title, string expected) =>
        LocalEventKinds.Classify(title).Should().Be(expected);

    [Fact]
    public void Classify_ShouldTrustTheSourcesCategoryFirst()
    {
        LocalEventKinds.Classify("Bears vs. Furman", ["Athletics"]).Should().Be(LocalEventKinds.Sports);
        LocalEventKinds.Classify("Wright Brothers Day", ["Special Education Event"]).Should().Be(LocalEventKinds.Learning);
    }

    [Fact]
    public void ToEvent_ShouldKeepWhatThePublicCanGoTo_AndPlaceItInATown()
    {
        var mercer = LocalEventSources.Feeds.Single(source => source.Name == "Mercer University");
        var centreplex = LocalEventSources.Feeds.Single(source => source.Name == "Macon Centreplex");
        var start = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        FeedEvent Feed(string title, IReadOnlyList<string> categories, string? city = "Macon", bool online = false) =>
            new(title, start, null, false, "Hawkins Arena", "https://example.com/e", string.Empty, categories, city, Online: online);

        LocalEventSources.ToEvent(mercer, Feed("Bears vs. Furman", ["Athletics"]))!.Kind.Should().Be(LocalEventKinds.Sports);
        LocalEventSources.ToEvent(mercer, Feed("World AIDS Day", ["Faculty & Staff", "Public", "Student"]))!.City.Should().Be(CivicPlaces.Macon);
        LocalEventSources.ToEvent(mercer, Feed("Program info session", ["Admissions - Graduate/Professional"])).Should().BeNull("not a public event");
        LocalEventSources.ToEvent(mercer, Feed("Staff lunch", ["Faculty & Staff"])).Should().BeNull();
        LocalEventSources.ToEvent(mercer, Feed("Atlanta lecture", ["Public"], city: "Atlanta")).Should().BeNull("another campus");
        LocalEventSources.ToEvent(mercer, Feed("Bears watch party", ["Athletics"], online: true)).Should().BeNull("online only");
        LocalEventSources.ToEvent(centreplex, Feed("CANCELED – Heavy Hitters of Comedy", [])).Should().BeNull();
        LocalEventSources.ToEvent(centreplex, Feed("Allman Betts Family Revival", [], city: null))!.Kind.Should().Be(LocalEventKinds.Music,
            "the venue's usual kind beats a loose word like \"family\"");
        LocalEventSources.ToEvent(centreplex, Feed("Macon Mayhem vs. Knoxville Ice Bears", []))!.Kind.Should().Be(LocalEventKinds.Sports);
    }

    [Fact]
    public void WithKind_ShouldCallTheChambersUnclearEventsBusiness()
    {
        var start = new DateTimeOffset(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);
        LocalEventSources.WithKind(new CivicEvent("8:00 am - Robins Circle Legislative Breakfast", "https://x/1", start, null, "", LocalEventSources.ChamberName, null))
            .Kind.Should().Be(LocalEventKinds.Business);
        LocalEventSources.WithKind(new CivicEvent("Candy Cane Classic", "https://x/2", start, null, "", LocalEventSources.VisitMaconName, null))
            .Kind.Should().Be(LocalEventKinds.Holiday);
    }

    // ── What the desk shows ────────────────────────────────────────────────────────────────

    [Fact]
    public void Query_ShouldShowAnEventOnEveryDayItRuns_AndLeaveMeetingsOutUnlessAsked()
    {
        var exhibit = Event("Art exhibit", new DateOnly(2026, 10, 6), allDayUntil: new DateOnly(2027, 3, 16));
        var parade = Event("Christmas Parade", new DateOnly(2026, 12, 5), city: CivicPlaces.Perry, kind: LocalEventKinds.Holiday);
        var council = Event("City Council Meeting", new DateOnly(2026, 12, 5), kind: LocalEventKinds.Meetings);
        var day = new LocalEventQuery(new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5));

        day.Matches(exhibit, Eastern).Should().BeTrue("the exhibit runs from October to March");
        day.Matches(parade, Eastern).Should().BeTrue();
        day.Matches(council, Eastern).Should().BeFalse("meetings are their own kind, left out of All events");
        (day with { IncludeMeetings = true }).Matches(council, Eastern).Should().BeTrue();
        (day with { Kind = LocalEventKinds.Meetings }).Matches(council, Eastern).Should().BeTrue();
        new LocalEventQuery(new DateOnly(2027, 3, 16), new DateOnly(2027, 3, 20)).Matches(exhibit, Eastern).Should().BeFalse(
            "an all-day end is the morning after the last day (15-03)");
        (day with { Town = CivicPlaces.Macon }).Matches(parade, Eastern).Should().BeFalse();
        (day with { Text = "christmas perry" }).Matches(parade, Eastern).Should().BeTrue("every word, in any field");
        (day with { Text = "christmas macon" }).Matches(parade, Eastern).Should().BeFalse();
    }

    [Fact]
    public void Browse_ShouldTurnEachChoiceIntoDays_AndKeepItInTheAddress()
    {
        var today = new DateOnly(2026, 11, 25);   // a Wednesday
        LocalEventsBrowse.Window(new LocalEventsBrowseState(), today).Should().Be((today, today.AddDays(30)));
        LocalEventsBrowse.Window(new LocalEventsBrowseState(LocalEventsBrowse.Today), today).Should().Be((today, today));
        LocalEventsBrowse.Window(new LocalEventsBrowseState(LocalEventsBrowse.Weekend), today).Should().Be((new DateOnly(2026, 11, 28), new DateOnly(2026, 11, 29)));
        LocalEventsBrowse.Window(new LocalEventsBrowseState(LocalEventsBrowse.Weekend), new DateOnly(2026, 11, 29)).Should().Be((new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 29)), "on Sunday, the rest of today");
        LocalEventsBrowse.Window(new LocalEventsBrowseState(LocalEventsBrowse.Day, Day: new DateOnly(2026, 12, 5)), today).Should().Be((new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5)));
        LocalEventsBrowse.Window(new LocalEventsBrowseState(LocalEventsBrowse.Range, From: new DateOnly(2026, 12, 20), To: new DateOnly(2026, 12, 1)), today)
            .Should().Be((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 20)), "a backwards range is turned round");
        LocalEventsBrowse.Window(new LocalEventsBrowseState(LocalEventsBrowse.Range, From: today, To: today.AddYears(3)), today).To.Should().Be(today.AddDays(LocalEventsBrowse.MaxRangeDays));

        var state = new LocalEventsBrowseState(LocalEventsBrowse.Range, From: new DateOnly(2026, 12, 1), To: new DateOnly(2026, 12, 7),
            Kind: LocalEventKinds.Music, Town: "Warner Robins", Text: "jazz & blues");
        var url = LocalEventsBrowse.Url(state);
        url.Should().Be("admin/government-intelligence?desk=events&when=range&from=2026-12-01&to=2026-12-07&type=music&town=Warner%20Robins&q=jazz%20%26%20blues");
        var query = System.Web.HttpUtility.ParseQueryString(new Uri("https://x/" + url).Query);
        LocalEventsBrowse.Parse(name => query[name]).Should().Be(state);
        LocalEventsBrowse.Url(new LocalEventsBrowseState()).Should().Be("admin/government-intelligence?desk=events");
        LocalEventsBrowse.Parse(name => name == "type" ? "nonsense" : name == "when" ? "never" : null).Should().Be(new LocalEventsBrowseState());
        LocalEventsBrowse.Heading(new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5)).Should().Be("Today, 05-12-26");
        LocalEventsBrowse.Heading(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 5)).Should().Be("Monday 07-12-26");
    }

    // ── Kept events ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Store_ShouldUpdateEvents_DropFutureOnesNoLongerListed_AndKeepThePast()
    {
        var store = new LocalEventStore(_factory);
        var service = new LocalEventsService(_factory);
        var now = new DateTimeOffset(2026, 11, 28, 17, 0, 0, TimeSpan.Zero);
        var past = Event("Turkey Trot", new DateOnly(2026, 11, 26), city: CivicPlaces.Kathleen, kind: LocalEventKinds.Sports);
        var parade = Event("Christmas Parade", new DateOnly(2026, 12, 5), city: CivicPlaces.Perry, kind: LocalEventKinds.Holiday);
        var concert = Event("Vinyl Revival", new DateOnly(2026, 12, 12), city: CivicPlaces.Perry, kind: LocalEventKinds.Music);

        (await store.SaveAsync("City of Perry", [past, parade, concert], complete: true, now, default)).Should().Be(3);
        (await store.SaveAsync("City of Perry", [past, parade with { Location = "Downtown" }], complete: true, now, default)).Should().Be(2,
            "the concert was taken off the calendar");
        await store.SaveAsync("Visit Macon", [parade with { Source = "Visit Macon" }], complete: true, now, default);

        var found = await service.FindAsync(new LocalEventQuery(new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 31)));
        found.Select(e => e.Title).Should().Equal(["Turkey Trot", "Christmas Parade"], "a past event stays; a future one no longer listed goes; two sources' parade shows once");
        found[1].Location.Should().Be("Downtown");
        found[1].Source.Should().Be("City of Perry", "the town's own listing beats a round-up");

        (await store.SaveAsync("City of Perry", [], complete: false, now, default)).Should().Be(0);
        (await service.FindAsync(new LocalEventQuery(new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5)))).Should().ContainSingle(
            "a source that couldn't be read leaves its events alone");

        (await store.PruneAsync(now.AddDays(120), default)).Should().BeGreaterThan(0);
        (await service.FindAsync(new LocalEventQuery(new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 31)))).Should().BeEmpty("90 days past its end, an event is forgotten");
    }

    [Fact]
    public async Task Sources_ShouldListEveryCalendar_WithItsUpcomingCount()
    {
        var store = new LocalEventStore(_factory);
        await store.SaveAsync("Museum of Aviation", [Event("Wright Brothers Day", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)), city: CivicPlaces.WarnerRobins)],
            complete: true, DateTimeOffset.UtcNow, default);

        var sources = await new LocalEventsService(_factory).SourcesAsync();

        sources.Select(s => s.Name).Should().BeEquivalentTo(LocalEventSources.All.Select(s => s.Name));
        sources.Single(s => s.Name == "Museum of Aviation").Upcoming.Should().Be(1);
        sources.Single(s => s.Name == "Visit Macon").LastSeenAt.Should().BeNull();
    }

    private static CivicEvent Event(string title, DateOnly day, string city = CivicPlaces.Macon, string kind = LocalEventKinds.Arts, DateOnly? allDayUntil = null)
    {
        var start = allDayUntil is null
            ? new DateTimeOffset(day.ToDateTime(new TimeOnly(19, 0)), Eastern.GetUtcOffset(day.ToDateTime(new TimeOnly(19, 0))))
            : LocalEventDates.StartOfDay(day, Eastern);
        DateTimeOffset? end = allDayUntil is { } until ? LocalEventDates.StartOfDay(until, Eastern) : null;
        return new CivicEvent(title, $"https://example.com/{LocalEventText.Normalize(title)}", start, end, string.Empty, "Test", null, city,
            Kind: kind, AllDay: allDayUntil is not null);
    }

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
    }
}
