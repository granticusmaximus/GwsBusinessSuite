using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// 04-12-26: every Overwatch layer row shows the kit's glyph; seven new layers had none.
public sealed class OverwatchLayerGlyphTests
{
    private static string Pages => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite"));

    [Fact]
    public void EveryLayerRow_ShouldHaveAGlyph()
    {
        var razor = File.ReadAllText(Path.Combine(Pages, "OverwatchGrid.razor"));
        var css = File.ReadAllText(Path.Combine(Pages, "OverwatchGrid.razor.css"));
        var rows = Regex.Matches(razor, @"data-tg-toggle=""([a-z0-9-]+)"" class=""[^""]*tg-layer-row").Select(m => m.Groups[1].Value).Distinct().ToList();
        rows.Should().NotBeEmpty();
        rows.Where(row => !css.Contains($".tg-layer-row[data-tg-toggle=\"{row}\"]::before", StringComparison.Ordinal))
            .Should().BeEmpty("each layer row needs its glyph in OverwatchGrid.razor.css");
    }
}
