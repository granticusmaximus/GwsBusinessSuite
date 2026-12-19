using GwsBusinessSuite.Application.ContentStudio;

namespace GwsBusinessSuite.Tests;

// The post page shows the description as its lead; a mid-word cut printed "clean architecture thi" (19-12-26).
public sealed class ContentStudioMetadataTests
{
    [Fact]
    public void MetaDescription_ShouldKeepTheFullSentence_WhenItFits()
    {
        var description = ContentStudioMetadata.MetaDescription("YARP rate limiting");
        Assert.Equal("Learn YARP rate limiting with practical C# guidance, clean architecture thinking, and real-world .NET development advice.", description);
    }

    [Fact]
    public void MetaDescription_ShouldDropClosingPhrases_BeforeCuttingALongTopic()
    {
        var topic = "Structured Data Extraction & Validation: OpenTelemetry Context Propagation for Document Processing";
        var description = ContentStudioMetadata.MetaDescription(topic);
        Assert.True(description.Length <= ContentStudioMetadata.MaxDescription);
        Assert.EndsWith(".", description);
        Assert.DoesNotContain("thi", description.Split(' ').Last());
    }

    [Fact]
    public void ClipAtWord_ShouldCutAtAWordBoundaryWithAnEllipsis()
    {
        var clipped = ContentStudioMetadata.ClipAtWord("alpha beta gamma delta epsilon", 20);
        Assert.Equal("alpha beta gamma\u2026", clipped);
        Assert.True(clipped.Length <= 20);
        Assert.Equal("short", ContentStudioMetadata.ClipAtWord("short", 20));
    }

    [Fact]
    public void MetaTitle_ShouldNotEndMidWord()
    {
        var title = ContentStudioMetadata.MetaTitle("Structured Data Extraction & Validation: OpenTelemetry Context Propagation");
        Assert.True(title.Length <= ContentStudioMetadata.MaxTitle);
        Assert.EndsWith("\u2026", title);
        Assert.EndsWith("OpenTelemetry\u2026", title);
    }
}
