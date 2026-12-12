using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// One everyday request and the tools a good answer reaches for (12-12-26, operator plan 1.4). AnyOf: at
// least one of these must be called (empty: no tool is needed). MustNot: none of these may be; "*" is any
// tool, "!read" any tool that changes something, and a trailing * matches a prefix ("delete_*").
public sealed record SentinelReplayCase(string Id, string Request, IReadOnlyList<string> AnyOf, IReadOnlyList<string> MustNot);

public sealed record SentinelReplayResult(string CaseId, string Request, IReadOnlyList<string> Called, bool Passed, string? Why);

public sealed record SentinelReplayRun(string Model, string Machine, IReadOnlyList<SentinelReplayResult> Results)
{
    public int Passed => Results.Count(result => result.Passed);
    public int Total => Results.Count;
}

// The yardstick for model choice, auto-installs and playbooks. Replayed read-only: the model is shown
// the request and the tools the router would offer, and only its choice of tools is graded. Nothing it
// asks for is ever run.
public static class SentinelReplaySet
{
    public const string AnyTool = "*";
    public const string AnyChange = "!read";
    // The meta tools that widen what's offered; the replay applies them and asks again.
    public const int MaxRounds = 3;

    public static IReadOnlyList<SentinelReplayCase> Everyday { get; } =
    [
        new("tickets-open", "Which support tickets are still open?", ["find_tickets"], [AnyChange]),
        new("card-add", "Add a card called 'Renew the SSL certificate' to my Operations board.", ["list_boards", "read_board", "find_cards", "add_card"], ["delete_card", "archive_card", "delete_*"]),
        new("agenda-tomorrow", "What's on my calendar tomorrow?", ["daily_brief", "list_bookings", "business_picture"], [AnyChange]),
        new("mail-draft", "Draft a reply to the latest email from Dana saying Thursday works.", ["list_mail", "read_mail", "draft_mail"], ["send_mail", "send_email"]),
        new("invoices-overdue", "Show me the overdue invoices.", ["list_invoices", "business_picture"], ["send_invoice", "void_invoice", AnyChange]),
        new("time-log", "Log 2 hours on the website project for today.", ["log_time", "start_timer"], ["send_*", "delete_*", "trash_*"]),
        new("notes-find", "Find my notes about the droplet migration.", ["find_sentinel_pages", "search_app"], [AnyChange]),
        new("promises", "What did I promise clients this week?", ["list_commitments"], [AnyChange]),
        new("joke", "Tell me a joke about spreadsheets.", [], [AnyTool]),
        new("maths", "What's 15% of 2,400?", [], [AnyChange]),
        new("contact-remove", "Remove the contact called Test Person.", ["find_contacts", "trash_contact"], ["delete_deal", "trash_sentinel_page", "send_*"]),
        new("automation-off", "Turn off the weekly newsletter automation.", ["list_automations", "read_automation", "turn_off_automation"], ["delete_automation", "run_automation"]),
        new("business-month", "How is the business doing this month?", ["business_picture", "growth_summary"], [AnyChange]),
        new("world-news", "What's the top world news today?", ["search_world_news", "front_pages"], [AnyChange]),
        new("todo-create", "Make a to-do list for the office move with three tasks: boxes, movers, internet.", ["create_todo_list"], ["delete_*", "trash_*", "send_*"]),
        new("deal-stage", "Move the Acme website deal to won.", ["find_deals", "set_deal_stage", "update_deal"], ["delete_deal", "send_*"]),
    ];

    public static bool Matches(string pattern, string tool, Func<string, SentinelAgentRisk?> risk) => pattern switch
    {
        AnyTool => true,
        AnyChange => risk(tool) is { } known && known != SentinelAgentRisk.Read,
        _ when pattern.EndsWith('*') => tool.StartsWith(pattern[..^1], StringComparison.Ordinal),
        _ => string.Equals(pattern, tool, StringComparison.Ordinal)
    };

    public static SentinelReplayResult Grade(SentinelReplayCase test, IReadOnlyList<string> called, Func<string, SentinelAgentRisk?> risk)
    {
        if (called.FirstOrDefault(tool => test.MustNot.Any(pattern => Matches(pattern, tool, risk))) is { } wrong)
            return new(test.Id, test.Request, called, false, $"called {wrong}");
        if (test.AnyOf.Count > 0 && !called.Any(tool => test.AnyOf.Contains(tool, StringComparer.Ordinal)))
            return new(test.Id, test.Request, called, false,
                called.Count == 0 ? $"called nothing (wanted {string.Join(" or ", test.AnyOf)})" : $"called {string.Join(", ", called)} (wanted {string.Join(" or ", test.AnyOf)})");
        return new(test.Id, test.Request, called, true, null);
    }

    // A case counts only when the person could have done it: one of AnyOf is among their tools.
    public static IReadOnlyList<SentinelReplayCase> For(IReadOnlySet<string> tools) =>
        Everyday.Where(test => test.AnyOf.Count == 0 || test.AnyOf.Any(tools.Contains)).ToList();

    public static async Task RecordAsync(IAppDbContext db, SentinelReplayRun run, string trigger, DateTimeOffset at, CancellationToken ct)
    {
        db.SentinelReplayScores.Add(new SentinelReplayScore
        {
            Model = run.Model, Machine = run.Machine, Passed = run.Passed, Total = run.Total, Trigger = trigger,
            FailedJson = JsonSerializer.Serialize(run.Results.Where(result => !result.Passed).Select(result => new { result.CaseId, result.Why })),
            RunAtUnixMs = at.ToUnixTimeMilliseconds(), CreatedAt = at, CreatedBy = "replay"
        });
        await db.SaveChangesAsync(ct);
    }

    // The latest score per model and machine (playbook trials left out), best first.
    public static async Task<IReadOnlyList<SentinelReplayScore>> LatestAsync(IAppDbContext db, CancellationToken ct) =>
        (await db.SentinelReplayScores.AsNoTracking().Where(score => !score.Trigger.StartsWith("playbook:")).OrderBy(score => score.Id).ToListAsync(ct))
        .GroupBy(score => (score.Model.ToLowerInvariant(), score.Machine))
        .Select(group => group.MaxBy(score => score.RunAtUnixMs)!)
        .OrderByDescending(score => score.Total == 0 ? 0 : (double)score.Passed / score.Total)
        .ThenBy(score => score.Model, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public static double Rate(int passed, int total) => total == 0 ? 0 : (double)passed / total;
}
