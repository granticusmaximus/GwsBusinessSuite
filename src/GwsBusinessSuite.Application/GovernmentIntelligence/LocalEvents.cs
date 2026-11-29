using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.GovernmentIntelligence;

// What's on in Perry, Warner Robins, Kathleen and Macon (28-11-26, Grant: "any and all events that are
// happening within those cities", by date range, single date or type). Events are kept (LocalEvent)
// and read through ILocalEventsService; LocalEventFeeds reads each source's published format.

// The kinds of event the Events desk filters by. A source's own category decides first, then words in
// the title. Government meetings are a kind of their own, so they can be left out or shown alone.
public static partial class LocalEventKinds
{
    public const string Music = "music";
    public const string Arts = "arts";
    public const string Sports = "sports";
    public const string Family = "family";
    public const string Festivals = "festivals";
    public const string Food = "food";
    public const string Learning = "learning";
    public const string Holiday = "holiday";
    public const string Faith = "faith";
    public const string Business = "business";
    public const string Outdoors = "outdoors";
    public const string Community = "community";
    public const string Meetings = "meetings";
    public const string Other = "other";

    // In the order the chips show them.
    public static readonly IReadOnlyList<string> All =
        [Music, Arts, Sports, Festivals, Holiday, Family, Food, Learning, Community, Outdoors, Business, Faith, Meetings, Other];

    public static string Label(string kind) => kind switch
    {
        Music => "Music",
        Arts => "Arts & theatre",
        Sports => "Sports",
        Family => "Family & kids",
        Festivals => "Festivals & fairs",
        Food => "Food & markets",
        Learning => "Talks & classes",
        Holiday => "Holiday",
        Faith => "Faith",
        Business => "Business & networking",
        Outdoors => "Outdoors",
        Community => "Community",
        Meetings => "Government meetings",
        _ => "Other"
    };

    public static string Icon(string kind) => kind switch
    {
        Music => "bi-music-note-beamed",
        Arts => "bi-mask",
        Sports => "bi-trophy",
        Family => "bi-balloon",
        Festivals => "bi-stars",
        Food => "bi-basket",
        Learning => "bi-mortarboard",
        Holiday => "bi-gift",
        Faith => "bi-heart",
        Business => "bi-briefcase",
        Outdoors => "bi-tree",
        Community => "bi-people",
        Meetings => "bi-bank",
        _ => "bi-calendar-event"
    };

    public static string Classify(string title, IEnumerable<string>? categories = null, string? summary = null)
    {
        // Meetings first, from the title: "Main Street Advisory Board" is a meeting whatever else it says.
        if (MeetingWords().IsMatch(title)) return Meetings;
        foreach (var category in categories ?? [])
        {
            if (FromCategory(category) is { } kind) return kind;
        }
        foreach (var (pattern, kind) in TitleRules)
        {
            if (pattern.IsMatch(title)) return kind;
        }
        if (!string.IsNullOrWhiteSpace(summary))
        {
            foreach (var (pattern, kind) in TitleRules)
            {
                if (pattern.IsMatch(summary)) return kind;
            }
        }
        return Other;
    }

    private static string? FromCategory(string category)
    {
        var c = category.ToLowerInvariant();
        if (c.Contains("athletic") || c.Contains("sport")) return Sports;
        if (c.Contains("music") || c.Contains("concert")) return Music;
        if (c.Contains("theat") || c.Contains("perform") || c.Contains("exhibit") || c.Contains("art")) return Arts;
        if (c.Contains("festival") || c.Contains("fair")) return Festivals;
        if (c.Contains("market") || c.Contains("food")) return Food;
        if (c.Contains("education") || c.Contains("workshop") || c.Contains("class") || c.Contains("lecture") || c.Contains("field trip")) return Learning;
        if (c.Contains("veteran") || c.Contains("volunteer") || c.Contains("community")) return Community;
        if (c.Contains("holiday")) return Holiday;
        if (c.Contains("network") || c.Contains("business") || c.Contains("chamber")) return Business;
        return null;
    }

