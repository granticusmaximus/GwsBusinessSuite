namespace GwsBusinessSuite.Application.ThreatIntel;

// CIRCL's public MISP OSINT feed (04-12-26, key-less): curated threat reports, each tagged with the
// threat actors, malware and MITRE ATT&CK techniques it covers. The list comes from the feed's
// manifest; an event's indicators (only attributes its authors flagged for detection) load on demand.
public interface IMispFeedService
{
    Task<IReadOnlyList<MispEvent>> RecentAsync(CancellationToken cancellationToken = default);

    // Null when the event couldn't be read (gone, too large, or the feed didn't answer).
    Task<IReadOnlyList<ClassifiedIndicator>?> IndicatorsAsync(Guid eventId, CancellationToken cancellationToken = default);
}

public sealed record MispEvent(
    Guid Id,
    string Info,
    DateTimeOffset Updated,
    int ThreatLevel,
    IReadOnlyList<string> Actors,
    IReadOnlyList<string> Malware,
    IReadOnlyList<string> Techniques)
{
    // MISP's threat levels: 1 high, 2 medium, 3 low, 4 undefined.
    public string ThreatLevelName => ThreatLevel switch { 1 => "High", 2 => "Medium", 3 => "Low", _ => "Undefined" };
}
