using System.Globalization;

namespace GwsBusinessSuite.Application.SentinelAgent;

public static class SentinelDecimalMath
{
    public static decimal[] Parse(string input)
    {
        var tokens = input.Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length is < 1 or > 100) throw new SentinelAgentToolException("Supply 1 to 100 values.");
        return tokens.Select(token => decimal.TryParse(token, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) ? value
                : throw new SentinelAgentToolException("Values must be decimal numbers without grouping separators or currency symbols."))
            .ToArray();
    }

    public static decimal Calculate(string operation, IReadOnlyList<decimal> values)
    {
        if (values.Count is < 1 or > 100) throw new SentinelAgentToolException("Supply 1 to 100 values.");
        try
        {
            return operation switch
            {
                "sum" => values.Sum(),
                "average" => values.Average(),
                "difference" when values.Count == 2 => values[0] - values[1],
                "ratio" when values.Count == 2 && values[1] != 0 => values[0] / values[1],
                "percentage" when values.Count == 2 && values[1] != 0 => values[0] / values[1] * 100,
                _ => throw new SentinelAgentToolException("Use sum or average for a list, or difference, ratio or percentage with two values. The divisor cannot be zero.")
            };
        }
        catch (OverflowException)
        {
            throw new SentinelAgentToolException("The result is too large for decimal arithmetic.");
        }
    }
}
