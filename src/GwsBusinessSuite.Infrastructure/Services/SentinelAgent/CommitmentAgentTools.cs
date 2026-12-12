using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// The commitments ledger in chat (12-12-26, SentinelGPT operator plan 1.2): "what did I promise Acme?",
// "remind me I owe Dana the contract by Friday", "I sent the quote". The person's own ledger only.
public sealed class CommitmentAgentTools(IAppDbContext db, TimeProvider time) : ISentinelAgentToolset
{
    public SentinelAgentArea Area { get; } = new("commitments", "promises the person made or was made: what they owe whom and by when, and what others owe them",
        ["promise", "promised", "commitment", "commitments", "i owe", "owe me", "owes me", "follow up", "follow-up", "what did i say i'd", "get back to", "due by"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "list_commitments",
            "List the person's commitments: what they promised (mine) and what others promised them (theirs), with who, due dates and where each was found. " +
            "Optionally only those mentioning some words, such as a client's name.",
            SentinelAgentJson.Schema(("words", "string", "Optional words to look for in what, who or where", false),
                ("include_closed", "boolean", "Also list ones marked done or dropped", false)),
            SentinelAgentRisk.Read, [],
            _ => "Looking at your commitments",
            ListAsync),
        new SentinelAgentTool(
            "add_commitment",
            "Add a commitment to the person's ledger, when they say they promised something or someone promised them something.",
            SentinelAgentJson.Schema(("what", "string", "What will be done, short, starting with a verb: \"send the quote\"", true),
                ("direction", "string", "mine (the person promised it) or theirs (someone promised it to them)", true),
                ("who", "string", "The other person or company", false),
                ("due", "string", "Optional due date as yyyy-MM-dd", false)),
            SentinelAgentRisk.Change, [],
            args => $"Adding: {args.OptionalText("what")}",
            AddAsync,
            UndoAddAsync),
        new SentinelAgentTool(
            "commitment_done",
            "Mark one of the person's commitments done, by its id from list_commitments.",
            SentinelAgentJson.Schema(("id", "string", "The commitment's id", true)),
            SentinelAgentRisk.Change, [],
            _ => "Marking it done",
            (args, context, ct) => CloseAsync(args, context, SentinelCommitments.Done, ct),
            ReopenAsync),
        new SentinelAgentTool(
            "drop_commitment",
            "Drop one of the person's commitments (it no longer applies), by its id from list_commitments.",
            SentinelAgentJson.Schema(("id", "string", "The commitment's id", true)),
            SentinelAgentRisk.Change, [],
            _ => "Dropping it",
            (args, context, ct) => CloseAsync(args, context, SentinelCommitments.Dropped, ct),
            ReopenAsync)
    ];

    private async Task<SentinelAgentToolResult> ListAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var rows = await SentinelCommitments.ListAsync(db, context.User.Username, args.Flag("include_closed", false), ct);
        var words = SentinelTriggers.SplitWords(args.OptionalText("words"));
        if (words.Count > 0)
            rows = rows.Where(row => words.All(word => $"{row.What} {row.Who} {row.SourceTitle}".Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
        var now = time.GetUtcNow();
        var zone = time.LocalTimeZone;
        return SentinelAgentToolResult.Of(new
        {
            commitments = rows.Take(50).Select(row => new
            {
                id = row.Id,
                what = row.What,
                who = row.Who,
                direction = row.Direction == SentinelCommitments.Mine ? "you promised" : "promised to you",
                due = row.DueUnixMs is { } due ? SentinelCommitments.FormatDue(due, zone) : null,
                overdue = SentinelCommitments.IsOverdue(row, now),
                status = row.Status,
                foundIn = row.SourceTitle,
                link = row.SourceLink,
                words = row.Quote
            }),
            more = Math.Max(0, rows.Count - 50),
            page = SentinelCommitments.Link,
            note = rows.Count == 0 ? "No commitments found." : null
        });
    }

    private async Task<SentinelAgentToolResult> AddAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        long? due = null;
        if (args.OptionalText("due") is { } date)
            due = SentinelCommitments.Due(date, time.GetUtcNow(), time.LocalTimeZone)
                ?? throw new SentinelAgentToolException("Give the due date as yyyy-MM-dd, within the next two years.");
        Domain.Entities.SentinelCommitment row;
        bool added;
        try
        {
            (row, added) = await SentinelCommitments.AddAsync(db, context.User.Username, args.Text("what"), args.OptionalText("who"), args.Text("direction"),
                due, null, null, time.GetUtcNow(), ct);
        }
        catch (ArgumentException ex)
        {
            throw new SentinelAgentToolException(ex.Message);
        }
        var described = SentinelCommitments.Describe(row, time.LocalTimeZone);
        if (!added) return SentinelAgentToolResult.Of(new { alreadyThere = described });
        return SentinelAgentToolResult.Of(new { added = described },
            new SentinelAgentChange($"Commitment: {row.What}", "commitment", row.Id.ToString(), described, SentinelCommitments.Link,
                SentinelAgentJson.Serialize(new Undo(row.Id))));
    }

    private async Task UndoAddAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct) =>
        await SentinelCommitments.DeleteAsync(db, context.User.Username, SentinelAgentJson.Deserialize<Undo>(undoJson).Id, ct);

    private async Task<SentinelAgentToolResult> CloseAsync(JsonObject args, SentinelAgentToolContext context, string status, CancellationToken ct)
    {
        if (!Guid.TryParse(args.Text("id"), out var id)) throw new SentinelAgentToolException("Use an id from list_commitments.");
        var owner = SentinelCommandLibrary.Owner(context.User.Username);
        var row = await db.SentinelCommitments.AsNoTracking().FirstOrDefaultAsync(item => item.Id == id && item.OwnerUsername == owner, ct)
            ?? throw new SentinelAgentToolException("That isn't one of yours. Use an id from list_commitments.");
        await SentinelCommitments.SetStatusAsync(db, context.User.Username, id, status, time.GetUtcNow(), ct);
        var verb = status == SentinelCommitments.Done ? "Done" : "Dropped";
        return SentinelAgentToolResult.Of(new { marked = status, what = row.What },
            new SentinelAgentChange($"{verb}: {row.What}", "commitment", id.ToString(), row.What, SentinelCommitments.Link,
                SentinelAgentJson.Serialize(new Undo(id))));
    }

    private async Task ReopenAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct) =>
        await SentinelCommitments.SetStatusAsync(db, context.User.Username, SentinelAgentJson.Deserialize<Undo>(undoJson).Id, SentinelCommitments.Open, time.GetUtcNow(), ct);

    private sealed record Undo(Guid Id);
}
