using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Automation;
using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.Tests;

// F-343 connection allow-list (03-12-26): with Automation:ConnectorAllowlist set, a connector node
// it doesn't name is refused before it runs; unset allows them all.
public sealed class AutomationConnectorAllowlistTests
{
    [Fact]
    public void Allows_ShouldAcceptListedKeys_OrEverythingWhenEmpty()
    {
        AutomationConnectorAllowlist.Parse(null).Allows("slack.sendMessage").Should().BeTrue();
        var list = AutomationConnectorAllowlist.Parse(" gmail.sendEmail , ");
        list.Allows("GMAIL.sendEmail").Should().BeTrue();
        list.Allows("slack.sendMessage").Should().BeFalse();
    }

    [Fact]
    public async Task ARefusedConnector_ShouldNotRun()
    {
        var services = new ServiceCollection().AddSingleton(AutomationConnectorAllowlist.Parse("gmail.sendEmail")).BuildServiceProvider();
        var registry = new AutomationNodeRegistry(new NoHttp(), serviceProvider: services);
        var node = new AutomationNodeSnapshot(Guid.NewGuid(), "Tell the team", "slack.sendMessage", 1, "{}", null, false, false, false, 1, 0, 30000);

        await registry.Invoking(r => r.ExecuteAsync(node, JsonDocument.Parse("{}").RootElement, credentialJson: null))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*doesn't allow*");
    }

    private sealed class NoHttp : IAutomationHttpClient
    {
        public Task<AutomationHttpResponse> SendAsync(AutomationHttpRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No HTTP in this test.");
    }
}
