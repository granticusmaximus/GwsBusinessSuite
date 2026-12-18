using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Overwatch;

// WorldMonitor + Gods-Eye-View pure domain models & engines (18-12-26):
//   - Country Instability Index (CII, 0-100) correlating Conflict, World News, IODA Outages,
//     Sanctions, Humanitarian alerts, and Travel advisories.
//   - Focal Point Convergence detector highlighting multi-domain hotspots.
//   - 1-Click Situation Lens Presets.
//   - Natural-Language Spatial Command Parser (instant deterministic execution + geocoding fallback).
public interface IWorldMonitorService
{
    Task<WorldMonitorSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
}

public sealed record CountryInstabilityInput(
    string Code,
    string Name,
    double Latitude,
    double Longitude,
    int ConflictEvents,
    int NewsStories,
    int InternetOutages,
    int SanctionsEntities,
    int HumanitarianAlerts,
    int TravelAdvisoryLevel,
    bool HasReportingBlackout = false,
    int PriorWeekConflictAndNews = 0);

public sealed record CountryInstabilityScore(
    string Code,
    string Name,
    int Score,
    string Tier,
    int Delta7d,
    int ConflictPoints,
    int NewsPoints,
    int OutagePoints,
    int SanctionsPoints,
    int HumanitarianPoints,
    int TravelPoints,
    double Latitude,
    double Longitude,
    IReadOnlyList<string> Drivers);

public sealed record FocalPointAlert(
    string Id,
    string Title,
    string CountryCode,
    string Severity,
    int DomainCount,
    IReadOnlyList<string> Domains,
    string Summary,
    double Latitude,
    double Longitude);

public sealed record WorldMonitorSnapshot(
    IReadOnlyList<CountryInstabilityScore> Countries,
    IReadOnlyList<FocalPointAlert> FocalPoints,
    DateTimeOffset GeneratedAt);

public sealed record OverwatchSituationPreset(
    string Key,
    string Label,
    string Description,
    IReadOnlyList<string> Layers,
    bool EnableCii = false,
    string? Optics = null);

public static class OverwatchOpticsModes
{
    public const string Standard = "standard";
    public const string Flir = "flir";
    public const string Nvg = "nvg";
    public const string Crt = "crt";
    public const string Noir = "noir";

    public static readonly IReadOnlyList<(string Key, string Label, string Hint)> All =
    [
        (Standard, "STD", "Standard optics"),
        (Flir, "FLIR", "Thermal high-contrast optics (WebKit/Mac safe)"),
        (Nvg, "NVG", "Night-vision phosphor green optics"),
        (Crt, "CRT", "Tactical CRT scanline optics"),
        (Noir, "NOIR", "Monochrome high-contrast noir optics"),
    ];

    public static bool IsValid(string? key) => All.Any(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
}

public static class OverwatchPresets
{
    public static readonly IReadOnlyList<OverwatchSituationPreset> All =
    [
        new("geopolitical", "GEOPOLITICAL", "Country Instability Index + World News + Conflict + Convergence + Travel",
            ["world-news", "conflict", "convergence", "travel"], EnableCii: true),
        new("maritime", "MARITIME", "Live Ships (AIS) + 28 Maritime Chokepoints + Submarine Cables + Hazards",
            ["ships", "chokepoints", "cables", "hazards"]),
        new("cyber", "CYBER & INFRA", "C2 Threats + Internet Outages + Power Outages + Critical Infra + Cables",
            ["c2", "internet-outages", "outages", "infrastructure", "cables"]),
        new("aerospace", "AIR & ORBIT", "Live Aircraft (ADS-B) + Satellites + Airports + Space Weather",
            ["aircraft", "satellites", "airports", "aurora"]),
        new("sanctions", "SANCTIONS", "People Sanctions Shading + Conflict + Live Ships + Live Aircraft",
            ["people-sanctions", "conflict", "ships", "aircraft"]),
    ];

