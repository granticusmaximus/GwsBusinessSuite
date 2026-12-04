namespace GwsBusinessSuite.Application.ThreatIntel;

// The Signals tab (04-12-26, design A): the feeds that used to be seven separate cards, merged
// into one dated stream that can be filtered by source. abuse.ch's live infrastructure (C2
// servers, malicious URLs, indicators, samples) isn't merged in: it is hundreds of raw
// indicators rather than news, and it has its own defanged view.
public enum ThreatSignalSource
{
    Kev,
    NewCve,
    Otx,
    Briefing,
    Breach,
    MaliciousPackage,
    SecFiling,
    Ransomware,
    News,
    Misp
}

public enum ThreatSignalSeverity
{
    Info,
    Medium,
    High
}

public sealed record ThreatSignal(
    ThreatSignalSource Source,
    string Title,
    string Detail,
    DateTimeOffset At,
    string? Url,
    ThreatSignalSeverity Severity,
    // Set for a CVE id the page can open in its own CVE detail rather than an outside link.
    string? CveId = null,
    // The indicators a news article names, for one-click investigation (04-12-26).
    IReadOnlyList<ClassifiedIndicator>? Indicators = null,
    // A CIRCL MISP OSINT event, whose indicators load on demand.
    Guid? MispEventId = null);

public sealed record ThreatSignalInputs(
    IReadOnlyList<KnownExploitedVulnerability> Kev,
    IReadOnlyList<NewCve> NewCves,
    IReadOnlyList<OtxPulse> Pulses,
    IReadOnlyList<ThreatBriefing> Briefings,
    IReadOnlyList<DataBreach> Breaches,
    IReadOnlyList<MaliciousPackage> Packages,
    IReadOnlyList<CyberDisclosure> Filings,
    IReadOnlyList<RansomwareVictim>? Ransomware = null,
    IReadOnlyList<SecurityNewsItem>? News = null,
    IReadOnlyList<MispEvent>? Misp = null);

public static class ThreatSignalStream
{
    // The KEV catalog holds over a thousand entries; only its most recent additions are news.
    public const int KevTaken = 40;

    // A breach this large, or one exposing passwords, is worth a closer look.
    private const long LargeBreachAccounts = 1_000_000;

    public static string Label(ThreatSignalSource source) => source switch
    {
        ThreatSignalSource.Kev => "Exploited (CISA KEV)",
        ThreatSignalSource.NewCve => "New CVE",
        ThreatSignalSource.Otx => "OTX pulse",
        ThreatSignalSource.Briefing => "Briefing",
        ThreatSignalSource.Breach => "Data breach",
        ThreatSignalSource.MaliciousPackage => "Malicious package",
        ThreatSignalSource.SecFiling => "SEC filing",
        ThreatSignalSource.Ransomware => "Ransomware victim",
        ThreatSignalSource.News => "Security news",
        ThreatSignalSource.Misp => "MISP OSINT (CIRCL)",
        _ => source.ToString()
    };

