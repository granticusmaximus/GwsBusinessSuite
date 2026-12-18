using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Intelligence;

// The proof log (G7, 11-12-26): a hash chain per owner over everything the intelligence work does.
public interface IIntelLedger
{
    // Payload is the exact content the entry vouches for (a read's text, a file's SHA-256, an
    // assessment); only its SHA-256 is kept.
    Task<IntelLedgerEntryView> AppendAsync(string owner, string kind, string summary, string payload, string? subjectRef = null,
        CancellationToken cancellationToken = default);
    // Newest first; before = a Seq to page back from.
    Task<IReadOnlyList<IntelLedgerEntryView>> ListAsync(string owner, int limit = 100, long? before = null, CancellationToken cancellationToken = default);
    Task<IntelLedgerVerification> VerifyAsync(string owner, CancellationToken cancellationToken = default);
    // The whole chain as JSON, oldest first, with what anyone needs to check it again.
    Task<string> ExportAsync(string owner, CancellationToken cancellationToken = default);
    // Removes one entry for good (12-12-26, Grant: individual entries must be deletable). The chain
    // gets a receipt in its place, naming only the entry's number, kind and hash, so it still
    // verifies and a removal any other way still shows. Receipts themselves can't be deleted.
    // False when there's no such entry of the owner's, or it's a receipt.
    Task<bool> DeleteAsync(string owner, long seq, CancellationToken cancellationToken = default);
}

public static class IntelLedgerKinds
{
    public const string Search = "search";
    public const string Read = "read";
    public const string Decision = "decision";
    public const string Question = "question";
    public const string Assessment = "assessment";
    public const string Watch = "watch";
    public const string Alert = "alert";
    public const string Brief = "brief";
    public const string Forecast = "forecast";
    public const string Resolution = "resolution";
    public const string Evidence = "evidence";
    public const string Retention = "retention";
    public const string Export = "export";
    public const string Deletion = "deletion";
    public const string ContactReveal = "contact_reveal";
    public const string OptOut = "opt_out";
}

public sealed record IntelLedgerEntryView(long Seq, string Kind, string Summary, string? SubjectRef, string PayloadSha256,
    string PreviousHash, string Hash, DateTimeOffset At);

// BrokenAt = the first entry whose hash doesn't follow (null when intact).
// Deleted = entries removed with a receipt (DeleteAsync), which the chain accounts for.
public sealed record IntelLedgerVerification(bool Intact, int Entries, long? BrokenAt, string? Problem, string? LastHash, int Deleted = 0);

public static class IntelLedgerChain
{
    public static readonly string Genesis = new('0', 64);

    // One line per field, in a fixed order; the owner is part of it, so one person's chain can't
    // be passed off as another's.
    public static string Hash(string owner, long seq, string kind, long atUnixMs, string? subjectRef, string summary, string payloadSha256, string previousHash)
    {
        var text = string.Join('\n', owner, seq.ToString(CultureInfo.InvariantCulture), kind, atUnixMs.ToString(CultureInfo.InvariantCulture),
            subjectRef ?? string.Empty, summary, payloadSha256, previousHash);
        return Sha256(text);
    }

    public static string Sha256(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    // A deletion receipt's SubjectRef: "deleted:<seq>:<the deleted entry's hash>".
    public static string DeletionRef(long seq, string hash) => $"deleted:{seq.ToString(CultureInfo.InvariantCulture)}:{hash}";

    private static readonly Regex DeletionRefPattern = new(@"^deleted:(\d+):([0-9a-f]{64})$", RegexOptions.CultureInvariant);

    // Entries oldest first. Checks numbering, links and every hash. A missing entry is accepted only
    // where a later receipt names it: its recorded hash then stands in for it in the chain.
    public static IntelLedgerVerification Verify(string owner, IReadOnlyList<IntelLedgerEntryView> entries)
    {
        var deleted = new Dictionary<long, string>();
        foreach (var receipt in entries.Where(e => e.Kind == IntelLedgerKinds.Deletion && e.SubjectRef is not null))
        {
            var match = DeletionRefPattern.Match(receipt.SubjectRef!);
            if (match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var gone) && gone < receipt.Seq)
                deleted.TryAdd(gone, match.Groups[2].Value);
        }
        var previous = Genesis;
        long expected = 1;
        var skipped = 0;
        foreach (var entry in entries)
        {
            while (entry.Seq > expected && deleted.TryGetValue(expected, out var goneHash))
            {
                previous = goneHash;
                expected++;
                skipped++;
            }
            if (entry.Seq != expected)
                return new(false, entries.Count, entry.Seq, $"Entry {expected} is missing (found {entry.Seq} next).", null);
            if (!string.Equals(entry.PreviousHash, previous, StringComparison.Ordinal))
                return new(false, entries.Count, entry.Seq, $"Entry {entry.Seq} doesn't point at the entry before it.", null);
            var hash = Hash(owner, entry.Seq, entry.Kind, entry.At.ToUnixTimeMilliseconds(), entry.SubjectRef, entry.Summary, entry.PayloadSha256, entry.PreviousHash);
            if (!string.Equals(hash, entry.Hash, StringComparison.Ordinal))
                return new(false, entries.Count, entry.Seq, $"Entry {entry.Seq} was changed after it was written.", null);
            previous = entry.Hash;
            expected++;
        }
        return new(true, entries.Count, null, null, entries.Count == 0 ? null : previous, skipped);
    }
}

