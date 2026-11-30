using System.Globalization;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Check answers against what was found (30-11-26, plan sentinelgpt-model-intelligence unit 8). Small
// models invent figures: an invoice total, a date, a time. After an answer that used tools or app
// lookups, every figure in it is compared with what the turn actually had in front of it (tool
// results, the looked-up records, the conversation); one it can't find is corrected once, or said
// plainly. Names and wording aren't checked: figures are what can be checked without a model.
public static partial class SentinelClaimCheck
{
    public sealed record Result(int Sources, IReadOnlyList<string> Unconfirmed)
    {
        public bool Passed => Unconfirmed.Count == 0;
    }

    [GeneratedRegex(@"https?://\S+|\[[^\]]*\]\([^)]*\)|\[/[^\]]*\]|(?<!\w)/admin/\S+")]
    private static partial Regex Links();

    [GeneratedRegex(@"(?<!\d)\d{4}-\d{2}-\d{2}(?!\d)|(?<!\d)\d{1,2}[-/]\d{1,2}[-/]\d{2,4}(?!\d)")]
    private static partial Regex Dates();

    [GeneratedRegex(@"(?<![\d:])\d{1,2}:\d{2}(?!\d)")]
    private static partial Regex Times();

    [GeneratedRegex(@"\$?\d{1,3}(?:,\d{3})+(?:\.\d+)?%?|\$?\d+(?:\.\d+)?%?")]
    private static partial Regex Numbers();

    private static readonly string[] DateFormats = ["dd-MM-yy", "d-M-yy", "dd-MM-yyyy", "d-M-yyyy", "yyyy-MM-dd", "MM/dd/yyyy", "M/d/yyyy", "dd/MM/yyyy", "M/d/yy"];

    // The figures in a text worth checking: dates, times, percentages and amounts (written with $, a
    // thousands comma or decimals). Plain whole numbers are left alone: counts, list numbers, years and
    // anything worked out (17 x 23 = 391) aren't in any record to check against. Links are skipped.
    public static IReadOnlyList<string> Figures(string text)
    {
        var rest = Links().Replace(text, " ");
        var figures = new List<string>();
        foreach (Match date in Dates().Matches(rest)) figures.Add(date.Value);
        rest = Dates().Replace(rest, " ");
        foreach (Match time in Times().Matches(rest)) figures.Add(time.Value);
        rest = Times().Replace(rest, " ");
        foreach (Match number in Numbers().Matches(rest))
        {
            var value = number.Value;
            var marked = value.StartsWith('$') || value.EndsWith('%') || value.Contains(',') || value.Contains('.');
            if (marked) figures.Add(value);
        }
        return figures.Distinct(StringComparer.Ordinal).ToList();
    }

    // Each figure in the answer that appears nowhere in the sources, compared by value: 8,400 is 8400.00,
    // 12-01-27 is 2027-01-12, 9:30 is 09:30.
    public static Result Check(string answer, IReadOnlyList<string> sources)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            foreach (var figure in Figures(source))
            {
                foreach (var key in Keys(figure)) known.Add(key);
            }
            // Plain digits in JSON (ids, totals) without the figure filter: anything the tools returned counts.
            foreach (Match number in Numbers().Matches(source))
            {
                foreach (var key in Keys(number.Value)) known.Add(key);
            }
        }
        var unconfirmed = Figures(answer).Where(figure => !Keys(figure).Any(known.Contains)).ToList();
        return new Result(sources.Count, unconfirmed);
    }

    // The comparable forms of a figure: a date's days, a time's minutes, a number's value.
    private static IEnumerable<string> Keys(string figure)
    {
        if (Dates().IsMatch(figure) && Dates().Match(figure).Value == figure)
        {
            foreach (var format in DateFormats)
            {
                if (DateOnly.TryParseExact(figure, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    yield return "d:" + date.DayNumber;
            }
            yield break;
        }
        if (Times().IsMatch(figure) && Times().Match(figure).Value == figure && TimeOnly.TryParse(figure, CultureInfo.InvariantCulture, out var time))
        {
            yield return "t:" + time.ToString("HH:mm", CultureInfo.InvariantCulture);
            yield break;
        }
        var plain = figure.Trim('$', '%').Replace(",", "", StringComparison.Ordinal);
        if (decimal.TryParse(plain, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)) yield return "n:" + value.ToString("0.######", CultureInfo.InvariantCulture);
    }

    // The correction asked for once when a figure can't be found.
    public static string CorrectionRequest(IReadOnlyList<string> unconfirmed) =>
        $"These figures in your answer don't appear in what the tools or the app returned: {string.Join(", ", unconfirmed)}. "
        + "Rewrite the answer using only figures that appear there, or say plainly that you couldn't find them. Reply with the corrected answer only.";

    public static string Note(IReadOnlyList<string> unconfirmed) =>
        $"(I couldn't confirm {string.Join(", ", unconfirmed)} against what I found in the app.)";
}
