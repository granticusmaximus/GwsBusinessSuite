using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// "Tell me when the Smith invoice is paid" (30-11-26, plan sentinelgpt-model-intelligence unit 11): a
// standing question of the person's own, checked every few minutes as them (SentinelRoutineRunner), and
// told once to the bell and their phone when it happens.
public sealed class StandingQuestionAgentTools(IAppDbContext db, TimeProvider time) : ISentinelAgentToolset
{
    public SentinelAgentArea Area { get; } = new("alerts", "tell me when something happens: standing questions checked for you",
        ["tell me when", "let me know when", "notify me when", "alert me when", "tell me if", "let me know if", "watch for", "stop watching"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "watch_for",
            "Watch for something to happen in the app and tell the person once when it does (\"tell me when the Smith invoice is paid\"). It's checked every few minutes as them.",
            SentinelAgentJson.Schema(("what", "string", "What to watch for, as a short statement: \"the Smith invoice is paid\"", true),
                ("repeat", "boolean", "True to tell them every time it happens again, not just once", false)),
            SentinelAgentRisk.Change, [],
            args => $"Watching for \"{SentinelStandingQuestions.Tidy(args.OptionalText("what") ?? string.Empty)}\"",
            WatchAsync,
            UndoWatchAsync),
        new SentinelAgentTool(
            "list_watching",
            "List what the person has asked to be told about (their standing questions), with what was last found.",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, [],
            _ => "Listing what you're watching for",
            ListAsync),
        new SentinelAgentTool(
            "stop_watching",
            "Stop watching for something, by its id from list_watching.",
            SentinelAgentJson.Schema(("id", "string", "The standing question's id", true)),
            SentinelAgentRisk.Change, [],
            _ => "Stopping a standing question",
            StopAsync,
            UndoStopAsync)
    ];

    private async Task<SentinelAgentToolResult> WatchAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        SentinelStandingQuestion question;
        try
        {
            question = await SentinelStandingQuestions.AddAsync(db, context.User.Username, args.Text("what"), args.Flag("repeat", false), time.GetUtcNow(), ct);
        }
        catch (ArgumentException ex)
        {
            throw new SentinelAgentToolException(ex.Message);
        }
        return SentinelAgentToolResult.Of(new { watching = question.Question, checkedEvery = "10 minutes", repeat = question.Repeat },
            new SentinelAgentChange($"Watching for: {question.Question}", "standing question", question.Id.ToString(), question.Question,
                SentinelStandingQuestions.Link, SentinelAgentJson.Serialize(new Undo(question.Id))));
    }

    private async Task UndoWatchAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct) =>
        await SentinelStandingQuestions.DeleteAsync(db, context.User.Username, SentinelAgentJson.Deserialize<Undo>(undoJson).Id, ct);

    private async Task<SentinelAgentToolResult> ListAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var questions = await SentinelStandingQuestions.ListAsync(db, context.User.Username, ct);
        return SentinelAgentToolResult.Of(new
        {
            watching = questions.Select(q => new
            {
                id = q.Id,
                what = q.Question,
                active = q.IsActive,
                repeat = q.Repeat,
                lastFound = q.LastWhy,
                happened = q.FiredAt?.ToLocalTime().ToString("dd-MM-yy HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            }),
            note = questions.Count == 0 ? "Nothing is being watched." : null
        });
    }

    private async Task<SentinelAgentToolResult> StopAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        if (!Guid.TryParse(args.Text("id"), out var id)) throw new SentinelAgentToolException("Use an id from list_watching.");
        var owner = SentinelCommandLibrary.Owner(context.User.Username);
        var question = await db.SentinelStandingQuestions.AsNoTracking().FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == owner, ct)
            ?? throw new SentinelAgentToolException("That isn't one of yours. Use an id from list_watching.");
        await SentinelStandingQuestions.SetActiveAsync(db, context.User.Username, id, false, time.GetUtcNow(), ct);
        return SentinelAgentToolResult.Of(new { stopped = question.Question },
            new SentinelAgentChange($"Stopped watching for: {question.Question}", "standing question", id.ToString(), question.Question,
                SentinelStandingQuestions.Link, SentinelAgentJson.Serialize(new Undo(id))));
    }

    private async Task UndoStopAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct) =>
        await SentinelStandingQuestions.SetActiveAsync(db, context.User.Username, SentinelAgentJson.Deserialize<Undo>(undoJson).Id, true, time.GetUtcNow(), ct);

    private sealed record Undo(Guid Id);
}
