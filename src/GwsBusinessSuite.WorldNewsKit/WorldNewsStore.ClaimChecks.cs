using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GwsBusinessSuite.WorldNewsKit;

// Saved claim checks, story evidence checks and research reports (06-12-26), so a check can be opened
// again and, once a claim's truth is known, scored (calibration). Per person: username is the owner.
public sealed partial class WorldNewsStore
{
    private static readonly JsonSerializerOptions ClaimJson = new(JsonSerializerDefaults.Web);
    private bool _claimTableReady;

    private void EnsureClaimTable(SqliteConnection connection)
    {
        if (_claimTableReady) return;
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS claim_checks (
                id TEXT PRIMARY KEY, username TEXT NOT NULL, mode TEXT NOT NULL, claim TEXT NOT NULL, event_id TEXT,
                leaning TEXT NOT NULL, confidence INTEGER NOT NULL, capped_from INTEGER, reason TEXT,
                strength TEXT, sub_questions TEXT, sources TEXT NOT NULL, report TEXT, note TEXT,
                at INTEGER NOT NULL, outcome TEXT, outcome_at INTEGER);
            CREATE INDEX IF NOT EXISTS ix_claim_checks_user ON claim_checks(username, at);
            CREATE INDEX IF NOT EXISTS ix_claim_checks_event ON claim_checks(event_id, at);
            CREATE TABLE IF NOT EXISTS claim_check_text_parts (
                check_id TEXT PRIMARY KEY REFERENCES claim_checks(id) ON DELETE CASCADE,
                parts TEXT NOT NULL);
            """);
        _claimTableReady = true;
    }

    public ClaimCheckResult SaveClaimCheck(ClaimCheckResult result, string username, IReadOnlyList<ClaimCheckResult>? textParts = null)
    {
        var saved = result with { Id = result.Id ?? Guid.NewGuid().ToString("N") };
        using var connection = Open();
        EnsureClaimTable(connection);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO claim_checks(id, username, mode, claim, event_id, leaning, confidence, capped_from, reason,
                strength, sub_questions, sources, report, note, at, outcome, outcome_at)
            VALUES ($id, $user, $mode, $claim, $event, $leaning, $confidence, $capped, $reason,
                $strength, $subs, $sources, $report, $note, $at, $outcome, NULL)
            """;
        command.Parameters.AddWithValue("$id", saved.Id);
        command.Parameters.AddWithValue("$user", username);
        command.Parameters.AddWithValue("$mode", saved.Mode);
        command.Parameters.AddWithValue("$claim", saved.Claim);
        command.Parameters.AddWithValue("$event", (object?)saved.EventId ?? DBNull.Value);
        command.Parameters.AddWithValue("$leaning", saved.Verdict.Leaning);
        command.Parameters.AddWithValue("$confidence", saved.Verdict.Confidence);
        command.Parameters.AddWithValue("$capped", (object?)saved.Verdict.CappedFrom ?? DBNull.Value);
        command.Parameters.AddWithValue("$reason", saved.Verdict.Reason);
        command.Parameters.AddWithValue("$strength", saved.Strength is null ? DBNull.Value : JsonSerializer.Serialize(saved.Strength, ClaimJson));
        command.Parameters.AddWithValue("$subs", saved.SubQuestions is null ? DBNull.Value : JsonSerializer.Serialize(saved.SubQuestions, ClaimJson));
        command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(saved.Sources, ClaimJson));
        command.Parameters.AddWithValue("$report", (object?)saved.Report ?? DBNull.Value);
        command.Parameters.AddWithValue("$note", (object?)saved.Note ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", saved.At.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$outcome", (object?)saved.Outcome ?? DBNull.Value);
        command.ExecuteNonQuery();
        if (saved.Mode == WorldNewsKit.ClaimCheck.Modes.Text && textParts is { Count: > 0 })
        {
            using var parts = connection.CreateCommand();
            parts.Transaction = transaction;
            parts.CommandText = "INSERT OR REPLACE INTO claim_check_text_parts(check_id, parts) VALUES ($id, $parts)";
            parts.Parameters.AddWithValue("$id", saved.Id);
            var snapshots = textParts.Select(check => check with { Sources = check.Sources.Select(s => s with { Text = null }).ToList() });
            parts.Parameters.AddWithValue("$parts", JsonSerializer.Serialize(snapshots, ClaimJson));
            parts.ExecuteNonQuery();
        }
        transaction.Commit();
        return saved;
    }

    public IReadOnlyList<ClaimCheckResult> ClaimCheckTextParts(string id, string username)
    {
        using var connection = Open();
        EnsureClaimTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.parts FROM claim_check_text_parts p
            JOIN claim_checks c ON c.id = p.check_id
            WHERE p.check_id = $id AND c.username = $user AND c.mode = 'text'
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$user", username);
        return command.ExecuteScalar() is string parts
            ? JsonSerializer.Deserialize<List<ClaimCheckResult>>(parts, ClaimJson) ?? []
            : [];
    }

    private const string ClaimColumns = "id, mode, claim, event_id, leaning, confidence, capped_from, reason, strength, sub_questions, sources, report, note, at, outcome";

    public ClaimCheckResult? GetClaimCheck(string id, string username) =>
        QueryClaimChecks("WHERE id = $id AND username = $user", ("$id", id), ("$user", username)).FirstOrDefault();

    // A person's checks and reports, newest first.
    public IReadOnlyList<ClaimCheckResult> ClaimChecks(string username, int limit = 50) =>
        QueryClaimChecks("WHERE username = $user ORDER BY at DESC LIMIT $limit", ("$user", username), ("$limit", Math.Clamp(limit, 1, 500)));

    // A story's latest evidence check, whoever ran it (stories are shared; claims and research aren't).
    public ClaimCheckResult? LatestStoryCheck(string eventId) =>
        QueryClaimChecks("WHERE event_id = $event ORDER BY at DESC LIMIT 1", ("$event", eventId)).FirstOrDefault();

    public IReadOnlySet<string> EventsCheckedSince(DateTimeOffset since)
    {
        using var connection = Open();
        EnsureClaimTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT event_id FROM claim_checks WHERE event_id IS NOT NULL AND at >= $since";
        command.Parameters.AddWithValue("$since", since.ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public bool SetClaimOutcome(string id, string username, string? outcome, DateTimeOffset at)
    {
        if (outcome is not (null or WorldNewsKit.ClaimCheck.Outcomes.True or WorldNewsKit.ClaimCheck.Outcomes.False or WorldNewsKit.ClaimCheck.Outcomes.Unclear)) return false;
        using var connection = Open();
        EnsureClaimTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE claim_checks SET outcome = $outcome, outcome_at = $at WHERE id = $id AND username = $user AND mode = 'claim'";
        command.Parameters.AddWithValue("$outcome", (object?)outcome ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", outcome is null ? DBNull.Value : at.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$user", username);
        return command.ExecuteNonQuery() > 0;
    }

    // How often each confidence band was right, over the claims whose outcome was recorded.
    public IReadOnlyList<CalibrationBand> Calibration(string username)
    {
        var checks = QueryClaimChecks("WHERE username = $user AND mode = 'claim'", ("$user", username));
        return new[] { "90-100%", "70-89%", "50-69%", "0-49%" }.Select(band =>
        {
            var inBand = checks.Where(c => WorldNewsKit.ClaimCheck.Band(c.Verdict.Confidence) == band).ToList();
            var scored = inBand.Select(c => WorldNewsKit.ClaimCheck.WasRight(c.Verdict.Leaning, c.Outcome)).Where(r => r is not null).ToList();
            return new CalibrationBand(band, inBand.Count, scored.Count, scored.Count(r => r == true));
        }).ToList();
    }

    private IReadOnlyList<ClaimCheckResult> QueryClaimChecks(string where, params (string Name, object Value)[] parameters)
    {
        using var connection = Open();
        EnsureClaimTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ClaimColumns} FROM claim_checks {where}";
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var results = new List<ClaimCheckResult>();
        while (reader.Read())
        {
            string? S(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            results.Add(new ClaimCheckResult(
                reader.GetString(2),
                JsonSerializer.Deserialize<List<ClaimEvidence>>(reader.GetString(10), ClaimJson) ?? [],
                S(11),
                new ClaimVerdict(reader.GetString(4), reader.GetInt32(5), S(7) ?? "", reader.IsDBNull(6) ? null : reader.GetInt32(6)),
                S(12),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(13)),
                S(8) is { } strength ? JsonSerializer.Deserialize<EvidenceStrength>(strength, ClaimJson) : null,
                S(9) is { } subs ? JsonSerializer.Deserialize<List<string>>(subs, ClaimJson) : null,
                reader.GetString(0), S(3), S(14), reader.GetString(1)));
        }
        return results;
    }
}
