using System.Reflection;

namespace GwsBusinessSuite.SentinelAgentKit;

// One browsable entry in the suggested-model list. ApproximateSize is a string rather than a
// number because it's a human hint for "will this fit and how long will it take", not something
// to compute with - Ollama only reports a real size once a model is actually installed.
public sealed record SuggestedModel(
    string Name,
    string Description,
    string ApproximateSize,
    bool SupportsTools);

public static class ModelCatalog
{
    private const string ModelResource = "GwsBusinessSuite.SentinelAgentKit.required-models.txt";
    private const string ProfileResource = "GwsBusinessSuite.SentinelAgentKit.SentinelGPT.Modelfile";

    public static IReadOnlyList<string> RequiredModels { get; } = ReadResource(ModelResource)
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(line => !line.StartsWith('#'))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public static string SentinelProfile => ReadResource(ProfileResource);

    public static IReadOnlyList<string> ExpectedInstalledModels =>
        [.. RequiredModels, "sentinelgpt"];

    // A curated starting point, not the full Ollama library (https://ollama.com/library has the
    // complete catalog, and there is no public API to enumerate it) - every browser built on
    // this also accepts any model name typed directly, so this list is a shortcut rather than a
    // limit. All of these are free, openly-licensed weights. The list itself lives in OllamaKit
    // (FreeModelCatalogue, 12-12-26), which the server's Mac auto-installs read too.
    //
    // SupportsTools is the field worth reading before installing something for SentinelGPT: a
    // model without it can hold a conversation but can never search the wiki or touch an
    // attached folder, because Ollama rejects a populated tools array outright for such a model.
    public static IReadOnlyList<SuggestedModel> SuggestedFreeModels { get; } = OllamaKit.FreeModelCatalogue.All
        .Select(model => new SuggestedModel(model.Name, model.Description, model.ApproximateSize, model.SupportsTools))
        .ToArray();

    private static string ReadResource(string resourceName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource is missing: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
