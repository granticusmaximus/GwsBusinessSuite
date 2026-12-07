using FluentAssertions;

namespace GwsBusinessSuite.Tests;

public sealed class KnownCausesTests
{
    [Fact]
    public void RecurringKnownWarnings_AreExplained()
    {
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.Match(null, "x", "SentinelGPT's Mac stopped answering; the AI droplet takes over until it's back", null)
            .Should().Contain("asleep");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.Match(null, "x", "Google News Ghana: Response status code does not indicate success: 429 (Too Many Requests).", null)
            .Should().Contain("slow down");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.LikelyCause("System.Threading.Tasks.TaskCanceledException", "OllamaService", "Ollama generate request failed", null)
            .Should().Contain("AI droplet was too busy");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.LikelyCause(null, "x", "Failed to fetch feed", "The request was canceled due to the configured HttpClient.Timeout of 20 seconds elapsing.")
            .Should().Contain("outside site was slow");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.Match(null, "x", "Something new broke", null).Should().BeNull();
    }
}
