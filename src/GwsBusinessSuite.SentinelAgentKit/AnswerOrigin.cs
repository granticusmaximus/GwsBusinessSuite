namespace GwsBusinessSuite.SentinelAgentKit;

// Where an app-agent answer ran (29-11-26, the Mac tab redesign): the server's turn snapshot lists each
// machine that answered one of its AI calls (OllamaMachineTrail on the server): "your Mac" for the
// agent's own thinking through the relay, "SentinelGPT's Mac" or "backup server" for server AI a tool
// asked for. The status line names them; "What this answer used" counts them.
public static class AnswerOrigin
{
    public sealed record Use(string Machine, int Calls);

    public static string StatusLine(string model, IReadOnlyList<Use>? ranOn) =>
        ranOn is { Count: > 0 }
            ? $"{model} · App agent · on {string.Join(" + ", ranOn.Select(use => use.Machine))}"
            : $"{model} · App agent";

    // Null when the server didn't say (an older server, or a turn that never reached a model).
    public static string? Evidence(IReadOnlyList<Use>? ranOn) =>
        ranOn is { Count: > 0 }
            ? "Ran on: " + string.Join(", ", ranOn.Select(use => $"{use.Machine} ({use.Calls} {(use.Calls == 1 ? "call" : "calls")})"))
            : null;
}
