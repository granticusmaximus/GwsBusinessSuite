using System.Text.Json;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Rehearsals (12-12-26, operator plan 6). A bulk or risky job runs first against a copy of the database:
// while one is under way on this call path, every database context the scope makes opens the copy, and
// any write that would still reach the real database is stopped (RehearsalDatabaseGuard). What changed
// on the copy is recorded row by row, before and after. Approving replays the exact tool calls the
// rehearsal made, on the real database.
public sealed class SentinelRehearsalRun(string copyPath)
{
    private static readonly AsyncLocal<SentinelRehearsalRun?> CurrentRun = new();

    public static SentinelRehearsalRun? Current => CurrentRun.Value;

    public string CopyPath { get; } = copyPath;

    public string ConnectionString => $"Data Source={CopyPath}";

    public List<SentinelRehearsalChange> Changes { get; } = [];

    // Writes something tried to make to the real database, stopped and listed.
    public List<string> Stopped { get; } = [];

    public IDisposable Begin()
    {
        var previous = CurrentRun.Value;
        CurrentRun.Value = this;
        return new Restore(previous);
    }

    private sealed class Restore(SentinelRehearsalRun? previous) : IDisposable
    {
        public void Dispose() => CurrentRun.Value = previous;
    }
}

// One row the job would add, change or remove. Fields are "name: before -> after".
public sealed record SentinelRehearsalChange(string Entity, string State, string Key, IReadOnlyList<string> Fields);

// One tool call the rehearsal made, to replay for real. ObjectId is what it made on the copy, so a later
// step that names it gets the real one instead.
public sealed record SentinelRehearsalStep(string Tool, string ArgumentsJson, string Summary, string Status, string? ObjectId);

public static class SentinelRehearsals
{
    public const int MaxChangesShown = 300;
    public const long MaxDatabaseBytes = 4L * 1024 * 1024 * 1024;

    // Bookkeeping a turn writes about itself, left out of the before/after.
    public static readonly IReadOnlySet<string> Bookkeeping = new HashSet<string>(StringComparer.Ordinal)
    {
        "SentinelAgentAction", "SentinelAiRun", "SentinelAgentJob", "SentinelAgentJobStep", "SentinelRoutingScore", "SentinelMiss",
        "ActivityFeedItem", "SentinelEvent", "SemanticSearchDocument", "SentinelRehearsal", "SentinelLesson", "SentinelTrust", "AuditLog"
    };

    public static bool Shown(SentinelRehearsalChange change) => !Bookkeeping.Contains(change.Entity);

    public static string Serialize(IEnumerable<SentinelRehearsalChange> changes) =>
        JsonSerializer.Serialize(changes.Where(Shown).Take(MaxChangesShown));

    public static IReadOnlyList<SentinelRehearsalChange> ReadChanges(string json) =>
        JsonSerializer.Deserialize<List<SentinelRehearsalChange>>(json) ?? [];

    public static IReadOnlyList<SentinelRehearsalStep> ReadSteps(string json) =>
        JsonSerializer.Deserialize<List<SentinelRehearsalStep>>(json) ?? [];

    // Later steps name what earlier ones made on the copy; on the real database those have new ids.
    public static string Substitute(string argumentsJson, IReadOnlyDictionary<string, string> ids) =>
        ids.Aggregate(argumentsJson, (json, pair) => json.Replace(pair.Key, pair.Value, StringComparison.OrdinalIgnoreCase));

    public static string Describe(SentinelRehearsalChange change) =>
        $"{change.State} {change.Entity} {change.Key}" + (change.Fields.Count == 0 ? string.Empty : ": " + string.Join("; ", change.Fields.Take(6)));

    // The text of a value for the before/after, cut short.
    public static string Value(object? value) => value switch
    {
        null => "∅",
        string text => text.Length <= 80 ? $"\"{text}\"" : $"\"{text[..79]}…\"",
        DateTimeOffset at => at.ToLocalTime().ToString("dd-MM-yy HH:mm"),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "?"
    };
}
