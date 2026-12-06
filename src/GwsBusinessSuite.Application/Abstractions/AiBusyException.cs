namespace GwsBusinessSuite.Application.Abstractions;

// Optional AI work (an affiliate pick, a bill overview, a per-report summary) found the AI already busy
// and was skipped instead of queuing (06-12-26, one AI budget). Not a failure: try again later.
public sealed class AiBusyException() : Exception("The AI is busy with more important work; this optional task was skipped.");
