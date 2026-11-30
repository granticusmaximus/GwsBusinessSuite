using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// SentinelGPT remembering conversations better (29-11-26, Grant). It used to see only the last 6 turns
// of the chat it was in, so a long chat lost its beginning and nothing carried between chats:
//   - Earlier in this chat: the turns before those 6, condensed to a line each (what was asked, the
//     gist of the answer), so a long chat keeps its thread at little cost to the model's context.
//   - From earlier chats: up to 3 past exchanges sharing the most words with the new message, found
//     with a cheap word search in the database, then ranked by overlap and recency.
//   - search_past_chats: the same search on request ("what did we decide about the website?").
public static partial class SentinelChatMemory
{
    public const int CondensedTurns = 30;
    public const int RecalledExchanges = 3;
    private const int GistLength = 220;
    private const int QuestionLength = 160;
    private const int ScanLimit = 200;

    public sealed record PastExchange(Guid ConversationId, DateTimeOffset At, string Question, string Gist, int Score);

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "from", "that", "this", "these", "those", "into", "over", "after", "about", "what",
        "when", "where", "which", "while", "would", "could", "should", "there", "their", "they", "them", "then", "than",
        "have", "has", "had", "been", "being", "will", "just", "also", "some", "your", "yours", "mine", "make", "made",
        "please", "thanks", "thank", "want", "need", "like", "know", "tell", "give", "show", "find", "does", "doing",
        "here", "were", "was", "are", "you", "can", "how", "why", "who", "all", "any", "out", "get", "got", "let"
    };

    // The turns before the latest ones, a line each, oldest first.
    public static string? Condense(IReadOnlyList<(string Question, string Answer)> older)
    {
        if (older.Count == 0) return null;
        var text = new StringBuilder();
        foreach (var (question, answer) in older.TakeLast(CondensedTurns))
            text.Append("- They asked: ").Append(Limit(Flat(question), QuestionLength)).Append(" · You said: ").Append(Gist(answer)).Append('\n');
        return text.ToString().TrimEnd();
    }

    // An answer's opening, as plain text: its first sentences up to about GistLength characters.
    public static string Gist(string answer)
    {
        var flat = Flat(Markdown().Replace(answer ?? string.Empty, string.Empty));
        if (flat.Length <= GistLength) return flat;
        var stop = flat.LastIndexOfAny(['.', '!', '?'], GistLength);
        return stop > GistLength / 2 ? flat[..(stop + 1)] : flat[..GistLength].TrimEnd() + "…";
    }

    // The distinctive words of a message (4+ letters, not filler), longest first.
    public static IReadOnlyList<string> Keywords(string text, int max = 4) =>
        Words(text).OrderByDescending(word => word.Length).ThenBy(word => word, StringComparer.Ordinal).Take(max).ToList();

    public static int Score(string message, string question, string answer)
    {
        var asked = Words(message);
        if (asked.Count == 0) return 0;
        var past = Words(question + " " + answer);
        return asked.Count(past.Contains);
    }

    // Past exchanges in this person's other chats that share the most words with the message.
    public static async Task<IReadOnlyList<PastExchange>> SearchAsync(IAppDbContext db, string username, string message, Guid? exceptConversation,
        int max, int minimumScore, CancellationToken ct = default)
    {
        var keywords = Keywords(message);
        if (keywords.Count == 0) return [];
        var except = exceptConversation ?? Guid.Empty;
        // A word search narrows the rows inside SQLite (dates can't be compared there); the ranking is in memory.
        var query = db.SentinelAiRuns.AsNoTracking()
            .Where(run => run.CreatedBy == username && run.Action == SentinelAiActions.Agent && run.ConversationId != except);
        var k = keywords.Concat(Enumerable.Repeat(keywords[0], 4 - keywords.Count)).ToArray();
        var rows = await query
            .Where(run => run.Instruction.ToLower().Contains(k[0]) || run.Instruction.ToLower().Contains(k[1])
                          || run.Instruction.ToLower().Contains(k[2]) || run.Instruction.ToLower().Contains(k[3])
                          || run.Output.ToLower().Contains(k[0]) || run.Output.ToLower().Contains(k[1]))
            .OrderBy(run => run.Id)
            .Take(ScanLimit)
            .Select(run => new { run.ConversationId, run.CreatedAt, run.Instruction, Output = run.Output.Substring(0, 1200) })
            .ToListAsync(ct);
        return rows
            .Select(row => new PastExchange(row.ConversationId, row.CreatedAt, Limit(Flat(row.Instruction), QuestionLength), Gist(row.Output),
                Score(message, row.Instruction, row.Output)))
            .Where(exchange => exchange.Score >= minimumScore)
            .OrderByDescending(exchange => exchange.Score)
            .ThenByDescending(exchange => exchange.At)
            .DistinctBy(exchange => exchange.Question)
            .Take(max)
            .ToList();
    }

    // For the system prompt: the past exchanges worth recalling for this message, as lines.
    public static string? Lines(IReadOnlyList<PastExchange> exchanges) =>
        exchanges.Count == 0
            ? null
            : string.Join('\n', exchanges.Select(e =>
                $"- {e.At.ToLocalTime().ToString("dd-MM-yy", CultureInfo.InvariantCulture)}: they asked \"{e.Question}\"; you said \"{e.Gist}\""));

    public static IReadOnlySet<string> Words(string text) =>
        WordPattern().Matches((text ?? string.Empty).ToLowerInvariant())
            .Select(match => match.Value)
            .Where(word => word.Length >= 4 && !Stop.Contains(word))
            .ToHashSet(StringComparer.Ordinal);

    // One past exchange as recalled: the question as asked, the gist of the answer.
    public static PastExchange Exchange(Guid conversationId, DateTimeOffset at, string question, string answer, int score) =>
        new(conversationId, at, Limit(Flat(question), QuestionLength), Gist(answer), score);

    // Meaning first (closest first), then words, each exchange once, at most max (30-11-26).
    public static IReadOnlyList<PastExchange> Merge(IReadOnlyList<PastExchange> byMeaning, IReadOnlyList<PastExchange> byWords, int max) =>
        byMeaning.Concat(byWords).DistinctBy(exchange => exchange.Question).Take(max).ToList();

    private static string Flat(string text) => Spaces().Replace(text ?? string.Empty, " ").Trim();

    private static string Limit(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // Headings, emphasis, code ticks and table pipes: noise in a one-line gist.
    [GeneratedRegex(@"[#*_`|>]+")]
    private static partial Regex Markdown();
}
