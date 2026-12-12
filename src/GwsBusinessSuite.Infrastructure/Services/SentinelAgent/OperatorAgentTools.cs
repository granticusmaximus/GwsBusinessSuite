using System.Globalization;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.SentinelAgent;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// A person's own decision deck and missions. SentinelOperatorService applies the owner filter to
// every read and write; there is deliberately no Admin bypass into another person's rows.
public sealed class OperatorAgentTools(SentinelOperatorService operators) : ISentinelAgentToolset
{
    private const string Link = "/admin/sentinelgpt/operator";

    public SentinelAgentArea Area { get; } = new("operator", "your decision deck and standing missions",
        ["decision", "deck", "mission", "goal", "approve", "reject"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool("list_decision_cards", "List your recent decision-deck cards, including drafts, evidence, status and ids.",
            SentinelAgentJson.Schema(("includeDecided", "boolean", "Include cards already decided", false)), SentinelAgentRisk.Read, [],
            _ => "Looking at your decision deck", ListCardsAsync),
        new SentinelAgentTool("approve_decision_card", "Approve one of your pending decision-deck cards. If it contains a draft, editedDraft can replace it first.",
            SentinelAgentJson.Schema(("cardId", "string", "The decision card id", true), ("editedDraft", "string", "Optional replacement draft", false)),
            SentinelAgentRisk.Change, [], _ => "Approving a decision card", ApproveAsync, UndoApprovalAsync),
        new SentinelAgentTool("reject_decision_card", "Reject one of your pending decision-deck cards and optionally say why.",
            SentinelAgentJson.Schema(("cardId", "string", "The decision card id", true), ("why", "string", "Optional reason", false)),
            SentinelAgentRisk.Change, [], _ => "Rejecting a decision card", RejectAsync),
        new SentinelAgentTool("list_missions", "List your standing missions, targets, latest readings and whether each is active.",
            SentinelAgentJson.Schema(), SentinelAgentRisk.Read, [], _ => "Looking at your missions", ListMissionsAsync),
        new SentinelAgentTool("add_mission", "Add a standing mission with a measurable target. Use one of the measure keys returned by list_missions.",
            SentinelAgentJson.Schema(("goal", "string", "What outcome to pursue", true), ("measure", "string", "A measure key", true),
                ("target", "number", "The numeric target", true), ("atMost", "boolean", "True when lower is better", true)),
            SentinelAgentRisk.Change, [], args => $"Adding the mission '{args.OptionalText("goal")}'", AddMissionAsync, UndoAddMissionAsync),
        new SentinelAgentTool("stop_mission", "Stop one of your active missions.",
            SentinelAgentJson.Schema(("missionId", "string", "The mission id", true)), SentinelAgentRisk.Change, [],
            _ => "Stopping a mission", StopMissionAsync)
    ];

    private async Task<SentinelAgentToolResult> ListCardsAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var cards = await operators.DeckAsync(context.User, args.Flag("includeDecided", false), ct);
        return SentinelAgentToolResult.Of(new { cards = cards.Select(row => new { id = row.Card.Id, row.Card.Kind, row.Card.Title,
            row.Card.Evidence, row.Card.Draft, row.Card.Status, row.Card.HighStakes, row.Card.Outcome, row.Card.Link, trust = SentinelTrustLevels.Label(row.TrustLevel) }) });
    }

    private async Task<SentinelAgentToolResult> ApproveAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var id = args.Id("cardId");
        var outcome = await operators.ApproveAsync(context.User, id, args.OptionalText("editedDraft"), ct);
        return SentinelAgentToolResult.Of(new { approved = id, outcome },
            new SentinelAgentChange(outcome, "decision card", id.ToString(), "Approved decision", Link, SentinelAgentJson.Serialize(new IdUndo(id))));
    }

    private async Task UndoApprovalAsync(string json, SentinelAgentToolContext context, CancellationToken ct) =>
        _ = await operators.UndoAsync(context.User, SentinelAgentJson.Deserialize<IdUndo>(json).Id, ct);

    private async Task<SentinelAgentToolResult> RejectAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var id = args.Id("cardId");
        await operators.RejectAsync(context.User, id, args.OptionalText("why"), ct);
        return SentinelAgentToolResult.Of(new { rejected = id });
    }

    private async Task<SentinelAgentToolResult> ListMissionsAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var missions = await operators.MissionsAsync(context.User, ct);
        return SentinelAgentToolResult.Of(new {
            measures = SentinelMissions.Measures.Where(measure => context.User.IsAdmin || !measure.AdminOnly)
                .Select(measure => new { measure.Key, measure.Label, measure.Unit, measure.AdminOnly }),
            missions = missions.Select(row => new { id = row.Mission.Id, row.Mission.Goal, measure = row.Mission.Measure,
                row.Mission.Target, row.Mission.AtMost, row.Mission.IsActive, row.Mission.LastValue, row.Mission.Plan,
                readings = row.Readings.Select(reading => new { reading.Value, at = DateTimeOffset.FromUnixTimeMilliseconds(reading.AtUnixMs).ToLocalTime()
                    .ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture) }) })
        });
    }

    private async Task<SentinelAgentToolResult> AddMissionAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var target = args.OptionalNumber("target") ?? throw new SentinelAgentToolException("'target' is required.");
        var mission = await operators.AddMissionAsync(context.User, args.Text("goal"), args.Text("measure"), (double)target, args.Flag("atMost", true), ct);
        return SentinelAgentToolResult.Of(new { id = mission.Id, mission.Goal },
            new SentinelAgentChange($"Added mission '{mission.Goal}'", "mission", mission.Id.ToString(), mission.Goal, Link,
                SentinelAgentJson.Serialize(new IdUndo(mission.Id))));
    }

    private async Task UndoAddMissionAsync(string json, SentinelAgentToolContext context, CancellationToken ct) =>
        await operators.StopMissionAsync(context.User, SentinelAgentJson.Deserialize<IdUndo>(json).Id, ct);

    private async Task<SentinelAgentToolResult> StopMissionAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var id = args.Id("missionId");
        await operators.StopMissionAsync(context.User, id, ct);
        return SentinelAgentToolResult.Of(new { stopped = id });
    }

    private sealed record IdUndo(Guid Id);
}