    // Newest first. Items without a date (a pulse or briefing the source left undated) sort last
    // rather than being dropped.
    public static IReadOnlyList<ThreatSignal> Build(ThreatSignalInputs inputs)
    {
        var signals = new List<ThreatSignal>();

        signals.AddRange(inputs.Kev
            .OrderByDescending(k => k.DateAdded)
            .Take(KevTaken)
            .Select(k => new ThreatSignal(
                ThreatSignalSource.Kev,
                $"{k.CveId}: {k.Vendor} {k.Product}",
                k.KnownRansomwareUse ? $"{k.Name}. Used by ransomware." : k.Name,
                StartOfDay(k.DateAdded),
                null,
                k.KnownRansomwareUse ? ThreatSignalSeverity.High : ThreatSignalSeverity.Medium,
                k.CveId)));

        signals.AddRange(inputs.NewCves.Select(c => new ThreatSignal(
            ThreatSignalSource.NewCve,
            string.Join(" · ", new[] { c.Id, c.Vendor, c.Product }.Where(part => !string.IsNullOrWhiteSpace(part))),
            c.Summary,
            c.Published,
            null,
            c.Score switch { >= 9 => ThreatSignalSeverity.High, >= 7 => ThreatSignalSeverity.Medium, _ => ThreatSignalSeverity.Info },
            c.Id)));

        signals.AddRange(inputs.Pulses.Select(p => new ThreatSignal(
            ThreatSignalSource.Otx,
            p.Name,
            p.IndicatorCount == 1 ? "1 indicator" : $"{p.IndicatorCount} indicators",
            p.Created ?? DateTimeOffset.MinValue,
            p.PulseUrl,
            ThreatSignalSeverity.Info)));

        signals.AddRange(inputs.Briefings.Select(b => new ThreatSignal(
            ThreatSignalSource.Briefing,
            b.Title,
            b.Description,
            b.PublishedAt ?? DateTimeOffset.MinValue,
            b.Url,
            b.Severity?.ToUpperInvariant() switch
            {
                "CRITICAL" or "HIGH" => ThreatSignalSeverity.High,
                "MEDIUM" => ThreatSignalSeverity.Medium,
                _ => ThreatSignalSeverity.Info
            })));

        signals.AddRange(inputs.Breaches.Select(b => new ThreatSignal(
            ThreatSignalSource.Breach,
            b.Title,
            $"{b.AccountCount:N0} accounts" + (b.DataClasses.Count > 0 ? $": {string.Join(", ", b.DataClasses.Take(4))}" : ""),
            b.AddedDate,
            b.ReferenceUrl,
            b.AccountCount >= LargeBreachAccounts || b.DataClasses.Contains("Passwords", StringComparer.OrdinalIgnoreCase)
                ? ThreatSignalSeverity.Medium
                : ThreatSignalSeverity.Info)));

        signals.AddRange(inputs.Packages.Select(p => new ThreatSignal(
            ThreatSignalSource.MaliciousPackage,
            $"{p.Name} ({p.Ecosystem})",
            p.Summary,
            p.Published ?? DateTimeOffset.MinValue,
            p.Url,
            ThreatSignalSeverity.Medium)));

        signals.AddRange(inputs.Filings.Select(f => new ThreatSignal(
            ThreatSignalSource.SecFiling,
            f.Company,
            "8-K, Item 1.05: a material cybersecurity incident",
            StartOfDay(f.Filed),
            f.Url,
            ThreatSignalSeverity.Medium)));

        signals.AddRange((inputs.Ransomware ?? []).Select(v => new ThreatSignal(
            ThreatSignalSource.Ransomware,
            $"{v.Name} (claimed by {v.Group})",
            v.Description ?? "Posted on a ransomware leak site",
            v.Discovered,
            v.Url,
            ThreatSignalSeverity.Medium)));

        signals.AddRange((inputs.News ?? []).Select(n => new ThreatSignal(
            ThreatSignalSource.News,
            n.Title,
            $"{n.Source}: {n.Summary}",
            n.Published ?? DateTimeOffset.MinValue,
            n.Url,
            n.HasActionableIndicators ? ThreatSignalSeverity.Medium : ThreatSignalSeverity.Info,
            Indicators: n.Indicators.Count > 0 ? n.Indicators : null)));

        signals.AddRange((inputs.Misp ?? []).Select(e => new ThreatSignal(
            ThreatSignalSource.Misp,
            e.Info,
            MispDetail(e),
            e.Updated,
            null,
            e.ThreatLevel == 1 ? ThreatSignalSeverity.Medium : ThreatSignalSeverity.Info,
            MispEventId: e.Id)));

        return signals.OrderByDescending(s => s.At).ToList();
    }

    // "Actors: Turla Group · Malware: Kazuar · ATT&CK: Email Collection (T1114), +3 more".
    public static string MispDetail(MispEvent e)
    {
        static string List(IReadOnlyList<string> items, int shown) =>
            string.Join(", ", items.Take(shown)) + (items.Count > shown ? $", +{items.Count - shown} more" : "");
        var parts = new List<string>();
        if (e.Actors.Count > 0) parts.Add("Actors: " + List(e.Actors, 3));
        if (e.Malware.Count > 0) parts.Add("Malware: " + List(e.Malware, 3));
        if (e.Techniques.Count > 0) parts.Add("ATT&CK: " + List(e.Techniques, 3));
        parts.Add($"Threat level {e.ThreatLevelName.ToLowerInvariant()}");
        return string.Join(" · ", parts);
    }

    // "All" leaves out new CVEs scored under 7 (or unscored): CIRCL sends about 100 a day, which
    // buried the KEV entries, breaches and briefings (04-12-26). The New CVE chip shows them all.
    // News without an indicator to act on is left out of "All" the same way; its chip shows every article.
    public static bool InAll(ThreatSignal signal) =>
        signal.Source is not (ThreatSignalSource.NewCve or ThreatSignalSource.News) || signal.Severity >= ThreatSignalSeverity.Medium;

    // KEV records only the day an entry was added, so "new" means on or after the day of the
    // last visit; other sources carry a time. A first visit marks nothing as new.
    public static bool IsNew(ThreatSignal signal, DateTimeOffset? lastVisit) =>
        lastVisit is { } visit && signal.At != DateTimeOffset.MinValue
        && (signal.Source is ThreatSignalSource.Kev or ThreatSignalSource.SecFiling
            ? signal.At >= StartOfDay(DateOnly.FromDateTime(visit.UtcDateTime))
            : signal.At >= visit);

    private static DateTimeOffset StartOfDay(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
