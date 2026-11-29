using System.Collections.Concurrent;
using System.Globalization;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.WebCrawl;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The Civic Watch Events desk's sources (28-11-26; .claude/plans/civic-local-events-2026-11-28.md).
// Every one was checked live: public, no key, and its robots.txt allows reading it. Each is read once
// an hour in the format it publishes, under an honest name; a robots.txt refusal skips it and a
// 403/405 pauses its site for a day (RefusedHostPauseHandler). Two more (the Robins Region Chamber and
// Visit Macon) render in the browser only and stay with LocalEventsScraperService's Playwright reads.
public enum LocalEventFeedFormat { Calendar, EventsCalendarApi, Squarespace, ModernEventsCalendarList }

public sealed record LocalEventFeedSource(
    string Name,
    string Town,
    string FeedUrl,
    string PageUrl,
    LocalEventFeedFormat Format,
    string Venue = "",
    string DefaultKind = LocalEventKinds.Other,
    // Only what the public can go to (Mercer: its games and Public events, not admissions sessions).
    bool PublicOnly = false);

public static class LocalEventSources
{
    public const string ChamberName = "Robins Region Chamber of Commerce";
    public const string VisitMaconName = "Visit Macon";

    public static readonly IReadOnlyList<LocalEventFeedSource> Feeds =
    [
        new("City of Perry", CivicPlaces.Perry, "https://www.perry-ga.gov/calendar-all-events/ical",
            "https://www.perry-ga.gov/calendar-all-events", LocalEventFeedFormat.Calendar),
        // Its robots.txt keeps crawlers off ?format=json and ?format=ical, so the events page is read.
        new("Perry special events", CivicPlaces.Perry, "https://www.perrygaspecialevents.com/events-calendar",
            "https://www.perrygaspecialevents.com/events-calendar", LocalEventFeedFormat.Squarespace, "Historic Downtown Perry", LocalEventKinds.Festivals),
        new("Museum of Aviation", CivicPlaces.WarnerRobins, "https://museumofaviation.org/events.ics",
            "https://museumofaviation.org/events/upcoming-events/", LocalEventFeedFormat.Calendar, "Museum of Aviation, Warner Robins", LocalEventKinds.Community),
        new("Mercer University", CivicPlaces.Macon, "https://events.mercer.edu/wp-json/tribe/events/v1/events",
            "https://events.mercer.edu/", LocalEventFeedFormat.EventsCalendarApi, "Mercer University, Macon", PublicOnly: true),
        // The Macon Centreplex: the Coliseum, City Auditorium and Atrium Health Amphitheater.
        new("Macon Centreplex", CivicPlaces.Macon, "https://www.maconcentreplex.org/wp-json/tribe/events/v1/events",
            "https://www.maconcentreplex.org/events/", LocalEventFeedFormat.EventsCalendarApi, "Macon Centreplex", LocalEventKinds.Music),
        new("The Grand Opera House", CivicPlaces.Macon, "https://www.thegrandmacon.com/all-events/",
            "https://www.thegrandmacon.com/all-events/", LocalEventFeedFormat.ModernEventsCalendarList, "The Grand Opera House, Macon", LocalEventKinds.Arts)
    ];

    // Every source the desk lists, with the page a person would open.
    public static readonly IReadOnlyList<(string Name, string Town, string PageUrl)> All =
    [
        .. Feeds.Select(feed => (feed.Name, feed.Town, feed.PageUrl)),
        (ChamberName, CivicPlaces.WarnerRobins, "https://chamber.robinsregion.com/events/"),
        (VisitMaconName, CivicPlaces.Macon, "https://visitmacon.org/events/")
    ];

    // When two sources list one event, the venue's own listing wins over a round-up of the town's.
    public static int Priority(string source) => source switch
    {
        "The Grand Opera House" => 0,
        "Museum of Aviation" => 1,
        "Macon Centreplex" => 1,
        "Mercer University" => 2,
        "Perry special events" => 3,
        "City of Perry" => 4,
        ChamberName => 5,
        VisitMaconName => 6,
        _ => 9
    };

