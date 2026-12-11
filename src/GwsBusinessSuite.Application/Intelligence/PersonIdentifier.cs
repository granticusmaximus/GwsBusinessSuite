using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Intelligence;

// Identifier-first people search (11-12-26, people search unit 3). An identifier settles who is
// meant within its source, so searching by one returns that exact record instead of everyone who
// shares a name: a Wikidata item (Q42), an LEI (ISO 17442, check digits verified), an SEC CIK, a
// FARA registration number, or a Senate LDA lobbyist id.
public static partial class PersonIdentifier
{
    public const string Wikidata = "wikidata";
    public const string Lei = "lei";
    public const string Cik = "cik";
    public const string Fara = "fara";
    public const string Lda = "lda";

    public static PersonIdentifierMatch? Parse(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        if (value.Length is < 2 or > 40) return null;
        if (WikidataPattern().Match(value) is { Success: true } q)
            return new(Wikidata, "Q" + q.Groups[1].Value, "Wikidata item");
        if (LeiPattern().Match(value) is { Success: true } l && IsValidLei(l.Groups[1].Value.ToUpperInvariant()))
            return new(Lei, l.Groups[1].Value.ToUpperInvariant(), "LEI (legal entity)");
        if (CikPattern().Match(value) is { Success: true } c)
            return new(Cik, long.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture).ToString("D10", CultureInfo.InvariantCulture), "SEC CIK");
        if (FaraPattern().Match(value) is { Success: true } f)
            return new(Fara, int.Parse(f.Groups[1].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture), "FARA registration");
        if (LdaPattern().Match(value) is { Success: true } d)
            return new(Lda, long.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture), "Senate LDA lobbyist");
        return null;
    }

    // ISO 17442: 20 characters, the last two check digits; letters count 10-35, and the whole
    // number mod 97 must be 1 (as an IBAN).
    public static bool IsValidLei(string lei)
    {
        if (lei.Length != 20 || !lei.All(char.IsAsciiLetterOrDigit) || !char.IsAsciiDigit(lei[18]) || !char.IsAsciiDigit(lei[19])) return false;
        var digits = string.Concat(lei.Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (char.ToUpperInvariant(ch) - 'A' + 10).ToString(CultureInfo.InvariantCulture)));
        return BigInteger.Parse(digits, CultureInfo.InvariantCulture) % 97 == 1;
    }

    [GeneratedRegex(@"^(?:wikidata:\s*)?[Qq](\d{1,10})$")]
    private static partial Regex WikidataPattern();

    [GeneratedRegex(@"^(?:lei:\s*)?([A-Za-z0-9]{18}\d{2})$")]
    private static partial Regex LeiPattern();

    [GeneratedRegex(@"^(?:CIK|cik)[:\s#]*0*(\d{1,10})$")]
    private static partial Regex CikPattern();

    [GeneratedRegex(@"^(?:FARA|fara)[:\s#]*(\d{1,6})$")]
    private static partial Regex FaraPattern();

    [GeneratedRegex(@"^(?:LDA|lda)[:\s#]*(\d{1,10})$")]
    private static partial Regex LdaPattern();
}

public sealed record PersonIdentifierMatch(string Kind, string Value, string Label)
{
    public string Key => Kind + ":" + Value;
}
