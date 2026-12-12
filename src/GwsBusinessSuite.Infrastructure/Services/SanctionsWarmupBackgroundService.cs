using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Loads the sanctions lists soon after start and again every 12 hours (12-12-26). Before this the
// first person to need them (a people search, the aircraft check, Overwatch's sanctions layer)
// waited for eight downloads, and a slow list made Overwatch's layer look empty.
public sealed class SanctionsWarmupBackgroundService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<SanctionsWarmupBackgroundService> logger) : BackgroundService
{
    internal static readonly TimeSpan Every = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Sanctions:Warmup", true)) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(configuration.GetValue("Sanctions:WarmupDelaySeconds", 120)), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    if (scope.ServiceProvider.GetRequiredService<ISanctionsService>() is SanctionsService sanctions)
                    {
                        var entries = await sanctions.RefreshAsync(stoppingToken);
                        logger.LogInformation("Sanctions lists loaded: {Entries} entries", entries);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The sanctions lists didn't refresh; the last copy stays in use");
                }
                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
