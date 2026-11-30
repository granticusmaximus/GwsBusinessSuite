using GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.SentinelAgentKit;

// Retries under Auto, per model and job, in the app's data folder: each one in the last 30 days takes
// half a point off that pair (at most 2), so a model that keeps getting retried for a job drops back.
public sealed class ModelFeedbackStore(string path)
{
    public static readonly TimeSpan RememberFor = TimeSpan.FromDays(30);
    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);

    public sealed record Miss(string Model, ModelJob Job, DateTimeOffset At);

    public IReadOnlyList<Miss> Load()
    {
        try
        {
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<List<Miss>>(File.ReadAllText(path), Options) ?? [] : [];
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Record(string model, ModelJob job, DateTimeOffset now)
    {
        var kept = Load().Where(miss => now - miss.At <= RememberFor).Append(new Miss(model, job, now)).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(kept, Options));
    }

    public IReadOnlyDictionary<string, double> Penalties(DateTimeOffset now) =>
        Load().Where(miss => now - miss.At <= RememberFor)
            .GroupBy(miss => ModelAuto.PenaltyKey(miss.Model, miss.Job))
            .ToDictionary(group => group.Key, group => Math.Min(2, group.Count() * 0.5));
}
