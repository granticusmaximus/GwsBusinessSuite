using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.ThreatIntel;

// Paste watch (04-12-26, OSINT expansion phase 4): new public GitHub gists and paste.gg pastes
// that name a watched domain (a host under it or an address at it), for the exposure monitor.
// Each paste is read once. Only watched domains are searched: a person's own identities are private
// to them, and a finding is shared.
public interface IPasteWatchService
{
    Task<IReadOnlyList<PasteHit>> ScanAsync(IReadOnlyCollection<string> domains, CancellationToken cancellationToken = default);
}

// Matches holds what was found (addresses masked), never the paste's text, which may hold secrets.
public sealed record PasteHit(string Source, string PasteId, string Url, DateTimeOffset Created, string Domain, IReadOnlyList<string> Matches);

public static class PasteMatcher
{
    public const int MaxMatches = 5;

    // Hosts under the domain and addresses at it, distinct, lower case, addresses masked
    // (j***@example.com). "example.com.evil.net" and "notexample.com" don't count.
    public static IReadOnlyList<string> Find(string text, string domain)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(domain)) return [];
        var pattern = $@"(?<![A-Za-z0-9._%+@-])(?:[A-Za-z0-9._%+-]+@)?(?:[A-Za-z0-9-]+\.)*{Regex.Escape(domain.Trim().ToLowerInvariant())}(?![A-Za-z0-9-]|\.[A-Za-z0-9])";
        var found = new List<string>();
        try
        {
            foreach (Match match in Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                var value = Mask(match.Value.ToLowerInvariant());
                if (found.Contains(value)) continue;
                found.Add(value);
                if (found.Count == MaxMatches) break;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological paste; whatever was found before the timeout still counts.
        }
        return found;
    }

    // Identity watch (05-12-26): a term "id:<email or username>" matches that identity exactly,
    // and the hit goes to its owner only. Usernames under 5 characters are too common to match.
    public const string IdentityPrefix = "id:";
    public const int MinUsernameLength = 5;

    public static IReadOnlyList<string> FindIdentity(string text, string identity)
    {
        var term = identity.Trim();
        if (string.IsNullOrEmpty(text) || (!term.Contains('@') && term.Length < MinUsernameLength)) return [];
        var pattern = $@"(?<![A-Za-z0-9._%+@-]){Regex.Escape(term)}(?![A-Za-z0-9_-]|\.[A-Za-z0-9])";
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
                ? [Mask(term.ToLowerInvariant())]
                : [];
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    private static string Mask(string value)
    {
        var at = value.IndexOf('@');
        return at <= 0 ? value : value[0] + "***" + value[at..];
    }
}
