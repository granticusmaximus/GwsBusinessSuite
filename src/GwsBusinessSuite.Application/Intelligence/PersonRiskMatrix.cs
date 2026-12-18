namespace GwsBusinessSuite.Application.Intelligence;

// Explainable 6-axis Risk Matrix & 2nd-Degree Org/Sanctions Exposure (18-12-26).
// Every point is deterministically computed from graded evidence with plain-English reasons;
// zero opaque scoring or invented claims.
public sealed record SecondDegreeExposure(
    string Organisation,
    string Relation,
    string HitSource,
    string HitName,
    string Detail,
    string? Url);

public sealed record RiskAxis(
    string Key,
    string Label,
    int Score,
    int MaxScore,
    string Level,
    IReadOnlyList<string> Reasons);

public sealed record PersonRiskSummary(
    int CompositeScore,
    string OverallTier,
    IReadOnlyList<RiskAxis> Axes,
    string Summary);

public static class PersonRiskMatrix
{
    public static PersonRiskSummary Evaluate(
        IReadOnlyList<PersonRecord> records,
        IReadOnlyList<SecondDegreeExposure>? secondDegree = null,
        IReadOnlyList<BrokerSighting>? brokerSightings = null,
        int adverseNewsCount = 0)
    {
        var second = secondDegree ?? [];
        var brokers = brokerSightings ?? [];

        // 1. Direct Sanctions & Wanted (0..30)
        var sanctionsHits = records.Where(r => r.Source == PeopleSourceNames.Sanctions).ToList();
        var wantedHits = records.Where(r => r.Source == PeopleSourceNames.FbiWanted).ToList();
        var sScore = Math.Min(30, sanctionsHits.Count * 22 + wantedHits.Count * 25);
        var sReasons = new List<string>();
        if (sanctionsHits.Count > 0) sReasons.Add($"{sanctionsHits.Count} direct sanctions list match(es) ({string.Join(", ", sanctionsHits.Select(h => h.Organisation ?? h.Source).Distinct().Take(3))}).");
        if (wantedHits.Count > 0) sReasons.Add($"{wantedHits.Count} FBI Wanted poster match(es).");
        if (sReasons.Count == 0) sReasons.Add("No direct sanctions or FBI Wanted matches.");

        // 2. Politically Exposed Person / Public Office (0..20)
        var pepRecords = records.Where(r => r.PoliticallyExposed || r.Source is PeopleSourceNames.UsCongress or PeopleSourceNames.UkParliament or PeopleSourceNames.Lobbyists or PeopleSourceNames.ForeignAgents).ToList();
        var pepScore = Math.Min(20,
            (records.Any(r => r.PoliticallyExposed) ? 10 : 0)
            + (records.Any(r => r.Source is PeopleSourceNames.UsCongress or PeopleSourceNames.UkParliament) ? 8 : 0)
            + (records.Any(r => r.Source == PeopleSourceNames.ForeignAgents) ? 12 : 0)
            + (records.Any(r => r.Source == PeopleSourceNames.Lobbyists) ? 6 : 0));
        var pepReasons = new List<string>();
        if (records.Any(r => r.PoliticallyExposed)) pepReasons.Add("Holds or held public office (Wikidata P39).");
        if (records.Any(r => r.Source == PeopleSourceNames.ForeignAgents)) pepReasons.Add("Registered under FARA (Foreign Agents Registration Act).");
        if (records.Any(r => r.Source == PeopleSourceNames.Lobbyists)) pepReasons.Add("Registered federal lobbyist (Senate LDA).");
        if (records.Any(r => r.Source is PeopleSourceNames.UsCongress or PeopleSourceNames.UkParliament)) pepReasons.Add("Legislative public official record found.");
        if (pepReasons.Count == 0) pepReasons.Add("No public office, lobbying, or FARA registration found.");

        // 3. Legal, Court & Adverse Media (0..20)
        var courtHits = records.Where(r => r.Source == PeopleSourceNames.CourtListener).ToList();
        var factChecks = records.Where(r => r.Source == PeopleSourceNames.FactCheck).ToList();
        var legalScore = Math.Min(20, courtHits.Count * 5 + adverseNewsCount * 6 + factChecks.Count * 4);
        var legalReasons = new List<string>();
        if (courtHits.Count > 0) legalReasons.Add($"Named in {courtHits.Count} CourtListener opinion(s).");
        if (adverseNewsCount > 0) legalReasons.Add($"{adverseNewsCount} adverse news item(s) matched.");
        if (factChecks.Count > 0) legalReasons.Add($"{factChecks.Count} Google Fact Check ClaimReview record(s).");
        if (legalReasons.Count == 0) legalReasons.Add("No court opinions, fact-checks, or adverse media matches.");

        // 4. Offshore, Financial & Corporate Filings (0..15)
        var offshoreHits = records.Where(r => r.Source == PeopleSourceNames.OffshoreLeaks).ToList();
        var edgarHits = records.Where(r => r.Source == PeopleSourceNames.Edgar).ToList();
        var nonprofitHits = records.Where(r => r.Source == PeopleSourceNames.ProPublica990).ToList();
        var finScore = Math.Min(15, offshoreHits.Count * 10 + (edgarHits.Count > 0 ? 3 : 0) + (nonprofitHits.Count > 0 ? 2 : 0));
        var finReasons = new List<string>();
        if (offshoreHits.Count > 0) finReasons.Add($"{offshoreHits.Count} ICIJ Offshore Leaks entity/officer match(es).");
        if (edgarHits.Count > 0) finReasons.Add($"{edgarHits.Count} SEC EDGAR insider filing(s).");
        if (nonprofitHits.Count > 0) finReasons.Add($"{nonprofitHits.Count} ProPublica Form 990 nonprofit match(es).");
        if (finReasons.Count == 0) finReasons.Add("No offshore leaks or insider financial filings found.");

        // 5. 2nd-Degree Organisation & Sanctions Exposure (0..10)
        var orgScore = Math.Min(10, second.Count * 5);
        var orgReasons = second.Count > 0
            ? second.Take(3).Select(e => $"{e.Organisation} matched {e.HitSource} ({e.HitName}).").ToList()
            : ["No 2nd-degree sanctions or federal-award hits on linked organisations."];

        // 6. Broker & Personal Privacy Exposure (0..5)
        var brokerScore = Math.Min(5, brokers.Count switch { 0 => 0, <= 2 => 2, <= 5 => 4, _ => 5 });
        var brokerReasons = brokers.Count > 0
            ? new List<string> { $"Passively indexed on {brokers.Count} people-search broker domain(s) ({string.Join(", ", brokers.Select(b => b.SiteName).Distinct().Take(4))})." }
            : ["No broker index sightings checked or detected."];

        var axes = new List<RiskAxis>
        {
            BuildAxis("sanctions", "Sanctions & Wanted", sScore, 30, sReasons),
            BuildAxis("pep", "PEP & Public Role", pepScore, 20, pepReasons),
            BuildAxis("legal", "Legal & Adverse Media", legalScore, 20, legalReasons),
            BuildAxis("financial", "Offshore & Filings", finScore, 15, finReasons),
            BuildAxis("org_exposure", "2nd-Degree Org Exposure", orgScore, 10, orgReasons),
            BuildAxis("privacy", "Broker Privacy Exposure", brokerScore, 5, brokerReasons),
        };

        var total = Math.Clamp(axes.Sum(a => a.Score), 0, 100);
        var tier = total >= 50 || sScore >= 20 ? "Critical"
            : total >= 25 ? "Elevated"
            : total >= 10 ? "Moderate"
            : "Low";
        var activeAxes = axes.Where(a => a.Score > 0).Select(a => $"{a.Label} ({a.Score}/{a.MaxScore})").ToList();
        var summary = activeAxes.Count == 0
            ? "No elevated risk indicators across checked public registries."
            : $"Driven by: {string.Join(" · ", activeAxes)}.";

        return new PersonRiskSummary(total, tier, axes, summary);
    }

