using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.GovernmentIntelligence;

// One event as a source publishes it, before it's placed in a town and given a kind.
public sealed record FeedEvent(
    string Title,
    DateTimeOffset Start,
    DateTimeOffset? End,
    bool AllDay,
    string Location,
    string? Url,
    string Summary,
    IReadOnlyList<string> Categories,
    string? City = null,
    double? Latitude = null,
    double? Longitude = null,
    string? ImageUrl = null,
    bool Online = false);

// The published formats the Events desk reads (28-11-26). Each parser is lenient: an entry it can't
// read is skipped, never the whole feed.
public static partial class LocalEventFeeds
{
    // ── iCalendar (RFC 5545): Perry's city calendar, the Museum of Aviation ──────────────────────

    private static readonly HashSet<string> CalendarProperties = new(StringComparer.Ordinal)
    {
        "BEGIN", "END", "VERSION", "PRODID", "CALSCALE", "METHOD", "UID", "DTSTAMP", "DTSTART", "DTEND", "DURATION",
        "SUMMARY", "DESCRIPTION", "LOCATION", "URL", "CATEGORIES", "ATTACH", "GEO", "STATUS", "CLASS", "TRANSP",
        "SEQUENCE", "CREATED", "LAST-MODIFIED", "ORGANIZER", "ATTENDEE", "CONTACT", "COMMENT", "RRULE", "RDATE",
        "EXDATE", "RECURRENCE-ID", "PRIORITY", "RESOURCES", "RELATED-TO", "TZID", "TZNAME", "TZOFFSETFROM",
        "TZOFFSETTO", "TZURL", "IMAGE"
    };

    public static IReadOnlyList<FeedEvent> ParseCalendar(string ics, TimeZoneInfo zone)
    {
        var events = new List<FeedEvent>();
        if (string.IsNullOrWhiteSpace(ics) || !ics.Contains("BEGIN:VEVENT", StringComparison.Ordinal)) return events;
        Dictionary<string, (Dictionary<string, string> Params, string Value)>? current = null;
        foreach (var (name, parameters, value) in CalendarLines(ics))
        {
            if (name == "BEGIN" && value == "VEVENT") { current = new(StringComparer.Ordinal); continue; }
            if (name == "END" && value == "VEVENT")
            {
                if (current is not null && FromCalendar(current, zone) is { } item) events.Add(item);
                current = null;
                continue;
            }
            if (current is not null && !current.ContainsKey(name)) current[name] = (parameters, value);
        }
        return events;
    }

