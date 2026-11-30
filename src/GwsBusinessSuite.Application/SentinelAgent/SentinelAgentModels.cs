namespace GwsBusinessSuite.Application.SentinelAgent;

// Which of this computer's Ollama models to try for the agent, best first. Only families that do
// Ollama tool calling are listed (gemma3 and deepseek-r1 don't); sentinelgpt is the Mac's
// gemma4-based build, 7/7 in the 04-09-26 competence pass against llama3.2's 2/7. A model whose
// template turns out to lack tools answers HTTP 400 and the next one is tried.
public static class SentinelAgentModels
{
    private static readonly string[] Families = ["sentinelgpt", "gemma4", "qwen3", "qwen2.5", "llama3.1", "llama3.3", "mistral", "llama3.2"];

    // With what each model can do (29-11-26, plan sentinelgpt-model-intelligence unit 1): every model
    // that reports Ollama's "tools" capability can run the agent, so a newly downloaded family
    // (granite, a new llama) joins in. The proven families keep their order at the top; the rest
    // follow by name. Null capabilities (an older Mac app, or an Ollama that doesn't report them)
    // fall back to the family list.
    public static IReadOnlyList<string> Candidates(IEnumerable<string> installed, IReadOnlyCollection<string>? toolCapable)
    {
        if (toolCapable is null) return LocalCandidates(installed);
        var tools = new HashSet<string>(toolCapable, StringComparer.OrdinalIgnoreCase);
        return installed
            .Where(name => tools.Contains(name) && !name.Contains("embed", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(Rank)
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int Rank(string model)
    {
        var index = Array.FindIndex(Families, family => model.StartsWith(family, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? Families.Length : index;
    }

    public static IReadOnlyList<string> LocalCandidates(IEnumerable<string> installed)
    {
        var models = installed.Where(name => !name.Contains("embed", StringComparison.OrdinalIgnoreCase)).ToList();
        return Families
            .SelectMany(family => models.Where(name => name.StartsWith(family, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsNoToolsError(Exception exception) =>
        exception.Message.Contains("does not support tools", StringComparison.OrdinalIgnoreCase);
}
