namespace GwsBusinessSuite.Application.Abstractions;

// Which model answers a SentinelGPT prompt on the server (30-11-26, plan sentinelgpt-model-intelligence
// unit 3b). A model set by hand in Settings wins; otherwise Auto picks from the Mac's scorecard; otherwise
// the default. needsTools: the turn offers tools (agent turns, routines), so only models that can use them.
public interface ISentinelModelChooser
{
    Task<SentinelModelChoice> ChooseAsync(string prompt, bool needsTools, CancellationToken cancellationToken);
}

// Reason is Auto's "why" (null for a hand-set or default model). Think: run this prompt with the model's
// thinking on (OllamaThinking.When), for a reasoning question where the scorecard shows it pays.
public sealed record SentinelModelChoice(string Model, string? Reason = null, bool Think = false);