    public static OverwatchSituationPreset? Find(string? key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
}

public static class WorldMonitorEngine
{
    // Computes a transparent 0-100 Country Instability Index from live multi-domain inputs.
    public static CountryInstabilityScore ScoreCountry(CountryInstabilityInput input)
    {
        var conflictPts = Math.Min(30, input.ConflictEvents switch
        {
            <= 0 => 0,
            1 => 8,
            <= 3 => 16,
            <= 8 => 24,
            _ => 30
        });
        var newsPts = Math.Min(20, input.NewsStories switch
        {
            <= 0 => 0,
            1 => 5,
            <= 3 => 10,
            <= 7 => 15,
            _ => 20
        });
        var outagePts = Math.Min(20, (input.InternetOutages > 0 ? Math.Min(15, 8 + input.InternetOutages * 3) : 0) + (input.HasReportingBlackout ? 8 : 0));
        var sanctionsPts = Math.Min(15, input.SanctionsEntities switch
        {
            <= 0 => 0,
            <= 5 => 4,
            <= 25 => 8,
            <= 100 => 12,
            _ => 15
        });
        var humPts = Math.Min(10, input.HumanitarianAlerts switch
        {
            <= 0 => 0,
            1 => 4,
            <= 3 => 7,
            _ => 10
        });
        var travelPts = input.TravelAdvisoryLevel switch
        {
            >= 4 => 5,
            3 => 3,
            2 => 1,
            _ => 0
        };

        var total = Math.Clamp(conflictPts + newsPts + outagePts + sanctionsPts + humPts + travelPts, 0, 100);
        var tier = total >= 70 ? "CRITICAL" : total >= 45 ? "HIGH" : total >= 25 ? "ELEVATED" : "GUARDED";
        var currentActivity = input.ConflictEvents * 3 + input.NewsStories * 2;
        var delta = Math.Clamp(currentActivity - input.PriorWeekConflictAndNews, -25, 25);

        var drivers = new List<string>();
        if (conflictPts > 0) drivers.Add($"{input.ConflictEvents} conflict");
        if (newsPts > 0) drivers.Add($"{input.NewsStories} crisis news");
        if (outagePts > 0) drivers.Add(input.HasReportingBlackout ? "internet blackout" : $"{input.InternetOutages} outage(s)");
        if (sanctionsPts > 0) drivers.Add($"{input.SanctionsEntities} sanctions");
        if (humPts > 0) drivers.Add($"{input.HumanitarianAlerts} humanitarian");
        if (travelPts >= 3) drivers.Add($"Level {input.TravelAdvisoryLevel} travel");

        return new CountryInstabilityScore(
            input.Code.ToUpperInvariant(), input.Name, total, tier, delta,
            conflictPts, newsPts, outagePts, sanctionsPts, humPts, travelPts,
            input.Latitude, input.Longitude, drivers);
    }

