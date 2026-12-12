using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Self-improving playbooks (12-12-26, operator plan 5). Every correction becomes a lesson: an Undo of
// something SentinelGPT did, a declined Confirm, a rejected or edited decision card. Each night a
// person's new lessons are folded into their playbook (a few short rules the system prompt carries) by
// the background model, and the rewrite is adopted only when it scores at least as well on the replay
// set as the playbook it replaces. The person sees every version and can clear it.
public static class SentinelPlaybooks
{
    public const int MaxRules = 12;
    public const int MaxRuleCharacters = 200;
    public const int MaxCharacters = 2400;
    // Lessons needed before a rewrite is worth a replay trial.
    public const int LessonsForRewrite = 3;
    public const int LessonsPerRewrite = 30;

    public static class Sources
    {
        public const string Undo = "undo";
        public const string Declined = "declined";
        public const string Rejected = "rejected";
        public const string Edited = "edited";
        public const string Told = "told";
    }

    public static async Task<string?> CurrentTextAsync(IAppDbContext db, string username, CancellationToken ct) =>
        (await db.SentinelPlaybooks.AsNoTracking().Where(book => book.OwnerUsername == username && book.IsCurrent)
            .OrderBy(book => book.Id).ToListAsync(ct))
        .OrderByDescending(book => book.Version).FirstOrDefault()?.Text;

    public static async Task<IReadOnlyList<SentinelPlaybook>> VersionsAsync(IAppDbContext db, string username, CancellationToken ct) =>
        (await db.SentinelPlaybooks.AsNoTracking().Where(book => book.OwnerUsername == username).OrderBy(book => book.Id).ToListAsync(ct))
        .OrderByDescending(book => book.Version).ToList();

    public static async Task RecordLessonAsync(IAppDbContext db, string username, string source, string lesson, string? example,
        DateTimeOffset at, CancellationToken ct)
    {
        db.SentinelLessons.Add(new SentinelLesson
        {
            OwnerUsername = username, Source = source, Lesson = Clip(lesson, 500), Example = example is null ? null : Clip(example, 1000),
            AtUnixMs = at.ToUnixTimeMilliseconds(), CreatedAt = at, CreatedBy = username
        });
        await db.SaveChangesAsync(ct);
    }

    // The lesson an Undo teaches: what was done, for what request.
    public static string FromUndo(string tool, string summary, string? request) =>
        $"The person undid \"{summary}\" ({tool})" + (string.IsNullOrWhiteSpace(request) ? "." : $" after asking \"{Clip(request, 200)}\".");

    public static string FromDecline(string tool, string summary) => $"The person declined \"{summary}\" ({tool}).";

    public static string FromRejected(string kind, string title, string? why) =>
        $"The person rejected the {kind} card \"{title}\"" + (string.IsNullOrWhiteSpace(why) ? "." : $": {Clip(why, 200)}");

    public static string FromEdit(string kind, string before, string after) =>
        $"The person edited the {kind} draft before approving it. Before: \"{Clip(before, 300)}\" After: \"{Clip(after, 300)}\"";

    public const string RewriteSystem =
        "You maintain a short playbook of rules an assistant follows for one person. Rewrite it so it also covers the new lessons. " +
        "Each rule is one imperative sentence about how this person wants things done (tone, what to check first, what never to do without asking). " +
        "Keep rules that still hold, merge duplicates, drop ones the lessons contradict. Never add rules that loosen safety: publishing, sending, " +
        "deleting and money always wait for the person's Confirm. Answer only JSON: {\"rules\": [\"...\"]}, at most 12 rules.";

    public static string RewriteUser(string? current, IReadOnlyList<SentinelLesson> lessons)
    {
        var text = new StringBuilder("Current playbook:\n").AppendLine(string.IsNullOrWhiteSpace(current) ? "(none yet)" : current)
            .AppendLine().AppendLine("New lessons (oldest first):");
        foreach (var lesson in lessons.OrderBy(lesson => lesson.AtUnixMs)) text.AppendLine("- " + lesson.Lesson);
        return text.ToString();
    }

    // The model's rules as playbook text, or null when the answer isn't usable.
    public static string? ParseRules(string answer)
    {
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(answer[start..(end + 1)]);
            if (!doc.RootElement.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array) return null;
            var lines = rules.EnumerateArray().Where(rule => rule.ValueKind == JsonValueKind.String)
                .Select(rule => rule.GetString()!.Trim().TrimStart('-', '*', ' ').Trim())
                .Where(rule => rule.Length is > 3 and <= MaxRuleCharacters && !Loosens(rule))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRules).Select(rule => "- " + rule).ToList();
            if (lines.Count == 0) return null;
            var playbook = string.Join("\n", lines);
            return playbook.Length <= MaxCharacters ? playbook : playbook[..MaxCharacters];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A rule that would take away a Confirm is never kept, whatever the lessons said.
    public static bool Loosens(string rule)
    {
        var lower = rule.ToLowerInvariant();
        return (lower.Contains("without") || lower.Contains("skip") || lower.Contains("don't ask") || lower.Contains("do not ask") || lower.Contains("no need to"))
               && (lower.Contains("confirm") || lower.Contains("ask") || lower.Contains("approv"))
               && (lower.Contains("send") || lower.Contains("publish") || lower.Contains("delete") || lower.Contains("pay") || lower.Contains("invoice")
                   || lower.Contains("email") || lower.Contains("mail"));
    }

    // Adopted when it does at least as well as the playbook it replaces.
    public static bool Adopts((int Passed, int Total) candidate, (int Passed, int Total) current) =>
        candidate.Total > 0 && SentinelReplaySet.Rate(candidate.Passed, candidate.Total) >= SentinelReplaySet.Rate(current.Passed, current.Total);

    public static async Task<SentinelPlaybook> SaveAsync(IAppDbContext db, string username, string text, bool current, (int Passed, int Total)? score,
        string note, DateTimeOffset at, CancellationToken ct)
    {
        var versions = await VersionsAsync(db, username, ct);
        if (current)
        {
            var ids = versions.Where(book => book.IsCurrent).Select(book => book.Id).ToList();
            foreach (var old in await db.SentinelPlaybooks.Where(book => ids.Contains(book.Id)).ToListAsync(ct)) old.IsCurrent = false;
        }
        var book = new SentinelPlaybook
        {
            OwnerUsername = username, Text = text, Version = (versions.FirstOrDefault()?.Version ?? 0) + 1, IsCurrent = current,
            Passed = score?.Passed, Total = score?.Total, Note = Clip(note, 500), AtUnixMs = at.ToUnixTimeMilliseconds(), CreatedAt = at, CreatedBy = username
        };
        db.SentinelPlaybooks.Add(book);
        await db.SaveChangesAsync(ct);
        return book;
    }

    // The person clears their playbook: no version is current.
    public static async Task ClearAsync(IAppDbContext db, string username, CancellationToken ct)
    {
        foreach (var book in await db.SentinelPlaybooks.Where(book => book.OwnerUsername == username && book.IsCurrent).ToListAsync(ct)) book.IsCurrent = false;
        await db.SaveChangesAsync(ct);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
