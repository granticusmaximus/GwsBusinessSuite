using System.Text.Json;
using System.Text.Json.Serialization;

namespace GwsBusinessSuite.OllamaKit;

public sealed record OllamaToolDefinition(string Name, string Description, string ParametersJsonSchema)
{
    public object ToApiShape() => new
    {
        type = "function",
        function = new
        {
            name = Name,
            description = Description,
            parameters = JsonSerializer.Deserialize<JsonElement>(ParametersJsonSchema)
        }
    };
}

// ArgumentsJson is a raw string rather than JsonElement so a call round-trips cleanly through
// JSON persistence (session history) without a JsonDocument lifetime to manage - callers that
// need structured access parse it themselves via JsonDocument.Parse(call.ArgumentsJson).
public sealed record OllamaToolCall(string Name, string ArgumentsJson);

public sealed class OllamaChatMessage
{
    public OllamaChatMessage(string role, string content)
    {
        Role = role;
        Content = content;
    }

    [JsonPropertyName("role")]
    public string Role { get; init; }

    [JsonPropertyName("content")]
    public string Content { get; init; }

    [JsonPropertyName("tool_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolName { get; init; }

    [JsonPropertyName("tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<OllamaApiToolCall>? ToolCalls { get; init; }

    // Pictures sent with the message, base64 (vision models only; the scorecard's picture tasks).
    [JsonPropertyName("images")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Images { get; init; }
}

public sealed class OllamaApiToolCall
{
    [JsonPropertyName("type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; init; }

    [JsonPropertyName("function")]
    public required OllamaApiFunctionCall Function { get; init; }
}

public sealed class OllamaApiFunctionCall
{
    [JsonPropertyName("index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Index { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("arguments")]
    public JsonElement Arguments { get; init; }
}

// One progress line from a long-running model operation (pull/create). Total is 0 on the status
// lines that carry no byte counts at all ("verifying sha256 digest"), which is why Fraction is
// nullable rather than defaulting to zero - a UI showing 0% for those would look stuck.
public sealed record OllamaProgress(string Status, long Completed, long Total)
{
    public double? Fraction => Total > 0 ? Math.Clamp((double)Completed / Total, 0, 1) : null;
}

public sealed record OllamaChatResult(
    string Content,
    IReadOnlyList<OllamaToolCall> ToolCalls,
    OllamaChatMessage AssistantMessage,
    string Thinking = "",
    OllamaTiming? Timing = null);

// Ollama's own numbers for one answer (29-11-26, the model scorecard): tokens written, how long that
// took, and how long loading the model took first (zero when it was already loaded).
public sealed record OllamaTiming(int EvalCount, long EvalDurationNs, long LoadDurationNs)
{
    public double? TokensPerSecond => EvalDurationNs > 0 ? EvalCount / (EvalDurationNs / 1e9) : null;
    public double LoadSeconds => LoadDurationNs / 1e9;
}

// One item per streamed /api/chat line. ToolCalls is populated on the (typically final) chunk
// that carries them - Ollama does not interleave tool_calls across multiple chunks - and Done
// marks the terminal chunk, mirroring OllamaChatResult's shape closely enough that a caller can
// accumulate ContentDelta into the same Content a non-streaming ChatAsync would have returned.
//
// ThinkingDelta is kept separate from ContentDelta rather than concatenated into it: a reasoning
// model's deliberation is not part of its answer, and a caller that appended both would show the
// user the model talking itself through the problem. Hosts that want a "thinking..." indicator
// read this; hosts that don't can ignore it and lose nothing.
public sealed record OllamaChatStreamChunk(
    string ContentDelta,
    IReadOnlyList<OllamaToolCall>? ToolCalls,
    bool Done,
    string ThinkingDelta = "");