    public static PersonRiskSummary EvaluateProfile(PersonProfile profile, int brokerExposureCount = 0)
    {
        var active = profile.Facts.Where(f => !f.Disputed).ToList();
        var sScore = Math.Min(30, (profile.Sanctioned ? 25 : 0) + (profile.Wanted ? 25 : 0));
        var sReasons = new List<string>();
        if (profile.Sanctioned) sReasons.Add("Listed on a sanctions list.");
        if (profile.Wanted) sReasons.Add("Matched on FBI Wanted.");
        if (sReasons.Count == 0) sReasons.Add("No direct sanctions or wanted findings.");

        var pepScore = Math.Min(20, (profile.PoliticallyExposed ? 12 : 0)
            + (active.Any(f => f.Source == PeopleSourceNames.ForeignAgents) ? 10 : 0)
            + (active.Any(f => f.Source == PeopleSourceNames.Lobbyists) ? 6 : 0));
        var pepReasons = new List<string>();
        if (profile.PoliticallyExposed) pepReasons.Add("Holds or held public office.");
        if (active.Any(f => f.Source == PeopleSourceNames.ForeignAgents)) pepReasons.Add("FARA registrant finding.");
        if (active.Any(f => f.Source == PeopleSourceNames.Lobbyists)) pepReasons.Add("Senate LDA lobbyist finding.");
        if (pepReasons.Count == 0) pepReasons.Add("No PEP or lobbying findings.");

        var legalHits = active.Count(f => f.Source is PeopleSourceNames.CourtListener or PeopleSourceNames.AdverseNews or PeopleSourceNames.FactCheck);
        var legalScore = Math.Min(20, legalHits * 5);
        var legalReasons = legalHits > 0 ? new List<string> { $"{legalHits} court, fact-check, or adverse news finding(s)." } : ["No legal or adverse news findings."];

        var offshore = active.Count(f => f.Source == PeopleSourceNames.OffshoreLeaks);
        var filings = active.Count(f => f.Source is PeopleSourceNames.Edgar or PeopleSourceNames.ProPublica990);
        var finScore = Math.Min(15, offshore * 10 + Math.Min(5, filings * 2));
        var finReasons = new List<string>();
        if (offshore > 0) finReasons.Add($"{offshore} ICIJ Offshore Leaks finding(s).");
        if (filings > 0) finReasons.Add($"{filings} SEC/990 filing finding(s).");
        if (finReasons.Count == 0) finReasons.Add("No offshore or corporate filing findings.");

        var orgScore = Math.Min(10, profile.Chains.Count * 3 + Math.Min(4, profile.Pivots.Count));
        var orgReasons = orgScore > 0
            ? new List<string> { $"{profile.Chains.Count} ownership chain(s) and {profile.Pivots.Count} shared-organisation pivot(s)." }
            : ["No ownership chains or co-affiliated pivots in graph."];

        var brokerScore = Math.Min(5, brokerExposureCount switch { 0 => 0, <= 2 => 2, <= 5 => 4, _ => 5 });
        var brokerReasons = brokerExposureCount > 0
            ? new List<string> { $"{brokerExposureCount} tracked broker exposure sighting(s)." }
            : ["No tracked broker exposures."];

        var axes = new List<RiskAxis>
        {
            BuildAxis("sanctions", "Sanctions & Wanted", sScore, 30, sReasons),
            BuildAxis("pep", "PEP & Public Role", pepScore, 20, pepReasons),
            BuildAxis("legal", "Legal & Adverse Media", legalScore, 20, legalReasons),
            BuildAxis("financial", "Offshore & Filings", finScore, 15, finReasons),
            BuildAxis("org_exposure", "Network & Ownership", orgScore, 10, orgReasons),
            BuildAxis("privacy", "Broker Privacy Exposure", brokerScore, 5, brokerReasons),
        };
        var total = Math.Clamp(axes.Sum(a => a.Score), 0, 100);
        var tier = total >= 50 || sScore >= 20 ? "Critical" : total >= 25 ? "Elevated" : total >= 10 ? "Moderate" : "Low";
        var activeAxes = axes.Where(a => a.Score > 0).Select(a => $"{a.Label} ({a.Score}/{a.MaxScore})").ToList();
        var summary = activeAxes.Count == 0 ? "No elevated risk indicators recorded in this profile." : $"Driven by: {string.Join(" · ", activeAxes)}.";
        return new PersonRiskSummary(total, tier, axes, summary);
    }

    private static RiskAxis BuildAxis(string key, string label, int score, int max, IReadOnlyList<string> reasons)
    {
        var ratio = max == 0 ? 0d : (double)score / max;
        var level = ratio >= 0.65 ? "high" : ratio >= 0.25 ? "medium" : score > 0 ? "low" : "none";
        return new RiskAxis(key, label, score, max, level, reasons);
    }
}
