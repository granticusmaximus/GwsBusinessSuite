namespace GwsBusinessSuite.OllamaKit;

// What kind of job a prompt is, for Auto (29-11-26, plan sentinelgpt-model-intelligence unit 3).
public enum PromptKind
{
    AppAction,
    Vision,
    Code,
    Reasoning,
    Quick,
    General
}

// What the Mac tab knows about a prompt before it goes out.
public sealed record PromptSignals(string Prompt, bool HasPictures = false, bool HasFolder = false, bool IsCommand = false,
    bool DeepAnalysis = false);

// Think: turn the model's thinking on for this prompt (unit 4): a reasoning question, and the scorecard
// shows the model does better with it.
public sealed record AutoChoice(string Model, PromptKind Kind, string Reason, bool Think = false);

// Auto (29-11-26): the best model on this Mac for each prompt, from the scorecard. Rules first, so the
// choice is cheap, predictable and testable; a model is only chosen once it has been scored.
public static class ModelAuto
{
    // Switching models costs a load (seconds, and memory): stay on the loaded one unless another
    // scores at least this much better (out of 6) for the job.
    public const double SwitchMargin = 2;

    // macOS and the app need room too (Grant's Mac: 36 GB, so models up to about 26 GB).
    public const long ReservedForMacBytes = 10L * 1024 * 1024 * 1024;

    private static readonly string[] AppWords =
    [
        "board", "card", "contact", "deal", "invoice", "ticket", "page", "calendar", "meeting", "todo", "to-do", "list",
        "remind", "email", "mail", "client", "crm", "post", "blog", "automation", "workflow", "event", "schedule"
    ];

    private static readonly string[] ReasoningWords =
    [
        "why", "compare", "plan", "prove", "work out", "calculate", "how many", "how much", "step by step", "trade-off",
        "pros and cons", "should i", "which is better", "explain how"
    ];

    private static readonly string[] CodeMarks =
    [
        "```", "stack trace", "exception", "compile", "function", "method", "class ", "refactor", "regex", "sql",
        ".cs", ".js", ".ts", ".py", ".razor", ".json", "public static", "=>", "null reference"
    ];

    public static PromptKind Classify(PromptSignals signals)
    {
        var text = signals.Prompt.Trim();
        var lower = text.ToLowerInvariant();
        if (signals.HasPictures) return PromptKind.Vision;
        if (signals.IsCommand) return PromptKind.AppAction;
        if (signals.HasFolder || CodeMarks.Any(lower.Contains)) return PromptKind.Code;
        if (signals.DeepAnalysis || ReasoningWords.Any(word => lower.Contains(word, StringComparison.Ordinal)) || HasFigures(lower))
            return PromptKind.Reasoning;
        if (AppWords.Any(word => ContainsWord(lower, word))) return PromptKind.AppAction;
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 8 ? PromptKind.Quick : PromptKind.General;
    }

    public static ModelJob JobFor(PromptKind kind) => kind switch
    {
        PromptKind.AppAction => ModelJob.AppAction,
        PromptKind.Vision => ModelJob.Vision,
        PromptKind.Code => ModelJob.Code,
        PromptKind.Reasoning => ModelJob.Reasoning,
        _ => ModelJob.Answer
    };

    public static string Describe(PromptKind kind) => kind switch
    {
        PromptKind.AppAction => "app work",
        PromptKind.Vision => "pictures",
        PromptKind.Code => "code",
        PromptKind.Reasoning => "reasoning",
        PromptKind.Quick => "a quick answer",
        _ => "a general answer"
    };