    // A public body's meeting: named as one, or a title that ends with the body ("Planning Commission",
    // "Downtown Development Authority", "Main Street Promotions Committee").
    [GeneratedRegex(@"\b(city council|county commission|commission meeting|commissioners|council meeting|work session|board meeting|advisory board|board of (?:education|commissioners|zoning|appeals|directors)|planning commission|planning (?:and|&) zoning|zoning|public hearing|authority meeting|preservation commission|committee meeting|town hall meeting)\b|\b(?:commission|authority|committee|council|board)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingWords();

    private static readonly (Regex Pattern, string Kind)[] TitleRules =
    [
        (Words(@"christmas|santa|holiday|tree lighting|new year|thanksgiving|halloween|trunk or treat|easter|fourth of july|4th of july|independence day|red, white|juneteenth|hanukkah|kwanzaa|buzzard drop|winter wonderland|festival of trees|lights|light show|candy cane|nutcracker market"), Holiday),
        (Words(@"vs\.?|basketball|football|baseball|softball|soccer|volleyball|tennis|golf|wrestling|rodeo|5k|10k|marathon|fun run|race|tournament|cheer|swim meet|pickleball"), Sports),
        (Words(@"chamber|networking|ribbon cutting|business after hours|luncheon|job fair|career fair|hiring event|small business"), Business),
        (Words(@"concert|live music|band|symphony|orchestra|choir|chorale|jazz|blues|bluegrass|gospel concert|tribute|dj|open mic|karaoke|music"), Music),
        (Words(@"theatre|theater|musical|broadway|ballet|nutcracker|dance|comedy|comedian|opera|play|art|arts|exhibit|exhibition|gallery|film|movie|screening|poetry"), Arts),
        (Words(@"festival|fest|fair|carnival|parade|expo"), Festivals),
        (Words(@"farmers market|market|food truck|soul food|tasting|wine|beer|brew|bbq|barbecue|chili|cook-?off|crawfish|brunch|dinner|happy hour|thirsty"), Food),
        (Words(@"class|classes|workshop|seminar|lecture|talk|training|course|webinar|info session|information session|book club|scam|tutorial|lesson"), Learning),
        (Words(@"kids|children|child|family|storytime|story time|toddler|teen|youth|camp|easter egg|lego"), Family),
        (Words(@"church|worship|prayer|gospel|bible|mass"), Faith),
        (Words(@"hike|trail|park cleanup|garden|nature|fishing|kayak|bird|outdoor|campout|star party|walking tour|riding tour|bike tour|tour|tours"), Outdoors),
        (Words(@"volunteer|fundraiser|benefit|blood drive|food drive|toy drive|clean-?up|veterans|memorial|ceremony|stuff the|meet and greet|library"), Community)
    ];

    private static Regex Words(string alternatives) =>
        new($@"(?<![\w]){"("}{alternatives}{")"}(?![\w])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
}

// What the Events desk asks for: the days (inclusive, local), and optionally a kind, a town and words.
// An event that runs across the range (an exhibit from October to March) counts on every day of it.
// Without a kind, government meetings are left out unless IncludeMeetings (the desk loads everything
// once and filters as chips are clicked).
public sealed record LocalEventQuery(DateOnly From, DateOnly To, string Kind = "", string Town = "", string Text = "", bool IncludeMeetings = false)
{
    public bool Matches(CivicEvent item, TimeZoneInfo zone)
    {
        if (item.StartAt is not { } start) return false;
        var first = LocalEventDates.LocalDate(start, zone);
        var last = item.EndAt is { } end && end > start ? LocalEventDates.LocalDate(LocalEventDates.LastMoment(end, item.AllDay), zone) : first;
        if (first > To || last < From) return false;
        if (Kind.Length > 0 && !string.Equals(item.Kind, Kind, StringComparison.Ordinal)) return false;
        if (Kind.Length == 0 && item.Kind == LocalEventKinds.Meetings && !IncludeMeetings) return false;
        if (Town.Length > 0 && !string.Equals(item.City, Town, StringComparison.OrdinalIgnoreCase)) return false;
        if (Text.Trim() is { Length: > 0 } words)
        {
            var haystack = $"{item.Title} {item.Location} {item.City} {item.Summary} {item.Source}";
            if (!words.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => haystack.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
                return false;
        }
        return true;
    }
}

public static class LocalEventDates
{
    // Middle Georgia's clock: every source is local, and the desk reads days in it.
    public static TimeZoneInfo Eastern { get; } = FindEastern();

    private static TimeZoneInfo FindEastern()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("Eastern (fixed)", TimeSpan.FromHours(-5), "Eastern", "Eastern");
    }

    public static DateOnly LocalDate(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    // An all-day event's end is the next midnight (iCal's DTEND is exclusive): its last day is the one before.
    public static DateTimeOffset LastMoment(DateTimeOffset end, bool allDay) => allDay ? end.AddMinutes(-1) : end;

    // Local midnight of a day, as an instant.
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    // Saturday and Sunday of this weekend (today, when it's the weekend).
    public static (DateOnly From, DateOnly To) ThisWeekend(DateOnly today) => today.DayOfWeek switch
    {
        DayOfWeek.Saturday => (today, today.AddDays(1)),
        DayOfWeek.Sunday => (today, today),
        _ => (today.AddDays(DayOfWeek.Saturday - today.DayOfWeek), today.AddDays(DayOfWeek.Saturday - today.DayOfWeek + 1))
    };
}

public static partial class LocalEventText
{
    // The key an event keeps between reads: its title and start, as some feeds regenerate their ids.
    public static string KeyFor(string title, DateTimeOffset start) =>
        $"{Normalize(title)}|{start.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}";

    // Lower-case letters and digits only, for matching the same event listed by two sources.
    public static string Normalize(string title)
    {
        var builder = new StringBuilder(title.Length);
        foreach (var c in title.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) builder.Append(c);
        }
        return builder.ToString();
    }

    // Plain text from a feed's HTML or iCal description, cut at a word near maxLength.
    public static string Plain(string? html, int maxLength = 400)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        // Block tags (paragraphs, breaks) part words; inline ones (bold, links) don't: "<strong>Perry</strong>-style".
        var text = System.Net.WebUtility.HtmlDecode(Tags().Replace(BlockTags().Replace(html, " "), string.Empty));
        text = Whitespace().Replace(text.Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase), " ").Trim();
        // A tag removed before punctuation ("<strong>Perry</strong>.") leaves "Perry ."
        text = SpaceBeforePunctuation().Replace(text, "$1");
        if (text.Length <= maxLength) return text;
        var cut = text.LastIndexOf(' ', maxLength);
        return text[..(cut > maxLength / 2 ? cut : maxLength)].TrimEnd(',', ';', ':', '-', ' ') + "…";
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"</?(?:p|div|br|li|ul|ol|h[1-6]|tr|td|th|table|section|article|blockquote|hr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\s+([.,;:!?])")]
    private static partial Regex SpaceBeforePunctuation();
}

