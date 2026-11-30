using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Learn from misses (30-11-26, plan sentinelgpt-model-intelligence unit 9): turns their owner showed were
// wrong, kept for that person only, to mark with what should have happened and test again.
public static class SentinelMisses
{
    public const string SaidWrong = "said-wrong";
    public const string Undone = "undone";
    public const string TriedAnother = "tried-another-model";
    // ExpectedArea for "it only needed a plain answer, no tools".
    public const string NoTools = "none";
    public const int Kept = 200;

    private static readonly string[] WrongCues =
    [
        "that's wrong", "that is wrong", "thats wrong", "wrong answer", "not what i asked", "not what i meant", "no, i meant", "no i meant",
        "that's not right", "that is not right", "that's incorrect", "that is incorrect", "you got that wrong", "that isn't right"
    ];

    // The person telling SentinelGPT its last answer was wrong.
    public static bool SaysWrong(string message)
    {
        var text = message.Trim().ToLowerInvariant().Replace('’', '\'');
        return WrongCues.Any(cue => text.Contains(cue, StringComparison.Ordinal));
    }

    public static string KindLabel(string kind) => kind switch
    {
        SaidWrong => "You said it was wrong",
        Undone => "You undid its change",
        TriedAnother => "You tried another model",
        _ => kind
    };

    public static async Task RecordAsync(IAppDbContext db, string owner, Guid conversationId, string question, string answer, string? model, string kind,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var clean = Limit(question, 500);
        if (clean.Length == 0) return;
        var already = await db.SentinelMisses.AnyAsync(miss => miss.OwnerUsername == owner && miss.ConversationId == conversationId
                                                               && miss.Question == clean && miss.Kind == kind, cancellationToken);
        if (already) return;
        db.SentinelMisses.Add(new SentinelMiss
        {
            OwnerUsername = owner,
            ConversationId = conversationId,
            Question = clean,
            Answer = Limit(answer, 500),
            Model = model is null ? null : Limit(model, 200),
            Kind = kind,
            CreatedAt = time.GetUtcNow(),
            CreatedBy = owner
        });
        await db.SaveChangesAsync(cancellationToken);
        // Only the newest Kept per person.
        var all = await db.SentinelMisses.AsNoTracking().Where(miss => miss.OwnerUsername == owner).OrderBy(miss => miss.Id)
            .Select(miss => new { miss.Id, miss.CreatedAt }).ToListAsync(cancellationToken);
        var old = all.OrderByDescending(miss => miss.CreatedAt.UtcTicks).Skip(Kept).Select(miss => miss.Id).ToList();
        if (old.Count > 0) await db.SentinelMisses.Where(miss => old.Contains(miss.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    // Whether the areas a turn would now be offered include the one that should have handled it.
    public static bool Passes(string expectedArea, IReadOnlyCollection<string> offeredRoutedAreas) =>
        expectedArea == NoTools ? offeredRoutedAreas.Count == 0 : offeredRoutedAreas.Contains(expectedArea, StringComparer.OrdinalIgnoreCase);

    private static string Limit(string text, int max)
    {
        var flat = string.Join(' ', (text ?? string.Empty).Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }
}

public sealed record SentinelMissView(Guid Id, DateTimeOffset At, string Question, string Answer, string? Model, string Kind,
    string? ExpectedArea, string? ExpectedNote, bool? LastPassed, DateTimeOffset? LastTestedAt);

public sealed record SentinelAreaChoice(string Name, string About);