    // Unfolds lines (RFC 5545 3.1) and, for feeds that break a long description over unfolded lines
    // (Perry's), treats any line that doesn't start with a known property as more of the one before.
    private static IEnumerable<(string Name, Dictionary<string, string> Params, string Value)> CalendarLines(string ics)
    {
        var logical = new List<StringBuilder>();
        foreach (var raw in ics.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && logical.Count > 0) { logical[^1].Append(raw.AsSpan(1)); continue; }
            if (logical.Count > 0 && !StartsWithProperty(raw)) { logical[^1].Append('\n').Append(raw); continue; }
            logical.Add(new StringBuilder(raw));
        }
        foreach (var line in logical.Select(builder => builder.ToString()))
        {
            var colon = IndexOfValueColon(line);
            if (colon <= 0) continue;
            var head = line[..colon].Split(';');
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in head.Skip(1))
            {
                var eq = part.IndexOf('=');
                if (eq > 0) parameters[part[..eq]] = part[(eq + 1)..].Trim('"');
            }
            yield return (head[0].ToUpperInvariant(), parameters, line[(colon + 1)..]);
        }
    }

    private static bool StartsWithProperty(string line)
    {
        var match = PropertyName().Match(line);
        return match.Success && (CalendarProperties.Contains(match.Groups[1].Value) || match.Groups[1].Value.StartsWith("X-", StringComparison.Ordinal));
    }

    // The colon that ends the property name and parameters (a quoted parameter may hold one).
    private static int IndexOfValueColon(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) return i;
        }
        return -1;
    }

    private static FeedEvent? FromCalendar(Dictionary<string, (Dictionary<string, string> Params, string Value)> p, TimeZoneInfo zone)
    {
        if (p.TryGetValue("STATUS", out var status) && status.Value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase)) return null;
        if (!p.TryGetValue("SUMMARY", out var summary) || !p.TryGetValue("DTSTART", out var startProp)) return null;
        var title = Unescape(summary.Value).Trim();
        if (title.Length == 0 || CalendarTime(startProp.Params, startProp.Value, zone) is not { } start) return null;
        DateTimeOffset? end = p.TryGetValue("DTEND", out var endProp) ? CalendarTime(endProp.Params, endProp.Value, zone)?.At : null;
        var categories = p.TryGetValue("CATEGORIES", out var cats)
            ? Unescape(cats.Value).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        string? image = null;
        if (p.TryGetValue("ATTACH", out var attach) && attach.Params.TryGetValue("FMTTYPE", out var type) && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            image = attach.Value.Trim();
        double? lat = null, lon = null;
        if (p.TryGetValue("GEO", out var geo) && geo.Value.Split(';') is [var a, var b]
            && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var la)
            && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var lo))
        {
            lat = la;
            lon = lo;
        }
        return new FeedEvent(title, start.At, end, start.AllDay,
            p.TryGetValue("LOCATION", out var location) ? Unescape(location.Value).Trim() : string.Empty,
            p.TryGetValue("URL", out var url) ? HttpUrl(url.Value.Trim()) : null,
            LocalEventText.Plain(p.TryGetValue("DESCRIPTION", out var description) ? Unescape(description.Value) : null),
            categories, Latitude: lat, Longitude: lon, ImageUrl: HttpUrl(image));
    }

    private static (DateTimeOffset At, bool AllDay)? CalendarTime(Dictionary<string, string> parameters, string value, TimeZoneInfo zone)
    {
        value = value.Trim();
        if ((parameters.TryGetValue("VALUE", out var kind) && kind.Equals("DATE", StringComparison.OrdinalIgnoreCase)) || value.Length == 8)
        {
            if (!DateOnly.TryParseExact(value[..Math.Min(8, value.Length)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return null;
            return (LocalEventDates.StartOfDay(day, zone), true);
        }
        var utc = value.EndsWith('Z');
        if (!DateTime.TryParseExact(value.TrimEnd('Z'), ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        if (utc) return (new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Utc)), false);
        var tz = parameters.TryGetValue("TZID", out var id) ? FindZone(id) ?? zone : zone;
        return (new DateTimeOffset(local, tz.GetUtcOffset(local)), false);
    }

    private static TimeZoneInfo? FindZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }

    private static string Unescape(string value) =>
        value.Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\N", "\n", StringComparison.Ordinal)
            .Replace("\\,", ",", StringComparison.Ordinal).Replace("\\;", ";", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);

    // ── The Events Calendar's REST API (WordPress): Mercer University ────────────────────────────

    public static IReadOnlyList<FeedEvent> ParseEventsCalendarApi(string json)
    {
        var events = new List<FeedEvent>();
        if (!TryParseJson(json, out var document)) return events;
        using (document)
        {
            if (!document.RootElement.TryGetProperty("events", out var list) || list.ValueKind != JsonValueKind.Array) return events;
            foreach (var e in list.EnumerateArray())
            {
                var title = Decode(Text(e, "title"));
                if (title.Length == 0 || UtcTime(Text(e, "utc_start_date")) is not { } start) continue;
                var venue = e.TryGetProperty("venue", out var v) && v.ValueKind == JsonValueKind.Object ? v : default;
                var venueName = venue.ValueKind == JsonValueKind.Object ? Decode(Text(venue, "venue")) : string.Empty;
                var address = venue.ValueKind == JsonValueKind.Object ? Decode(Text(venue, "address")) : string.Empty;
                var city = venue.ValueKind == JsonValueKind.Object ? Decode(Text(venue, "city")) : string.Empty;
                var categories = e.TryGetProperty("categories", out var c) && c.ValueKind == JsonValueKind.Array
                    ? c.EnumerateArray().Select(x => Decode(Text(x, "name"))).Where(x => x.Length > 0).ToList()
                    : [];
                var image = e.TryGetProperty("image", out var img) && img.ValueKind == JsonValueKind.Object ? Text(img, "url") : null;
                var online = OnlineWords().IsMatch(venueName) || OnlineWords().IsMatch(title);
                events.Add(new FeedEvent(title, start, UtcTime(Text(e, "utc_end_date")),
                    e.TryGetProperty("all_day", out var allDay) && allDay.ValueKind == JsonValueKind.True,
                    string.Join(", ", new[] { venueName, address }.Where(x => x.Length > 0)),
                    HttpUrl(Text(e, "url")),
                    LocalEventText.Plain(Text(e, "excerpt") is { Length: > 0 } excerpt ? excerpt : Text(e, "description")),
                    categories,
                    city.Length > 0 ? city : null,
                    venue.ValueKind == JsonValueKind.Object ? Number(venue, "geo_lat") : null,
                    venue.ValueKind == JsonValueKind.Object ? Number(venue, "geo_lng") : null,
                    HttpUrl(image),
                    online));
            }
        }
        return events;
    }

    [GeneratedRegex(@"\b(virtual|zoom|online|webinar|livestream|teams meeting)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OnlineWords();

    // ── Squarespace event list pages: Perry's special events site ────────────────────────────────
    // Its robots.txt keeps crawlers off the ?format=json and ?format=ical exports, so the page itself
    // is read. Each event's "Google Calendar" link carries its exact start and end (UTC); the page's
    // own dates are the fallback, as all-day.

    public static IReadOnlyList<FeedEvent> ParseSquarespaceEventList(string html, Uri site, TimeZoneInfo zone)
    {
        var events = new List<FeedEvent>();
        if (string.IsNullOrEmpty(html)) return events;
        foreach (Match article in SquarespaceArticle().Matches(html))
        {
            var body = article.Value;
            if (body.Contains("eventlist-event--past", StringComparison.Ordinal)) continue;
            var link = SquarespaceTitle().Match(body);
            if (!link.Success) continue;
            var title = LocalEventText.Plain(link.Groups[2].Value, 300);
            if (title.Length == 0) continue;
            DateTimeOffset start;
            DateTimeOffset? end = null;
            var allDay = false;
            var dates = SquarespaceGoogleDates().Match(body);
            if (dates.Success && GoogleTime(dates.Groups[1].Value, zone) is { } first)
            {
                start = first.At;
                allDay = first.AllDay;
                end = GoogleTime(dates.Groups[2].Value, zone)?.At;
            }
            else if (SquarespaceDate().Match(body) is { Success: true } day
                     && DateOnly.TryParseExact(day.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                start = LocalEventDates.StartOfDay(date, zone);
                end = LocalEventDates.StartOfDay(date.AddDays(1), zone);
                allDay = true;
            }
            else
            {
                continue;
            }
            var address = SquarespaceAddress().Match(body);
            var excerpt = SquarespaceExcerpt().Match(body);
            events.Add(new FeedEvent(title, start, end, allDay,
                address.Success ? LocalEventText.Plain(MapLink().Replace(address.Groups[1].Value, string.Empty), 300) : string.Empty,
                Uri.TryCreate(site, WebUtility.HtmlDecode(link.Groups[1].Value), out var full) ? full.ToString() : null,
                excerpt.Success ? LocalEventText.Plain(excerpt.Groups[1].Value) : string.Empty,
                []));
        }
        return events;
    }

    // "20270101T010000Z" (UTC) or "20261231" (a day).
    private static (DateTimeOffset At, bool AllDay)? GoogleTime(string value, TimeZoneInfo zone) =>
        value.Length == 8 ? CalendarTime(new Dictionary<string, string>(), value, zone)
        : value.EndsWith('Z') ? CalendarTime(new Dictionary<string, string>(), value, zone)
        : null;

    [GeneratedRegex(@"<article class=""eventlist-event.*?</article>", RegexOptions.Singleline)]
    private static partial Regex SquarespaceArticle();

    [GeneratedRegex(@"<a href=""([^""]+)"" class=""eventlist-title-link"">(.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex SquarespaceTitle();

    [GeneratedRegex(@"calendar/event\?action=TEMPLATE[^""]*?dates=(\d{8}(?:T\d{6}Z)?)/(\d{8}(?:T\d{6}Z)?)")]
    private static partial Regex SquarespaceGoogleDates();

    [GeneratedRegex(@"<time class=""event-date"" datetime=""(\d{4}-\d{2}-\d{2})""")]
    private static partial Regex SquarespaceDate();

    [GeneratedRegex(@"eventlist-meta-address[^>]*>(.*?)</li>", RegexOptions.Singleline)]
    private static partial Regex SquarespaceAddress();

    [GeneratedRegex(@"<div class=""eventlist-excerpt"">(.*?)</div>", RegexOptions.Singleline)]
    private static partial Regex SquarespaceExcerpt();

    [GeneratedRegex(@"<a[^>]*eventlist-meta-address-maplink[^>]*>.*?</a>", RegexOptions.Singleline)]
    private static partial Regex MapLink();

    // ── Modern Events Calendar list pages (WordPress): The Grand Opera House ─────────────────────
    // The list gives a day and month (no year), in date order: the year is today's, moving on one
    // each time the months go back (December, then January).

    public static IReadOnlyList<FeedEvent> ParseModernEventsCalendarList(string html, Uri site, DateOnly today, TimeZoneInfo zone, string venue)
    {
        var events = new List<FeedEvent>();
        if (string.IsNullOrEmpty(html)) return events;
        var year = today.Year;
        DateOnly? previous = null;
        foreach (Match article in MecArticle().Matches(html))
        {
            var body = article.Value;
            var day = MecDay().Match(body);
            var month = MecMonth().Match(body);
            var link = MecTitle().Match(body);
            if (!day.Success || !month.Success || !link.Success) continue;
            if (!DateTime.TryParseExact(month.Groups[1].Value, ["MMMM", "MMM"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var monthDate)) continue;
            var dayNumber = int.Parse(day.Groups[1].Value, CultureInfo.InvariantCulture);
            DateOnly date;
            while (true)
            {
                if (dayNumber > DateTime.DaysInMonth(year, monthDate.Month)) { date = default; break; }
                date = new DateOnly(year, monthDate.Month, dayNumber);
                if (previous is null && date < today.AddDays(-31)) { year++; continue; }
                if (previous is { } before && date < before) { year++; continue; }
                break;
            }
            if (date == default) continue;
            previous = date;
            var title = Decode(LocalEventText.Plain(link.Groups[2].Value, 300));
            var href = WebUtility.HtmlDecode(link.Groups[1].Value);
            var detail = MecDetail().Match(body);
            var location = detail.Success ? LocalEventText.Plain(detail.Groups[1].Value, 300) : venue;
            events.Add(new FeedEvent(title, LocalEventDates.StartOfDay(date, zone), LocalEventDates.StartOfDay(date.AddDays(1), zone), true,
                location.Length > 0 ? location : venue,
                Uri.TryCreate(site, href, out var full) ? full.ToString() : null, string.Empty, []));
        }
        return events;
    }

    [GeneratedRegex(@"<article class=""mec-event-article.*?</article>", RegexOptions.Singleline)]
    private static partial Regex MecArticle();

    [GeneratedRegex(@"class=""event-d[^""]*""[^>]*>\s*(\d{1,2})\s*<")]
    private static partial Regex MecDay();

    [GeneratedRegex(@"class=""event-f[^""]*""[^>]*>\s*([A-Za-z]+)\s*<")]
    private static partial Regex MecMonth();

    [GeneratedRegex(@"class=""mec-event-title""[^>]*>\s*<a[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex MecTitle();

    [GeneratedRegex(@"class=""mec-event-detail""[^>]*>(.*?)</div>", RegexOptions.Singleline)]
    private static partial Regex MecDetail();

    [GeneratedRegex(@"^([A-Z][A-Z0-9-]*)[;:]")]
    private static partial Regex PropertyName();

    // ── Shared ─────────────────────────────────────────────────────────────────────────────────

    private static bool TryParseJson(string json, out JsonDocument document)
    {
        document = null!;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            document = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty
            }
            : string.Empty;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDouble(out var n) ? n : (double?)null,
            JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : (double?)null,
            _ => null
        } is { } number && number != 0 ? number : null;

    private static DateTimeOffset? UtcTime(string value) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
            ? new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc))
            : null;

    private static string Decode(string text) => WebUtility.HtmlDecode(text ?? string.Empty).Trim();

    // Only web links: a feed's URL could be anything.
    private static string? HttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri.ToString() : null;
}
