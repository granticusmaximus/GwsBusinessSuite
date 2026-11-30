using System.Text.Json;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.OllamaKit;

// How much a model may read at once, its num_ctx (30-11-26, plan sentinelgpt-model-intelligence unit 5).
// Every request used 16k. A small model with room to spare gets 32k, so it keeps more of the chat, the
// memories and the tool results; nothing is asked beyond the model's own limit, which Ollama reports.
public static class ContextWindow
{
    public const int Default = 16_384;
    public const int Roomy = 32_768;
    private const long SmallModelBytes = 6L * 1024 * 1024 * 1024;
    // What a 32k window's working memory may need on top of the model itself.
    private const long RoomForLargeWindowBytes = 12L * 1024 * 1024 * 1024;

    public static int For(long? sizeBytes, int? modelLimit, long memoryBudgetBytes)
    {
        var wanted = sizeBytes is { } size && size <= SmallModelBytes && memoryBudgetBytes - size >= RoomForLargeWindowBytes ? Roomy : Default;
        return modelLimit is > 0 and var limit ? Math.Min(wanted, limit) : wanted;
    }

    // The model's own limit from Ollama's /api/show reply ("llama.context_length": 131072); null when absent.
    public static int? LimitFromShow(string showJson)
    {
        try
        {
            using var document = JsonDocument.Parse(showJson);
            if (!document.RootElement.TryGetProperty("model_info", out var info) || info.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in info.EnumerateObject())
            {
                if (property.Name.EndsWith(".context_length", StringComparison.Ordinal) && property.Value.TryGetInt32(out var limit)) return limit;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A /api/chat request with its num_ctx set (other options kept), for the relay running the server's
    // requests on this Mac. The payload as it was when it isn't a JSON object.
    public static string Apply(string payloadJson, int numCtx)
    {
        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject payload) return payloadJson;
            if (payload["options"] is not JsonObject options)
            {
                options = new JsonObject();
                payload["options"] = options;
            }
            options["num_ctx"] = numCtx;
            return payload.ToJsonString();
        }
        catch (JsonException)
        {
            return payloadJson;
        }
    }

    // The model a /api/chat request names, or null.
    public static string? ModelOf(string payloadJson)
    {
        try
        {
            return JsonNode.Parse(payloadJson)?["model"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
