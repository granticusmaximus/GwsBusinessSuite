using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;

namespace GwsBusinessSuite.Tests;

// Mind map blocks (28-11-26, Grant: mind maps became Sentinel pages).
public sealed class SentinelMindMapTests
{
    private static JsonElement Doc(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void NormalizeDoc_ShouldKeepTheTree_DropUnknownFields_AndFixIds()
    {
        var doc = Doc(SentinelMindMap.NormalizeDoc("""
            { "id": "root", "topic": " Launch ", "extra": 1, "children": [
              { "id": "a", "topic": "Plan", "direction": "left", "expanded": false, "children": [
                { "topic": "", "children": [] } ] },
              { "id": "a", "topic": "Ship", "isroot": true } ] }
            """));
        doc.GetProperty("topic").GetString().Should().Be("Launch");
        doc.TryGetProperty("extra", out _).Should().BeFalse();
        var children = doc.GetProperty("children").EnumerateArray().ToList();
        children[0].GetProperty("direction").GetString().Should().Be("left");
        children[0].GetProperty("expanded").GetBoolean().Should().BeFalse();
        children[0].GetProperty("children")[0].GetProperty("topic").GetString().Should().Be("Topic", "an empty topic gets a name");
        children[0].GetProperty("children")[0].GetProperty("id").GetString().Should().NotBeNullOrEmpty();
        children[1].GetProperty("id").GetString().Should().NotBe("a", "two topics can't share an id");
        children[1].TryGetProperty("isroot", out _).Should().BeFalse();
    }

    [Fact]
    public void NormalizeDoc_ShouldRefuseACorruptOrOversizedMap_ButStartAnEmptyOneFresh()
    {
        Doc(SentinelMindMap.NormalizeDoc(null)).GetProperty("topic").GetString().Should().Be("Central idea");
        ((Action)(() => SentinelMindMap.NormalizeDoc("{not json"))).Should().Throw<InvalidOperationException>().WithMessage("*couldn't be read*");
        ((Action)(() => SentinelMindMap.NormalizeDoc("[1,2]"))).Should().Throw<InvalidOperationException>();
        var wide = """{"topic":"Root","children":[""" + string.Join(",", Enumerable.Range(0, SentinelMindMap.MaxNodes).Select(i => $$"""{"topic":"T{{i}}"}""")) + "]}";
        ((Action)(() => SentinelMindMap.NormalizeDoc(wide))).Should().Throw<InvalidOperationException>().WithMessage("*up to 2000 topics*");
        var deep = string.Concat(Enumerable.Repeat("""{"topic":"x","children":[""", SentinelMindMap.MaxDepth + 2)) + """{"topic":"leaf"}""" + string.Concat(Enumerable.Repeat("]}", SentinelMindMap.MaxDepth + 2));
        ((Action)(() => SentinelMindMap.NormalizeDoc(deep))).Should().Throw<InvalidOperationException>().WithMessage("*levels deep*");
        // A map right at the limit still reads (the JSON parser's own nesting limit is raised to fit).
        var atLimit = string.Concat(Enumerable.Repeat("""{"topic":"x","children":[""", SentinelMindMap.MaxDepth)) + """{"topic":"leaf"}""" + string.Concat(Enumerable.Repeat("]}", SentinelMindMap.MaxDepth));
        SentinelMindMap.Topics(SentinelMindMap.NormalizeDoc(atLimit)).Should().HaveCount(SentinelMindMap.MaxDepth + 1);
    }

    [Fact]
    public void Normalize_ShouldGiveTheBlockItsTopicsAsText_ForSearchAndTags()
    {
        var block = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.MindMap, 0, [], new Dictionary<string, string>
        {
            ["doc"] = """{"id":"root","topic":"Launch","children":[{"id":"a","topic":"Plan #q1","children":[{"id":"b","topic":"Budget"}]}]}"""
        });
        var normalized = SentinelMindMap.Normalize(block);
        normalized.PlainText.Should().Be("Launch\nPlan #q1\nBudget");
        WikiBlockTypes.All.Should().Contain(WikiBlockTypes.MindMap);
        SentinelMindMap.IsMindMapPage([normalized]).Should().BeTrue();
        SentinelMindMap.IsMindMapPage([normalized, normalized]).Should().BeFalse();
    }

    [Fact]
    public void NormalizeBlocksJson_ShouldLeaveOtherPagesAlone_AndCleanMindMaps()
    {
        var plain = WikiBlockJson.Serialize([new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [new WikiRichTextSpan("Hi")], new Dictionary<string, string>())]);
        SentinelMindMap.NormalizeBlocksJson(plain).Should().BeSameAs(plain);
        var map = WikiBlockJson.Serialize([SentinelMindMap.NewBlock("Goals")]);
        WikiBlockJson.ParseBlocks(SentinelMindMap.NormalizeBlocksJson(map)).Single().PlainText.Should().Be("Goals");
    }

    [Fact]
    public void ReadOnlyViews_ShouldShowTheOutline_Encoded()
    {
        const string doc = """{"id":"root","topic":"Launch <b>","children":[{"id":"a","topic":"Plan","children":[{"id":"b","topic":"Budget & time"}]},{"id":"c","topic":"Ship"}]}""";
        SentinelMindMap.ToHtml(doc).Should().Be(
            "<div class=\"wiki-mindmap-outline\" role=\"group\" aria-label=\"Mind map\"><p class=\"wiki-mindmap-root\"><strong>Launch &lt;b&gt;</strong></p>"
            + "<ul><li>Plan<ul><li>Budget &amp; time</li></ul></li><li>Ship</li></ul></div>");
        SentinelMindMap.ToMarkdown(doc).Should().Be("**Launch <b>**\n- Plan\n  - Budget & time\n- Ship\n");
        var html = WikiBlockHtmlRenderer.RenderPage([SentinelMindMap.Normalize(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.MindMap, 0, [], new Dictionary<string, string> { ["doc"] = doc }))]);
        html.Should().Contain("<li>Plan<ul><li>Budget &amp; time</li></ul></li>");
    }
}
