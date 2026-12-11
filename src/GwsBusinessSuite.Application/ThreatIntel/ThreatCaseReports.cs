using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;

namespace GwsBusinessSuite.Application.ThreatIntel;

// Case report downloads (04-12-26, after Kogarasu and Exposure-Check): CSV of the entries and JSON of
// the whole case, masked or defanged exactly as the Sentinel export is (ThreatCaseAnalysis.Present).
// The PDF is the same Markdown report (Infrastructure's ThreatCasePdf).
public static class ThreatCaseReports
{
    public static string FileName(ThreatCaseSummary @case, string extension) =>
        $"case-{@case.CreatedAt:yyyyMMdd}-{Slug(@case.Title)}.{extension}";

    public static string Csv(ThreatCaseDetail detail, bool mask)
    {
        var aliases = ThreatCaseAnalysis.Aliases(detail.Entries);
        var csv = new StringBuilder("Kind,Title,Indicator kind,Detail,Verdict,SHA-256,Added\r\n");
        string Show(string? text) => ThreatCaseAnalysis.Present(text ?? string.Empty, aliases, mask);
        foreach (var entry in detail.Entries.OrderBy(e => e.CreatedAt))
        {
            var title = entry.Kind == "indicator" && mask ? aliases[entry.Title] : ThreatCaseAnalysis.Present(entry.Title, aliases, mask);
            csv.Append(string.Join(',', new[]
            {
                entry.Kind, title, entry.IndicatorKind ?? string.Empty, ThreatCaseAnalysis.Present(entry.Body ?? string.Empty, aliases, mask),
                entry.Verdict ?? string.Empty, entry.Sha256 ?? string.Empty, entry.CreatedAt.ToGwsDateTime(),
            }.Select(Field))).Append("\r\n");
        }
        var hypotheses = detail.Entries.Where(e => e.Kind == "hypothesis").ToDictionary(e => e.Id);
        foreach (var change in detail.VerdictChanges)
        {
            var actor = mask ? "case owner" : Show(change.ChangedBy);
            csv.Append(string.Join(',', new[]
            {
                "verdict", Show(hypotheses.GetValueOrDefault(change.HypothesisId)?.Title), "",
                $"{change.PreviousVerdict} → {change.Verdict} · {actor} · {Show(change.Rationale)}", change.Verdict, "", change.ChangedAt.ToGwsDateTime(),
            }.Select(Field))).Append("\r\n");
        }
        return csv.ToString();
    }

    public static string Json(ThreatCaseDetail detail, bool mask)
    {
        var aliases = ThreatCaseAnalysis.Aliases(detail.Entries);
        string Show(string? text) => ThreatCaseAnalysis.Present(text ?? string.Empty, aliases, mask);
        var report = new
        {
            title = detail.Case.Title,
            status = detail.Case.Status,
            opened = detail.Case.CreatedAt,
            masked = mask,
            description = Show(detail.Case.Description),
            entries = detail.Entries.OrderBy(e => e.CreatedAt).Select(e => new
            {
                id = e.Id,
                kind = e.Kind,
                title = e.Kind == "indicator" && mask ? aliases[e.Title] : Show(e.Title),
                indicatorKind = e.IndicatorKind,
                detail = Show(e.Body),
                verdict = e.Verdict,
                grade = e.Grade,
                sha256 = e.Sha256,
                added = e.CreatedAt,
            }),
            hypothesisLinks = detail.Links.Select(l => new { hypothesis = l.HypothesisId, entry = l.EntryId, supports = l.Supports }),
            connections = detail.Graph.Edges.Select(edge => new
            {
                from = edge.From, to = edge.To, relation = Show(edge.Relation),
                evidence = (edge.Evidence ?? []).Select(item => new { entry = item.EntryId, source = item.Source, observation = Show(item.Observation) }),
            }),
            verdictHistory = detail.VerdictChanges.Select(change => new
            {
                hypothesis = change.HypothesisId, previous = change.PreviousVerdict, verdict = change.Verdict,
                rationale = Show(change.Rationale), by = mask ? "case owner" : Show(change.ChangedBy), at = change.ChangedAt,
            }),
            timeline = detail.Timeline.Select(t => new { at = t.At, title = Show(t.Title), source = t.Source }),
        };
        return JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
    }

    // RFC 4180: quoted when it holds a comma, quote or line break; a leading = + - @ is prefixed so a
    // spreadsheet doesn't run it as a formula.
    private static string Field(string value)
    {
        if (value.Length > 0 && "=+-@".Contains(value[0])) value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private static string Slug(string title)
    {
        var slug = new string(title.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        return slug.Length == 0 ? "case" : slug[..Math.Min(40, slug.Length)];
    }
}
