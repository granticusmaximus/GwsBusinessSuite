namespace GwsBusinessSuite.Application.Abstractions;

// Thinking on for one piece of work (30-11-26, plan sentinelgpt-model-intelligence unit 4). Every request
// turns a model's thinking off for speed; Auto turns it on for a reasoning question when the scorecard
// shows it pays for that model. AsyncLocal, like MacRelayScope: the requests a turn makes (relay or
// server) read it when they build their payload, so no call needs a new parameter.
public static class OllamaThinking
{
    private static readonly AsyncLocal<bool> On = new();

    public static bool IsOn => On.Value;

    public static IDisposable Begin()
    {
        var previous = On.Value;
        On.Value = true;
        return new Restore(previous);
    }

    // Null (nothing to dispose) when think is false, for `using (OllamaThinking.When(choice.Think))`.
    public static IDisposable? When(bool think) => think ? Begin() : null;

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => On.Value = previous;
    }
}