    // requireTools: the Mac tab offers tools on every turn (the app's, or this Mac's for a folder), so it
    // only chooses among models that can use them. penalties: points off a (model, job) for recent
    // Retries. exclude: models not to choose (Try another model). Null when no scored model fits; the
    // caller then keeps its usual model.
    public static AutoChoice? Choose(PromptKind kind, IReadOnlyList<OllamaModelInfo> installed, IReadOnlyDictionary<string, ModelScore> scores,
        IReadOnlyCollection<string> loaded, long memoryBudgetBytes, bool requireTools = true,
        IReadOnlyDictionary<string, double>? penalties = null, IReadOnlyCollection<string>? exclude = null)
    {
        var job = JobFor(kind);
        var candidates = installed
            .Where(model => model.SupportsChat && (!requireTools || model.SupportsTools))
            .Where(model => kind != PromptKind.Vision || model.SupportsVision)
            .Where(model => model.SizeBytes is not { } size || size <= memoryBudgetBytes)
            .Where(model => exclude is null || !exclude.Contains(model.Name, StringComparer.OrdinalIgnoreCase))
            .Select(model => (Model: model, Score: scores.GetValueOrDefault(model.Name)))
            .Where(entry => entry.Score?.For(job) is not null)
            .Select(entry => (entry.Model.Name, entry.Score!, Points: Points(entry.Score!, job, entry.Model.Name, penalties)))
            .ToList();
        if (candidates.Count == 0) return null;

        var ranked = kind == PromptKind.Quick
            // A quick answer: any model that answers well (5 of 6), the fastest first.
            ? candidates.OrderByDescending(entry => entry.Points >= 5).ThenByDescending(entry => entry.Item2.TokensPerSecond ?? 0).ToList()
            : candidates.OrderByDescending(entry => entry.Points).ThenByDescending(entry => entry.Item2.TokensPerSecond ?? 0).ToList();
        var best = ranked[0];

        var warm = ranked.FirstOrDefault(entry => loaded.Contains(entry.Name, StringComparer.OrdinalIgnoreCase));
        if (warm.Name is not null && warm.Name != best.Name
            && (kind == PromptKind.Quick ? warm.Points >= 5 : best.Points - warm.Points < SwitchMargin))
            return WithThinking(new AutoChoice(warm.Name, kind,
                $"kept {Short(warm.Name)} for {Describe(kind)}: already loaded, and {Short(best.Name)} isn't clearly better ({Shown(warm)}; {Short(best.Name)} {Shown(best)})"),
                warm.Item2);

        var runnerUp = ranked.Skip(1).FirstOrDefault();
        var comparison = runnerUp.Name is null ? Shown(best) : $"{Shown(best)}; {Short(runnerUp.Name)} {Shown(runnerUp)}";
        return WithThinking(new AutoChoice(best.Name, kind, $"chosen for {Describe(kind)} ({comparison})"), best.Item2);

        AutoChoice WithThinking(AutoChoice choice, ModelScore score) =>
            ThinkingPays(score, job) is { } result
                ? choice with { Think = true, Reason = $"{choice.Reason}; thinking on ({result.Thinking}/{result.Total} with it, {result.Passed}/{result.Total} without)" }
                : choice;

        string Shown((string Name, ModelScore Score, double Points) entry) =>
            kind == PromptKind.Quick && entry.Score.TokensPerSecond is { } speed
                ? $"{entry.Points:0.#}/6, {speed:0} tokens/s"
                : $"{entry.Points:0.#}/6";
    }

    // Thinking pays for a reasoning question when the model scored at least one more task right with it.
    public static (int Thinking, int Passed, int Total)? ThinkingPays(ModelScore score, ModelJob job) =>
        job == ModelJob.Reasoning && score.For(job) is { PassedThinking: { } thinking } result && thinking >= result.Passed + 1
            ? (thinking, result.Passed, result.Total)
            : null;

    // Out of 6 for the job: the better of with and without thinking for reasoning, less any penalty.
    private static double Points(ModelScore score, ModelJob job, string model, IReadOnlyDictionary<string, double>? penalties)
    {
        var result = score.For(job)!;
        var passed = Math.Max(result.Passed, result.PassedThinking ?? 0);
        var outOfSix = result.Total == 0 ? 0 : passed * 6.0 / result.Total;
        return Math.Max(0, outOfSix - (penalties?.GetValueOrDefault(PenaltyKey(model, job)) ?? 0));
    }

    public static string PenaltyKey(string model, ModelJob job) => $"{model.ToLowerInvariant()}|{job}";

    private static string Short(string model) =>
        model.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) ? model[..^7] : model;

    private static bool ContainsWord(string text, string word)
    {
        var index = text.IndexOf(word, StringComparison.Ordinal);
        while (index >= 0)
        {
            var before = index == 0 || !char.IsLetter(text[index - 1]);
            var end = index + word.Length;
            var after = end >= text.Length || !char.IsLetter(text[end]) || text[end] == 's';
            if (before && after) return true;
            index = text.IndexOf(word, index + 1, StringComparison.Ordinal);
        }
        return false;
    }

    // Two or more numbers with arithmetic between them ("17 x 23", "12 pens at $2").
    private static bool HasFigures(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, @"\d+(\.\d+)?\s*[-+*/x×÷%]\s*\$?\d", System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromMilliseconds(100));
}