    // A feed's event as the desk shows it: in a town, with a kind. Online-only events are left out (a
    // "what's on near me" list isn't the place for webinars), and Mercer's list keeps what the public
    // can go to (its games and Public events in Macon), not admissions sessions and staff notices.
    public static CivicEvent? ToEvent(LocalEventFeedSource source, FeedEvent item)
    {
        if (item.Online || Called.IsMatch(item.Title)) return null;
        if (source.PublicOnly)
        {
            var open = item.Categories.Any(c => c.Contains("athletic", StringComparison.OrdinalIgnoreCase) || c.Equals("Public", StringComparison.OrdinalIgnoreCase));
            if (!open) return null;
            if (item.City is { Length: > 0 } elsewhere && !elsewhere.Equals(source.Town, StringComparison.OrdinalIgnoreCase)) return null;
        }
        var location = item.Location.Length > 0 ? item.Location : source.Venue;
        var city = CivicPlaces.Resolve(string.Empty, $"{location} {item.City}");
        if (city == CivicPlaces.Unknown) city = source.Town;
        var miles = item.Latitude is { } lat && item.Longitude is { } lon
            ? Math.Round(CivicPlaces.MilesFromHomeTo(lat, lon), 1)
            : CivicPlaces.MilesFor(city);
        var kind = LocalEventKinds.Classify(item.Title, item.Categories, item.Summary);
        // A venue's usual kind beats a loose word match: "Allman Betts Family Revival" at the
        // Centreplex is a concert, not a family or faith event.
        if (source.DefaultKind != LocalEventKinds.Other && kind is LocalEventKinds.Other or LocalEventKinds.Family or LocalEventKinds.Community or LocalEventKinds.Faith)
            kind = source.DefaultKind;
        return new CivicEvent(item.Title, item.Url ?? source.PageUrl, item.Start, item.End, location, source.Name, item.ImageUrl,
            city, miles, item.Latitude, item.Longitude, kind, item.Summary.Length > 0 ? item.Summary : null, item.AllDay);
    }

    private static readonly System.Text.RegularExpressions.Regex Called =
        new(@"^\s*(canceled|cancelled|postponed)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // The Playwright reads (Chamber, Visit Macon) arrive without a kind: give them one. What the Chamber
    // lists that isn't otherwise clear (a legislative breakfast, its annual meeting) is business.
    public static CivicEvent WithKind(CivicEvent item)
    {
        if (item.Kind != LocalEventKinds.Other) return item;
        var kind = LocalEventKinds.Classify(item.Title, null, item.Summary);
        if (kind == LocalEventKinds.Other && item.Source == ChamberName) kind = LocalEventKinds.Business;
        return item with { Kind = kind };
    }
}

// Reads one feed source: its robots.txt first (once a day per site), then the feed.
public sealed class LocalEventFeedReader(IHttpClientFactory httpClientFactory, ILogger<LocalEventFeedReader> logger)
{
    public const string ClientName = "LocalEvents";
    public const string ProductToken = "GwsBusinessSuite-CivicWatch";
    private const int MercerPages = 4;

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, RobotsTxt? Rules)> _robots = new(StringComparer.OrdinalIgnoreCase);

