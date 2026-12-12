using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.Application.SentinelAgent;

// What the operator needs from the runner (12-12-26, operator plan 2-6): run the exact tool call a person
// approved on a card, as them, recorded like any other change so Undo works; and learn from Confirm and
// Undo (earned trust goes up and down, corrections become playbook lessons).
public sealed partial class SentinelAgentRunner
{
    public sealed record ApprovedRun(SentinelAgentActionView Action, string? ObjectId, string ForModel);

    // The person approved this call on a card (or a rehearsal replays it): it runs whatever its risk,
    // because the approval is their Confirm.
    public async Task<ApprovedRun> RunApprovedAsync(SentinelAgentUser user, Guid conversationId, string toolName, string argumentsJson,
        CancellationToken cancellationToken)
    {
        await using var scope = ScopeFor(user);
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var tools = ToolsFor(scope.ServiceProvider, user);
        if (!tools.TryGetValue(toolName, out var tool)) throw new InvalidOperationException($"You can't use {toolName}.");
        var arguments = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson) as JsonObject ?? [];
        var at = time.GetUtcNow();
        var action = new SentinelAgentAction
        {
            ConversationId = conversationId, Tool = toolName, ArgumentsJson = arguments.ToJsonString(), Summary = tool.Describe(arguments),
            CreatedAt = at, CreatedBy = user.Username
        };
        SentinelAgentToolResult result;
        try
        {
            result = await tool.RunAsync(arguments, new SentinelAgentToolContext(user, conversationId), cancellationToken);
        }
        catch (SentinelAgentToolException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        Apply(action, result.Change);
        action.Status = SentinelAgentActionStatuses.Done;
        db.SentinelAgentActions.Add(action);
        await db.SaveChangesAsync(cancellationToken);
        return new ApprovedRun(View(action, tool), result.Change?.ObjectId, result.ForModel);
    }

    public SentinelAgentRisk? RiskOf(SentinelAgentUser user, string toolName)
    {
        using var scope = ScopeFor(user);
        return ToolsFor(scope.ServiceProvider, user).TryGetValue(toolName, out var tool) ? tool.Risk : null;
    }

    // Level-2 chat changes don't interrupt the conversation with an action card. They are kept in
    // the same morning deck as overnight work, with the original action id so Undo still works.
    private async Task AddQuietSummaryAsync(IAppDbContext db, SentinelAgentUser user, SentinelAgentAction action,
        SentinelAgentChange change, CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        db.SentinelDecisions.Add(new SentinelDecision
        {
            OwnerUsername = user.Username,
            Deck = SentinelNightShift.Deck(time.GetLocalNow()),
            Kind = change.ObjectKind,
            Title = change.Summary,
            Evidence = "Started from SentinelGPT chat under earned trust.",
            Link = change.Link,
            DedupeKey = $"chat:{action.Id:N}",
            Status = SentinelDecisionStatuses.DoneOvernight,
            AtUnixMs = at.ToUnixTimeMilliseconds(),
            DecidedAtUnixMs = at.ToUnixTimeMilliseconds(),
            Outcome = change.Summary,
            ActionId = action.Id,
            CreatedAt = at,
            CreatedBy = user.Username
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    // Undo by action id for the operator (a card done overnight). Same rules as the panel's Undo.
    public Task<SentinelAgentActionView> UndoActionAsync(Guid actionId, SentinelAgentUser user, CancellationToken cancellationToken) =>
        UndoAsync(actionId, user, cancellationToken);

    // Called after a Confirm card is answered: an approval counts toward trust; a decline is a lesson.
    private async Task LearnFromConfirmAsync(IAppDbContext db, SentinelAgentAction action, ISentinelAgentTool? tool, bool approved,
        SentinelAgentUser user, CancellationToken cancellationToken)
    {
        if (action.Tool == PlanToolName) return;
        var at = time.GetUtcNow();
        if (approved)
        {
            var trust = await SentinelTrustLevels.GetAsync(db, user.Username, action.Tool, at, cancellationToken);
            SentinelTrustLevels.Approve(trust, SentinelTrustLevels.Cap(tool?.Risk, action.Tool), at);
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            await SentinelPlaybooks.RecordLessonAsync(db, user.Username, SentinelPlaybooks.Sources.Declined,
                SentinelPlaybooks.FromDecline(action.Tool, action.Summary), action.ArgumentsJson, at, cancellationToken);
        }
    }

    // Called after an Undo: trust drops a level and the correction becomes a lesson.
    private async Task LearnFromUndoAsync(IAppDbContext db, SentinelAgentAction action, string? request, SentinelAgentUser user,
        CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        var trust = await SentinelTrustLevels.GetAsync(db, user.Username, action.Tool, at, cancellationToken);
        SentinelTrustLevels.Revert(trust, $"you undid \"{SentinelNightShift.Clip(action.Summary, 120)}\"", at);
        await db.SaveChangesAsync(cancellationToken);
        await SentinelPlaybooks.RecordLessonAsync(db, user.Username, SentinelPlaybooks.Sources.Undo,
            SentinelPlaybooks.FromUndo(action.Tool, action.Summary, request), action.ArgumentsJson, at, cancellationToken);
    }
}
