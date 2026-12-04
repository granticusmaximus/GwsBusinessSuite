using System.Text.Json;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Application.DeveloperApi;

// F-337 MCP connection (03-12-26): Sentinel as a Model Context Protocol server over HTTP
// (JSON-RPC 2.0, one request per POST, JSON replies). An AI client with a Developer API key that
// has sentinel:read can search Sentinel, read a page and list boards - only what the key's owner
// can see, through the same services as the REST API. No tool writes.
public static class SentinelMcpProtocol
{
    public const string ProtocolVersion = "2025-06-18";

    public sealed record Tool(string Name, string Description, JsonObject InputSchema);

    public static readonly IReadOnlyList<Tool> Tools =
    [
        new("sentinel_search", "Search the Sentinel pages and databases you can see by keyword and meaning.",
            Schema(("query", "string", "What to look for"))),
        new("sentinel_read_page", "Read one Sentinel page you can see, as text, by its id.",
            Schema(("id", "string", "The page id (a GUID)"))),
        new("boards_list", "List the Boards you can see (yours and those shared with you).", Schema())
    ];

    // Returns the JSON-RPC response, or null for a notification (no reply).
    public static async Task<JsonObject?> HandleAsync(JsonObject request, Func<string, JsonObject, CancellationToken, Task<object?>> callTool, CancellationToken cancellationToken = default)
    {
        var id = request["id"]?.DeepClone();
        var method = request["method"]?.GetValueKind() == JsonValueKind.String ? request["method"]!.GetValue<string>() : null;
        if (request["jsonrpc"]?.ToString() != "2.0" || method is null) return Error(id, -32600, "Not a JSON-RPC 2.0 request.");
        if (id is null) return null;
        try
        {
            switch (method)
            {
                case "initialize":
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "gws-sentinel", ["version"] = "1.0" }
                    });
                case "ping":
                    return Result(id, new JsonObject());
                case "tools/list":
                    return Result(id, new JsonObject
                    {
                        ["tools"] = new JsonArray(Tools.Select(tool => (JsonNode?)new JsonObject
                        {
                            ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = tool.InputSchema.DeepClone()
                        }).ToArray())
                    });
                case "tools/call":
                    var name = request["params"]?["name"]?.ToString();
                    if (name is null || Tools.All(tool => tool.Name != name)) return Error(id, -32602, $"There's no tool called \"{name}\".");
                    var arguments = request["params"]?["arguments"] as JsonObject ?? new JsonObject();
                    var output = await callTool(name, arguments, cancellationToken);
                    return Result(id, new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = JsonSerializer.Serialize(output, Json) }),
                        ["isError"] = false
                    });
                default:
                    return Error(id, -32601, $"Method \"{method}\" isn't supported.");
            }
        }
        catch (ArgumentException ex)
        {
            return Result(id, new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = ex.Message }),
                ["isError"] = true
            });
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static JsonObject Schema(params (string Name, string Type, string Description)[] properties) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(properties.Select(property => new KeyValuePair<string, JsonNode?>(property.Name,
            new JsonObject { ["type"] = property.Type, ["description"] = property.Description }))),
        ["required"] = new JsonArray(properties.Select(property => (JsonNode?)property.Name).ToArray())
    };

    public static string RequiredText(JsonObject arguments, string name) =>
        arguments[name]?.GetValueKind() == JsonValueKind.String && arguments[name]!.GetValue<string>().Trim() is { Length: > 0 } text
            ? text : throw new ArgumentException($"{name} is required.");
}