    // Ok is false when the source couldn't be read this time, so its stored events are left alone.
    public async Task<(IReadOnlyList<CivicEvent> Events, bool Ok)> ReadAsync(LocalEventFeedSource source, DateOnly today, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(ClientName);
        try
        {
            var feedUri = new Uri(source.FeedUrl);
            if (!await AllowedAsync(client, feedUri, ct))
            {
                logger.LogInformation("Local Events: {Source}'s robots.txt doesn't allow reading {Url}; skipped", source.Name, source.FeedUrl);
                return ([], false);
            }
            var items = new List<FeedEvent>();
            switch (source.Format)
            {
                case LocalEventFeedFormat.Calendar:
                    items.AddRange(LocalEventFeeds.ParseCalendar(await client.GetStringAsync(feedUri, ct), LocalEventDates.Eastern));
                    break;
                case LocalEventFeedFormat.Squarespace:
                    items.AddRange(LocalEventFeeds.ParseSquarespaceEventList(await client.GetStringAsync(feedUri, ct), feedUri, LocalEventDates.Eastern));
                    break;
                case LocalEventFeedFormat.ModernEventsCalendarList:
                    items.AddRange(LocalEventFeeds.ParseModernEventsCalendarList(await client.GetStringAsync(feedUri, ct), feedUri, today, LocalEventDates.Eastern, source.Venue));
                    break;
                case LocalEventFeedFormat.EventsCalendarApi:
                    var end = today.AddDays(120).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    for (var page = 1; page <= MercerPages; page++)
                    {
                        var url = $"{source.FeedUrl}?per_page=50&page={page}&start_date={today:yyyy-MM-dd}&end_date={end}";
                        using var response = await client.GetAsync(url, ct);
                        if (!response.IsSuccessStatusCode && page > 1) break;   // past the last page (400), or a bad page: keep the first ones
                        response.EnsureSuccessStatusCode();
                        var batch = LocalEventFeeds.ParseEventsCalendarApi(await response.Content.ReadAsStringAsync(ct));
                        items.AddRange(batch);
                        if (batch.Count < 50) break;
                    }
                    break;
            }
            var events = items.Select(item => LocalEventSources.ToEvent(source, item)).OfType<CivicEvent>().ToList();
            return (events, items.Count > 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // HostPausedException: the site refused this server and is being left alone (logged once there).
            if (ex is HostPausedException) logger.LogDebug("Local Events: {Source} skipped: {Reason}", source.Name, ex.Message);
            else logger.LogWarning(ex, "Local Events: {Source} couldn't be read", source.Name);
            return ([], false);
        }
    }

    // RFC 9309: a missing robots.txt (4xx) allows everything; an unreachable one (5xx, timeout)
    // allows nothing for now.
    private async Task<bool> AllowedAsync(HttpClient client, Uri url, CancellationToken ct)
    {
        var site = url.GetLeftPart(UriPartial.Authority);
        if (!_robots.TryGetValue(site, out var cached) || DateTimeOffset.UtcNow - cached.At > TimeSpan.FromDays(1))
        {
            RobotsTxt? rules;
            try
            {
                using var response = await client.GetAsync(site + "/robots.txt", ct);
                rules = response.IsSuccessStatusCode
                    ? RobotsTxt.Parse(await response.Content.ReadAsStringAsync(ct), ProductToken)
                    : (int)response.StatusCode is >= 400 and < 500 ? RobotsTxt.AllowAll : null;
            }
            catch (HttpRequestException)
            {
                rules = null;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                rules = null;
            }
            cached = (DateTimeOffset.UtcNow, rules);
            if (rules is not null) _robots[site] = cached;
        }
        return cached.Rules?.IsAllowed(url.PathAndQuery) == true;
    }
}

// Keeps each source's events (LocalEvent rows): updated every hour, a source's future events it no
// longer lists removed (moved or cancelled), and everything 90 days past its end forgotten.
public sealed class LocalEventStore(IDbContextFactory<ApplicationDbContext> dbContextFactory)
{
    public static readonly TimeSpan KeepAfterEnd = TimeSpan.FromDays(90);

    public async Task<int> SaveAsync(string source, IReadOnlyList<CivicEvent> events, bool complete, DateTimeOffset now, CancellationToken ct)
    {
        var oldest = (now - KeepAfterEnd).ToUnixTimeSeconds();
        var incoming = new Dictionary<string, CivicEvent>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            if (item.StartAt is not { } start || string.IsNullOrWhiteSpace(item.Title)) continue;
            if ((item.EndAt ?? start).ToUnixTimeSeconds() < oldest) continue;
            incoming.TryAdd(LocalEventText.KeyFor(item.Title, start), item);
        }
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var nowUnix = now.ToUnixTimeSeconds();
        var keys = incoming.Keys.ToList();
        var existing = await db.LocalEvents
            .Where(row => row.Source == source && (keys.Contains(row.SourceKey) || row.StartAtUnixSeconds > nowUnix))
            .ToListAsync(ct);
        var byKey = existing.ToDictionary(row => row.SourceKey, StringComparer.Ordinal);
        foreach (var (key, item) in incoming)
        {
            if (!byKey.TryGetValue(key, out var row))
            {
                row = new LocalEvent { Source = source, SourceKey = key, Title = item.Title };
                db.LocalEvents.Add(row);
                byKey[key] = row;
            }
            Apply(row, item, now);
        }
        if (complete && incoming.Count > 0)
        {
            db.LocalEvents.RemoveRange(existing.Where(row => row.StartAtUnixSeconds > nowUnix && !incoming.ContainsKey(row.SourceKey)));
        }
        await db.SaveChangesAsync(ct);
        return incoming.Count;
    }

