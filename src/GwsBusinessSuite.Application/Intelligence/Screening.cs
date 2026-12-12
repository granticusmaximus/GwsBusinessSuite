using System.Globalization;
using System.Text;

namespace GwsBusinessSuite.Application.Intelligence;

// List screening (people search unit C, 11-12-26): a CSV of names checked against the sanctions
// lists, the FBI's wanted posters, the current US Congress and UK Parliament, and adverse news in
// World News and Media Watch. Each row with a possible match waits in a review queue until someone
// marks it a match or not; the batch exports as CSV with every decision. Only the name, a birth
// year and a country are read from the file: any other column is ignored and never stored.
public interface IPeopleScreeningService
{
    Task<ScreeningBatchView> ScreenAsync(string owner, string fileName, string csv, string purpose,
        IProgress<ScreeningProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScreeningBatchView>> BatchesAsync(string owner, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScreeningRowView>> RowsAsync(string owner, Guid batchId, CancellationToken cancellationToken = default);
    Task<ScreeningRowView> DecideAsync(string owner, Guid rowId, string decision, string? note, CancellationToken cancellationToken = default);
    Task<string> ExportAsync(string owner, Guid batchId, CancellationToken cancellationToken = default);
    Task DeleteAsync(string owner, Guid batchId, CancellationToken cancellationToken = default);
}

// The watch lists and offices a row is checked against (PeopleSearchService), and which of them
// didn't answer.
public interface IPeopleListSources
{
    Task<ScreeningSourcesResult> ScreenAsync(ScreeningRowInput row, CancellationToken cancellationToken = default);
}

public sealed record ScreeningSourcesResult(IReadOnlyList<ScreeningHit> Hits, IReadOnlyList<string> Unavailable);

public sealed record ScreeningProgress(int Done, int Total);

public sealed record ScreeningRowInput(int Row, string Name, int? BirthYear, string? Country);

public sealed record ScreeningParse(IReadOnlyList<ScreeningRowInput> Rows, IReadOnlyList<string> Problems);

// One possible match. Kind is one of ScreeningKinds.
public sealed record ScreeningHit(string Kind, string Source, string Name, string? Detail, string? Url, double Score);

public sealed record ScreeningBatchView(Guid Id, string FileName, string Purpose, int Rows, int ToReview, int Matches,
    string? Notes, DateTimeOffset CreatedAt);

public sealed record ScreeningRowView(Guid Id, int Row, string Name, int? BirthYear, string? Country, string Status,
    IReadOnlyList<ScreeningHit> Hits, string? Note, string? ReviewedBy, DateTimeOffset? ReviewedAt);

public static class ScreeningKinds
{
    public const string Sanctions = "sanctions";
    public const string Wanted = "wanted";
    public const string Official = "official";
    public const string News = "news";

    public static string Label(string kind) => kind switch
    {
        Sanctions => "Sanctions",
        Wanted => "Wanted",
        Official => "Public office",
        News => "Adverse news",
        _ => kind
    };
}

public static class ScreeningStatus
{
    public const string Clear = "clear";
    public const string Review = "review";
    public const string Match = "match";
    public const string NotMatch = "not-match";

    public static readonly IReadOnlySet<string> Decisions = new HashSet<string>(StringComparer.Ordinal) { Match, NotMatch, Review };

    public static string Label(string status) => status switch
    {
        Clear => "Clear",
        Review => "To review",
        Match => "Match",
        NotMatch => "Not a match",
        _ => status
    };
}

public static class Screening
{
    public const int MaxRows = 500;
    public const int MaxBytes = 1024 * 1024;
    public const int MaxNoteLength = 1000;
    public const int MaxHitsPerRow = 12;
    // A sanctions, wanted or office name this close to the row's name goes to review.
    public const double ReviewFloor = 0.85;

    private static readonly string[] NameHeaders = ["name", "full name", "fullname", "person", "subject", "customer", "client"];
    private static readonly string[] YearHeaders = ["birth year", "year of birth", "born", "birthyear", "yob"];
    private static readonly string[] CountryHeaders = ["country", "nationality", "citizenship"];

    public static ScreeningParse Parse(string? text, int currentYear)
    {
        var problems = new List<string>();
        var rows = new List<ScreeningRowInput>();
        text ??= string.Empty;
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes) return new([], ["The file is over 1 MB. Split it into smaller lists."]);
        var lines = Records(text.TrimStart('﻿')).Where(r => r.Any(c => c.Trim().Length > 0)).ToList();
        if (lines.Count == 0) return new([], ["The file has no rows."]);

        var header = lines[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        var nameAt = header.FindIndex(h => NameHeaders.Contains(h));
        var firstAt = header.FindIndex(h => h is "first name" or "given name" or "first");
        var lastAt = header.FindIndex(h => h is "last name" or "surname" or "family name" or "last");
        var yearAt = header.FindIndex(h => YearHeaders.Contains(h));
        var countryAt = header.FindIndex(h => CountryHeaders.Contains(h));
        var hasHeader = nameAt >= 0 || (firstAt >= 0 && lastAt >= 0);
        if (!hasHeader) nameAt = 0;

        var dataLines = (hasHeader ? lines.Skip(1) : lines).ToList();
        var number = hasHeader ? 1 : 0;
        foreach (var cells in dataLines)
        {
            number++;
            string Cell(int at) => at >= 0 && at < cells.Count ? cells[at].Trim() : string.Empty;
            var name = nameAt >= 0 ? Cell(nameAt) : $"{Cell(firstAt)} {Cell(lastAt)}".Trim();
            if (NameMatcher.Normalize(name).Length < 3) { problems.Add($"Row {number}: no name, skipped."); continue; }
            if (name.Length > 120) { problems.Add($"Row {number}: the name is over 120 characters, skipped."); continue; }
            int? year = null;
            var yearText = Cell(yearAt);
            if (yearText.Length > 0)
            {
                // A full date is cut to its year: nothing finer than the year is kept.
                var digits = new string(yearText.Where(char.IsDigit).ToArray());
                var found = digits.Length >= 4 ? FourDigitYear(yearText) : null;
                if (found is { } y && y >= 1900 && y <= currentYear) year = y;
                else problems.Add($"Row {number}: \"{Clip(yearText, 20)}\" isn't a birth year, ignored.");
            }
            // Under-18s are never screened.
            if (year is { } born && currentYear - born < 18) { problems.Add($"Row {number}: under 18, skipped."); continue; }
            var country = Cell(countryAt);
            rows.Add(new ScreeningRowInput(number, name, year, country.Length == 0 ? null : Clip(country, 80)));
            if (rows.Count == MaxRows)
            {
                if (dataLines.Count > number - (hasHeader ? 1 : 0)) problems.Add($"Only the first {MaxRows} names are screened.");
                break;
            }
        }
        if (rows.Count == 0 && problems.Count == 0) problems.Add("The file has no names.");
        return new(rows, problems);
    }

    private static int? FourDigitYear(string text)
    {
        for (var i = 0; i + 4 <= text.Length; i++)
        {
            if (!text.Substring(i, 4).All(char.IsDigit)) continue;
            if (i > 0 && char.IsDigit(text[i - 1])) continue;
            if (i + 4 < text.Length && char.IsDigit(text[i + 4])) continue;
            return int.Parse(text.AsSpan(i, 4), CultureInfo.InvariantCulture);
        }
        return null;
    }

    // RFC 4180 records: quoted fields may hold commas, quotes ("") and line breaks.
    internal static IEnumerable<List<string>> Records(string text)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',' || c == ';' || c == '\t') { cells.Add(cell.ToString()); cell.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                cells.Add(cell.ToString()); cell.Clear();
                yield return cells;
                cells = [];
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || cells.Count > 0) { cells.Add(cell.ToString()); yield return cells; }
    }

