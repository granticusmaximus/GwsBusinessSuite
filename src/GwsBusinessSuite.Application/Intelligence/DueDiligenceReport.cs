using System.Globalization;
using System.Net;
using System.Text;

namespace GwsBusinessSuite.Application.Intelligence;

// The due-diligence report (people search unit B): one self-contained HTML page, printable, that
// shows what was found, how good each source is, where sources disagree, what wasn't checked,
// the analyst's notes, why the searches were run, and the SHA-256 of every source answer.
public static class DueDiligenceReport
{
    public static string Html(PersonProfile profile, string preparedBy, DateTimeOffset now)
    {
        string E(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
        static string Day(DateTimeOffset at) => at.ToString("dd-MM-yy", CultureInfo.InvariantCulture);
        static string Stamp(DateTimeOffset at) => at.ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>Due diligence: ").Append(E(profile.Person.Name)).Append("</title><style>")
          .Append("body{font:15px/1.5 -apple-system,Segoe UI,Roboto,sans-serif;max-width:60rem;margin:2rem auto;padding:0 1rem;color:#1c1f23}")
          .Append("h1{font-size:1.6rem;margin:0}h2{font-size:1.1rem;margin:2rem 0 .5rem;border-bottom:1px solid #ccd;padding-bottom:.25rem}")
          .Append("table{border-collapse:collapse;width:100%;font-size:.9rem}th,td{text-align:left;vertical-align:top;padding:.35rem .5rem;border-bottom:1px solid #e3e6ea}")
          .Append(".muted{color:#5a626c}.flag{display:inline-block;border:1px solid #b26a00;border-radius:999px;padding:0 .5rem;margin-right:.25rem;font-size:.8rem}")
          .Append(".disputed{text-decoration:line-through;color:#8a1f11}code{font-size:.8rem;word-break:break-all}")
          .Append("@media print{body{margin:0}a{color:inherit}}</style></head><body>");

        sb.Append("<h1>").Append(E(profile.Person.Name)).Append("</h1>");
        sb.Append("<p class=\"muted\">Due-diligence report prepared ").Append(E(Stamp(now))).Append(" (UTC) by ").Append(E(preparedBy))
          .Append(" from public records. It covers what the sources below said when they were read, nothing more.</p>");
        var flags = new List<string>();
        if (profile.Sanctioned) flags.Add("On a sanctions list");
        if (profile.Wanted) flags.Add("FBI wanted poster");
        if (profile.PoliticallyExposed) flags.Add("Public office (politically exposed)");
        if (profile.Conflicts.Count > 0) flags.Add("Sources disagree");
        sb.Append("<p>");
        if (flags.Count == 0) sb.Append("<span class=\"muted\">No sanctions listing, wanted poster or public office was found.</span>");
        foreach (var flag in flags) sb.Append("<span class=\"flag\">").Append(E(flag)).Append("</span>");
        sb.Append("</p>");
        if (profile.SamePerson.Count > 1)
            sb.Append("<p class=\"muted\">Records you judged to be this person: ")
              .Append(E(string.Join("; ", profile.SamePerson.Select(p => p.Name).Distinct()))).Append(".</p>");

        sb.Append("<h2>Why this was searched</h2>");
        if (profile.Searches.Count == 0) sb.Append("<p class=\"muted\">No search for this name is in your log.</p>");
        else
        {
            sb.Append("<table><tr><th>When</th><th>Search</th><th>Purpose</th></tr>");
            foreach (var s in profile.Searches.Take(10))
                sb.Append("<tr><td>").Append(E(Stamp(s.At))).Append("</td><td>").Append(E(s.Query)).Append("</td><td>").Append(E(s.Purpose)).Append("</td></tr>");
            sb.Append("</table>");
        }

        sb.Append("<h2>Findings</h2>");
        if (profile.Facts.Count == 0) sb.Append("<p class=\"muted\">Nothing recorded.</p>");
        else
        {
            sb.Append("<table><tr><th>#</th><th>Finding</th><th>Grade</th><th>Source</th><th>Read</th></tr>");
            foreach (var f in profile.Facts)
            {
                sb.Append("<tr><td>").Append(f.Number).Append("</td><td")
                  .Append(f.Disputed ? " class=\"disputed\" title=\"Disputed by your correction\"" : "").Append('>').Append(E(f.Text)).Append("</td><td>")
                  .Append(E(f.Grade)).Append("<br><span class=\"muted\">").Append(E(SourceGrades.Explain(f.Grade))).Append("</span></td><td>");
                if (f.SourceUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http")
                    sb.Append("<a href=\"").Append(E(url)).Append("\" rel=\"noopener noreferrer nofollow\">").Append(E(f.Source)).Append("</a>");
                else sb.Append(E(f.Source));
                sb.Append("</td><td>").Append(E(Day(f.ReadAt))).Append("<br><code title=\"SHA-256 of what the source returned\">")
                  .Append(E(f.ContentSha256.Length > 16 ? f.ContentSha256[..16] : f.ContentSha256)).Append("</code></td></tr>");
            }
            sb.Append("</table>");
        }

        if (profile.Conflicts.Count > 0)
        {
            sb.Append("<h2>Where sources disagree</h2><ul>");
            foreach (var c in profile.Conflicts)
                sb.Append("<li>").Append(E(c.Field)).Append(": ").Append(E(string.Join(", ", c.Claims.Select(x => $"{x.Value} ({x.Source})")))).Append("</li>");
            sb.Append("</ul>");
        }

        if (profile.Timeline.Count > 0)
        {
            sb.Append("<h2>Timeline</h2><table><tr><th>Year</th><th>Event</th><th>Source</th></tr>");
            foreach (var t in profile.Timeline)
                sb.Append("<tr><td>").Append(t.At.Year).Append("</td><td>").Append(E(t.Text)).Append("</td><td>").Append(E(t.Source)).Append("</td></tr>");
            sb.Append("</table>");
        }

        if (profile.Chains.Count > 0)
        {
            sb.Append("<h2>Ownership</h2><ul>");
            foreach (var chain in profile.Chains) sb.Append("<li>").Append(E(string.Join(" → owned by ", chain.Names))).Append("</li>");
            sb.Append("</ul>");
        }

        sb.Append("<h2>Coverage</h2><table><tr><th>Source</th><th>Reliability</th><th>Findings</th><th>Last read</th></tr>");
        foreach (var c in profile.Coverage)
            sb.Append("<tr><td>").Append(E(c.Source)).Append("</td><td>").Append(c.Reliability).Append("</td><td>")
              .Append(c.Facts == 0 ? "<span class=\"muted\">No record</span>" : c.Facts.ToString(CultureInfo.InvariantCulture)).Append("</td><td>")
              .Append(c.LastRead is { } at ? E(Day(at)) : "").Append("</td></tr>");
        sb.Append("</table>");

        if (profile.Gaps.Count > 0)
        {
            sb.Append("<h2>Gaps and next steps</h2><ul>");
            foreach (var gap in profile.Gaps) sb.Append("<li>").Append(E(gap)).Append("</li>");
            sb.Append("</ul>");
        }

        if (profile.Notes.Count > 0)
        {
            sb.Append("<h2>Analyst's notes and corrections</h2><ul>");
            foreach (var note in profile.Notes)
            {
                var fact = note.FactId is { } id ? profile.Facts.FirstOrDefault(f => f.FactId == id) : null;
                sb.Append("<li>").Append(E(Day(note.At))).Append(": ")
                  .Append(fact is null ? "" : $"<em>Correction to #{fact.Number}:</em> ").Append(E(note.Text)).Append("</li>");
            }
            sb.Append("</ul>");
        }

        sb.Append("<h2>Method and limits</h2><ul>")
          .Append("<li>Grades are on the Admiralty scale: a letter for the source's record (A official registers and government lists; B curated datasets; C Wikidata; D an account under a username, which anyone could register; F can't be judged), a number for confirmation (1 when two independent sources agree).</li>")
          .Append("<li>Names are matched, not proven: a record with the same name may be someone else unless an identifier ties it to this person.</li>")
          .Append("<li>Being named in the ICIJ Offshore Leaks doesn't suggest wrongdoing.</li>")
          .Append("<li>Never read or kept: home addresses, phone numbers, faces, live location, data broker sites, anyone under 18, religion, ethnicity, sexuality, gender, health and political party.</li>")
          .Append("<li>Each source answer is stored with the SHA-256 of exactly what came back, so a finding can be traced to its read.</li>")
          .Append("</ul></body></html>");
        return sb.ToString();
    }
}