    // Surfaces multi-domain focal points where 2+ independent domains converge on the same country or chokepoint.
    public static IReadOnlyList<FocalPointAlert> DetectFocalPoints(
        IReadOnlyList<CountryInstabilityScore> scores,
        IReadOnlyList<(string Name, string CountryCode, double Lat, double Lon, string Detail)>? disruptedChokepoints = null)
    {
        var alerts = new List<FocalPointAlert>();
        foreach (var c in scores.Where(s => s.Score >= 25))
        {
            var domains = new List<string>();
            if (c.ConflictPoints > 0) domains.Add("Conflict");
            if (c.NewsPoints > 0) domains.Add("World News");
            if (c.OutagePoints > 0) domains.Add("Internet Outage");
            if (c.SanctionsPoints > 0) domains.Add("Sanctions");
            if (c.HumanitarianPoints > 0) domains.Add("Humanitarian");
            if (c.TravelPoints >= 3) domains.Add("Travel Warning");
            if (domains.Count < 2) continue;

            var severity = c.Score >= 70 || domains.Count >= 4 ? "CRITICAL" : c.Score >= 45 || domains.Count >= 3 ? "HIGH" : "ELEVATED";
            alerts.Add(new FocalPointAlert(
                "fp-" + c.Code.ToLowerInvariant(),
                $"{c.Name} Multi-Domain Convergence",
                c.Code,
                severity,
                domains.Count,
                domains,
                $"CII {c.Score}/100 ({c.Tier}) — {string.Join(" + ", c.Drivers)}",
                c.Latitude,
                c.Longitude));
        }

        foreach (var cp in disruptedChokepoints ?? [])
        {
            alerts.Add(new FocalPointAlert(
                "fp-cp-" + cp.Name.ToLowerInvariant().Replace(' ', '-'),
                $"Maritime Chokepoint Stress: {cp.Name}",
                cp.CountryCode,
                "HIGH",
                2,
                ["Maritime Chokepoint", "Supply Chain"],
                cp.Detail,
                cp.Lat,
                cp.Lon));
        }

        return alerts
            .OrderByDescending(a => a.Severity == "CRITICAL" ? 3 : a.Severity == "HIGH" ? 2 : 1)
            .ThenByDescending(a => a.DomainCount)
            .ThenBy(a => a.Title, StringComparer.Ordinal)
            .Take(12)
            .ToList();
    }
}

public sealed record SpatialCommandTarget(string Name, double Latitude, double Longitude, double AltitudeMeters);

public sealed record SpatialCommandPlan(
    string RawInput,
    SpatialCommandTarget? FlyToTarget,
    string? GeocodeQuery,
    string? OpticsMode,
    string? PresetKey,
    IReadOnlyList<string> EnableLayers,
    bool EnableCii,
    bool ReleaseLock,
    string? LockTargetName,
    string Summary);

public static partial class OverwatchCommandParser
{
    private static readonly IReadOnlyDictionary<string, SpatialCommandTarget> Landmarks = new Dictionary<string, SpatialCommandTarget>(StringComparer.OrdinalIgnoreCase)
    {
        ["strait of hormuz"] = new("Strait of Hormuz", 26.5667, 56.2500, 420_000),
        ["hormuz"] = new("Strait of Hormuz", 26.5667, 56.2500, 420_000),
        ["suez"] = new("Suez Canal", 30.5852, 32.2654, 260_000),
        ["suez canal"] = new("Suez Canal", 30.5852, 32.2654, 260_000),
        ["bab el-mandeb"] = new("Bab el-Mandeb", 12.5833, 43.3333, 420_000),
        ["red sea"] = new("Red Sea", 20.0, 38.5, 1_800_000),
        ["panama canal"] = new("Panama Canal", 9.08, -79.68, 180_000),
        ["taiwan strait"] = new("Taiwan Strait", 24.5, 119.5, 750_000),
        ["taiwan"] = new("Taiwan", 23.6978, 120.9605, 850_000),
        ["malacca"] = new("Strait of Malacca", 2.5, 101.2, 650_000),
        ["south china sea"] = new("South China Sea", 13.0, 114.0, 2_200_000),
        ["black sea"] = new("Black Sea", 43.4, 34.0, 1_200_000),
        ["ukraine"] = new("Ukraine", 48.3794, 31.1656, 1_600_000),
        ["kyiv"] = new("Kyiv", 50.4501, 30.5234, 80_000),
        ["gaza"] = new("Gaza", 31.5017, 34.4668, 120_000),
        ["israel"] = new("Israel", 31.0461, 34.8516, 650_000),
        ["iran"] = new("Iran", 32.4279, 53.6880, 2_200_000),
        ["washington"] = new("Washington, DC", 38.9072, -77.0369, 60_000),
        ["london"] = new("London", 51.5074, -0.1278, 60_000),
        ["moscow"] = new("Moscow", 55.7558, 37.6173, 100_000),
        ["beijing"] = new("Beijing", 39.9042, 116.4074, 120_000),
        ["tokyo"] = new("Tokyo", 35.6762, 139.6503, 90_000),
        ["new york"] = new("New York", 40.7128, -74.0060, 55_000),
        ["st louis"] = new("St. Louis", 38.6270, -90.1994, 70_000),
        ["st. louis"] = new("St. Louis", 38.6270, -90.1994, 70_000),
    };

    private static readonly (string Keyword, string LayerKey)[] LayerKeywords =
    [
        ("chokepoint", "chokepoints"),
        ("ship", "ships"),
        ("maritime", "ships"),
        ("vessel", "ships"),
        ("aircraft", "aircraft"),
        ("flight", "aircraft"),
        ("plane", "aircraft"),
        ("satellite", "satellites"),
        ("orbit", "satellites"),
        ("iss", "satellites"),
        ("conflict", "conflict"),
        ("war", "conflict"),
        ("news", "world-news"),
        ("convergence", "convergence"),
        ("cable", "cables"),
        ("internet", "internet-outages"),
        ("outage", "internet-outages"),
        ("power", "outages"),
        ("hazard", "hazards"),
        ("earthquake", "hazards"),
        ("fire", "hazards"),
        ("radar", "radar"),
        ("weather", "radar"),
        ("cyber", "c2"),
        ("c2", "c2"),
        ("sanction", "people-sanctions"),
        ("travel", "travel"),
        ("humanitarian", "humanitarian"),
        ("3d", "threed"),
    ];

