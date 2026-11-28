using System.Globalization;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;

namespace GwsBusinessSuite.Tests;

// 19-11-26: three deploys failed because "C0" and "P0" print "¤1,200" and "88 %" in the invariant
// culture CI and the container run with, while a Mac prints "$1,200" and "88%". GwsMoney is the same
// everywhere.
public sealed class GwsMoneyTests
{
    [Fact]
    public void Money_ShouldNotDependOnTheCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("en-US"), CultureInfo.GetCultureInfo("de-DE") })
            {
                CultureInfo.CurrentCulture = culture;
                GwsMoney.Usd(1200m).Should().Be("$1,200", culture.Name);
                GwsMoney.Usd(-50m).Should().Be("-$50");
                GwsMoney.Percent(0.875).Should().Be("88%");
                GwsMoney.UsdCents(1200.5m).Should().Be("$1,200.50");
                GwsMoney.UsdCents(-0.25m).Should().Be("-$0.25");
            }
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    // 28-11-26: Home showed "¤0 pipeline" and "¤0.00 commission" in production; 18 more C0/C2/P0
    // formats sat in Web pages. Any culture-dependent money or percent format in the web project fails.
    [Fact]
    public void WebPages_ShouldFormatMoneyAndPercentWithGwsMoney()
    {
        var web = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web"));
        var pattern = new System.Text.RegularExpressions.Regex(@"ToString\(""[CP][0-9]?""\)|\{[^{}:]+:[CP][0-9]?\}");
        var offenders = Directory.EnumerateFiles(web, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".razor", StringComparison.Ordinal) || path.EndsWith(".cs", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, index)))
            .Where(entry => pattern.IsMatch(entry.line) && !entry.line.Contains("CultureInfo", StringComparison.Ordinal))
            .Select(entry => $"{Path.GetRelativePath(web, entry.path)}:{entry.index + 1}")
            .ToList();
        offenders.Should().BeEmpty("C0/C2/P0 print ¤ and \"88 %\" in the container's invariant culture: use GwsMoney");
    }
}
