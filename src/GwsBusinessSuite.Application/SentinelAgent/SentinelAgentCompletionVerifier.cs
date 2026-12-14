using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.SentinelAgent;

// A model can describe an action it never took. The application decides whether a change is
// complete from the persisted action views produced by successful tool calls.
public static class SentinelAgentCompletionVerifier
{
    private static readonly string[] MutationWords =
    [
        "add", "archive", "change", "complete", "create", "delete", "draft", "edit", "forget",
        "log", "make", "move", "publish", "remember", "rename", "reply", "reschedule", "run",
        "send", "set", "start", "stop", "trash", "turn", "update"
    ];

    public const string UnverifiedMessage =
        "I couldn't verify that any requested change was made, so I haven't marked this complete.";

    public static string Verify(string request, string modelAnswer, IReadOnlyList<SentinelAgentActionView> actions)
    {
        var changed = actions.Where(action => action.Status == SentinelAgentActionStatuses.Done
            && action.Tool != SentinelAgentRunner.PlanToolName).ToList();
        var waiting = actions.Where(action => action.Status == SentinelAgentActionStatuses.AwaitingConfirm).ToList();

        if (waiting.Count > 0 || changed.Count > 0) return modelAnswer;
        return RequestsMutation(request) && ClaimsCompletion(modelAnswer) ? UnverifiedMessage : modelAnswer;
    }

    // An instruction to SentinelGPT: a sentence that starts with a change verb, after any
    // "please" or "can you". A verb further in ("updates to make you smarter") is someone
    // talking, not asking (13-12-26: a question about recent updates got UnverifiedMessage).
    public static bool RequestsMutation(string request)
    {
        if (request.TrimStart().StartsWith("how ", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var sentence in Sentences(request))
        {
            var words = Words(sentence);
            var index = 0;
            while (index < words.Length && Lead.Contains(words[index], StringComparer.OrdinalIgnoreCase)) index++;
            if (index < words.Length && MutationWords.Contains(words[index], StringComparer.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // Politeness and framing before the verb: "please", "can you", "I want you to", "go ahead and".
    private static readonly string[] Lead =
    [
        "please", "pls", "can", "could", "would", "will", "you", "kindly", "now", "then", "also", "and",
        "just", "go", "ahead", "i", "want", "need", "to", "let's", "lets", "ok", "okay", "sentinelgpt", "hey"
    ];

    private static readonly string[] Claims =
        ["added", "completed", "created", "deleted", "done", "drafted", "made", "moved", "published", "renamed", "sent", "updated"];

    // SentinelGPT saying it did it: a sentence that opens with the claim ("Done.", "Added it to
    // To do."), "I('ve|have|just) <claim>", or "<thing> has/have been <claim>". Describing what
    // someone else did ("Claude added...") isn't a claim about this turn.
    private static bool ClaimsCompletion(string answer)
    {
        foreach (var sentence in Sentences(answer))
        {
            var words = Words(sentence);
            if (words.Length == 0) continue;
            if (IsClaim(words[0])) return true;
            for (var index = 0; index < words.Length - 1; index++)
            {
                var word = words[index];
                if (word.Equals("I", StringComparison.OrdinalIgnoreCase) || word.Equals("I've", StringComparison.OrdinalIgnoreCase))
                {
                    var next = index + 1;
                    while (next < words.Length && (words[next].Equals("have", StringComparison.OrdinalIgnoreCase) || words[next].Equals("just", StringComparison.OrdinalIgnoreCase)
                        || words[next].Equals("now", StringComparison.OrdinalIgnoreCase) || words[next].Equals("also", StringComparison.OrdinalIgnoreCase))) next++;
                    if (next < words.Length && IsClaim(words[next])) return true;
                }
                if (word.Equals("been", StringComparison.OrdinalIgnoreCase) && index > 0
                    && (words[index - 1].Equals("has", StringComparison.OrdinalIgnoreCase) || words[index - 1].Equals("have", StringComparison.OrdinalIgnoreCase))
                    && IsClaim(words[index + 1])) return true;
            }
        }
        return false;
    }

    private static bool IsClaim(string word) => Claims.Contains(word, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Sentences(string text) =>
        text.Split(['.', '!', '?', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[] Words(string sentence) =>
        sentence.Replace('\u2019', '\'').Split([' ', '\t', '\r', ',', ':', '"', '(', ')', '*'], StringSplitOptions.RemoveEmptyEntries);
}
