using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;

namespace GwsBusinessSuite.Tests;

public sealed class SentinelDocumentFormatterTests
{
    [Fact]
    public void Format_ShouldDetectMeetingNotesAndUpgradeMetadataAgendaAndActionItems()
    {
        const string pasted = """
            Q4 Launch Sync
            Date: 15-12-26
            Attendees: Grant, Maya, Liam

            AGENDA:
            • Review launch readiness
            • Confirm migration cutover

            NOTES:
            We reviewed the staging telemetry and confirmed zero migration regressions.

            ACTION ITEMS:
            • Send release notes to stakeholders
            • Verify DNS cutover window
            """;

        var result = SentinelDocumentFormatter.Format(pasted);

        result.FormatKey.Should().Be(SentinelDocumentFormats.MeetingNotes);
        result.FormatLabel.Should().Be("Meeting notes");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading1 && b.PlainText == "Q4 Launch Sync");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Callout && b.PlainText.Contains("Date:") && b.PlainText.Contains("Attendees:"));
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Agenda");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.BulletedListItem && b.PlainText == "Review launch readiness");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Action items");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Send release notes to stakeholders" && b.Props["checked"] == "false");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Verify DNS cutover window");
    }

    [Fact]
    public void Format_ShouldDetectTodoListAndPreserveCheckedAndUncheckedItems()
    {
        const string pasted = """
            Release Checklist

            Today:
            ☐ Run full verification suite
            ☑ Update user guides
            TODO: Publish release notes

            Later:
            • Clean up old containers
            """;

        var result = SentinelDocumentFormatter.Format(pasted);

        result.FormatKey.Should().Be(SentinelDocumentFormats.TodoList);
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading1 && b.PlainText == "Release Checklist");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Today");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Run full verification suite" && b.Props["checked"] == "false");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Update user guides" && b.Props["checked"] == "true");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Publish release notes" && b.Props["checked"] == "false");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Clean up old containers" && b.Props["checked"] == "false");
    }

    [Fact]
    public void Format_ShouldDetectTechnicalGuideWithNumberedStepsCodeAndCallouts()
    {
        const string pasted = """
            Deploy GWS Web Droplet

            Prerequisites:
            • Docker 27 installed
            • SSH access configured

            Steps:
            Step 1: Pull the latest code from dev
            Step 2: Run the release verification script
            $ git fetch origin
            $ dotnet test

            Warning: Always verify the health check before switching traffic.
            """;

        var result = SentinelDocumentFormatter.Format(pasted);

        result.FormatKey.Should().Be(SentinelDocumentFormats.TechnicalGuide);
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading1 && b.PlainText == "Deploy GWS Web Droplet");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Prerequisites");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.NumberedListItem && b.PlainText == "Pull the latest code from dev");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.NumberedListItem && b.PlainText == "Run the release verification script");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Code && b.PlainText.Contains("git fetch origin") && b.Props["language"] == "bash");
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Callout && b.Props["icon"] == "⚠️" && b.PlainText.Contains("Always verify the health check"));
    }

    [Fact]
    public void Format_ShouldDetectProjectTrackerAndRoadmapFormats()
    {
        const string tracker = """
            Sentinel Search Overhaul
            Goal: Cut query latency under 100ms
            Owner: Grant

            Milestones:
            • Add FTS index
            • Benchmark against 5,000 rows

            Risks:
            • Rebuild time on startup
            """;

        var trackerResult = SentinelDocumentFormatter.Format(tracker);
        trackerResult.FormatKey.Should().Be(SentinelDocumentFormats.ProjectTracker);
        trackerResult.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Add FTS index");
        trackerResult.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.BulletedListItem && b.PlainText == "Rebuild time on startup");

        const string roadmap = """
            2026 Product Roadmap

            Now
            • Sentinel document auto-formatting
            • Content Studio article series

            Next
            • Windows code signing

            Later
            • Formula builder
            """;

        var roadmapResult = SentinelDocumentFormatter.Format(roadmap);
        roadmapResult.FormatKey.Should().Be(SentinelDocumentFormats.Roadmap);
        roadmapResult.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Now");
        roadmapResult.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Next");
        roadmapResult.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Later");
    }

    [Fact]
    public void Format_ShouldConvertTsvTablesHtmlAndBareUrlsIntoNativeSentinelBlocks()
    {
        const string pasted = """
            Service Inventory

            Service	Port	Owner
            Web	8080	Grant
            Ollama	11434	AI Droplet

            See https://learn.microsoft.com/en-us/dotnet/ for official documentation.
            """;

        var result = SentinelDocumentFormatter.Format(pasted);
        result.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Table);
        var linkBlock = result.Blocks.Single(b => b.PlainText.Contains("learn.microsoft.com", StringComparison.Ordinal));
        linkBlock.RichText.Should().Contain(span =>
            span.Link == "https://learn.microsoft.com/en-us/dotnet/"
            && span.Text == "https://learn.microsoft.com/en-us/dotnet/");

        const string html = "<h1>Release Notes</h1><p>Check <strong>important</strong> updates at <a href=\"https://example.com\">Example</a>.</p><ul><li>First fix</li><li>Second fix</li></ul>";
        var htmlResult = SentinelDocumentFormatter.Format(html);
        htmlResult.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading1 && b.PlainText == "Release Notes");
        htmlResult.Blocks.Should().Contain(b => b.Type == WikiBlockTypes.BulletedListItem && b.PlainText == "First fix");
        htmlResult.Blocks.Should().Contain(b => b.RichText.Any(s => s.Bold && s.Text == "important"));
        htmlResult.Blocks.Should().Contain(b => b.RichText.Any(s => s.Link == "https://example.com" && s.Text == "Example"));
    }

    [Fact]
    public void Format_ShouldRespectExplicitFormatOverride()
    {
        const string pasted = """
            Sprint Notes
            • Ship feature A
            • Verify backup job
            """;

        var asTodo = SentinelDocumentFormatter.Format(pasted, SentinelDocumentFormats.TodoList);
        asTodo.FormatKey.Should().Be(SentinelDocumentFormats.TodoList);
        asTodo.Blocks.Count(b => b.Type == WikiBlockTypes.ToDo).Should().Be(2);
    }
}
