using System.Globalization;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Application.SentinelAgent;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// Civic Watch for the agent (29-11-26, /events): local events in Perry, Warner Robins, Kathleen and
// Macon by day, range, kind or town (the Events desk's own store), the public meeting calendar, and
// the bills you watch. Civic Watch is open to everyone signed in, and so are these.
public sealed class CivicAgentTools(
    ILocalEventsService events,
    IGovernmentIntelligenceService government,
    ICivicWatchService civic,
    TimeProvider time) : ISentinelAgentToolset
{
    private const int MaxEvents = 40;
    private const int MaxRangeDays = 92;

    public SentinelAgentArea Area { get; } = new("civic", "Civic Watch: local events, public meetings and watched bills",
        ["event", "what's on", "things to do", "concert", "festival", "meeting", "council", "commission", "bill", "civic",
         "perry", "warner robins", "kathleen", "macon", "weekend"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "find_local_events",
            "Events in Perry, Warner Robins, Kathleen and Macon (concerts, games, festivals, shows, exhibits, classes, holiday events and more) between two dates, optionally of one kind, in one town, or matching words. Government meetings only when kind is \"meetings\".",
            SentinelAgentJson.Schema(
                ("from", "string", "First day, yyyy-MM-dd (default today)", false),
                ("to", "string", "Last day, yyyy-MM-dd (default 7 days on)", false),
                ("kind", "string", "One of: " + string.Join(", ", LocalEventKinds.All), false),
                ("town", "string", "Perry, Warner Robins, Kathleen, Macon or another nearby town", false),
                ("words", "string", "Words to match in the title, place or summary", false)),
            SentinelAgentRisk.Read, [],
            args => $"Finding local events{(args.OptionalText("town") is { } town ? $" in {town}" : "")}",
            FindEventsAsync),
        new SentinelAgentTool(
            "list_civic_meetings",
            "The public meeting calendar for Houston County and the towns around it: council, commission and board meetings with dates and places.",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, [],
            _ => "Reading the meeting calendar",
            MeetingsAsync),
        new SentinelAgentTool(
            "list_watched_bills",
            "The Georgia and federal bills being watched: each one's latest status and when it last changed.",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, [],
            _ => "Reading the watched bills",
            BillsAsync)
    ];

    private async Task<SentinelAgentToolResult> FindEventsAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var today = LocalEventDates.LocalDate(time.GetUtcNow(), LocalEventDates.Eastern);
        var from = Day(args.OptionalText("from")) ?? today;
        var to = Day(args.OptionalText("to")) ?? from.AddDays(7);
        if (to < from) (from, to) = (to, from);
        if (to.DayNumber - from.DayNumber > MaxRangeDays) to = from.AddDays(MaxRangeDays);
        var kind = Kind(args.OptionalText("kind"));
        var query = new LocalEventQuery(from, to, kind, args.OptionalText("town")?.Trim() ?? string.Empty, args.OptionalText("words")?.Trim() ?? string.Empty);
        var found = await events.FindAsync(query, ct);
        return SentinelAgentToolResult.Of(new
        {
            from = from.ToString("dd-MM-yy", CultureInfo.InvariantCulture),
            to = to.ToString("dd-MM-yy", CultureInfo.InvariantCulture),
            count = found.Count,
            events = found.Take(MaxEvents).Select(e =>
            {
                var start = TimeZoneInfo.ConvertTime(e.StartAt!.Value, LocalEventDates.Eastern);
                return new
                {
                    day = start.ToString("ddd dd-MM-yy", CultureInfo.InvariantCulture),
                    time = e.AllDay ? "all day" : start.ToString("HH:mm", CultureInfo.InvariantCulture),
                    title = e.Title,
                    kind = LocalEventKinds.Label(e.Kind),
                    town = e.City,
                    place = e.Location,
                    source = e.Source,
                    link = e.Url
                };
            }),
            more = found.Count > MaxEvents ? $"{found.Count - MaxEvents} more on the Events desk" : null,
            desk = LocalEventsBrowse.Url(new LocalEventsBrowseState(LocalEventsBrowse.Range, From: from, To: to, Kind: kind, Town: query.Town)),
            note = found.Count == 0 ? "Nothing listed for those days. Try wider dates or another kind." : null
        });
    }

    private async Task<SentinelAgentToolResult> MeetingsAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var snapshot = await government.GetSnapshotAsync(false, ct);
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        var meetings = snapshot.Community.Meetings
            .Where(m => m.MeetingDate is null || m.MeetingDate >= today)
            .OrderBy(m => m.MeetingDate ?? DateOnly.MaxValue)
            .Take(20)
            .Select(m => new { title = m.Title, date = m.MeetingDate?.ToString("ddd dd-MM-yy", CultureInfo.InvariantCulture), place = m.Location, source = m.Source, link = m.Url });
        return SentinelAgentToolResult.Of(new { meetings });
    }

    private async Task<SentinelAgentToolResult> BillsAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var bills = await civic.ListWatchedBillsAsync(ct);
        return SentinelAgentToolResult.Of(new
        {
            bills = bills.Select(b => new
            {
                bill = b.Label,
                b.Jurisdiction,
                b.Title,
                status = b.LatestStatus,
                statusDate = b.LatestStatusDate,
                lastChanged = b.LastChangedAt?.ToLocalTime().ToString("dd-MM-yy", CultureInfo.InvariantCulture),
                link = b.OfficialUrl
            }),
            note = bills.Count == 0 ? "No bills are being watched. Add one on Civic Watch's State or Federal desk." : null
        });
    }

    private static DateOnly? Day(string? text) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    // A kind as given ("music", "Arts & theatre", "sports"), else none.
    private static string Kind(string? text)
    {
        var asked = text?.Trim().ToLowerInvariant() ?? string.Empty;
        if (asked.Length == 0) return string.Empty;
        return LocalEventKinds.All.FirstOrDefault(k => k == asked
                   || LocalEventKinds.Label(k).Contains(asked, StringComparison.OrdinalIgnoreCase)
                   || asked.Contains(k, StringComparison.Ordinal))
               ?? string.Empty;
    }
}