    public async Task<int> PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        var oldest = (now - KeepAfterEnd).ToUnixTimeSeconds();
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        return await db.LocalEvents.Where(row => row.EndAtUnixSeconds < oldest).ExecuteDeleteAsync(ct);
    }

    private static void Apply(LocalEvent row, CivicEvent item, DateTimeOffset now)
    {
        row.Title = Cut(item.Title, 300);
        row.Url = Cut(item.Url, 1000);
        row.StartAt = item.StartAt!.Value;
        row.EndAt = item.EndAt is { } end && end > item.StartAt.Value ? end : null;
        row.AllDay = item.AllDay;
        row.Location = Cut(item.Location, 300);
        row.City = Cut(item.City, 60);
        row.Latitude = item.Latitude;
        row.Longitude = item.Longitude;
        row.Kind = Cut(item.Kind, 30);
        row.Summary = Cut(item.Summary ?? string.Empty, 600);
        row.ImageUrl = item.ImageUrl is { Length: <= 1000 } image ? image : null;
        row.LastSeenAt = now;
        row.UpdatedAt = now;
    }

    private static string Cut(string? text, int max) => string.IsNullOrEmpty(text) ? string.Empty : text.Length <= max ? text : text[..max];
}

// The Events desk's reads.
public sealed class LocalEventsService(IDbContextFactory<ApplicationDbContext> dbContextFactory) : ILocalEventsService
{
    public async Task<IReadOnlyList<CivicEvent>> FindAsync(LocalEventQuery query, CancellationToken cancellationToken = default)
    {
        var zone = LocalEventDates.Eastern;
        var from = LocalEventDates.StartOfDay(query.From, zone).ToUnixTimeSeconds();
        var to = LocalEventDates.StartOfDay(query.To.AddDays(1), zone).ToUnixTimeSeconds();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.LocalEvents.AsNoTracking()
            .Where(row => row.StartAtUnixSeconds < to && row.EndAtUnixSeconds >= from)
            .ToListAsync(cancellationToken);
        return rows
            .Select(ToEvent)
            .Where(item => query.Matches(item, zone))
            .OrderBy(item => LocalEventSources.Priority(item.Source))
            .DistinctBy(item => (LocalEventText.Normalize(item.Title), LocalEventDates.LocalDate(item.StartAt!.Value, zone)))
            .OrderBy(item => item.StartAt)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<LocalEventSourceStatus>> SourcesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.LocalEvents.AsNoTracking()
            .Where(row => row.EndAtUnixSeconds >= now)
            .Select(row => new { row.Source, row.LastSeenAt })
            .ToListAsync(cancellationToken);
        return LocalEventSources.All
            .Select(source =>
            {
                var mine = rows.Where(row => row.Source == source.Name).ToList();
                return new LocalEventSourceStatus(source.Name, source.Town, source.PageUrl, mine.Count,
                    mine.Count == 0 ? null : mine.Max(row => row.LastSeenAt));
            })
            .ToList();
    }

    private static CivicEvent ToEvent(LocalEvent row) =>
        new(row.Title, row.Url, row.StartAt, row.EndAt, row.Location, row.Source, row.ImageUrl,
            string.IsNullOrEmpty(row.City) ? CivicPlaces.Unknown : row.City,
            row.Latitude is { } lat && row.Longitude is { } lon ? Math.Round(CivicPlaces.MilesFromHomeTo(lat, lon), 1) : CivicPlaces.MilesFor(row.City),
            row.Latitude, row.Longitude,
            string.IsNullOrEmpty(row.Kind) ? LocalEventKinds.Other : row.Kind,
            string.IsNullOrEmpty(row.Summary) ? null : row.Summary,
            row.AllDay);
}
