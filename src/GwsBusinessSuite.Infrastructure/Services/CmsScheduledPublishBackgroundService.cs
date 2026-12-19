using GwsBusinessSuite.Application.Articles;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Scheduled publishing sweep: fires deferred automation/alert triggers for both scheduled CMS
// pages and scheduled blog articles once their PublishedAt instant arrives.
public sealed class CmsScheduledPublishBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOperationalAlertService alerts,
    ILogger<CmsScheduledPublishBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var cmsBuilderService = scope.ServiceProvider.GetRequiredService<ICmsBuilderService>();
                var pageCount = await cmsBuilderService.RunScheduledPublishSweepAsync(stoppingToken);
                if (pageCount > 0) logger.LogInformation("Fired the publish automation trigger for {Count} scheduled CMS page(s).", pageCount);

                var articleWorkbench = scope.ServiceProvider.GetService<IArticleWorkbenchService>();
                if (articleWorkbench is not null)
                {
                    var articleCount = await articleWorkbench.RunScheduledArticlePublishSweepAsync(stoppingToken);
                    if (articleCount > 0) logger.LogInformation("Published and triggered alerts for {Count} scheduled article(s).", articleCount);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "CMS scheduled-publish sweep failed.");
                await alerts.NotifyFailureAsync("cms-scheduled-publish-sweep", "The CMS scheduled-publish automation sweep failed.", ex, stoppingToken);
            }
        }
    }
}
