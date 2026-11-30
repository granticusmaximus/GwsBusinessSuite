using System.Text.Json.Serialization;

namespace GwsBusinessSuite.OllamaKit;

// The model scorecard's results and Auto's choice (29-11-26, plan sentinelgpt-model-intelligence units
// 2-3) live here, beside the Ollama client, because both the Mac app and the server use them: the Mac
// scores its models (SentinelAgentKit.ModelScorecard) and the server picks from those scores for its
// Mac-first turns. OllamaKit reaches the server already (through WorldNewsKit), so nothing new ships.

// What a model is being asked to do (29-11-26, plan sentinelgpt-model-intelligence unit 2): the
// scorecard scores each model per job, and Auto (unit 3) picks per job.
[JsonConverter(typeof(JsonStringEnumConverter<ModelJob>))]
public enum ModelJob
{
    AppAction,
    Answer,
    Code,
    Reasoning,
    Vision
}

public sealed record ModelJobScore(ModelJob Job, int Passed, int Total)
{
    // Reasoning again with thinking on, for models that can think (unit 4 decides from this).
    public int? PassedThinking { get; init; }
}

// One model's scorecard on this Mac.
public sealed record ModelScore(string Model, DateTimeOffset ScoredAt, IReadOnlyList<ModelJobScore> Jobs,
    double? TokensPerSecond, double? LoadSeconds, long? SizeBytes)
{
    // Jobs that scored 2 or more lower than the run before: a model update that made it worse.
    public IReadOnlyList<ModelJob> Dropped { get; init; } = [];

    public ModelJobScore? For(ModelJob job) => Jobs.FirstOrDefault(score => score.Job == job);

    // "App actions 6/6 · Answers 5/6 · Code 6/6 · Reasoning 4/6 (thinking 6/6) · Pictures 2/2 · 38 tokens/s"
    public string Summary =>
        string.Join("  ·  ", Jobs.Select(score =>
                $"{ModelJobs.Describe(score.Job)} {score.Passed}/{score.Total}"
                + (score.PassedThinking is { } thinking ? $" (thinking {thinking}/{score.Total})" : "")
                + (Dropped.Contains(score.Job) ? " (lower than last time)" : ""))
            .Concat(TokensPerSecond is { } speed ? [$"{speed:0} tokens/s"] : []));
}

public static class ModelJobs
{
    public static string Describe(ModelJob job) => job switch
    {
        ModelJob.AppAction => "App actions",
        ModelJob.Answer => "Answers",
        ModelJob.Code => "Code",
        ModelJob.Reasoning => "Reasoning",
        _ => "Pictures"
    };
}
