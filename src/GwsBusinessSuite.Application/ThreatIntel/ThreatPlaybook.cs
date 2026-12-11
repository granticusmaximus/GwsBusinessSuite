using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Intelligence;

namespace GwsBusinessSuite.Application.ThreatIntel;

// SentinelGPT playbooks (11-12-26, intelligence unit 21): "investigate this domain / person / company"
// runs the same tools a person would (the search box's lookups, people search, the company registry
// and sanctions lists), files what they found in a case, and writes a brief there in which every
// statement cites the source it came from. The model only words the brief; a claim citing no source
// it was given is dropped, and without a model the brief is written from the facts alone.
public interface IThreatPlaybookService
{
    Task<PlaybookResult> RunAsync(PlaybookRequest request, string owner, CancellationToken cancellationToken = default);
}

public sealed record PlaybookRequest(string Target, string Kind = PlaybookKinds.Auto, Guid? CaseId = null, string? Purpose = null);

public sealed record PlaybookResult(Guid CaseId, string CaseTitle, Guid BriefEntryId, string Kind, string Bluf, int SourceCount,
    bool WrittenByModel, IReadOnlyList<string> Steps);

public sealed record PlaybookSource(string Name, string Url);

// One finding, with the number of the source (1-based) it came from.
public sealed record PlaybookFact(string Statement, int Source);

public static class PlaybookKinds
{
    public const string Auto = "auto";
    public const string Indicator = "indicator";
    public const string Person = "person";
    public const string Company = "company";
    public static readonly IReadOnlyList<string> All = [Auto, Indicator, Person, Company];

    private static readonly Regex CompanySuffix = new(
        @"\b(inc|incorporated|llc|ltd|limited|plc|gmbh|ag|sa|s\.a\.|bv|b\.v\.|nv|corp|corporation|company|co|holdings?|group|lp|llp|oy|ab|as|spa|s\.p\.a\.|pty)\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // What to run for the target: an indicator if it reads as one, a company if its name ends like
    // one, otherwise a person.
    public static string Resolve(string target, string kind)
    {
        if (kind is Indicator or Person or Company) return kind;
        if (ThreatIndicatorClassifier.Classify(target).Kind != IndicatorKind.Unknown) return Indicator;
        return CompanySuffix.IsMatch(target.Trim()) ? Company : Person;
    }
}

public static class PlaybookBrief
{
    public const int MaxFacts = 30;

    // Findings from the search box's lookups. The saved lookup itself is source 1, so every line
    // can be checked against what was read.
    public static (IReadOnlyList<PlaybookFact> Facts, IReadOnlyList<PlaybookSource> Sources) FromInvestigation(
        ClassifiedIndicator indicator, ThreatInvestigationSnapshot snapshot, string investigationUrl)
    {
        var sources = new List<PlaybookSource> { new("GWS lookups for " + indicator.Value, investigationUrl) };
        var facts = new List<PlaybookFact> { new(ThreatInvestigationSummary.Summarize(indicator, snapshot), 1) };
        foreach (var match in snapshot.Matches.Take(10))
            facts.Add(new($"{indicator.Value} is listed on {match.Feed}: {match.Description}", Source(sources, match.Feed, match.ReferenceUrl)));
        if (snapshot.Exposure?.SpamhausDrop is { } drop) facts.Add(new($"Its network {drop.Cidr} is on Spamhaus DROP ({drop.SblId}).", 1));
        if (snapshot.Exposure?.IsTorExitNode == true) facts.Add(new("It is a Tor exit node.", 1));
        if (snapshot.Cve is { } cve)
        {
            facts.Add(new($"{cve.CveId}: {cve.Description ?? "no description"}", Source(sources, "NVD " + cve.CveId, $"https://nvd.nist.gov/vuln/detail/{cve.CveId}")));
            if (cve.KnownExploited is not null) facts.Add(new($"{cve.CveId} is on CISA's Known Exploited Vulnerabilities list.", Source(sources, "CISA KEV", "https://www.cisa.gov/known-exploited-vulnerabilities-catalog")));
        }
        if (snapshot.Crypto is { } crypto)
        {
            foreach (var match in crypto.Sanctions)
                facts.Add(new($"{crypto.Address} is on the {match.List} list ({match.Name}).", Source(sources, match.List, match.Url)));
            foreach (var party in crypto.SanctionedCounterparties ?? [])
                facts.Add(new($"{crypto.Address} {(party.Direction == "sent to" ? "paid" : "was paid by")} {party.Address}, which the {party.Match.List} list names ({party.Match.Name}).",
                    Source(sources, "mempool.space transaction", party.TxUrl)));
        }
        return (facts.Take(MaxFacts).ToList(), sources);
    }

    public static (IReadOnlyList<PlaybookFact> Facts, IReadOnlyList<PlaybookSource> Sources) FromPeople(PeopleSearchResult result)
    {
        var sources = new List<PlaybookSource>();
        var facts = new List<PlaybookFact>();
        foreach (var record in result.Records.Take(15))
        {
            var detail = string.Join(", ", new[] { record.Role, record.Organisation, record.Country, record.BirthYear is { } born ? $"born {born}" : null }.OfType<string>().Where(s => s.Length > 0));
            facts.Add(new($"{record.Source} has a record for {record.Name}{(detail.Length > 0 ? $" ({detail})" : "")}{(record.Detail is { Length: > 0 } d ? $": {d}" : "")}.",
                Source(sources, record.Source, record.Url)));
        }
        foreach (var account in result.Accounts.Take(10))
            facts.Add(new($"An account with that username exists on {account.Site} (not proof it's the same person).", Source(sources, account.Site, account.Url)));
        return (facts.Take(MaxFacts).ToList(), sources);
    }

