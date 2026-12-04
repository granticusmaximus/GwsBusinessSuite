namespace GwsBusinessSuite.Application.ThreatIntel;

// CVSS 3.1 base score calculator (04-12-26) for the Threat Intelligence Toolbox, after the
// calculators in the OSINT kits Grant shared. The equations and weights are FIRST's CVSS v3.1
// specification (section 7), including its Roundup that avoids floating-point drift. A 3.0 vector
// scores the same way (3.1 only changed Roundup's implementation and wording).
public sealed record CvssVector(char AttackVector, char AttackComplexity, char PrivilegesRequired, char UserInteraction,
    char Scope, char Confidentiality, char Integrity, char Availability)
{
    public static readonly CvssVector Default = new('N', 'L', 'N', 'N', 'U', 'H', 'H', 'H');

    public override string ToString() =>
        $"CVSS:3.1/AV:{AttackVector}/AC:{AttackComplexity}/PR:{PrivilegesRequired}/UI:{UserInteraction}/S:{Scope}/C:{Confidentiality}/I:{Integrity}/A:{Availability}";
}

public sealed record CvssScore(double Base, double Impact, double Exploitability, string Severity);

public static class CvssCalculator
{
    // Each metric's allowed values, in the order the Toolbox lists them.
    public static readonly IReadOnlyDictionary<string, string> AllowedValues = new Dictionary<string, string>
    {
        ["AV"] = "NALP", ["AC"] = "LH", ["PR"] = "NLH", ["UI"] = "NR", ["S"] = "UC", ["C"] = "HLN", ["I"] = "HLN", ["A"] = "HLN",
    };

    // Reads "CVSS:3.1/AV:N/AC:L/..." (or 3.0, or without the prefix). All eight base metrics are
    // required, each once; temporal and environmental metrics after them are ignored. Null if not valid.
    public static CvssVector? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Trim().ToUpperInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries);
        var values = new Dictionary<string, char>();
        foreach (var (part, index) in parts.Select((p, i) => (p, i)))
        {
            if (index == 0 && part.StartsWith("CVSS:", StringComparison.Ordinal))
            {
                if (part is not ("CVSS:3.1" or "CVSS:3.0")) return null;
                continue;
            }
            var pair = part.Split(':');
            if (pair.Length != 2 || pair[1].Length != 1) return null;
            if (!AllowedValues.TryGetValue(pair[0], out var allowed)) continue;
            if (!allowed.Contains(pair[1][0]) || !values.TryAdd(pair[0], pair[1][0])) return null;
        }
        return values.Count == AllowedValues.Count
            ? new CvssVector(values["AV"], values["AC"], values["PR"], values["UI"], values["S"], values["C"], values["I"], values["A"])
            : null;
    }

    public static CvssScore Score(CvssVector v)
    {
        var changed = v.Scope == 'C';
        var av = v.AttackVector switch { 'N' => 0.85, 'A' => 0.62, 'L' => 0.55, _ => 0.2 };
        var ac = v.AttackComplexity == 'L' ? 0.77 : 0.44;
        var pr = v.PrivilegesRequired switch { 'N' => 0.85, 'L' => changed ? 0.68 : 0.62, _ => changed ? 0.5 : 0.27 };
        var ui = v.UserInteraction == 'N' ? 0.85 : 0.62;
        static double Cia(char value) => value switch { 'H' => 0.56, 'L' => 0.22, _ => 0 };

        var iss = 1 - (1 - Cia(v.Confidentiality)) * (1 - Cia(v.Integrity)) * (1 - Cia(v.Availability));
        var impact = changed ? 7.52 * (iss - 0.029) - 3.25 * Math.Pow(iss - 0.02, 15) : 6.42 * iss;
        var exploitability = 8.22 * av * ac * pr * ui;
        var score = impact <= 0 ? 0 : Roundup(Math.Min((changed ? 1.08 : 1) * (impact + exploitability), 10));
        return new CvssScore(score, Math.Round(Math.Max(impact, 0), 1), Math.Round(exploitability, 1), Severity(score));
    }

    public static string Severity(double score) => score switch
    {
        0 => "None",
        < 4 => "Low",
        < 7 => "Medium",
        < 9 => "High",
        _ => "Critical",
    };

    // The specification's Roundup: the smallest one-decimal number at or above the input, done in
    // integers so 4.000000001 doesn't become 4.1.
    public static double Roundup(double value)
    {
        var integer = (long)Math.Round(value * 100000);
        return integer % 10000 == 0 ? integer / 100000.0 : (Math.Floor(integer / 10000.0) + 1) / 10.0;
    }
}
