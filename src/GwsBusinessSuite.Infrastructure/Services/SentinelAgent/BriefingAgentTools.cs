using System.Globalization;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Boards;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// Your day in one call (29-11-26, the /brief command): cards due or overdue, tickets and follow-ups (My
// day), what's slipping (Loose ends), today's local events and the world's top stories. Each part is
// read on its own, so one that fails leaves a note instead of failing the brief.
public sealed class BriefingAgentTools(
    IKanbanBoardService boards,
    LooseEndsService looseEnds,
    ILocalEventsService localEvents,
    WorldNewsService worldNews,
    TimeProvider time) : ISentinelAgentToolset
{
    private static readonly string[] Roles = [AppRoles.Admin];

    public SentinelAgentArea Area { get; } = new("brief", "your day at a glance: what's due, slipping, on locally and in the world",
        ["brief", "my day", "agenda", "morning", "today"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "daily_brief",
            "Everything for a brief of today in one call: your cards due or overdue on every board, open tickets, CRM follow-ups, loose ends (follow-ups, invoices, tickets and deals that slipped), today's local events, and the world's top stories.",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, Roles,
            _ => "Gathering your day",
            BriefAsync)
    ];

    private async Task<SentinelAgentToolResult> BriefAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var now = time.GetLocalNow();
        var today = DateOnly.FromDateTime(now.DateTime);
        var notes = new List<string>();

        object? day = null;
        try
        {
            var mine = await boards.GetMyDayAsync(context.User.Username, ct);
            day = new
            {
                cards = mine.Cards.Take(15).Select(c => new { title = c.Card.Title, board = c.BoardTitle, column = c.Column, when = c.Bucket }),
                tickets = mine.Tickets.Take(8).Select(t => new { subject = t.Subject, t.Priority, t.Status, contact = t.ContactName, due = t.ResolutionDueAt?.ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture) }),
                followUps = mine.FollowUps.Take(8).Select(f => new { f.Name, f.Company, due = f.FollowUp.ToString("dd-MM-yy", CultureInfo.InvariantCulture) })
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("Your boards couldn't be read just now."); }

        object? slipping = null;
        try
        {
            slipping = (await looseEnds.ListAsync(ct)).Take(8).Select(l => new { l.Kind, l.Title, l.Detail });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("Loose ends couldn't be read just now."); }

        object? events = null;
        try
        {
            events = (await localEvents.FindAsync(new LocalEventQuery(today, today), ct)).Take(10).Select(e => new
            {
                time = e.AllDay ? "all day" : TimeZoneInfo.ConvertTime(e.StartAt!.Value, LocalEventDates.Eastern).ToString("HH:mm", CultureInfo.InvariantCulture),
                e.Title,
                town = e.City,
                kind = LocalEventKinds.Label(e.Kind)
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("Local events couldn't be read just now."); }

        object? world = null;
        try
        {
            world = worldNews.TopEvents(24).Take(5).Select(e => new { headline = e.Headline ?? e.Title, outlets = e.OutletCount, countries = e.Countries.Take(4) });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("World News couldn't be read just now."); }

        return SentinelAgentToolResult.Of(new
        {
            today = now.ToString("dddd dd-MM-yy", CultureInfo.InvariantCulture),
            myDay = day,
            slipping,
            localEventsToday = events,
            topWorldStories = world,
            notes = notes.Count == 0 ? null : notes
        });
    }
}
