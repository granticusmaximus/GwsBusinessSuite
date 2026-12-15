using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Rewire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Project Rewire reminders on the phone (15-12-26). Reminders are derived, not stored: the bell
// works them out when it's read, so nothing ever told Web Push one was due. Every few minutes this
// asks RewireService for each person who has opened Rewire, and raises Due for a reminder that
// came due in the last FreshFor; WebPushDispatcher pushes it once (the reminder's id is fixed per
// person, kind and local day). A reminder older than that isn't pushed, so a restart doesn't send
// the day's reminders again; it's still in the bell.
public sealed class RewireReminderSweep(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<RewireReminderSweep> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(15);

    public event Action<string, InboxItem>? Due;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every, time);
        do
        {
            try { await SweepAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Project Rewire: the reminder sweep failed; it runs again in {Minutes} minutes.", Every.TotalMinutes);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // One pass: returns how many reminders were raised.
    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var rewire = scope.ServiceProvider.GetRequiredService<RewireService>();
        var active = (await db.AppUsers.AsNoTracking().Where(u => u.IsActive).Select(u => u.Username).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var people = (await db.RewireSettings.AsNoTracking().Select(s => s.Username).ToListAsync(ct))
            .Where(active.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var now = time.GetUtcNow();
        var raised = 0;
        foreach (var person in people)
        {
            foreach (var reminder in Fresh(await rewire.DueRemindersAsync(person, ct), now))
            {
                Due?.Invoke(person, new InboxItem("rewire", reminder.Id, reminder.Title, reminder.Message, false, reminder.DueAt, reminder.Link));
                raised++;
            }
        }
        return raised;
    }

    internal static IReadOnlyList<RewireReminder> Fresh(IEnumerable<RewireReminder> due, DateTimeOffset now) =>
        due.Where(r => r.DueAt <= now && now - r.DueAt < FreshFor).ToList();
}