// The forecast ledger (G6, 11-12-26).
public interface IIntelForecastService
{
    Task<IReadOnlyList<IntelForecastView>> ForecastsAsync(string owner, Guid? requirementId = null, CancellationToken cancellationToken = default);
    Task<IntelForecastView> AddAsync(string owner, Guid requirementId, double probability, DateOnly resolveBy, string? rationale,
        CancellationToken cancellationToken = default);
    // SentinelGPT's forecast on the same question and date, from the question's evidence. Null with a
    // note when no model answered or its answer had no probability in it.
    Task<(IntelForecastView? Forecast, string? Note)> AskModelAsync(string owner, Guid requirementId, DateOnly resolveBy, bool background = false,
        CancellationToken cancellationToken = default);
    // Settles every open forecast on the question.
    Task<int> ResolveAsync(string owner, Guid requirementId, bool happened, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ForecasterScore>> ScoresAsync(string owner, CancellationToken cancellationToken = default);
    // The night shift's part: a model forecast beside each open forecast of yours that has none yet.
    Task<int> MatchOpenForecastsAsync(string owner, CancellationToken cancellationToken = default);
}

public sealed record IntelForecastView(Guid Id, Guid RequirementId, string Question, double Probability, string Forecaster, string ResolveBy,
    string? Rationale, bool? Outcome, DateTimeOffset? ResolvedAt, DateTimeOffset MadeAt, double? Brier);

public sealed record CalibrationBin(double From, double To, int Count, double MeanForecast, double Observed);

public sealed record ForecasterScore(string Forecaster, int Resolved, int Open, double? Brier, IReadOnlyList<CalibrationBin> Calibration);

public static class ForecastScoring
{
    // 0 is perfect, 0.25 is what always saying 50% scores, 1 is always confidently wrong.
    public static double Brier(double probability, bool happened)
    {
        var outcome = happened ? 1d : 0d;
        return Math.Round((probability - outcome) * (probability - outcome), 6);
    }

    public static double? MeanBrier(IEnumerable<(double Probability, bool Happened)> resolved)
    {
        var list = resolved.ToList();
        return list.Count == 0 ? null : Math.Round(list.Average(r => Brier(r.Probability, r.Happened)), 4);
    }

    // Ten bins by forecast; in each, how often it actually happened. Empty bins are left out.
    public static IReadOnlyList<CalibrationBin> Calibration(IEnumerable<(double Probability, bool Happened)> resolved) =>
        resolved
            .GroupBy(r => Math.Min(9, (int)Math.Floor(r.Probability * 10)))
            .OrderBy(g => g.Key)
            .Select(g => new CalibrationBin(g.Key / 10d, (g.Key + 1) / 10d, g.Count(),
                Math.Round(g.Average(r => r.Probability), 4), Math.Round(g.Count(r => r.Happened) / (double)g.Count(), 4)))
            .ToList();

    public static string Judge(double? brier) => brier switch
    {
        null => "Nothing resolved yet",
        < 0.1 => "Sharp and well calibrated",
        < 0.2 => "Better than a coin flip",
        < 0.25 => "Barely better than a coin flip",
        _ => "Worse than always saying 50%"
    };
}

public static partial class ForecastComposer
{
    public const double Lowest = 0.01;
    public const double Highest = 0.99;

    // The owner's own assessment is left out on purpose, so the two forecasts stay independent.
    public static (string System, string User) Prompt(string question, DateOnly resolveBy, IReadOnlyList<IntelBriefEvidence> evidence)
    {
        var system = """
            You are a careful forecaster. Give the probability that the answer to the question is yes by the date given,
            using only the evidence listed and sensible base rates. Source grades are Admiralty (A best, F can't be judged;
            1 confirmed, 6 can't be judged). Reply with exactly two lines:
            Probability: <a whole number from 1 to 99>%
            Why: <one sentence>
            """;
        var text = new StringBuilder();
        text.AppendLine($"Question: {question}");
        text.AppendLine($"Resolve by: {resolveBy.ToString("dd-MM-yy", CultureInfo.InvariantCulture)}");
        text.AppendLine("Evidence:");
        if (evidence.Count == 0) text.AppendLine("  None caught yet.");
        foreach (var item in evidence.Take(IntelBriefComposer.MaxEvidencePerQuestion))
            text.AppendLine($"  - [{item.Grade}] {item.At.ToLocalTime().ToString("dd-MM-yy", CultureInfo.InvariantCulture)} {item.Title}. {item.Explanation}");
        return (system, text.ToString().TrimEnd());
    }

    // The first percentage (or 0.xx) in the answer, kept within 1-99%.
    public static (double Probability, string? Why)? Parse(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        double? p = null;
        var percent = PercentPattern().Match(answer);
        if (percent.Success && double.TryParse(percent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var whole)) p = whole / 100;
        else
        {
            var fraction = FractionPattern().Match(answer);
            if (fraction.Success && double.TryParse(fraction.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) p = f;
        }
        if (p is not { } value || value <= 0 || value >= 1) return null;
        var why = answer.Replace("\r", string.Empty).Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("Why:", StringComparison.OrdinalIgnoreCase))?[4..].Trim();
        return (Math.Clamp(value, Lowest, Highest), string.IsNullOrWhiteSpace(why) ? null : why.Length > 1000 ? why[..1000] : why);
    }

    [GeneratedRegex(@"(?<![\d.])(\d{1,2}(?:\.\d+)?)\s*%")]
    private static partial Regex PercentPattern();

    [GeneratedRegex(@"\b0\.\d+\b")]
    private static partial Regex FractionPattern();
}
