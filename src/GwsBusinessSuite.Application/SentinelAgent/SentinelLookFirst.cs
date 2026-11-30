using GwsBusinessSuite.Application.SuiteSearch;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Look things up before answering (30-11-26, plan sentinelgpt-model-intelligence unit 6). A small model
// often answers a question about the person's own data without calling search_app; this runs the same
// suite search first (the same access rules: it searches as the person) and puts the best matches in
// front of the model, so it answers from the records instead of guessing.
public static class SentinelLookFirst
{
    public const int Shown = 5;
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);

    // Areas holding the person's own records (not research, memory, public news or civic data).
    private static readonly HashSet<string> DataAreas = new(StringComparer.Ordinal)
    {
        "crm", "boards", "sentinel", "databases", "support", "billing", "blog", "site", "time", "scheduling",
        "forms", "mail", "comments", "automations", "reach", "media"
    };

    private static readonly HashSet<string> OwnWords = new(StringComparer.Ordinal) { "my", "our", "we", "us", "me", "mine", "ours" };

    // About the person's own data: a data area is in play, or the question speaks of "my", "our", "we".
    public static bool Wanted(string message, IReadOnlyCollection<string> offeredAreas)
    {
        var text = message.Trim();
        var words = text.ToLowerInvariant().Split((char[])[' ', '\n', '\t', ',', '.', '?', '!', ';', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (text.StartsWith('/') || words.Length < 4) return false;
        return offeredAreas.Any(DataAreas.Contains) || words.Any(OwnWords.Contains);
    }

    // The suite search matches each of its kinds as one piece of text, so a whole sentence rarely
    // matches: search the message's most distinctive words one at a time and rank what comes back by
    // how many of them it matched. Nothing when it takes longer than Wait.
    public static async Task<IReadOnlyList<SuiteSearchResult>> FindAsync(ISuiteSearchService search, string message, string username,
        CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(Wait);
        var hits = new Dictionary<string, (SuiteSearchResult Result, int Matched, int First)>(StringComparer.Ordinal);
        var order = 0;
        try
        {
            foreach (var word in SentinelChatMemory.Keywords(message, 3))
            {
                foreach (var result in await search.SearchAsync(word, username, Shown, wait.Token))
                {
                    hits[result.Url] = hits.TryGetValue(result.Url, out var seen) ? seen with { Matched = seen.Matched + 1 } : (result, 1, order++);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Too slow: answer without it, as before.
        }
        return hits.Values.OrderByDescending(hit => hit.Matched).ThenBy(hit => hit.First).Take(Shown).Select(hit => hit.Result).ToList();
    }

    public static string Describe(IReadOnlyList<SuiteSearchResult> found) =>
        "What I found in the app for this request (the person's own records, searched as them). Use these if they answer it, "
        + "say which record a fact came from, and don't invent records that aren't here:\n"
        + string.Join('\n', found.Select(result =>
            $"- {result.Title} ({result.Category}){(string.IsNullOrWhiteSpace(result.Subtitle) ? "" : ": " + result.Subtitle)} [{result.Url}]"));
}
