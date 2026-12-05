using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// DS Color / DS Accessibility (03-12-26): body and secondary text meet WCAG 2.2 AA (4.5:1) on every
// panel background, in the dark default and the light theme, read from app.css's own tokens.
public sealed partial class DesignContrastTests
{
    private static readonly string Css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));

    [Theory]
    [InlineData(":root {")]
    [InlineData("[data-theme=\"light\"]")]
    public void TextTokens_ShouldMeetAaOnEveryPanel(string themeSelector)
    {
        var start = Css.IndexOf(themeSelector, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        var block = Css[start..Css.IndexOf('}', start)];
        foreach (var text in new[] { "gws-text-strong", "gws-text-soft" })
            foreach (var surface in new[] { "gws-panel-bg", "gws-body-bg", "gws-panel-bg-2" })
                Ratio(Token(block, text), Token(block, surface)).Should().BeGreaterThanOrEqualTo(4.5, $"{text} on {surface} in {themeSelector}");
    }

    // A token is a hex colour or, since the neutral greys moved to one scale (04-12-26), a
    // reference to another token (var(--gws-stone-900)), followed to its hex wherever it's defined.
    private static string Token(string block, string name)
    {
        var match = TokenPattern(name).Match(block);
        if (!match.Success) throw new InvalidOperationException($"--{name} isn't a colour in this theme.");
        return match.Groups["hex"].Success ? match.Groups["hex"].Value : Token(Css, match.Groups["ref"].Value);
    }

    private static Regex TokenPattern(string name) => new($@"--{Regex.Escape(name)}:\s*(?:(?<hex>#[0-9a-fA-F]{{6}})|var\(--(?<ref>[a-z0-9-]+)\))");

    private static double Ratio(string a, string b)
    {
        static double Luminance(string hex)
        {
            double Channel(int i)
            {
                var c = Convert.ToInt32(hex.Substring(i, 2), 16) / 255d;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
        }
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