    public static (IReadOnlyList<PlaybookFact> Facts, IReadOnlyList<PlaybookSource> Sources) FromOrganisation(OrganisationSearchResult result)
    {
        var sources = new List<PlaybookSource>();
        var facts = new List<PlaybookFact>();
        foreach (var entity in result.Entities.Take(10))
        {
            var where = string.Join(", ", new[] { entity.City, entity.Country ?? entity.Jurisdiction }.OfType<string>());
            facts.Add(new($"{entity.LegalName} is registered with LEI {entity.Lei}{(where.Length > 0 ? $" in {where}" : "")}{(entity.Status is { } status ? $", status {status}" : "")}{(entity.ParentName is { } parent ? $", owned by {parent}" : "")}.",
                Source(sources, "GLEIF", entity.Url)));
        }
        foreach (var match in result.Sanctions.Take(10))
            facts.Add(new($"{match.List} names {match.Name}{(match.Programme is { } programme ? $" ({programme})" : "")}{(match.ExactName ? "" : " (a close name, not an exact match)")}.",
                Source(sources, match.List, match.Url)));
        return (facts.Take(MaxFacts).ToList(), sources);
    }

    private static int Source(List<PlaybookSource> sources, string name, string url)
    {
        var index = sources.FindIndex(s => s.Url == url);
        if (index >= 0) return index + 1;
        sources.Add(new PlaybookSource(name, string.IsNullOrWhiteSpace(url) ? "https://" : url));
        return sources.Count;
    }

    public static (string System, string User) Prompt(string target, string kind, IReadOnlyList<PlaybookFact> facts, IReadOnlyList<PlaybookSource> sources)
    {
        const string system = """
            You are an intelligence analyst writing a short brief for a case file. Use only the numbered findings given.
            Start with one line "BLUF: ..." (bottom line up front). Then 3 to 8 bullet points. End every sentence with the
            source number(s) in square brackets, like [2]. Use estimative words (almost certainly, likely, roughly even
            chance, unlikely) for judgements, and say what's missing or uncertain. Never add facts, names or numbers that are
            not in the findings. No headings, no source list: it's added for you.
            """;
        var user = new StringBuilder($"Target ({kind}): {target}\n\nFindings:\n");
        foreach (var fact in facts) user.Append("- ").Append(fact.Statement).Append(" [").Append(fact.Source).Append("]\n");
        user.Append("\nSources:\n");
        for (var i = 0; i < sources.Count; i++) user.Append('[').Append(i + 1).Append("] ").Append(sources[i].Name).Append('\n');
        return (system, user.ToString());
    }

    private static readonly Regex Citation = new(@"\[(\d+(?:\s*,\s*\d+)*)\]", RegexOptions.CultureInvariant);

    // The model's brief, checked: lines that cite nothing or a source it wasn't given are dropped. Null
    // when too little survives (the plain brief is used instead).
    public static (string Bluf, string Body)? FromModel(string answer, IReadOnlyList<PlaybookSource> sources)
    {
        var lines = answer.Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        string? bluf = null;
        var kept = new List<string>();
        foreach (var line in lines)
        {
            var cited = Citation.Matches(line).SelectMany(m => m.Groups[1].Value.Split(',')).Select(n => int.TryParse(n.Trim(), out var i) ? i : 0).ToList();
            if (cited.Count == 0 || cited.Any(i => i < 1 || i > sources.Count)) continue;
            if (bluf is null && line.StartsWith("BLUF", StringComparison.OrdinalIgnoreCase)) bluf = line[4..].TrimStart(':', ' ', '-');
            else kept.Add(line.StartsWith('-') || line.StartsWith('*') ? "- " + line.TrimStart('-', '*', ' ') : "- " + line);
        }
        if (bluf is null || kept.Count == 0) return null;
        return (bluf, Compose(bluf, kept, sources));
    }

    public static (string Bluf, string Body) Plain(string target, IReadOnlyList<PlaybookFact> facts, IReadOnlyList<PlaybookSource> sources)
    {
        var bluf = facts.Count == 0
            ? $"Nothing was found about {target} in the sources checked."
            : $"{facts.Count} finding{(facts.Count == 1 ? "" : "s")} about {target} from {sources.Count} source{(sources.Count == 1 ? "" : "s")}; read them below before drawing a conclusion.";
        return (bluf, Compose(bluf, facts.Select(f => $"- {f.Statement} [{f.Source}]").ToList(), sources));
    }

    private static string Compose(string bluf, IReadOnlyList<string> lines, IReadOnlyList<PlaybookSource> sources)
    {
        var md = new StringBuilder("**BLUF:** ").Append(bluf).Append("\n\n");
        foreach (var line in lines) md.Append(line).Append('\n');
        md.Append("\n**Sources**\n");
        for (var i = 0; i < sources.Count; i++) md.Append(i + 1).Append(". [").Append(sources[i].Name).Append("](").Append(sources[i].Url).Append(")\n");
        return md.ToString();
    }
}
