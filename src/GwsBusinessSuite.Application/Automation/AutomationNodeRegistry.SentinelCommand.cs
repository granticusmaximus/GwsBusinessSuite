using System.Text.Json;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.Application.Automation;

public sealed partial class AutomationNodeRegistry
{
    private async Task<AutomationNodeRunResult> ExecuteSentinelCommandAsync(
        AutomationNodeSnapshot node, string? owner, CancellationToken ct)
    {
        var model = ollama ?? throw new InvalidOperationException("SentinelGPT is unavailable.");
        var factory = dbContextFactory ?? throw new InvalidOperationException("Workflow owners are unavailable.");
        if (string.IsNullOrWhiteSpace(owner)) throw new InvalidOperationException("The workflow needs an owner.");
        var command = ParseObject(node.ParametersJson, node.Name)["command"]?.GetValue<string>()?.Trim();
        if (command is null || command.Length > 8000 || !SentinelCommands.TryParse(command, out var name, out var topic)
            || name != "news" || string.IsNullOrWhiteSpace(topic))
            throw new InvalidOperationException("Enter /news followed by a public topic.");

        await using var db = await factory.CreateDbContextAsync(ct);
        var user = await db.AppUsers.AsNoTracking().OrderBy(item => item.Id)
            .FirstOrDefaultAsync(item => item.Username == owner && item.IsActive, ct);
        if (user is null || user.Role != AppRoles.Admin)
            throw new InvalidOperationException("This workflow needs an active admin owner.");

        var services = serviceProvider ?? throw new InvalidOperationException("SentinelGPT services are unavailable.");
        string modelName;
        var think = false;
        if (services.GetService<GwsBusinessSuite.Application.Abstractions.ISentinelModelChooser>() is { } chooser)
        {
            var choice = await chooser.ChooseAsync(command, needsTools: true, ct);
            (modelName, think) = (choice.Model, choice.Think);
        }
        else
        {
            var settings = await services.GetRequiredService<ISiteSettingsService>().GetSettingsAsync(ct);
            modelName = string.IsNullOrWhiteSpace(settings.OllamaModelOverride) ? SentinelGptDefaults.Model : settings.OllamaModelOverride;
        }
        var runner = services.GetRequiredService<SentinelAgentRunner>();
        using var thinking = GwsBusinessSuite.Application.Abstractions.OllamaThinking.When(think);
        var result = await runner.RunAsync(new SentinelAgentRequest(Guid.NewGuid(),
            new SentinelAgentUser(user.Username, [user.Role]), command, null, model, modelName, ReadOnly: true),
            _ => Task.CompletedTask, ct);
        return SingleOutput("main", JsonSerializer.SerializeToElement(new { answer = result.Answer, model = result.Model }));
    }
}
