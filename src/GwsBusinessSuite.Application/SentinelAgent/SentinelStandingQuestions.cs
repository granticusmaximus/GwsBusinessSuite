using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Standing questions, "tell me when..." (30-11-26, plan sentinelgpt-model-intelligence unit 11). Personal,
// unlike Automations (shared workflows); event-based, unlike routines (clock-based). Each is checked
// read-only as its owner every CheckEvery (SentinelRoutineRunner) and tells its owner once when the
// answer turns to yes.
public static class SentinelStandingQuestions
{
    public const int MaxPerPerson = 10;
    public const int MaxLength = 300;
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(10);
    public const string Link = "/admin/sentinelgpt/commands";

    // What the check asks the model, read-only, as the question's owner.
    public static string Prompt(string question) =>
        $"""
        Check the app now for this: "{question}".
        Has it happened? Look it up with the tools. On the first line answer only YES or NO (YES only if the
        tools show it has happened). On the second line say in one short sentence what you found.
        """;

    // The check's answer: yes, no, or null when it said neither.
    public static (bool? Yes, string Why) Read(string answer)
    {
        var lines = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return (null, string.Empty);
        var first = lines[0].Trim('*', '#', ' ', '.', ':').ToUpperInvariant();
        bool? yes = first.StartsWith("YES", StringComparison.Ordinal) ? true : first.StartsWith("NO", StringComparison.Ordinal) ? false : null;
        var why = string.Join(' ', lines.Skip(yes is null ? 0 : 1)).Trim();
        if (why.Length == 0 && yes is not null) why = lines[0].Length > 3 ? lines[0][(yes.Value ? 3 : 2)..].Trim(' ', ',', '-', ':', '.') : string.Empty;
        return (yes, why.Length <= MaxLength ? why : why[..(MaxLength - 1)] + "…");
    }

    // Due: active, and not checked within CheckEvery.
    public static bool Due(SentinelStandingQuestion question, DateTimeOffset now) =>
        question.IsActive && (question.LastCheckedAt is not { } last || now - last >= CheckEvery);

    // Throws ArgumentException with a sentence for the person when something isn't right.
    public static async Task<SentinelStandingQuestion> AddAsync(IAppDbContext db, string username, string question, bool repeat,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        var text = Tidy(question);
        if (text.Length < 5) throw new ArgumentException("Say what to watch for, such as \"the Smith invoice is paid\".");
        if (text.Length > MaxLength) throw new ArgumentException($"Keep it under {MaxLength} characters.");
        var active = await db.SentinelStandingQuestions.CountAsync(row => row.OwnerUsername == owner && row.IsActive, cancellationToken);
        if (active >= MaxPerPerson) throw new ArgumentException($"You can watch for up to {MaxPerPerson} things at once. Stop one first.");
        var row = new SentinelStandingQuestion { OwnerUsername = owner, Question = text, Repeat = repeat, CreatedAt = now, CreatedBy = owner };
        db.SentinelStandingQuestions.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        return row;
    }

    public static async Task<IReadOnlyList<SentinelStandingQuestion>> ListAsync(IAppDbContext db, string username, CancellationToken cancellationToken)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        var rows = await db.SentinelStandingQuestions.AsNoTracking().Where(row => row.OwnerUsername == owner).OrderBy(row => row.Id)
            .ToListAsync(cancellationToken);
        return rows.OrderByDescending(row => row.IsActive).ThenByDescending(row => row.CreatedAt.UtcTicks).ToList();
    }

    public static async Task SetActiveAsync(IAppDbContext db, string username, Guid id, bool active, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        if (await db.SentinelStandingQuestions.FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == owner, cancellationToken) is not { } row) return;
        row.IsActive = active;
        if (active) row.LastCheckedAt = null;
        row.UpdatedAt = now;
        row.UpdatedBy = owner;
        await db.SaveChangesAsync(cancellationToken);
    }

    public static async Task DeleteAsync(IAppDbContext db, string username, Guid id, CancellationToken cancellationToken)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        await db.SentinelStandingQuestions.Where(row => row.Id == id && row.OwnerUsername == owner).ExecuteDeleteAsync(cancellationToken);
    }

    // "tell me when the Smith invoice is paid" -> "the Smith invoice is paid".
    public static string Tidy(string question)
    {
        var text = (question ?? string.Empty).Trim().TrimEnd('.', '?', '!').Trim();
        foreach (var lead in new[] { "tell me when", "let me know when", "notify me when", "alert me when", "tell me if", "let me know if", "watch for" })
        {
            if (text.StartsWith(lead, StringComparison.OrdinalIgnoreCase)) return text[lead.Length..].Trim(' ', ',', ':');
        }
        return text;
    }
}
