using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// 10-12-26: Ollama on the AI droplet was OOM-killed about once an hour. Its llama-server runner keeps
// past prompts in RAM (default 8192 MiB), more than the service's 7G MemoryMax, so the cache grew
// until the kernel killed it. The setup script caps it, and preloads only the model production uses.
public sealed class AiDropletSetupTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static readonly string Script = File.ReadAllText(Path.Combine(RepoRoot, "scripts/setup-ai-droplet.sh"));

    [Fact]
    public void PromptCache_ShouldFitInsideTheServiceMemoryLimit()
    {
        var cacheMiB = int.Parse(Regex.Match(Script, @"Environment=LLAMA_ARG_CACHE_RAM=(\d+)").Groups[1].Value);
        var limitMiB = int.Parse(Regex.Match(Script, @"MemoryMax=(\d+)G").Groups[1].Value) * 1024;

        // Chat runner (~3.7 GB at 8K context) plus embedding runner (~0.7 GB) must leave room for the cache.
        cacheMiB.Should().BeInRange(0, limitMiB - 4600);
    }

    [Fact]
    public void Setup_ShouldPreloadOnlySentinelGpt_NotASecondRunnerOfTheSameWeights()
    {
        Script.Should().Contain("\"model\":\"sentinelgpt\",\"keep_alive\":-1");
        Script.Should().NotContain("\"model\":\"llama3.2\",\"keep_alive\":-1");
    }
}