    public static SpatialCommandPlan Parse(string? raw)
    {
        var input = (raw ?? string.Empty).Trim();
        var lower = input.ToLowerInvariant();
        if (input.Length == 0)
            return new(input, null, null, null, null, [], false, false, null, "Type a spatial command (e.g. \"Fly to Strait of Hormuz, enable chokepoints + ships + FLIR\").");

        // Optics
        string? optics = null;
        if (Regex.IsMatch(lower, @"\b(flir|thermal|infrared)\b")) optics = OverwatchOpticsModes.Flir;
        else if (Regex.IsMatch(lower, @"\b(nvg|night\s*vision)\b")) optics = OverwatchOpticsModes.Nvg;
        else if (Regex.IsMatch(lower, @"\b(crt|scanline)\b")) optics = OverwatchOpticsModes.Crt;
        else if (Regex.IsMatch(lower, @"\bnoir\b")) optics = OverwatchOpticsModes.Noir;
        else if (Regex.IsMatch(lower, @"\b(standard\s+optics|normal\s+optics|reset\s+optics)\b")) optics = OverwatchOpticsModes.Standard;

        // Situation presets
        string? preset = null;
        if (Regex.IsMatch(lower, @"\bgeopolitical\b")) preset = "geopolitical";
        else if (Regex.IsMatch(lower, @"\b(maritime\s+preset|supply\s+chain)\b")) preset = "maritime";
        else if (Regex.IsMatch(lower, @"\b(cyber\s+preset|cyber\s+infra)\b")) preset = "cyber";
        else if (Regex.IsMatch(lower, @"\b(aerospace|air\s+and\s+orbit)\b")) preset = "aerospace";

        // CII shading
        var enableCii = Regex.IsMatch(lower, @"\b(cii|instability|focal\s*point)\b");

        // Target lock / release
        var releaseLock = Regex.IsMatch(lower, @"\b(release\s*lock|unlock|stop\s*follow|exit\s*cockpit)\b");
        string? lockTarget = null;
        var lockMatch = LockPattern().Match(input);
        if (lockMatch.Success) lockTarget = lockMatch.Groups[1].Value.Trim();

        // Layers
        var layers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kw, layerKey) in LayerKeywords)
        {
            if (Regex.IsMatch(lower, $@"\b{Regex.Escape(kw)}s?\b"))
                layers.Add(layerKey);
        }

        // Known strategic landmarks (longest match first)
        SpatialCommandTarget? target = null;
        foreach (var kv in Landmarks.OrderByDescending(k => k.Key.Length))
        {
            if (lower.Contains(kv.Key, StringComparison.Ordinal))
            {
                target = kv.Value;
                break;
            }
        }

        // Fallback geocode phrase ("fly to <place>" / "go to <place>" / "zoom to <place>")
        string? geocode = null;
        if (target is null)
        {
            var fly = FlyToPattern().Match(input);
            if (fly.Success)
            {
                var place = fly.Groups[1].Value.Trim().TrimEnd(',', ';', '.');
                if (place.Length >= 2) geocode = place;
            }
        }

        var parts = new List<string>();
        if (target is not null) parts.Add($"Fly to {target.Name}");
        else if (geocode is not null) parts.Add($"Locate \"{geocode}\"");
        if (preset is not null) parts.Add($"Preset: {preset.ToUpperInvariant()}");
        if (enableCii) parts.Add("CII Shading ON");
        if (layers.Count > 0) parts.Add($"Layers: {string.Join(", ", layers)}");
        if (optics is not null) parts.Add($"Optics: {optics.ToUpperInvariant()}");
        if (lockTarget is not null) parts.Add($"Track target: {lockTarget.ToUpperInvariant()}");
        if (releaseLock) parts.Add("Release target lock");

        var summary = parts.Count == 0
            ? $"Geocoding \"{input}\"…"
            : string.Join(" · ", parts);

        // If nothing structured matched, treat the whole query as a place lookup.
        if (parts.Count == 0) geocode = input;

        return new SpatialCommandPlan(input, target, geocode, optics, preset, layers.ToList(), enableCii, releaseLock, lockTarget, summary);
    }

    [GeneratedRegex(@"\b(?:fly|go|zoom|pan|jump|focus)\s+(?:to|on|over)\s+([^+\.;]+?)(?:\s+(?:and|with|enable|show|turn)\b|$)", RegexOptions.IgnoreCase)]
    private static partial Regex FlyToPattern();

    [GeneratedRegex(@"\b(?:track|lock|follow|cockpit)\s+(?:on\s+)?([A-Za-z0-9\-]{2,20})\b", RegexOptions.IgnoreCase)]
    private static partial Regex LockPattern();
}
