using GwsBusinessSuite.Application.Intelligence;

namespace GwsBusinessSuite.Application.ThreatIntel;

// The Admiralty (NATO) grading system for case entries (11-12-26, intelligence unit 15): how
// reliable the source is (A completely reliable to E unreliable, F can't be judged) and how
// credible the information is (1 confirmed by other sources to 5 improbable, 6 can't be judged).
// The two are judged separately: a reliable source can pass on a doubtful report.
public static class AdmiraltyGrade
{
    public static readonly string[] Reliabilities = ["A", "B", "C", "D", "E", "F"];
    public static readonly int[] Credibilities = [1, 2, 3, 4, 5, 6];

    public static (char Reliability, int Credibility)? Parse(string? grade)
    {
        var text = grade?.Trim().ToUpperInvariant();
        if (text is not { Length: 2 } || text[0] is < 'A' or > 'F' || text[1] is < '1' or > '6') return null;
        return (text[0], text[1] - '0');
    }

    public static string Explain(string grade) => SourceGrades.Explain(grade.ToUpperInvariant());

    // How much an entry counts as evidence, 0-1: the source's reliability times the report's
    // credibility. "Can't be judged" (F, 6) and ungraded entries count half.
    public static double Weight(string? grade)
    {
        if (Parse(grade) is not { } g) return 0.5;
        var reliability = g.Reliability switch { 'A' => 1.0, 'B' => 0.85, 'C' => 0.7, 'D' => 0.45, 'E' => 0.2, _ => 0.5 };
        var credibility = g.Credibility switch { 1 => 1.0, 2 => 0.8, 3 => 0.6, 4 => 0.3, 5 => 0.1, _ => 0.5 };
        return reliability * credibility;
    }

    // STIX 2.1 confidence (0-100) for a grade, or null when it can't be judged.
    public static int? StixConfidence(string? grade) =>
        Parse(grade) is { } g && g.Reliability != 'F' && g.Credibility != 6 ? (int)Math.Round(Weight(grade) * 100) : null;
}
