namespace GwsBusinessSuite.Application.Intelligence;

// The words for a probability, on the US intelligence community's scale (ICD 203), as
// design-system/README.md sets out: every view says "Likely (55-80%)", never a bare number or a
// word of its own.
public static class Likelihood
{
    private static readonly (double Below, string Words, string Range)[] Scale =
    [
        (0.05, "Almost no chance", "1–5%"),
        (0.20, "Very unlikely", "5–20%"),
        (0.45, "Unlikely", "20–45%"),
        (0.55, "Roughly even chance", "45–55%"),
        (0.80, "Likely", "55–80%"),
        (0.95, "Very likely", "80–95%"),
        (1.01, "Almost certain", "95–99%")
    ];

    public static string Words(double probability) => Band(probability).Words;

    public static string Describe(double probability)
    {
        var band = Band(probability);
        return $"{band.Words} ({band.Range})";
    }

    private static (double Below, string Words, string Range) Band(double probability)
    {
        var p = Math.Clamp(probability, 0, 1);
        return Scale.First(s => p < s.Below);
    }
}
