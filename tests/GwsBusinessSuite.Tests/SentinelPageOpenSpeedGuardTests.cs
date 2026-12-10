using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// 10-12-26 (Grant: Sentinel takes a few extra beats to load page content). SQLite runs EF's
// "async" queries synchronously on the Blazor circuit, so every query in OpenPageAsync held the
// editor back. Backlinks, Mentions and My Work each read every page's full content, and two access
// checks each read the whole tree. The page now opens with one access check where it can, and the
// rest loads in OnAfterRenderAsync after the editor has drawn the page.
public sealed class SentinelPageOpenSpeedGuardTests
{
    private static readonly string Source = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/Wiki.razor")));

    private static string MethodBody(string signature)
    {
        var start = Source.IndexOf(signature, StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, $"{signature} should exist");
        var open = Source.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < Source.Length; i++)
        {
            if (Source[i] == '{') depth++;
            else if (Source[i] == '}' && --depth == 0) return Source[open..(i + 1)];
        }
        throw new InvalidOperationException("Unbalanced braces.");
    }

    [Fact]
    public void OpeningAPage_ShouldNotScanEveryPageBeforeTheEditorShows()
    {
        var open = MethodBody("private async Task OpenPageAsync(Guid wikiPageId, bool recordHistory)");

        open.Should().NotContain("GetBacklinksAsync").And.NotContain("LoadWorkspaceNavigationAsync")
            .And.NotContain("RecordViewAsync").And.NotContain("TrackTabAsync");
        open.Should().Contain("_pageExtrasPendingFor = page.Id;");
        Regex.Matches(open, "SentinelAccessLevels.Edit").Count.Should().Be(1, "the Edit check answers View too");
    }

    [Fact]
    public void PageExtras_ShouldLoadAfterTheEditorIsInitialized()
    {
        var afterRender = MethodBody("protected override async Task OnAfterRenderAsync(bool firstRender)");

        afterRender.IndexOf("LoadPageExtrasAsync", StringComparison.Ordinal)
            .Should().BeGreaterThan(afterRender.LastIndexOf("\"initialize\"", StringComparison.Ordinal));
        afterRender.IndexOf("RefreshKeptOfflineAsync", StringComparison.Ordinal)
            .Should().BeGreaterThan(afterRender.LastIndexOf("\"initialize\"", StringComparison.Ordinal));
    }
}
