namespace GwsBusinessSuite.Application.ThreatIntel;

// Whether a file hash belongs to a known, legitimate file (04-12-26, phase 2a), from CIRCL's
// hashlookup: NIST's NSRL reference set plus common Windows builds. A hit means the hash is a
// known shipped file, which cuts false alarms on hash lookups; it isn't a verdict that the
// file is safe in every context. Free and key-less.
public interface IKnownFileService
{
    // Null when the hash isn't a known file (or the service didn't answer).
    Task<KnownFile?> LookupAsync(IndicatorKind kind, string hash, CancellationToken cancellationToken = default);
}

public sealed record KnownFile(string? FileName, string? ProductName, string? Vendor, string Source, int? Trust);