// One source the Events desk reads, as the desk lists it.
public sealed record LocalEventSourceStatus(string Name, string Town, string Url, int Upcoming, DateTimeOffset? LastSeenAt);

public interface ILocalEventsService
{
    // The events on the asked-for days, earliest first, each listed once when two sources carry it.
    Task<IReadOnlyList<CivicEvent>> FindAsync(LocalEventQuery query, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalEventSourceStatus>> SourcesAsync(CancellationToken cancellationToken = default);
}

// The Events desk's view, kept in the address (?desk=events&when=range&from=...&type=music&town=Perry).
public sealed record LocalEventsBrowseState(
    string When = LocalEventsBrowse.Upcoming,
    DateOnly? Day = null,
    DateOnly? From = null,
    DateOnly? To = null,
    string Kind = "",
    string Town = "",
    string Text = "");

public static class LocalEventsBrowse
{
    public const string Upcoming = "upcoming";
    public const string Today = "today";
    public const string Weekend = "weekend";
    public const string Day = "day";
    public const string Range = "range";
    public const int UpcomingDays = 30;
    public const int MaxRangeDays = 366;

    public static readonly IReadOnlyList<(string Key, string Label)> WhenOptions =
        [(Upcoming, "Next 30 days"), (Today, "Today"), (Weekend, "This weekend"), (Day, "Pick a day"), (Range, "Date range")];

    // The four places Grant asked for come first; any other town with events follows.
    public static readonly IReadOnlyList<string> HomeTowns = [CivicPlaces.Perry, CivicPlaces.WarnerRobins, CivicPlaces.Kathleen, CivicPlaces.Macon];

    public static (DateOnly From, DateOnly To) Window(LocalEventsBrowseState state, DateOnly today)
    {
        switch (state.When)
        {
            case Today:
                return (today, today);
            case Weekend:
                return LocalEventDates.ThisWeekend(today);
            case Day:
                return (state.Day ?? today, state.Day ?? today);
            case Range:
                var from = state.From ?? today;
                var to = state.To ?? from.AddDays(6);
                if (to < from) (from, to) = (to, from);
                return (from, to.DayNumber - from.DayNumber > MaxRangeDays ? from.AddDays(MaxRangeDays) : to);
            default:
                return (today, today.AddDays(UpcomingDays));
        }
    }

    public static string Url(LocalEventsBrowseState state)
    {
        var parts = new List<string> { "desk=events" };
        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) parts.Add($"{name}={Uri.EscapeDataString(value.Trim())}");
        }
        if (state.When != Upcoming) Add("when", state.When);
        if (state.When == Day) Add("day", state.Day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (state.When == Range)
        {
            Add("from", state.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Add("to", state.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        Add("type", state.Kind);
        Add("town", state.Town);
        Add("q", state.Text);
        return "admin/government-intelligence?" + string.Join('&', parts);
    }

    public static LocalEventsBrowseState Parse(Func<string, string?> query)
    {
        var when = query("when")?.Trim().ToLowerInvariant() ?? Upcoming;
        if (!WhenOptions.Any(option => option.Key == when)) when = Upcoming;
        var kind = query("type")?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!LocalEventKinds.All.Contains(kind)) kind = string.Empty;
        return new LocalEventsBrowseState(when, Date(query("day")), Date(query("from")), Date(query("to")), kind,
            query("town")?.Trim() ?? string.Empty, query("q")?.Trim() ?? string.Empty);
    }

    public static DateOnly? Date(string? text) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    // "Today, 05-12-26", "Tomorrow, 06-12-26", "Monday 07-12-26" (the app's date rule).
    public static string Heading(DateOnly day, DateOnly today)
    {
        var date = day.ToString("dd-MM-yy", CultureInfo.InvariantCulture);
        if (day == today) return $"Today, {date}";
        if (day == today.AddDays(1)) return $"Tomorrow, {date}";
        return $"{day.ToString("dddd", CultureInfo.InvariantCulture)} {date}";
    }

    // The window in words, under the chips.
    public static string Describe(DateOnly from, DateOnly to) =>
        from == to
            ? from.ToString("dddd dd-MM-yy", CultureInfo.InvariantCulture)
            : $"{from.ToString("dd-MM-yy", CultureInfo.InvariantCulture)} to {to.ToString("dd-MM-yy", CultureInfo.InvariantCulture)}";
}
