using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Boards;
using GwsBusinessSuite.Application.Community;
using GwsBusinessSuite.Application.DockerHealth;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Every source of the bell in one place (one alert engine, 11-12-26, intelligence unit 18): the bell
// loads from here, and so does the alert digest email, so both hold the same things. Its own scope
// per call: the bell is a layout island that shares the page's DbContext, and the digest runs in
// the background. A source that fails is left out, not the whole inbox.
public sealed class NotificationInboxCollector(
    IServiceScopeFactory scopes,
    WorldNewsService worldNews,
    SentinelAgentTurns agentTurns,
    SentinelRoutineRunner routines,
    ILogger<NotificationInboxCollector> logger)
{
    public async Task<List<InboxItem>> CollectAsync(string username, bool isAdmin, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username)) return [];
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var items = new List<InboxItem>();

        async Task Add(string kind, Func<Task<IEnumerable<InboxItem>>> load)
        {
            try { items.AddRange(await load()); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Couldn't load {Kind} notifications.", kind);
            }
        }

        if (isAdmin)
        {
            await Add("docker", async () => (await services.GetRequiredService<IDockerHealthService>().ListAlertsAsync(unreadOnly: false, ct)).Select(NotificationInboxItems.From));
            await Add("social", async () => (await services.GetRequiredService<ISocialPublishingService>().ListAlertsAsync(unreadOnly: false, ct)).Select(NotificationInboxItems.From));
            await Add("intel", async () => (await services.GetRequiredService<IIntelWatchService>().AlertsAsync(username, unreadOnly: true, limit: 50, cancellationToken: ct)).Select(NotificationInboxItems.From));
            await Add("exposure", async () => (await services.GetRequiredService<IThreatMonitorService>().ListFindingsAsync(cancellationToken: ct))
                .Where(f => f.AcknowledgedAt is null && ThreatAlertNotifier.Alerts(f.Severity)).Select(NotificationInboxItems.From));
            await Add("case", async () => (await services.GetRequiredService<ICaseIndicatorWatch>().RecentHitsAsync(username, cancellationToken: ct)).Select(NotificationInboxItems.From));
        }

        // Community messages: one entry per conversation with unread messages (opening it marks it read).
        await Add("chat", async () => (await services.GetRequiredService<IChatService>().ListThreadsForUserAsync(username, ct))
            .Where(t => t.UnreadCount > 0)
            .Select(t => new InboxItem("chat", t.ThreadId, t.Title, $"{t.UnreadCount} unread · {t.LastMessagePreview}", false,
                t.LastMessageAt ?? DateTimeOffset.UtcNow, $"/admin/community/messages/{t.ThreadId}")));
        await Add("overwatch", async () => (await services.GetRequiredService<OverwatchAreaService>().ListAlertsAsync(username, ct: ct)).Select(NotificationInboxItems.From));
        await Add("identity", async () => (await services.GetRequiredService<IIdentityExposureService>().ListUnreadHitsAsync(username, ct)).Select(NotificationInboxItems.From));
        await Add("world-news", () => Task.FromResult(worldNews.Store.Alerts(username).Select(NotificationInboxItems.From)));
        await Add("board", async () => (await services.GetRequiredService<IBoardNotificationService>().ListAsync(username, ct)).Select(NotificationInboxItems.From));
        await Add("access", async () => (await services.GetRequiredService<ISentinelAccessRequestService>().ListForManagerAsync(username, ct)).Select(NotificationInboxItems.From));
        await Add("sentinelgpt", () => Task.FromResult(agentTurns.FinishedUnwatched(username).Select(NotificationInboxItems.From)));
        await Add("routines", async () => await routines.RecentRunsAsync(username, ct));
        return items;
    }
}
