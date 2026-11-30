namespace GwsBusinessSuite.Application.Abstractions;

// Which machines answered the AI calls inside one piece of work (29-11-26, the Mac tab's "What this
// answer used"). Whoever does the work begins a trail; the relay and the failover service note each
// call that got an answer. AsyncLocal, so a tool's own AI call inside a turn counts and another
// turn's calls don't.
public sealed class OllamaMachineTrail
{
    // The person's own Mac, through SentinelGPT's relay.
    public const string RelayedMac = "your Mac";
    // The server's AI, answered by the Mac it reaches over Tailscale (FailoverOllamaService).
    public const string ServerMac = "SentinelGPT's Mac";
    // The server's AI, answered by the AI droplet because that Mac couldn't.
    public const string Backup = "backup server";

    private static readonly AsyncLocal<OllamaMachineTrail?> Current = new();
    private readonly Lock _gate = new();
    private readonly List<OllamaMachineUse> _uses = [];

    // Starts a trail for this async flow and everything it awaits or starts from here on.
    public static OllamaMachineTrail Begin()
    {
        var trail = new OllamaMachineTrail();
        Current.Value = trail;
        return trail;
    }

    // Counts one answered call on the trail in progress, if there is one.
    public static void Note(string machine) => Current.Value?.Add(machine);

    // Each machine once, in the order it first answered, with how many calls it answered.
    public IReadOnlyList<OllamaMachineUse> Uses
    {
        get { lock (_gate) return _uses.ToList(); }
    }

    private void Add(string machine)
    {
        lock (_gate)
        {
            var index = _uses.FindIndex(use => use.Machine == machine);
            if (index < 0) _uses.Add(new OllamaMachineUse(machine, 1));
            else _uses[index] = _uses[index] with { Calls = _uses[index].Calls + 1 };
        }
    }
}

public sealed record OllamaMachineUse(string Machine, int Calls);
