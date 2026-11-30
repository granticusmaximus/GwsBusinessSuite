using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.Tests;

// Right-sized context windows (30-11-26, plan sentinelgpt-model-intelligence unit 5).
public sealed class ContextWindowTests
{
    private static readonly long Budget = 26L * 1024 * 1024 * 1024;

    [Fact]
    public void For_ShouldGiveSmallModelsWithRoomMore_AndNeverPassTheModelsOwnLimit()
    {
        ContextWindow.For(2_000_000_000, 131_072, Budget).Should().Be(ContextWindow.Roomy, "llama3.2: small, with room to spare");
        ContextWindow.For(9_600_000_000, 131_072, Budget).Should().Be(ContextWindow.Default, "gemma4 stays at 16k");
        ContextWindow.For(2_000_000_000, 8_192, Budget).Should().Be(8_192, "never past what the model reads");
        ContextWindow.For(2_000_000_000, null, 8L * 1024 * 1024 * 1024).Should().Be(ContextWindow.Default, "not enough memory to spare");
        ContextWindow.For(null, null, Budget).Should().Be(ContextWindow.Default, "nothing known: as before");
    }

    [Fact]
    public void LimitFromShow_ShouldReadTheArchitecturesContextLength()
    {
        ContextWindow.LimitFromShow("""{"model_info":{"general.architecture":"llama","llama.context_length":131072}}""").Should().Be(131_072);
        ContextWindow.LimitFromShow("""{"model_info":{"gemma3.context_length":32768}}""").Should().Be(32_768);
        ContextWindow.LimitFromShow("""{"details":{}}""").Should().BeNull();
        ContextWindow.LimitFromShow("not json").Should().BeNull();
    }

    [Fact]
    public void Apply_ShouldSetTheWindow_AndKeepTheRestOfTheRequest()
    {
        var sized = JsonNode.Parse(ContextWindow.Apply("""{"model":"llama3.2:latest","options":{"num_ctx":16384,"temperature":0.2},"think":false}""", 32_768))!;
        sized["options"]!["num_ctx"]!.GetValue<int>().Should().Be(32_768);
        sized["options"]!["temperature"]!.GetValue<double>().Should().Be(0.2);
        sized["think"]!.GetValue<bool>().Should().BeFalse();
        JsonNode.Parse(ContextWindow.Apply("""{"model":"m"}""", 8_192))!["options"]!["num_ctx"]!.GetValue<int>().Should().Be(8_192);
        ContextWindow.Apply("[1,2]", 8_192).Should().Be("[1,2]");
        ContextWindow.ModelOf("""{"model":"qwen3:14b"}""").Should().Be("qwen3:14b");
        ContextWindow.ModelOf("nope").Should().BeNull();
    }
}