    // Which hits are worth a person's look: a close name on a list or in an office, or the name in
    // a news report with an adverse word. A birth year or country on both sides that disagree
    // lowers a list hit below review.
    public static IReadOnlyList<ScreeningHit> Keep(ScreeningRowInput row, IEnumerable<ScreeningHit> hits) =>
        hits.Where(h => h.Kind == ScreeningKinds.News || h.Score >= ReviewFloor)
            .GroupBy(h => (h.Kind, Key: h.Url ?? h.Name))
            .Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderBy(h => KindOrder(h.Kind)).ThenByDescending(h => h.Score)
            .Take(MaxHitsPerRow)
            .ToList();

    // How close a listed name is to the row: the name score, lowered when both give a birth year
    // more than a year apart or name different countries.
    public static double Score(ScreeningRowInput row, string name, int? birthYear, string? country)
    {
        var score = NameMatcher.Compare(row.Name, name).Score;
        if (row.BirthYear is { } a && birthYear is { } b && Math.Abs(a - b) > 1) score *= 0.8;
        if (!string.IsNullOrWhiteSpace(row.Country) && !string.IsNullOrWhiteSpace(country)
            && !country.Contains(row.Country.Trim(), StringComparison.OrdinalIgnoreCase)
            && !row.Country.Contains(country.Trim(), StringComparison.OrdinalIgnoreCase)) score *= 0.9;
        return Math.Round(score, 3);
    }

    public static string StatusFor(IReadOnlyList<ScreeningHit> kept) => kept.Count == 0 ? ScreeningStatus.Clear : ScreeningStatus.Review;

    private static int KindOrder(string kind) => kind switch
    {
        ScreeningKinds.Sanctions => 0,
        ScreeningKinds.Wanted => 1,
        ScreeningKinds.Official => 2,
        _ => 3
    };

    // The export: one line per row, every hit summarised, the decision and who made it. Cells that
    // a spreadsheet would run as a formula are prefixed with an apostrophe.
    public static string Export(IEnumerable<ScreeningRowView> rows)
    {
        var builder = new StringBuilder();
        builder.Append("Row,Name,Birth year,Country,Status,Possible matches,Note,Reviewed by,Reviewed at\r\n");
        foreach (var row in rows.OrderBy(r => r.Row))
        {
            var hits = string.Join("; ", row.Hits.Select(h => $"{ScreeningKinds.Label(h.Kind)}: {h.Name} ({h.Source}){(h.Url is null ? "" : " " + h.Url)}"));
            builder.Append(string.Join(',', new[]
            {
                row.Row.ToString(CultureInfo.InvariantCulture), row.Name, row.BirthYear?.ToString(CultureInfo.InvariantCulture) ?? "",
                row.Country ?? "", ScreeningStatus.Label(row.Status), hits, row.Note ?? "", row.ReviewedBy ?? "",
                row.ReviewedAt?.ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture) ?? ""
            }.Select(Csv)));
            builder.Append("\r\n");
        }
        return builder.ToString();
    }

    // A one-column list for screening names found elsewhere (a case's evidence).
    public static string CsvOfNames(IEnumerable<string> names) =>
        "name\r\n" + string.Join("\r\n", names.Select(Csv)) + "\r\n";

    internal static string Csv(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}
