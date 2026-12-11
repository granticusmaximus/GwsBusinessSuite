namespace GwsBusinessSuite.Application.ThreatIntel;

// Two watches that had no way to tell anyone (11-12-26, intelligence unit 18), now in the bell and
// Web Push like the rest: a new high or critical "My exposure" finding (watched domains and IPs,
// the software stack's CVEs, routes, pastes; business-wide, so for admins), and an indicator in one
// of your cases turning up on a threat feed or blocklist (for the case's owner).
public sealed class ThreatAlertNotifier
{
    public event Action<ThreatFindingView>? OnFinding;
    public event Action<string, CaseIndicatorHit>? OnCaseHit;

    public void Raise(ThreatFindingView finding)
    {
        try { OnFinding?.Invoke(finding); }
        catch (Exception) { /* a failing listener mustn't stop the monitor */ }
    }

    public void Raise(string owner, CaseIndicatorHit hit)
    {
        try { OnCaseHit?.Invoke(owner, hit); }
        catch (Exception) { /* a failing listener mustn't stop the case watch */ }
    }

    // Only these reach the bell and a phone; the rest wait for the digests.
    public static bool Alerts(string severity) =>
        severity is GwsBusinessSuite.Domain.Entities.ThreatFindingSeverities.Critical or GwsBusinessSuite.Domain.Entities.ThreatFindingSeverities.High;
}

// A case's indicator found on a feed. EntryId is the note written into the case.
public sealed record CaseIndicatorHit(Guid CaseId, string CaseTitle, Guid EntryId, string Indicator, string Feed, string Description, DateTimeOffset FoundAt);

// Watches every open case's indicators against the threat feeds and blocklists (daily).
public interface ICaseIndicatorWatch
{
    Task<int> RunAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CaseIndicatorHit>> RecentHitsAsync(string owner, int days = 14, CancellationToken cancellationToken = default);
}

public static class CaseIndicatorWatchRules
{
    // The note's title marks it as the watch's own, and makes a second sighting on the same feed a no-op.
    public const string TitlePrefix = "Now on a threat feed: ";
    public const int MaxIndicatorsPerRun = 300;

    public static string NoteTitle(string indicator, string feed) => $"{TitlePrefix}{indicator} ({feed})";

    // Back from a note title to (indicator, feed); null for any other note.
    public static (string Indicator, string Feed)? ParseTitle(string title)
    {
        if (!title.StartsWith(TitlePrefix, StringComparison.Ordinal) || !title.EndsWith(')')) return null;
        var rest = title[TitlePrefix.Length..^1];
        var open = rest.LastIndexOf(" (", StringComparison.Ordinal);
        return open <= 0 ? null : (rest[..open], rest[(open + 2)..]);
    }

    // Indicator entries worth asking the feeds about: IPs, domains, URLs and file hashes.
    public static bool Watchable(ClassifiedIndicator indicator) =>
        indicator.IsHash || indicator.Kind is IndicatorKind.IpAddress or IndicatorKind.Domain or IndicatorKind.Url;
}
