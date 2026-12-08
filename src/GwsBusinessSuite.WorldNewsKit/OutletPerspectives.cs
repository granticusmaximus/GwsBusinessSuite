namespace GwsBusinessSuite.WorldNewsKit;

// Editorial / institutional lane for outlets so SentinelGPT and the UI can balance perspectives
// and surface when coverage comes from a single side of the spectrum.
public static class OutletPerspectives
{
    public const string State = "State";
    public const string Public = "Public";
    public const string Wire = "Wire";
    public const string Center = "Center";
    public const string Left = "Left-leaning";
    public const string Right = "Right-leaning";
    public const string Specialist = "Specialist";
    public const string Independent = "Independent";

    private static readonly Dictionary<string, string> Lanes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Public & state-chartered international broadcasters
        ["BBC News"] = Public, ["BBC Arabic"] = Public, ["BBC Mundo"] = Public, ["BBC Russian"] = Public,
        ["BBC Ukrainian"] = Public, ["BBC Turkish"] = Public, ["BBC Persian"] = Public, ["BBC Urdu"] = Public,
        ["BBC Hindi"] = Public, ["BBC Chinese"] = Public, ["BBC Japanese"] = Public, ["BBC Korean"] = Public,
        ["BBC Vietnamese"] = Public, ["BBC Indonesia"] = Public, ["BBC News Brasil"] = Public, ["BBC Swahili"] = Public,
        ["NPR"] = Public, ["PBS News"] = Public, ["CBC News"] = Public, ["ABC News (Australia)"] = Public,
        ["RNZ"] = Public, ["DW"] = Public, ["RFI"] = Public, ["NHK"] = Public, ["NOS"] = Public,
        ["SVT Nyheter"] = Public, ["NRK"] = Public, ["tagesschau"] = Public, ["Euronews"] = Public,

        // Wire & institutional agencies
        ["Reuters"] = Wire, ["Associated Press"] = Wire, ["AP News"] = Wire, ["AFP"] = Wire,
        ["EFE"] = Wire, ["ANSA"] = Wire, ["PAP"] = Wire, ["Yonhap"] = Wire,

        // US mainstream / center / financial
        ["CBS News"] = Center, ["NBC News"] = Center, ["ABC News (US)"] = Center, ["Axios"] = Center,
        ["The Hill"] = Center, ["Politico"] = Center, ["Bloomberg"] = Center, ["CNBC"] = Center,
        ["The Christian Science Monitor"] = Center, ["ProPublica"] = Center,

        // Left-leaning / progressive
        ["The New York Times"] = Left, ["The Washington Post"] = Left, ["The Guardian"] = Left,
        ["Los Angeles Times"] = Left, ["Le Monde"] = Left, ["El País"] = Left, ["Der Spiegel"] = Left,
        ["la Repubblica"] = Left, ["Haaretz"] = Left, ["Daily Maverick"] = Left, ["Rappler"] = Left,

        // Right-leaning / conservative
        ["The Wall Street Journal"] = Right, ["Fox News"] = Right, ["New York Post"] = Right,
        ["Le Figaro"] = Right, ["Clarín"] = Right, ["La Nación"] = Right, ["Daily Sabah"] = Right,

        // Official / intergovernmental
        ["UN News"] = Specialist, ["ReliefWeb"] = Specialist, ["UN OCHA"] = Specialist,
        ["European Commission"] = Specialist, ["The White House"] = State, ["US Department of Defense"] = State,
        ["GOV.UK"] = State, ["CISA Advisories"] = Specialist, ["GDACS"] = Specialist,

        // Cyber, science & tech specialist
        ["BleepingComputer"] = Specialist, ["The Record"] = Specialist, ["Krebs on Security"] = Specialist,
        ["SecurityWeek"] = Specialist, ["The Hacker News"] = Specialist, ["Nature News"] = Specialist,
        ["ScienceDaily"] = Specialist, ["Ars Technica"] = Specialist, ["TechCrunch"] = Specialist,
        ["MIT Technology Review"] = Specialist,

        // Fact-checkers
        ["Snopes"] = Specialist, ["FactCheck.org"] = Specialist, ["PolitiFact"] = Specialist,
        ["Lead Stories"] = Specialist, ["Full Fact"] = Specialist,
    };

    public static string Of(string outletName)
    {
        if (string.IsNullOrWhiteSpace(outletName)) return Independent;
        if (Lanes.TryGetValue(outletName.Trim(), out var lane)) return lane;
        if (OutletNames.IsStateMedia(outletName)) return State;
        return Independent;
    }

    public sealed record SpectrumSummary(IReadOnlyList<(string Lane, int Count)> Lanes, bool IsOneSided);

    public static SpectrumSummary Summarize(IEnumerable<string> outletNames)
    {
        var counts = outletNames
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(Of, StringComparer.Ordinal)
            .Select(g => (Lane: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Lane, StringComparer.Ordinal)
            .ToList();
        var distinctEditorial = counts.Count(x => x.Lane is Left or Right or Center or Public or State or Wire);
        var isOneSided = counts.Count > 0 && distinctEditorial <= 1 && counts.Sum(x => x.Count) >= 2;
        return new SpectrumSummary(counts, isOneSided);
    }
}
