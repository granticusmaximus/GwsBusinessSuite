namespace GwsBusinessSuite.Application.ThreatIntel;

// Victims posted on ransomware leak sites (04-12-26), from RansomLook (ransomlook.io, open source,
// AGPL; /api/recent, key-less, confirmed live that day). ransomware.live was the first plan, but its
// free API was retired (every v2 endpoint 404s; only a paid API is left).
public interface IRansomwareLeakService
{
    Task<IReadOnlyList<RansomwareVictim>> RecentAsync(CancellationToken cancellationToken = default);
}

public sealed record RansomwareVictim(string Name, string Group, DateTimeOffset Discovered, string? Description, string Url)
{
    // Does this post name the vendor or domain? Whole words only, so "Box" doesn't match "Dropbox".
    public bool Names(string term)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Trim().Length < 3) return false;
        var t = term.Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(Name, $@"(?<![A-Za-z0-9]){System.Text.RegularExpressions.Regex.Escape(t)}(?![A-Za-z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}
