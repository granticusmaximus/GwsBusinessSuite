using System.Globalization;

namespace GwsBusinessSuite.Application.Growth;

// The Growth audience chart's date axis. One label per bar overlapped on a phone (30 "dd-MM" labels
// under 10 px bars, 28-11-26), and at 90 days every bar read "Nov". Labels go on every day up to two
// weeks, on every fifth day counted back from the latest up to 35 days, then on the first day of
// each month. A bar without a label gets an empty string; its date is in the bar's tooltip and the
// exact-values table.
public static class GrowthTrendAxis
{
    public static string Label(IReadOnlyList<AnalyticsPoint> trend, int index)
    {
        ArgumentNullException.ThrowIfNull(trend);
        if (index < 0 || index >= trend.Count) return "";
        var date = trend[index].Date;
        if (trend.Count <= 14) return date.ToString("dd-MM", CultureInfo.InvariantCulture);
        if (trend.Count <= 35)
            return (trend.Count - 1 - index) % 5 == 0 ? date.ToString("dd-MM", CultureInfo.InvariantCulture) : "";
        return date.Day == 1 ? date.ToString("MMM", CultureInfo.InvariantCulture) : "";
    }
}
