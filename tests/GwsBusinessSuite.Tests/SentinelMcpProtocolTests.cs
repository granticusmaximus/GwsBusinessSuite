using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.DeveloperApi;

namespace GwsBusinessSuite.Tests;

// F-337 MCP connection (03-12-26): Sentinel answers MCP's initialize, tools/list and tools/call.
public sealed class SentinelMcpProtocolTests
{
    private static JsonObject Request(string method, JsonObject? parameters = null, int? id = 1) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id is null ? null : JsonValue.Create(id.Value), ["method"] = method, ["params"] = parameters
    };

    private static Task<object?> Tools(string name, JsonObject arguments, CancellationToken _) => Task.FromResult<object?>(name switch
    {
        "sentinel_search" => new[] { new { title = "Launch plan", query = SentinelMcpProtocol.RequiredText(arguments, "query") } },
        _ => null
    });

    [Fact]
    public async Task Initialize_AndToolsList_ShouldDescribeTheReadOnlyTools()
    {
        var init = (await SentinelMcpProtocol.HandleAsync(Request("initialize"), Tools))!;
        init["result"]!["serverInfo"]!["name"]!.ToString().Should().Be("gws-sentinel");
        init["result"]!["capabilities"]!["tools"].Should().NotBeNull();

        var list = (await SentinelMcpProtocol.HandleAsync(Request("tools/list"), Tools))!;
        list["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.ToString()).Should().Equal("sentinel_search", "sentinel_read_page", "boards_list");
        (await SentinelMcpProtocol.HandleAsync(Request("notifications/initialized", id: null), Tools)).Should().BeNull("a notification gets no reply");
    }

    [Fact]
    public async Task ToolsCall_ShouldReturnText_AndReportBadInput()
    {
        var call = (await SentinelMcpProtocol.HandleAsync(Request("tools/call", new JsonObject { ["name"] = "sentinel_search", ["arguments"] = new JsonObject { ["query"] = "launch" } }), Tools))!;
        call["result"]!["isError"]!.GetValue<bool>().Should().BeFalse();
        call["result"]!["content"]![0]!["text"]!.ToString().Should().Contain("Launch plan");

        var missing = (await SentinelMcpProtocol.HandleAsync(Request("tools/call", new JsonObject { ["name"] = "sentinel_search", ["arguments"] = new JsonObject() }), Tools))!;
        missing["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        (await SentinelMcpProtocol.HandleAsync(Request("tools/call", new JsonObject { ["name"] = "delete_everything" }), Tools))!["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
        (await SentinelMcpProtocol.HandleAsync(Request("resources/list"), Tools))!["error"]!["code"]!.GetValue<int>().Should().Be(-32601);
        (await SentinelMcpProtocol.HandleAsync(new JsonObject { ["method"] = "ping" }, Tools))!["error"]!["code"]!.GetValue<int>().Should().Be(-32600);
    }
}
