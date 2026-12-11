using System.Globalization;
using System.Text;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Intelligence;

namespace GwsBusinessSuite.Application.ThreatIntel;

// A case written up as an intelligence summary (INTSUM) (11-12-26, intelligence unit 15): bottom
// line up front, a key judgement per hypothesis in estimative words (ICD 203) worked out from the
// graded evidence for and against it, the evidence with its Admiralty grades, the gaps, and what
// would change the assessment. Masked or not as the other reports are.
public static class ThreatCaseIntsum
{
    public sealed record Judgement(ThreatCaseEntryView Hypothesis, double Probability, IReadOnlyList<ThreatCaseEntryView> For, IReadOnlyList<ThreatCaseEntryView> Against);

    // The chance a hypothesis is true on its evidence: each linked entry counts by its grade's
    // weight, starting from even odds (1 + for) / (2 + for + against).
    public static IReadOnlyList<Judgement> Judgements(ThreatCaseDetail detail)
    {
        var entries = detail.Entries.ToDictionary(e => e.Id);
        return detail.Entries.Where(e => e.Kind == "hypothesis").Select(h =>
        {
            var links = detail.Links.Where(l => l.HypothesisId == h.Id && entries.ContainsKey(l.EntryId)).ToList();
            var supporting = links.Where(l => l.Supports).Select(l => entries[l.EntryId]).ToList();
            var against = links.Where(l => !l.Supports).Select(l => entries[l.EntryId]).ToList();
            var weightFor = supporting.Sum(e => AdmiraltyGrade.Weight(e.Grade));
            var weightAgainst = against.Sum(e => AdmiraltyGrade.Weight(e.Grade));
            return new Judgement(h, (1 + weightFor) / (2 + weightFor + weightAgainst), supporting, against);
        }).OrderByDescending(j => j.Probability).ThenBy(j => j.Hypothesis.CreatedAt).ToList();
    }

    public static string FileName(ThreatCaseSummary @case) => ThreatCaseReports.FileName(@case, "intsum.md");

    public static string Build(ThreatCaseDetail detail, string owner, DateTimeOffset now, bool mask)
    {
        var aliases = ThreatCaseAnalysis.Aliases(detail.Entries);
        string Show(string? text) => ThreatCaseAnalysis.Present(text ?? string.Empty, aliases, mask);
        string Title(ThreatCaseEntryView e) => e.Kind == "indicator" && mask ? aliases[e.Title] : Show(e.Title);
        string Graded(ThreatCaseEntryView e) => $"[{e.Grade ?? "ungraded"}] {Title(e)}";
        var judgements = Judgements(detail);
        var md = new StringBuilder();

        md.AppendLine(CultureInfo.InvariantCulture, $"# INTSUM: {Show(detail.Case.Title)}");
        md.AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"Prepared {now.UtcDateTime.ToGwsDateTime()} UTC by {(mask ? "the case owner" : owner)} · case {(detail.Case.Status == "closed" ? "closed" : "open")} since {detail.Case.CreatedAt.ToGwsDate()}");
        if (!string.IsNullOrWhiteSpace(detail.Case.Description)) { md.AppendLine(); md.AppendLine(Show(detail.Case.Description)); }

        md.AppendLine();
        md.AppendLine("## Bottom line");
        md.AppendLine();
        var supported = judgements.Where(j => j.Hypothesis.Verdict == ThreatCaseVerdicts.Supported).ToList();
        if (supported.Count > 0)
            foreach (var j in supported)
                md.AppendLine(CultureInfo.InvariantCulture, $"- We assess that {Lower(Show(j.Hypothesis.Title))}. On the graded evidence this is {Lower(Likelihood.Describe(j.Probability))}.");
        else if (judgements.Count > 0)
            md.AppendLine(CultureInfo.InvariantCulture, $"- No hypothesis is supported yet. The evidence leans most towards: {Show(judgements[0].Hypothesis.Title)} ({Lower(Likelihood.Describe(judgements[0].Probability))}).");
        else
            md.AppendLine("- No hypotheses yet: this case holds evidence only.");

        if (judgements.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("## Key judgements");
            foreach (var j in judgements)
            {
                md.AppendLine();
                md.AppendLine(CultureInfo.InvariantCulture, $"### {Show(j.Hypothesis.Title)}");
                md.AppendLine();
                md.AppendLine(CultureInfo.InvariantCulture, $"- Verdict: {j.Hypothesis.Verdict ?? ThreatCaseVerdicts.Open}");
                md.AppendLine(CultureInfo.InvariantCulture, $"- On the evidence: {Likelihood.Describe(j.Probability)}, from {j.For.Count} item{(j.For.Count == 1 ? "" : "s")} for and {j.Against.Count} against");
                foreach (var e in j.For) md.AppendLine(CultureInfo.InvariantCulture, $"  - For: {Graded(e)}");
                foreach (var e in j.Against) md.AppendLine(CultureInfo.InvariantCulture, $"  - Against: {Graded(e)}");
            }
        }

        var evidence = detail.Entries.Where(e => e.Kind != "hypothesis").ToList();
        md.AppendLine();
        md.AppendLine("## Evidence");
        md.AppendLine();
        if (evidence.Count == 0) md.AppendLine("- None yet.");
        foreach (var e in evidence.OrderBy(e => AdmiraltyGrade.Weight(e.Grade) * -1).ThenBy(e => e.CreatedAt))
            md.AppendLine(CultureInfo.InvariantCulture, $"- {Graded(e)} ({e.IndicatorKind ?? e.Kind}, added {e.CreatedAt.ToGwsDate()}){(e.Grade is { } g ? $": {AdmiraltyGrade.Explain(g)}" : "")}");

        md.AppendLine();
        md.AppendLine("## Gaps");
        md.AppendLine();
        var gaps = new List<string>();
        var ungraded = evidence.Count(e => e.Grade is null);
        if (ungraded > 0) gaps.Add($"{ungraded} of {evidence.Count} evidence item{(evidence.Count == 1 ? " is" : "s are")} ungraded and count half.");
        foreach (var j in judgements.Where(j => j.For.Count + j.Against.Count == 0))
            gaps.Add($"No evidence linked to \"{Show(j.Hypothesis.Title)}\" yet.");
        foreach (var j in judgements.Where(j => !string.IsNullOrWhiteSpace(j.Hypothesis.Body)))
            gaps.Add($"Open questions on \"{Show(j.Hypothesis.Title)}\": {Show(j.Hypothesis.Body).ReplaceLineEndings(" ")}");
        if (gaps.Count == 0) gaps.Add("None recorded.");
        foreach (var gap in gaps) md.AppendLine("- " + gap);

        if (judgements.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("## What would change this assessment");
            md.AppendLine();
            foreach (var j in judgements.Take(3))
                md.AppendLine(j.Probability >= 0.5
                    ? $"- \"{Show(j.Hypothesis.Title)}\": well-graded evidence against it (A-B source, 1-2 credibility) would lower it."
                    : $"- \"{Show(j.Hypothesis.Title)}\": well-graded evidence for it (A-B source, 1-2 credibility) would raise it.");
        }

        md.AppendLine();
        md.AppendLine("Grades: source A (completely reliable) to E (unreliable), F can't be judged; information 1 (confirmed by other sources) to 5 (improbable), 6 can't be judged.");
        return md.ToString();
    }

    private static string Lower(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];
}
