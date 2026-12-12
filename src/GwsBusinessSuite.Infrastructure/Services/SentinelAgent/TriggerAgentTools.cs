using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// "Whenever a customer replies to a ticket, draft my answer" (12-12-26, SentinelGPT operator plan 1.1): a
// rule of the person's own, run read-only as them by SentinelRoutineRunner when the event happens.
public sealed class TriggerAgentTools(IAppDbContext db, TimeProvider time) : ISentinelAgentToolset
{
    public SentinelAgentArea Area { get; } = new("triggers", "when something happens in the app, have SentinelGPT do something: rules on events",
        ["whenever", "every time", "each time", "when a ticket", "when a customer", "when an invoice", "when a container", "stop doing that when", "my triggers", "my rules"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "when_this_happens",
            "Set up a rule: whenever an event of this kind happens in the app, SentinelGPT does what the person asked, read-only, and tells them. " +
            "Events: " + string.Join("; ", SentinelTriggers.Kinds.Select(kind => $"{kind.Key} ({kind.Label})")) + ".",
            SentinelAgentJson.Schema(("event", "string", "One of the event keys listed", true),
                ("instruction", "string", "What to do each time, as the person said it: \"draft my reply\"", true),
                ("words", "string", "Optional words that must all appear in the event, such as a client's name", false),
                ("cooldown_minutes", "number", "Optional: run at most this often (default 15)", false)),
            SentinelAgentRisk.Change, [],
            args => $"Setting up: when {SentinelTriggers.Kind(args.OptionalText("event"))?.Label.ToLowerInvariant() ?? "this happens"}",
            AddAsync,
            UndoAddAsync),
        new SentinelAgentTool(
            "list_triggers",
            "List the person's rules on events (what they wait for, what they do, when they last ran).",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, [],
            _ => "Listing your rules",
            ListAsync),
        new SentinelAgentTool(
            "stop_trigger",
            "Pause one of the person's rules on events, by its id from list_triggers.",
            SentinelAgentJson.Schema(("id", "string", "The rule's id", true)),
            SentinelAgentRisk.Change, [],
            _ => "Pausing a rule",
            StopAsync,
            UndoStopAsync)
    ];

    private async Task<SentinelAgentToolResult> AddAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        Domain.Entities.SentinelEventRule rule;
        try
        {
            var cooldown = args.OptionalNumber("cooldown_minutes") is { } minutes ? (int)Math.Round(minutes) : SentinelTriggers.DefaultCooldownMinutes;
            rule = await SentinelTriggers.AddAsync(db, context.User.Username, context.User.IsAdmin, args.Text("event"), args.OptionalText("words"),
                args.Text("instruction"), cooldown, time.GetUtcNow(), ct);
        }
        catch (ArgumentException ex)
        {
            throw new SentinelAgentToolException(ex.Message);
        }
        var label = SentinelTriggers.Kind(rule.EventKind)!.Label;
        return SentinelAgentToolResult.Of(new { when = label, then = rule.Instruction, words = rule.Words, atMostEvery = $"{rule.CooldownMinutes} minutes" },
            new SentinelAgentChange($"When {label.ToLowerInvariant()}: {rule.Instruction}", "rule", rule.Id.ToString(), rule.Instruction,
                SentinelTriggers.Link, SentinelAgentJson.Serialize(new Undo(rule.Id))));
    }

    private async Task UndoAddAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct) =>
        await SentinelTriggers.DeleteAsync(db, context.User.Username, SentinelAgentJson.Deserialize<Undo>(undoJson).Id, ct);

    private async Task<SentinelAgentToolResult> ListAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var rules = await SentinelTriggers.ListAsync(db, context.User.Username, ct);
        return SentinelAgentToolResult.Of(new
        {
            rules = rules.Select(rule => new
            {
                id = rule.Id,
                when = SentinelTriggers.Kind(rule.EventKind)?.Label ?? rule.EventKind,
                words = rule.Words,
                then = rule.Instruction,
                active = rule.IsActive,
                runs = rule.RunCount,
                lastRun = rule.LastRunAt?.ToLocalTime().ToString("dd-MM-yy HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                lastOutcome = rule.LastOutcome
            }),
            note = rules.Count == 0 ? "No rules yet." : null
        });
    }

    private async Task<SentinelAgentToolResult> StopAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        if (!Guid.TryParse(args.Text("id"), out var id)) throw new SentinelAgentToolException("Use an id from list_triggers.");
        var owner = SentinelCommandLibrary.Owner(context.User.Username);
        var rule = await db.SentinelEventRules.AsNoTracking().FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == owner, ct)
            ?? throw new SentinelAgentToolException("That isn't one of yours. Use an id from list_triggers.");
        await SentinelTriggers.SetActiveAsync(db, context.User.Username, id, false, time.GetUtcNow(), ct);
        return SentinelAgentToolResult.Of(new { paused = rule.Instruction },
            new SentinelAgentChange($"Paused: {rule.Instruction}", "rule", id.ToString(), rule.Instruction, SentinelTriggers.Link,
                SentinelAgentJson.Serialize(new Undo(id))));
    }

    private async Task UndoStopAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct) =>
        await SentinelTriggers.SetActiveAsync(db, context.User.Username, SentinelAgentJson.Deserialize<Undo>(undoJson).Id, true, time.GetUtcNow(), ct);

    private sealed record Undo(Guid Id);
}
