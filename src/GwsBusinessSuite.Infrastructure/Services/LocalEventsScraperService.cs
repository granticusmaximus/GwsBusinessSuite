using System.Globalization;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Infrastructure.Services;

public interface ILocalEventsScraperService
{
    // Actually launches a headless browser and scrapes both sites; owns the cache write.
    // Only ever called by LocalEventsRefreshBackgroundService on its own hourly cadence -
    // never inline from GovernmentIntelligenceService.BuildCommunityCoverageAsync, since a
    // browser render (~5-10s per site) is far too slow for that 15-minute snapshot path.
    Task<IReadOnlyList<CivicEvent>> RefreshAsync(CancellationToken ct = default);

    // Pure cache read, no I/O, never triggers a browser launch - what
    // GovernmentIntelligenceService actually calls.
    IReadOnlyList<CivicEvent> GetCachedEventsOrEmpty();
}

// The Events desk's hourly read (28-11-26: every local event, kept in LocalEvent rows so any date or
// range shows). The feed sources (LocalEventSources: Perry's city calendar and special events, the
// Museum of Aviation, Mercer and the Grand Opera House) are plain HTTP in the format each publishes.
// Two sources render their listings in the browser only (the Robins Region Chamber's GrowthZone page
// and Visit Macon's Algolia list), so they're read with a headless browser here: the only Playwright
// reader in the app. Perry's calendar used to be one, and timed out every hour; its iCal feed replaced
// it. Eventbrite refused the server (405) and was dropped. Warner Robins' city site and its visitor
// bureau can't be read (a bot challenge, and a lapsed domain), so they aren't sources.
public sealed class LocalEventsScraperService(
    IMemoryCache cache,
    LocalEventFeedReader feedReader,
    LocalEventStore store,
    ILocalEventsService events,
    ILogger<LocalEventsScraperService> logger) : ILocalEventsScraperService
{
    private const string CacheKey = "government-intelligence:local-events";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(2);
    // What the Community desk's "Coming up" and the Events count read: the same next 30 days the Events
    // desk opens on, so the two numbers agree.
    private const int CachedDays = LocalEventsBrowse.UpcomingDays;

    private const string ChamberEventsUrl = "https://chamber.robinsregion.com/events/";
    // Visit Macon's listings come from an Algolia index rendered client-side, and the list only
    // fills once it is scrolled into view (verified 2026-10-07) - hence Playwright plus scrolling.
    private const string VisitMaconEventsUrl = "https://www.visitmacon.org/events/";
    private const string VisitMaconSource = LocalEventSources.VisitMaconName;

    private static readonly Regex TitlePunctuationRegex = new(@"[^\w\s]", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex MissingZipRegex = new(@"\s+0$", RegexOptions.Compiled);
    private static readonly Regex OffsetRegex = new(@"(?:Z|[+-]\d{2}:?\d{2})$", RegexOptions.Compiled);

    public IReadOnlyList<CivicEvent> GetCachedEventsOrEmpty() =>
        cache.TryGetValue(CacheKey, out IReadOnlyList<CivicEvent>? cached) && cached is not null
            ? cached
            : [];

    public async Task<IReadOnlyList<CivicEvent>> RefreshAsync(CancellationToken ct = default)
    {
        // What was kept from before, straight away: a restart doesn't leave the panel empty while the
        // sources are read.
        if (GetCachedEventsOrEmpty().Count == 0) await CacheUpcomingAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var today = LocalEventDates.LocalDate(now, LocalEventDates.Eastern);
        var counts = new List<string>();

        IReadOnlyList<CivicEvent> scraped = [];
        try
        {
            scraped = await ScrapeAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Total failure (e.g. browser install missing): the feeds below still run.
            logger.LogWarning(ex, "Local Events: Playwright read failed entirely");
        }
        foreach (var group in scraped.GroupBy(e => e.Source))
        {
            var saved = await store.SaveAsync(group.Key, group.Select(LocalEventSources.WithKind).ToList(), complete: true, now, ct);
            counts.Add($"{group.Key} {saved}");
        }

        foreach (var source in LocalEventSources.Feeds)
        {
            var (found, ok) = await feedReader.ReadAsync(source, today, ct);
            if (!ok)
            {
                counts.Add($"{source.Name} unread");
                continue;
            }
            var saved = await store.SaveAsync(source.Name, found, complete: true, now, ct);
            counts.Add($"{source.Name} {saved}");
        }

        await store.PruneAsync(now, ct);
        var upcoming = await CacheUpcomingAsync(ct);
        logger.LogInformation("Local Events: {Count} upcoming in the next {Days} days ({Sources})",
            upcoming.Count, CachedDays, string.Join(", ", counts));
        return upcoming;
    }

    private async Task<IReadOnlyList<CivicEvent>> CacheUpcomingAsync(CancellationToken ct)
    {
        try
        {
            var today = LocalEventDates.LocalDate(DateTimeOffset.UtcNow, LocalEventDates.Eastern);
            var upcoming = await events.FindAsync(new LocalEventQuery(today, today.AddDays(CachedDays)), ct);
            cache.Set(CacheKey, upcoming, CacheDuration);
            return upcoming;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Local Events: the kept events couldn't be read");
            return GetCachedEventsOrEmpty();
        }
    }

    private async Task<IReadOnlyList<CivicEvent>> ScrapeAsync(CancellationToken ct)
    {
        using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true
        });

        var events = new List<CivicEvent>();

        try
        {
            await using var chamberPage = await browser.NewPageAsync();
            await chamberPage.GotoAsync(ChamberEventsUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 45000 });
            events.AddRange(await ExtractChamberEventsAsync(chamberPage));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Local Events: Robins Region Chamber scrape failed");
        }

        try
        {
            await using var maconPage = await browser.NewPageAsync();
            await maconPage.GotoAsync(VisitMaconEventsUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60000 });
            var listings = await maconPage.QuerySelectorAsync(".block.listings");
            if (listings is not null) await listings.ScrollIntoViewIfNeededAsync();
            for (var i = 0; i < 6; i++)
            {
                await maconPage.Mouse.WheelAsync(0, 1500);
                await maconPage.WaitForTimeoutAsync(600);
            }
            await maconPage.WaitForSelectorAsync(".block.listings .card__heading", new PageWaitForSelectorOptions { Timeout = 15000 });
            events.AddRange(await ExtractVisitMaconEventsAsync(maconPage, DateOnly.FromDateTime(DateTime.Now)));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Local Events: Visit Macon scrape failed");
        }

        return DeduplicateEvents(events);
    }

    public static async Task<List<CivicEvent>> ExtractVisitMaconEventsAsync(IPage page, DateOnly today)
    {
        var results = new List<CivicEvent>();
        foreach (var card in await page.QuerySelectorAllAsync(".block.listings .card__inner"))
        {
            var heading = await card.QuerySelectorAsync("a.card__heading");
            if (heading is null) continue;
            var title = CleanText(await heading.InnerTextAsync());
            var href = await heading.GetAttributeAsync("href");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(href)) continue;

            var dateEl = await card.QuerySelectorAsync(".card__date-heading");
            var (start, end) = ParseVisitMaconDateRange(dateEl is null ? string.Empty : await dateEl.InnerTextAsync(), today);
            var venueEl = await card.QuerySelectorAsync(".card__location");
            var venue = venueEl is null ? string.Empty : CleanText(await venueEl.InnerTextAsync());
            var addressEl = await card.QuerySelectorAsync(".card__address");
            // A listing without a ZIP code shows "GA 0".
            var address = addressEl is null ? string.Empty : MissingZipRegex.Replace(CleanText(await addressEl.InnerTextAsync()), string.Empty);
            var city = CivicPlaces.Resolve(string.Empty, $"{address} {venue}");

            // Visit Macon gives days only: an all-day event, its end the morning after its last day.
            results.Add(new CivicEvent(
                title,
                new Uri(new Uri(VisitMaconEventsUrl), href).AbsoluteUri,
                start,
                (end ?? start)?.AddDays(1),
                string.Join(", ", new[] { venue, address }.Where(x => !string.IsNullOrWhiteSpace(x))),
                VisitMaconSource,
                null,
                city == CivicPlaces.Unknown ? CivicPlaces.Macon : city,
                CivicPlaces.MilesFor(city == CivicPlaces.Unknown ? CivicPlaces.Macon : city),
                AllDay: true));
        }
        return results;
    }

    private static readonly Regex VisitMaconDateRegex = new(
        @"^(?<m1>[A-Za-z]{3,9})\.?\s+(?<d1>\d{1,2})(?:\s*[-\u2013]\s*(?:(?<m2>[A-Za-z]{3,9})\.?\s+)?(?<d2>\d{1,2}))?",
        RegexOptions.Compiled);

    // "Oct 7", "Oct 7 - 31", "Oct 30 - Nov 2", "Dec 31 - Jan 2". No year is shown: a month
    // earlier than this one belongs to next year. Date-only, so StartAt carries no time of day.
    public static (DateTimeOffset? Start, DateTimeOffset? End) ParseVisitMaconDateRange(string text, DateOnly today)
    {
        var m = VisitMaconDateRegex.Match(CleanText(text ?? string.Empty));
        if (!m.Success || !TryMonth(m.Groups["m1"].Value, out var m1)) return (null, null);
        var y1 = m1 < today.Month - 1 ? today.Year + 1 : today.Year;
        if (!TryDate(y1, m1, int.Parse(m.Groups["d1"].Value), out var start)) return (null, null);
        DateTimeOffset? end = null;
        if (m.Groups["d2"].Success)
        {
            var m2 = m1;
            if (m.Groups["m2"].Success && !TryMonth(m.Groups["m2"].Value, out m2)) m2 = m1;
            var y2 = m2 < m1 ? y1 + 1 : y1;
            if (TryDate(y2, m2, int.Parse(m.Groups["d2"].Value), out var e)) end = e;
        }
        return (start, end);
    }

    private static bool TryMonth(string text, out int month)
    {
        month = 0;
        if (text.Length < 3) return false;
        var names = System.Globalization.CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames;
        var index = Array.FindIndex(names, n => n.Length > 0 && text[..3].Equals(n, StringComparison.OrdinalIgnoreCase));
        month = index + 1;
        return index >= 0;
    }

    private static bool TryDate(int year, int month, int day, out DateTimeOffset value)
    {
        value = default;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        value = LocalEventDates.StartOfDay(new DateOnly(year, month, day), LocalEventDates.Eastern);
        return true;
    }

    // Public + operates on IPage so tests can call it directly against
    // page.SetContentAsync(fixtureHtml) - the exact same code path as production.
    public static async Task<List<CivicEvent>> ExtractChamberEventsAsync(IPage page)
    {
        var results = new List<CivicEvent>();
        foreach (var card in await page.QuerySelectorAllAsync(".gz-events-card"))
        {
            var titleLink = await card.QuerySelectorAsync(".gz-card-title a");
            if (titleLink is null)
            {
                continue;
            }

            var title = CleanText(await titleLink.InnerTextAsync());
            var url = await titleLink.GetAttributeAsync("href");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var startSpan = await card.QuerySelectorAsync(".gz-card-date span[content]");
            var startAt = ParseIsoOrNull(startSpan is null ? null : await startSpan.GetAttributeAsync("content"));

            var endMeta = await card.QuerySelectorAsync(".gz-card-date meta[content]");
            var endAt = ParseIsoOrNull(endMeta is null ? null : await endMeta.GetAttributeAsync("content"));

            var imgEl = await card.QuerySelectorAsync(".gz-events-img");
            var imageUrl = imgEl is null ? null : await imgEl.GetAttributeAsync("src");

            // GrowthZone renders the venue in a couple of different slots depending on whether
            // the listing has a mapped address, so try both and fall back to the card text - the
            // city name usually appears somewhere in it even when there is no address block.
            var locationEl = await card.QuerySelectorAsync(".gz-card-address, .gz-event-location");
            var location = locationEl is null ? string.Empty : CleanText(await locationEl.InnerTextAsync());
            var cityHaystack = string.IsNullOrWhiteSpace(location)
                ? CleanText(await card.InnerTextAsync())
                : location;
            var chamberCity = CivicPlaces.Resolve("Robins Region Chamber of Commerce", cityHaystack);

            results.Add(new CivicEvent(
                title,
                url!,
                startAt,
                endAt,
                location,
                LocalEventSources.ChamberName,
                imageUrl,
                // The chamber covers the whole Robins region (Warner Robins, Centerville,
                // Bonaire, Perry...), so the city has to be recovered from the listing itself
                // rather than assumed from the source.
                chamberCity,
                CivicPlaces.MilesFor(chamberCity)));
        }

        return results;
    }

    // Dedup key: normalized title + date-only (not time), since the same regional event
    // could plausibly be listed on both sources with slightly different phrasing or
    // timestamps. When both sources report the same key, keep the richer entry (a real
    // time-of-day and/or an image beats Perry's date-only, linkless, imageless entries).
    public static IReadOnlyList<CivicEvent> DeduplicateEvents(IEnumerable<CivicEvent> events)
    {
        var byKey = new Dictionary<string, CivicEvent>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in events)
        {
            var key = BuildDedupKey(candidate);
            if (!byKey.TryGetValue(key, out var existing) || Score(candidate) > Score(existing))
            {
                byKey[key] = candidate;
            }
        }

        return byKey.Values
            .OrderBy(e => e.StartAt ?? DateTimeOffset.MaxValue)
            .ToList();
    }

    private static string BuildDedupKey(CivicEvent ev)
    {
        var normalizedTitle = WhitespaceRegex.Replace(
            TitlePunctuationRegex.Replace(ev.Title.ToLowerInvariant(), string.Empty), " ").Trim();
        var dateKey = ev.StartAt?.Date.ToString("yyyy-MM-dd") ?? "unknown";
        return $"{normalizedTitle}|{dateKey}";
    }

    private static int Score(CivicEvent ev) =>
        (ev.StartAt is { } s && s.TimeOfDay != TimeSpan.Zero ? 1 : 0) +
        (string.IsNullOrEmpty(ev.ImageUrl) ? 0 : 1);

    // An offset in the text is kept; a bare local time ("2026-07-21T08:30") is Middle Georgia's. It used
    // to be read as UTC, which put a 7 pm event at 2 pm and a midnight start on the day before.
    private static DateTimeOffset? ParseIsoOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (OffsetRegex.IsMatch(value))
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset) ? withOffset : null;
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        return new DateTimeOffset(local, LocalEventDates.Eastern.GetUtcOffset(local));
    }

    private static string CleanText(string value) =>
        WhitespaceRegex.Replace(value, " ").Trim();
}
