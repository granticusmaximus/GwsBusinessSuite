using System.Collections.Concurrent;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Recall by meaning (30-11-26, plan sentinelgpt-model-intelligence unit 7). The word search
// (SentinelChatMemory.SearchAsync) only finds an earlier chat that shares words with the new message;
// "my landlord" never found the chat about "rent with Mr. Davis". This embeds the person's recent
// exchanges (with the area router's model, on the droplet), keeps the vectors, and finds the ones closest
// in meaning. Only that person's own chats; word search alone when embeddings are slow or down.
public sealed class SentinelRecallIndex
{
    // How close counts as the same subject (cosine, embeddinggemma); calibrate with real chats.
    public const double Bar = 0.5;
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(2.5);
    private const int Recent = 200;
    private const int MaxCached = 20_000;
    private const int TextLength = 400;

    private readonly ConcurrentDictionary<Guid, float[]> _vectors = new();

    public sealed record Match(SentinelChatMemory.PastExchange Exchange, double Similarity);

    public async Task<IReadOnlyList<Match>> FindAsync(IAppDbContext db, IOllamaService embeddings, string username, string message,
        Guid? exceptConversation, int max, CancellationToken cancellationToken)
    {
        if (message.Trim().Length < 8) return [];
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(Wait);
        try
        {
            var except = exceptConversation ?? Guid.Empty;
            // The newest first (dates can't be ordered in SQLite: only ids and dates come back for this).
            var recent = (await db.SentinelAiRuns.AsNoTracking()
                    .Where(run => run.CreatedBy == username && run.Action == SentinelAiActions.Agent && run.ConversationId != except)
                    .Select(run => new { run.Id, run.CreatedAt })
                    .ToListAsync(wait.Token))
                .OrderByDescending(run => run.CreatedAt.UtcTicks)
                .Take(Recent)
                .Select(run => run.Id)
                .ToList();
            if (recent.Count == 0) return [];
            var rows = await db.SentinelAiRuns.AsNoTracking()
                .Where(run => recent.Contains(run.Id))
                .OrderBy(run => run.Id)
                .Select(run => new { run.Id, run.ConversationId, run.CreatedAt, run.Instruction, Output = run.Output.Substring(0, 1200) })
                .ToListAsync(wait.Token);

            var missing = rows.Where(row => !_vectors.ContainsKey(row.Id)).ToList();
            List<string> texts = [message.Trim(), .. missing.Select(row => Text(row.Instruction, row.Output))];
            var vectors = await embeddings.EmbedAsync(SentinelAreaRouter.Model, texts, wait.Token);
            if (vectors.Count != texts.Count) return [];
            if (_vectors.Count + missing.Count > MaxCached) _vectors.Clear();
            for (var i = 0; i < missing.Count; i++) _vectors[missing[i].Id] = vectors[i + 1];

            var query = vectors[0];
            return rows
                .Select(row => new Match(SentinelChatMemory.Exchange(row.ConversationId, row.CreatedAt, row.Instruction, row.Output, 0),
                    _vectors.TryGetValue(row.Id, out var vector) ? SentinelAreaRouter.Cosine(query, vector) : 0))
                .Where(match => match.Similarity >= Bar)
                .OrderByDescending(match => match.Similarity)
                .DistinctBy(match => match.Exchange.Question)
                .Take(max)
                .ToList();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                   && ex is OperationCanceledException or HttpRequestException or InvalidOperationException or NotSupportedException)
        {
            // Slow or no embeddings: the word search still runs.
            return [];
        }
    }

    private static string Text(string question, string answer)
    {
        var text = $"{question.Trim()} — {SentinelChatMemory.Gist(answer)}";
        return text.Length <= TextLength ? text : text[..TextLength];
    }
}
