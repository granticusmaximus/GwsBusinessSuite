using GwsBusinessSuite.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.Application.SentinelAgent;

// The replay set (12-12-26, operator plan 1.4): each everyday request through the same prompt, routing
// and tool list a real turn gets, against one model on one machine. Only the model's choice of tools is
// graded: nothing it calls is run. use_tools and discover_capabilities are answered (they only widen the
// list) and the model is asked again, up to SentinelReplaySet.MaxRounds.
public sealed partial class SentinelAgentRunner
{
    public async Task<SentinelReplayRun> ReplayAsync(SentinelAgentUser user, IOllamaService ollama, string model, string machine,
        string? playbook, CancellationToken cancellationToken)
    {
        await using var scope = ScopeFor(user);
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<IAppDbContext>();
        var tools = ToolsFor(services, user);
        var areas = AreasFor(services, user);
        var router = services.GetService<SentinelAreaRouter>();
        var embeddings = services.GetService<IOllamaService>();
        SentinelAgentRisk? Risk(string name) => tools.TryGetValue(name, out var tool) ? tool.Risk : null;

        var results = new List<SentinelReplayResult>();
        foreach (var test in SentinelReplaySet.For(tools.Keys.ToHashSet(StringComparer.Ordinal)))
        {
            // A fresh conversation: no chat history or working set leaks between cases.
            var request = new SentinelAgentRequest(Guid.NewGuid(), user, test.Request, null, ollama, model, Playbook: playbook);
            var messages = new List<OllamaChatMessage>
            {
                new("system", await SystemPromptAsync(db, request, cancellationToken)),
                new("user", test.Request)
            };
            var offered = await OfferedAreasAsync(db, request, areas, [], cancellationToken);
            if (router is not null && embeddings is not null)
            {
                try { offered.UnionWith(await router.AreasForAsync(test.Request, areas.Select(area => area.Area).ToList(), embeddings, cancellationToken)); }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException) { }
            }

            var called = new List<string>();
            for (var round = 0; round < SentinelReplaySet.MaxRounds; round++)
            {
                var reply = await ollama.ChatAsync(model, messages, Definitions(tools, areas, offered), cancellationToken);
                if (reply.ToolCalls.Count == 0) break;
                var real = reply.ToolCalls.Where(call => call.Name is not UseToolsName and not DiscoverCapabilitiesToolName).ToList();
                called.AddRange(real.Select(call => call.Name));
                if (real.Count > 0) break;
                messages.Add(new OllamaChatMessage("assistant", reply.Content, ToolCalls: reply.ToolCalls));
                foreach (var call in reply.ToolCalls)
                    messages.Add(new OllamaChatMessage("tool",
                        call.Name == UseToolsName ? UseTools(call, areas, offered) : DiscoverCapabilities(areas), Name: call.Name));
            }
            results.Add(SentinelReplaySet.Grade(test, called, Risk));
        }
        return new SentinelReplayRun(model, machine, results);
    }
}
