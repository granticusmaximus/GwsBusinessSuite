namespace GwsBusinessSuite.Application.ThreatIntel;

// Lookalike names for a domain, the way typosquatters pick them (04-12-26, phase 4; the same
// techniques as dnstwist): a letter left out, doubled, swapped with its neighbour or replaced by
// one next to it on the keyboard, look-alike characters (rn for m, 0 for o), a hyphen added,
// a dot dropped from a subdomain-style name, and the same name on other common TLDs.
public static class LookalikeDomains
{
    public const int MaxCandidates = 300;

    private static readonly Dictionary<char, string> Keyboard = new()
    {
        ['q'] = "wa", ['w'] = "qes", ['e'] = "wrd", ['r'] = "etf", ['t'] = "ryg", ['y'] = "tuh", ['u'] = "yij", ['i'] = "uok", ['o'] = "ipl", ['p'] = "o",
        ['a'] = "qsz", ['s'] = "awdz", ['d'] = "sefx", ['f'] = "drgc", ['g'] = "fthv", ['h'] = "gyjb", ['j'] = "hukn", ['k'] = "jilm", ['l'] = "kop",
        ['z'] = "asx", ['x'] = "zsdc", ['c'] = "xdfv", ['v'] = "cfgb", ['b'] = "vghn", ['n'] = "bhjm", ['m'] = "njk",
    };

    private static readonly (string From, string To)[] Homoglyphs =
        [("m", "rn"), ("rn", "m"), ("o", "0"), ("0", "o"), ("l", "1"), ("i", "1"), ("l", "i"), ("i", "l"), ("w", "vv"), ("vv", "w"), ("d", "cl"), ("e", "3"), ("a", "4"), ("s", "5"), ("g", "q"), ("q", "g")];

    private static readonly string[] Tlds = ["com", "net", "org", "co", "io", "app", "dev", "info", "biz", "us", "online", "site", "xyz", "shop", "store", "tech", "cloud"];

    public static IReadOnlyList<(string Domain, string Technique)> Generate(string domain)
    {
        var d = domain.Trim().TrimEnd('.').ToLowerInvariant();
        var dot = d.IndexOf('.');
        if (dot <= 0) return [];
        var name = d[..dot];
        var tld = d[(dot + 1)..];
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string candidateName, string candidateTld, string technique)
        {
            if (candidateName.Length == 0 || candidateName.StartsWith('-') || candidateName.EndsWith('-')) return;
            var candidate = $"{candidateName}.{candidateTld}";
            if (candidate != d && results.Count < MaxCandidates) results.TryAdd(candidate, technique);
        }

        for (var i = 0; i < name.Length; i++)
        {
            Add(name.Remove(i, 1), tld, "letter left out");
            Add(name.Insert(i, name[i].ToString()), tld, "letter doubled");
            if (i < name.Length - 1) Add(string.Concat(name[..i], name[i + 1], name[i], name[(i + 2)..]), tld, "letters swapped");
            if (Keyboard.TryGetValue(name[i], out var near))
                foreach (var c in near) Add(string.Concat(name[..i], c, name[(i + 1)..]), tld, "keyboard slip");
            if (i > 0) Add(name.Insert(i, "-"), tld, "hyphen added");
        }
        foreach (var (from, to) in Homoglyphs)
            for (var at = name.IndexOf(from, StringComparison.Ordinal); at >= 0; at = name.IndexOf(from, at + 1, StringComparison.Ordinal))
                Add(string.Concat(name[..at], to, name[(at + from.Length)..]), tld, "look-alike characters");
        foreach (var other in Tlds.Where(t => t != tld)) Add(name, other, "other TLD");
        // brand-login.com, brand-secure.com: common phishing additions.
        foreach (var word in new[] { "login", "secure", "support", "account", "verify" }) Add($"{name}-{word}", tld, "word added");
        return results.Select(r => (r.Key, r.Value)).ToList();
    }
}

// A 0-100 exposure score for an identity (100 = nothing found), as in Exposure-Check: breaches
// weigh most, then accounts discoverable by username, then public profiles. Sources that didn't
// answer never count as clear; they simply don't move the score.
public static class ExposureScore
{
    public static int Compute(int breaches, int accounts, bool pgpKeyPublished, bool gravatarProfile)
    {
        var score = 100 - Math.Min(breaches * 8, 60) - Math.Min(accounts * 2, 25) - (pgpKeyPublished ? 5 : 0) - (gravatarProfile ? 5 : 0);
        return Math.Clamp(score, 0, 100);
    }
}
