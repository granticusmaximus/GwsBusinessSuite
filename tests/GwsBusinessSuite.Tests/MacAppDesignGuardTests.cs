using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// 04-12-26 (Grant): the Mac app follows the slate blue design kit, and a button's colour fills the
// whole button. Amber stays only as the awaiting-confirmation highlight in NativeSessionClient.
public sealed class MacAppDesignGuardTests
{
    private static string App => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.App"));

    [Fact]
    public void MacApp_ShouldNotUseRetiredAccentColours()
    {
        var retired = new Regex(@"#(?:f59e0b|fbbf24|d97706|2563eb|0b93f6|66501f|5b4324|292219)\b", RegexOptions.IgnoreCase);
        var offenders = new[] { "*.xaml", "*.svg", "*.xml", "*.cs" }
            .SelectMany(pattern => Directory.EnumerateFiles(App, pattern, SearchOption.AllDirectories))
            .Where(path => !new[] { "obj", "bin" }.Any(folder => path.Contains($"{Path.DirectorySeparatorChar}{folder}{Path.DirectorySeparatorChar}")))
            .Where(path => Path.GetFileName(path) != "NativeSessionClient.cs")
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, index)))
            .Where(item => retired.IsMatch(item.line))
            .Select(item => $"{Path.GetRelativePath(App, item.path)}:{item.index + 1}")
            .ToList();
        offenders.Should().BeEmpty("the Mac app's accents are slate blue (#7FA3D9, #9DB9E6, #3D5F8F)");
    }

    [Fact]
    public void EveryMacButton_ShouldUseTheBezelFreeHandler()
    {
        var program = File.ReadAllText(Path.Combine(App, "MauiProgram.cs"));
        program.Should().Contain("handlers.AddHandler<Button, FilledButtonHandler>();",
            "a plain Mac push button keeps its bezel, so its colour only shows as a box around it");
    }
}
