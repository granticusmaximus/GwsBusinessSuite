using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace GwsBusinessSuite.Tests;

// Every agent turn resolves every toolset (SentinelAgentRunner.ToolsFor), so one that can't be
// built from the app's real registrations, or two tools with one name, would break every turn.
public sealed class SentinelAgentToolboxTests(ITestOutputHelper output)
{
    [Fact]
    public void EveryToolset_ShouldResolveFromTheAppsContainer_WithUniqueToolNames()
    {
        var folder = Path.Combine(Path.GetTempPath(), "gws-agent-toolbox", Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Data Source=:memory:",
                // Read by the research tools' World News, which opens its own store.
                ["WorldNews:DatabasePath"] = Path.Combine(folder, "worldnews.db")
            })
            .Build();
        var services = new ServiceCollection();
        // What the web host provides, then the app's own registrations.
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddInfrastructure(configuration);
        // Program.cs registers these two (the accessor is the Web project's).
        services.AddScoped<ActingUser>();
        services.AddScoped(_ => FixedCurrentUserAccessor.Unknown);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var tools = scope.ServiceProvider.GetServices<ISentinelAgentToolset>().SelectMany(toolset => toolset.Tools).ToList();

        tools.Select(tool => tool.Name).Should().OnlyHaveUniqueItems()
            .And.Contain(["create_todo_list", "add_card", "create_site_page_draft", "find_contacts", "create_automation",
                "update_ticket", "log_time", "create_blog_post_draft", "find_media", "send_email", "change_setting", "overwatch_briefing",
                "create_sentinel_database", "create_sentinel_database_row", "create_invoice_draft", "list_form_submissions", "create_booking_type",
                "read_link", "search_channel", "list_channels"]);
        tools.Where(tool => tool.Risk == SentinelAgentRisk.Change).Should().OnlyContain(tool => tool.Capability.Operation != SentinelAgentOperation.Read);
        tools.Single(tool => tool.Name == "send_invoice").Capability.Operation.Should().Be(SentinelAgentOperation.Communicate);
        var triage = tools.Single(tool => tool.Name == "set_log_issue_status");
        triage.Risk.Should().Be(SentinelAgentRisk.Confirm);
        new SentinelAgentUser("grantwatson", ["Admin"]).MayUse(triage).Should().BeTrue();
        new SentinelAgentUser("another-admin", ["Admin"]).MayUse(triage).Should().BeFalse();
        new SentinelAgentUser("grantwatson", ["Author"]).MayUse(triage).Should().BeFalse();
        var corrections = tools.Where(tool => tool.Name is "merge_world_news_stories" or "split_world_news_reports" or "move_world_news_reports").ToList();
        corrections.Should().HaveCount(3).And.OnlyContain(tool => tool.Risk == SentinelAgentRisk.Confirm);
        var owner = new SentinelAgentUser("grantwatson", ["Admin"]);
        var otherAdmin = new SentinelAgentUser("another-admin", ["Admin"]);
        corrections.Should().OnlyContain(tool => owner.MayUse(tool) && !otherAdmin.MayUse(tool));
        var reasoning = tools.Where(tool => tool.Name is "linked_contact_records" or "calculate_from_values").ToList();
        reasoning.Should().HaveCount(2).And.OnlyContain(tool =>
            tool.Risk == SentinelAgentRisk.Read && owner.MayUse(tool) && !otherAdmin.MayUse(tool));
        var definitionCharacters = tools.Sum(tool => tool.Name.Length + tool.Description.Length + tool.ParametersJson.Length);
        output.WriteLine($"{tools.Count} tools, {definitionCharacters} characters of definitions.");
        scope.Dispose();
        provider.Dispose();
        Directory.Delete(folder, recursive: true);
    }
}
