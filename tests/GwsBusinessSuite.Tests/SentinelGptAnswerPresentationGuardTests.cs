using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// SentinelGPT's answers (plan sentinelgpt-conversation-speed-formatting, unit 3, 10-12-26): the
// answer leads and a finished turn's steps fold behind "What I checked"; words streaming in don't
// make a screen reader read every draft; wide code and tables scroll inside the answer.
public sealed class SentinelGptAnswerPresentationGuardTests
{
    private static string Read(string relative) => File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/Components/Layout/", relative)));

    [Fact]
    public void FinishedSteps_ShouldFoldBehindWhatIChecked_WhileRunningStepsStayVisible()
    {
        var panel = Read("AssistantPanel.razor");
        panel.Should().Contain("<details class=\"gws-assistant-checked\">")
            .And.Contain("<summary>What I checked (@turn.Steps.Count)</summary>")
            .And.Contain("@if (turn.Steps.Count > 0 && turn.Done)");
    }

    [Fact]
    public void StreamingAnswer_ShouldBeBusyUntilDone_AndShowDrafts()
    {
        var panel = Read("AssistantPanel.razor");
        panel.Should().Contain("class=\"gws-assistant-text\" aria-busy=\"@(turn.Done ? \"false\" : \"true\")\"");
        panel.Should().Contain("case SentinelAgentDraft draft:").And.Contain("turn.Answer = snapshot.Draft;");
    }

    [Fact]
    public void WideCodeAndTables_ShouldScrollInsideTheAnswer()
    {
        var css = Read("AssistantPanel.razor.css").Replace("\r\n", "\n");
        css.Should().MatchRegex(@"\.gws-assistant-text ::deep pre \{[^}]*overflow-x: auto;");
        css.Should().MatchRegex(@"\.gws-assistant-text ::deep table \{[^}]*display: block;[^}]*overflow-x: auto;");
        css.Should().Contain("@media (forced-colors: active)");
    }
}
