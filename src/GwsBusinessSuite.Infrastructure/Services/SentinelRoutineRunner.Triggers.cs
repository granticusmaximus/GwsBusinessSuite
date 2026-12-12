using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// "When this happens, do that" (12-12-26, SentinelGPT operator plan 1.1). Each minute, every active rule
// with new matching events since its last look runs once, read-only as its owner, on the events that
// came in together (cooldown permitting), at background priority. Same lock, model choice, private page
// and bell as routines.
public sealed partial class SentinelRoutineRunner
{
    // The number of rules that ran.
    public async Task<int> CheckTriggersAsync(AgentModel? model, CancellationToken ct)
    {
        List<SentinelEventRule> active;
        await using (var scope = scopes.CreateAsyncScope())
        {
            active = await scope.ServiceProvider.GetRequiredService<IAppDbContext>().SentinelEventRules.AsNoTracking()
                .Where(rule => rule.IsActive).OrderBy(rule => rule.Id).ToListAsync(ct);
        }
        var ran = 0;
        foreach (var rule in active)
        {
            if (await RunTriggerAsync(rule.Id, model, ct)) ran++;
        }
        return ran;
    }

    private async Task<bool> RunTriggerAsync(Guid id, AgentModel? model, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<IAppDbContext>();
            var rule = await db.SentinelEventRules.FirstOrDefaultAsync(row => row.Id == id && row.IsActive, ct);
            if (rule is null) return false;
            var now = time.GetUtcNow();
            if (!SentinelTriggers.CooledDown(rule, now)) return false;

            var owner = rule.OwnerUsername;
            var user = await db.AppUsers.AsNoTracking().OrderBy(u => u.Id).FirstOrDefaultAsync(u => u.Username.ToLower() == owner && u.IsActive, ct);
            if (user is null)
            {
                rule.IsActive = false;
                rule.LastOutcome = "Its owner's account isn't active, so it stopped.";
                rule.LastFailed = true;
                await db.SaveChangesAsync(ct);
                return false;
            }
            var isAdmin = string.Equals(user.Role, AppRoles.Admin, StringComparison.OrdinalIgnoreCase);

            var newer = await db.SentinelEvents.AsNoTracking()
                .Where(item => item.Kind == rule.EventKind && item.AtUnixMs > rule.LastEventAtUnixMs && (item.Audience == null || item.Audience == owner))
                .OrderBy(item => item.AtUnixMs).Take(500).ToListAsync(ct);
            if (newer.Count == 0) return false;
            var cursor = newer[^1].AtUnixMs;
            var oldest = (now - SentinelTriggers.CatchUpFor).ToUnixTimeMilliseconds();
            var matched = newer.Where(item => item.AtUnixMs >= oldest && SentinelTriggers.Visible(item, owner, isAdmin) && SentinelTriggers.Matches(rule, item)).ToList();
            if (matched.Count == 0)
            {
                // Nothing for this rule among them: move past them without a run.
                rule.LastEventAtUnixMs = cursor;
                await db.SaveChangesAsync(ct);
                return false;
            }

            var shown = matched.TakeLast(SentinelTriggers.EventsPerRun).ToList();
            var prompt = SentinelTriggers.Prompt(rule.Instruction, shown, matched.Count - shown.Count,
                unixMs => SentinelTriggers.FormatTime(unixMs, time.LocalTimeZone));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(RunFor);
            try
            {
                using var priority = services.GetService<OllamaWorkloadScheduler>()?.UseBackgroundPriority();
                var (ollama, modelName, think) = model ?? await ServerModelAsync(services, prompt, ct);
                using var thinking = OllamaThinking.When(think);
                var turn = await services.GetRequiredService<SentinelAgentRunner>().RunAsync(
                    new SentinelAgentRequest(Guid.NewGuid(), new SentinelAgentUser(user.Username, [user.Role]), prompt, null, ollama, modelName,
                        ReadsOnly: true),
                    _ => Task.CompletedTask, limit.Token);
                var label = SentinelTriggers.Kind(rule.EventKind)?.Label ?? rule.EventKind;
                var happened = string.Join('\n', shown.Select(item => $"- {SentinelTriggers.FormatTime(item.AtUnixMs, time.LocalTimeZone)} · {item.Title}"));
                var markdown = $"_When: {label.ToLowerInvariant()} · run {time.GetLocalNow():dd-MM-yy HH:mm}_\n\n{turn.Answer}\n\n**What happened**\n\n{happened}";
                var pageId = await SentinelPersonalPages.WriteAsync(db, services.GetRequiredService<IWikiService>(),
                    SentinelTriggers.PageKeyPrefix + rule.Id.ToString("N"), user.Username, "When: " + label, "⚡", markdown, ct);
                rule.LastEventAtUnixMs = cursor;
                await FinishTriggerAsync(db, rule, user.Username, turn.Answer, failed: false, pageId, ct);
                return true;
            }
            catch (ServerAiUnavailableException ex)
            {
                // Waits: its events stay unread and the next minute tries again, for up to CatchUpFor.
                logger.LogDebug(ex, "SentinelGPT rule {Rule} waits for a model", rule.Id);
                return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                rule.LastEventAtUnixMs = cursor;
                await FinishTriggerAsync(db, rule, user.Username, $"It took longer than {RunFor.TotalMinutes:0} minutes, so it was stopped.", failed: true, null, ct);
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "SentinelGPT rule {Rule} failed", rule.Id);
                rule.LastEventAtUnixMs = cursor;
                await FinishTriggerAsync(db, rule, user.Username, "It couldn't finish: " + ex.Message, failed: true, null, ct);
                return false;
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task FinishTriggerAsync(IAppDbContext db, SentinelEventRule rule, string username, string outcome, bool failed, Guid? pageId, CancellationToken ct)
    {
        rule.LastRunAt = time.GetUtcNow();
        rule.LastRunId = Guid.NewGuid();
        rule.LastOutcome = Shorten(outcome);
        rule.LastFailed = failed;
        rule.RunCount++;
        if (pageId is not null) rule.PageId = pageId;
        await db.SaveChangesAsync(ct);
        try
        {
            Ran?.Invoke(username, TriggerNotice(rule));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            logger.LogWarning(ex, "Couldn't tell the bell a SentinelGPT rule ran");
        }
    }

    public static InboxItem TriggerNotice(SentinelEventRule rule) => new(
        "sentinelgpt", rule.LastRunId ?? rule.Id,
        (rule.LastFailed ? "Didn't finish: " : "When ") + (SentinelTriggers.Kind(rule.EventKind)?.Label.ToLowerInvariant() ?? rule.EventKind),
        rule.LastOutcome ?? string.Empty, false, rule.LastRunAt ?? rule.CreatedAt,
        !rule.LastFailed && rule.PageId is { } page ? PageLink(page) : SentinelTriggers.Link);
}
