using System.Globalization;

namespace GwsBusinessSuite.OllamaKit;

// The curated free models (moved here 12-12-26 from SentinelAgentKit.ModelCatalog so the server's Mac
// auto-installs and the Mac app's model browser read one list). Gigabytes is the download, a hint for
// "will it fit"; Ollama reports the real size once a model is installed. Embedding models are listed
// for search indexing and never auto-installed.
public sealed record FreeModel(string Name, string Description, double Gigabytes, bool SupportsTools)
{
    public string ApproximateSize => "~" + Gigabytes.ToString("0.#", CultureInfo.InvariantCulture) + " GB";

    public long Bytes => (long)(Gigabytes * 1024 * 1024 * 1024);

    public bool IsEmbedding => Name.Contains("embed", StringComparison.OrdinalIgnoreCase);
}

public static class FreeModelCatalogue
{
    public static IReadOnlyList<FreeModel> All { get; } =
    [
        new("gemma4", "Google - the SentinelGPT profile's base. Best all-round accuracy per second here.", 9.6, true),
        new("llama3.2", "Meta - very small and fast, but reaches for tools it doesn't need.", 2, true),
        new("qwen2.5-coder", "Alibaba - coding-focused, strong at code explanation and review.", 4.7, true),
        new("qwen3", "Alibaba - strong general reasoning; the 14b tag is noticeably slower.", 9, true),
        new("mistral", "Mistral AI - fast, capable general-purpose model.", 4, true),
        new("phi4", "Microsoft - small and efficient, good at structured reasoning.", 9, true),
        new("deepseek-r1", "DeepSeek - reasoning-focused. Cannot use tools; thinks before answering.", 5, false),
        new("gemma3", "Google - solid general-purpose chat, but no tool-calling support.", 8, false),
        new("llava", "Vision-capable model for image understanding. No tool-calling.", 4.7, false),
        new("embeddinggemma", "Google's embedding model - used for search indexing, not chat.", 0.6, false),
        new("nomic-embed-text", "Lightweight embedding model - used for search indexing, not chat.", 0.3, false)
    ];
}
