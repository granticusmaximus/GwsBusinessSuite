using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// The design system every assistant reads (10-12-26): design-system/README.md describes it and
// design-system/tokens.json lists its tokens, generated from app.css. These keep the two from
// drifting apart and keep AGENTS.md pointing at them.
public sealed class DesignSystemDocsTests
{
    private static readonly string Repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static readonly string AppCss = Path.Combine(Repo, "src/GwsBusinessSuite.Web/wwwroot/app.css");
    private static readonly string Tokens = Path.Combine(Repo, "design-system/tokens.json");

    [Fact]
    public void TokensJson_ShouldMatchAppCss()
    {
        var css = File.ReadAllText(AppCss);
        var first = css.IndexOf(":root {", StringComparison.Ordinal);
        var dark = Read(css[first..(css.IndexOf("\n}", first, StringComparison.Ordinal) + 2)], ":root");
        var light = Read(css, ":root[data-theme=\"light\"]");

        using var json = JsonDocument.Parse(File.ReadAllText(Tokens));
        var themes = json.RootElement.GetProperty("themes");
        Map(themes.GetProperty("dark")).Should().Equal(dark, "run python3 scripts/export-design-tokens.py after changing app.css");
        Map(themes.GetProperty("light")).Should().Equal(light, "run python3 scripts/export-design-tokens.py after changing app.css");
    }

    [Fact]
    public void Readme_ShouldOnlyNameTokensThatExist()
    {
        var known = Map(JsonDocument.Parse(File.ReadAllText(Tokens)).RootElement.GetProperty("themes").GetProperty("dark")).Keys.ToHashSet();
        var named = Regex.Matches(File.ReadAllText(Path.Combine(Repo, "design-system/README.md")), @"--gws-[a-z0-9-]+")
            .Select(m => m.Value.TrimEnd('-'))
            .Where(name => !name.EndsWith("-N", StringComparison.Ordinal))
            .Distinct();
        named.Where(name => !known.Contains(name) && !known.Any(k => k.StartsWith(name + "-", StringComparison.Ordinal)))
            .Should().BeEmpty("the design system guide names only tokens app.css defines");
    }

    [Fact]
    public void AgentsMd_ShouldPointEveryAssistantAtTheDesignSystem() =>
        File.ReadAllText(Path.Combine(Repo, "AGENTS.md")).Should().Contain("design-system/README.md");

    private static Dictionary<string, string> Read(string css, string selector)
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match block in Regex.Matches(css, Regex.Escape(selector) + @"\s*\{(.*?)\n\}", RegexOptions.Singleline))
        {
            var body = Regex.Replace(block.Groups[1].Value, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            foreach (Match token in Regex.Matches(body, @"(--gws-[a-z0-9-]+)\s*:\s*([^;]+);"))
                tokens[token.Groups[1].Value] = Regex.Replace(token.Groups[2].Value.Trim(), @"\s+", " ");
        }
        return tokens;
    }

    private static Dictionary<string, string> Map(JsonElement element) =>
        element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
}
