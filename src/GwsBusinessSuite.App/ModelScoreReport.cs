using GwsBusinessSuite.OllamaKit;
using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.App;

// This Mac's model scorecard, kept here and sent to the server (30-11-26, plan
// sentinelgpt-model-intelligence unit 3b), so the server's Auto can choose from the same scores for its
// Mac-first turns. The server only uses it from an Admin's Mac at its own primary-Mac address.
public static class ModelScoreReport
{
    public static string StorePath => Path.Combine(FileSystem.Current.AppDataDirectory, "sentinelgpt-model-scores.json");

    // What macOS leaves for models: the Mac's memory less room for macOS and this app.
    public static long MemoryBudget()
    {
#if MACCATALYST || IOS
        var physical = (long)Foundation.NSProcessInfo.ProcessInfo.PhysicalMemory;
        return Math.Max(4L * 1024 * 1024 * 1024, physical - ModelAuto.ReservedForMacBytes);
#else
        return long.MaxValue;
#endif
    }

    // Null when sent (used or not); the error when the server couldn't be reached. Nothing to send
    // before the first scoring run.
    public static async Task<string?> SendAsync(NativeSessionClient session, OllamaClient ollama, CancellationToken cancellationToken)
    {
        var scores = new ModelScoreStore(StorePath).Load().Values.ToList();
        if (scores.Count == 0) return null;
        var models = await ollama.ListModelDetailsAsync(cancellationToken);
        return await session.SendModelScoresAsync(ollama.PrimaryAddress.ToString(), models, scores, MemoryBudget(), cancellationToken);
    }
}
