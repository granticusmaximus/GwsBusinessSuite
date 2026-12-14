using FluentAssertions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.SentinelAgentKit;
using Xunit;

namespace GwsBusinessSuite.Tests;

// 13-12-26: SentinelGPT showed static dots while it worked, and answered a question about its own
// updates with "I couldn't verify that any requested change was made".
public sealed class SentinelLiveActivityTests
{
    private const string GrantsQuestion =
        "Myself and Claude made some updates to make you smarter and more efficient, also adding some trolling to you. "
        + "I wanted to verify that this is correct, and I wanted to see what you could tell me and what kind of overview "
        + "you would give me of what the update to your “logic” is";

    [Fact]
    public void AQuestionAboutUpdates_ShouldKeepItsAnswer_EvenThoughItMentionsMakingAndAdding()
    {
        SentinelAgentCompletionVerifier.RequestsMutation(GrantsQuestion).Should().BeFalse("nothing in it asks SentinelGPT to change anything");
        var overview = "The update added a claim check and made answers shorter. Claude updated the prompt, and the logic now verifies changes.";
        SentinelAgentCompletionVerifier.Verify(GrantsQuestion, overview, []).Should().Be(overview);
    }

    [Theory]
    [InlineData("Create a launch board")]
    [InlineData("Please rename the page to Roadmap")]
    [InlineData("Can you move the card to Done?")]
    [InlineData("I need you to send the reply. Thanks")]
    public void AnInstruction_ShouldStillCount_AsAskingForAChange(string request) =>
        SentinelAgentCompletionVerifier.RequestsMutation(request).Should().BeTrue();

    [Theory]
    [InlineData("Done. I made that change.")]
    [InlineData("Added it to To do.")]
    [InlineData("I've created the board for you.")]
    [InlineData("The page has been renamed to Roadmap.")]
    public void AClaimWithoutATool_ShouldStillBeCaught(string answer) =>
        SentinelAgentCompletionVerifier.Verify("Create a launch board", answer, []).Should().Be(SentinelAgentCompletionVerifier.UnverifiedMessage);

    [Fact]
    public void AnAnswerThatOnlyDescribesSomeoneElsesWork_IsNotAClaim() =>
        SentinelAgentCompletionVerifier.Verify("Create a launch board", "Before I do: Grant created a similar board last week. Want me to copy it?", [])
            .Should().NotBe(SentinelAgentCompletionVerifier.UnverifiedMessage);

    [Fact]
    public void TheLiveList_ShouldTickFinishedSteps_AndShowOnlyTheNewestFew()
    {
        var lines = AgentActivity.Lines(["Looked in the app first: 3 matches", "Reading the Launch board", "Checking the dates", "Searching Sentinel for venues", "Creating the card"]);
        lines.Should().HaveCount(AgentActivity.Shown);
        lines[0].Text.Should().Be("Reading the Launch board");
        lines.Take(3).Should().OnlyContain(line => line.Done);
        lines[^1].Pending.Should().BeTrue("the newest step is the one still going");
        AgentActivity.Lines(["A", "B"], finished: true).Should().OnlyContain(line => line.Done);
    }

    [Theory]
    [InlineData("Searching Sentinel for venues", "searching…")]
    [InlineData("Looked in the app first: 3 matches", "searching…")]
    [InlineData("Reading the Launch board", "reading…")]
    [InlineData("Checked the answer's figures against 2 sources", "checking…")]
    [InlineData("Creating the card", "making changes…")]
    [InlineData("Thinking the job through", "thinking…")]
    [InlineData(null, "working…")]
    public void TheHeaderStatus_ShouldSayWhatKindOfWorkItIs(string? step, string expected) =>
        AgentActivity.Status(step).Should().Be(expected);

    [Fact]
    public void WritingAndTime_ShouldReadLikeAChatApp()
    {
        AgentActivity.Status("Searching", writing: true).Should().Be("writing…");
        AgentActivity.Elapsed(TimeSpan.FromSeconds(9)).Should().Be("9s");
        AgentActivity.Elapsed(TimeSpan.FromSeconds(75)).Should().Be("1m 15s");
        AgentActivity.WorkedFor(TimeSpan.FromSeconds(14), 3).Should().Be("Worked for 14s · 3 steps");
        AgentActivity.WorkedFor(TimeSpan.FromSeconds(4), 0).Should().Be("Worked for 4s");
    }

    [Fact]
    public void AnEmptyRunningDraft_ShouldClearPartialText_WhenTheModelSwitchesToTools()
    {
        AgentActivity.VisibleDraft("The answer so far", string.Empty, running: true).Should().BeEmpty();
        AgentActivity.VisibleDraft("The final answer", string.Empty, running: false).Should().Be("The final answer");
    }
}
