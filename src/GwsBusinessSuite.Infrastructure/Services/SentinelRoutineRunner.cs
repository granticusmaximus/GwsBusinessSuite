using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Runs SentinelGPT routines (29-11-26, plan Unit 4): each one when it's due, as its owner and
// read-only, on the server's model (the Mac first, the AI droplet as backup). The answer replaces the
// routine's own private Sentinel page, made and owned by that person, so nobody else sees it. The
// bell and Web Push say it's there (Ran).
public sealed partial class SentinelRoutineRunner(IServiceScopeFactory scopes, TimeProvider time, ILogger<SentinelRoutineRunner> logger) : BackgroundService
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);
    // How long one run may take: enough for a slow backup, not enough to hold up the next routine all day.
    public static readonly TimeSpan RunFor = TimeSpan.FromMinutes(10);
    // How long a run stays in the bell.
    public static readonly TimeSpan ShowFor = TimeSpan.FromHours(24);
    public const string PageKeyPrefix = "sentinelgpt-routine-";
    public const string Unavailable = "SentinelGPT's model isn't available right now. It tries again for up to 3 hours after the routine's time.";

    // One routine at a time, scheduled or Run now, so two runs never write the same page at once.
    private readonly SemaphoreSlim _one = new(1, 1);

    // The model a run uses, when the caller brings its own (the tests); otherwise the server's.
    public sealed record AgentModel(IOllamaService Ollama, string Name, bool Think = false);

    // Raised with the owner's username and the bell's entry after every run, failed or not.
    public event Action<string, InboxItem>? Ran;

    public static string PageLink(Guid pageId) => $"/admin/sentinel?page={pageId}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckEvery, time);
        do
        {
            try
            {
                await RunDueAsync(time.GetLocalNow(), null, stoppingToken);
                await CheckQuestionsAsync(null, stoppingToken);
                await CheckTriggersAsync(null, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "SentinelGPT routines: the check for due routines failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Runs every routine due at nowLocal; the number that ran.
    public async Task<int> RunDueAsync(DateTimeOffset nowLocal, AgentModel? model, CancellationToken ct)
    {
        List<SentinelRoutine> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            // DateTimeOffset can't be compared in SQLite: the schedule is checked here.
            var enabled = await db.SentinelRoutines.AsNoTracking().Where(r => r.IsEnabled).OrderBy(r => r.Id).ToListAsync(ct);
            due = enabled.Where(r => SentinelRoutineSchedule.Due(r.Days, r.MinuteOfDay, r.LastRunAt, nowLocal)).ToList();
        }
        var ran = 0;
        foreach (var routine in due)
        {
            if (await RunAsync(routine.Id, routine.OwnerUsername, nowLocal, model, ct) is null) ran++;
        }
        return ran;
    }

    // Run now, from the Commands page. Null when it ran (the page and the bell have the answer);
    // otherwise why it didn't.
    public Task<string?> RunNowAsync(string username, Guid id, CancellationToken ct = default) =>
        RunAsync(id, SentinelCommandLibrary.Owner(username), null, null, ct);

    // dueAt is the scheduled check's time (checked again once this run has the lock); null for Run now.
    private async Task<string?> RunAsync(Guid id, string owner, DateTimeOffset? dueAt, AgentModel? model, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<IAppDbContext>();
            var routine = await db.SentinelRoutines.FirstOrDefaultAsync(r => r.Id == id && r.OwnerUsername == owner, ct);
            if (routine is null) return "That routine isn't there any more.";
            if (dueAt is { } now && !(routine.IsEnabled && SentinelRoutineSchedule.Due(routine.Days, routine.MinuteOfDay, routine.LastRunAt, now)))
                return "Not due.";

            var user = await db.AppUsers.AsNoTracking().OrderBy(u => u.Id)
                .FirstOrDefaultAsync(u => u.Username.ToLower() == owner && u.IsActive, ct);
            if (user is null)
            {
                await FinishAsync(db, routine, owner, "Its owner's account isn't active, so it didn't run.", failed: true, pageId: null, ct);
                return routine.LastOutcome;
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(RunFor);
            try
            {
                var (ollama, modelName, think) = model ?? await ServerModelAsync(services, routine.Command, ct);
                using var thinking = OllamaThinking.When(think);
                var turn = await services.GetRequiredService<SentinelAgentRunner>().RunAsync(
                    new SentinelAgentRequest(Guid.NewGuid(), new SentinelAgentUser(user.Username, [user.Role]), routine.Command, null,
                        ollama, modelName, ReadsOnly: true),
                    _ => Task.CompletedTask, limit.Token);
                var markdown = $"_{SentinelRoutineSchedule.Describe(routine.Days, routine.MinuteOfDay)} · run {time.GetLocalNow():dd-MM-yy HH:mm}_\n\n{turn.Answer}";
                var pageId = await SentinelPersonalPages.WriteAsync(db, services.GetRequiredService<IWikiService>(),
                    PageKeyPrefix + routine.Id.ToString("N"), user.Username, "Routine: " + routine.Command, "🕖", markdown, ct);
                await FinishAsync(db, routine, user.Username, turn.Answer, failed: false, pageId, ct);
                return null;
            }
            catch (ServerAiUnavailableException ex)
            {
                // Waits: the next minute's check tries again while the routine is still due.
                logger.LogDebug(ex, "SentinelGPT routine {Routine} waits for a model", routine.Id);
                return Unavailable;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await FinishAsync(db, routine, user.Username, $"It took longer than {RunFor.TotalMinutes:0} minutes, so it was stopped.", failed: true, pageId: null, ct);
                return routine.LastOutcome;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Recorded, so a broken routine fails once per run rather than every minute for hours.
                logger.LogWarning(ex, "SentinelGPT routine {Routine} failed", routine.Id);
                await FinishAsync(db, routine, user.Username, "It couldn't finish: " + ex.Message, failed: true, pageId: null, ct);
                return routine.LastOutcome;
            }
        }
        finally
        {
            _one.Release();
        }
    }

    // The model set in Settings, else Auto's pick for the command (30-11-26), else the default.
    private static async Task<AgentModel> ServerModelAsync(IServiceProvider services, string command, CancellationToken ct)
    {
        if (services.GetService<ISentinelModelChooser>() is { } chooser)
        {
            var choice = await chooser.ChooseAsync(command, needsTools: true, ct);
            return new AgentModel(services.GetRequiredService<IOllamaService>(), choice.Model, choice.Think);
        }
        var settings = await services.GetRequiredService<ISiteSettingsService>().GetSettingsAsync(ct);
        return new AgentModel(services.GetRequiredService<IOllamaService>(),
            string.IsNullOrWhiteSpace(settings.OllamaModelOverride) ? SentinelGptDefaults.Model : settings.OllamaModelOverride);
    }

    private async Task FinishAsync(IAppDbContext db, SentinelRoutine routine, string username, string outcome, bool failed, Guid? pageId, CancellationToken ct)
    {
        routine.LastRunAt = time.GetUtcNow();
        routine.LastRunId = Guid.NewGuid();
        routine.LastOutcome = Shorten(outcome);
        routine.LastFailed = failed;
        if (pageId is not null) routine.PageId = pageId;
        await db.SaveChangesAsync(ct);
        try
        {
            Ran?.Invoke(username, Notice(routine));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            logger.LogWarning(ex, "Couldn't tell the bell a SentinelGPT routine ran");
        }
    }

    // ---- Standing questions, "tell me when..." (30-11-26, plan unit 11) ----

    // Checks every active question not checked in the last SentinelStandingQuestions.CheckEvery; the number that fired.
    public async Task<int> CheckQuestionsAsync(AgentModel? model, CancellationToken ct)
    {
        List<SentinelStandingQuestion> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var now = time.GetUtcNow();
            var active = await scope.ServiceProvider.GetRequiredService<IAppDbContext>().SentinelStandingQuestions.AsNoTracking()
                .Where(question => question.IsActive).OrderBy(question => question.Id).ToListAsync(ct);
            due = active.Where(question => SentinelStandingQuestions.Due(question, now)).ToList();
        }
        var fired = 0;
        foreach (var question in due)
        {
            if (await CheckQuestionAsync(question.Id, question.OwnerUsername, model, ct)) fired++;
        }
        return fired;
    }

    // Check now, from the Commands page. True when it fired.
    public Task<bool> CheckQuestionNowAsync(string username, Guid id, CancellationToken ct = default) =>
        CheckQuestionAsync(id, SentinelCommandLibrary.Owner(username), null, ct);

    private async Task<bool> CheckQuestionAsync(Guid id, string owner, AgentModel? model, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<IAppDbContext>();
            var question = await db.SentinelStandingQuestions.FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == owner, ct);
            if (question is null) return false;
            var user = await db.AppUsers.AsNoTracking().OrderBy(u => u.Id)
                .FirstOrDefaultAsync(u => u.Username.ToLower() == owner && u.IsActive, ct);
            if (user is null)
            {
                question.IsActive = false;
                question.LastWhy = "Its owner's account isn't active, so it stopped.";
                question.LastCheckedAt = time.GetUtcNow();
                await db.SaveChangesAsync(ct);
                return false;
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(RunFor);
            string answer;
            try
            {
                var prompt = SentinelStandingQuestions.Prompt(question.Question);
                var (ollama, modelName, think) = model ?? await ServerModelAsync(services, prompt, ct);
                using var thinking = OllamaThinking.When(think);
                answer = (await services.GetRequiredService<SentinelAgentRunner>().RunAsync(
                    new SentinelAgentRequest(Guid.NewGuid(), new SentinelAgentUser(user.Username, [user.Role]), prompt, null, ollama, modelName,
                        ReadsOnly: true),
                    _ => Task.CompletedTask, limit.Token)).Answer;
            }
            catch (ServerAiUnavailableException)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Standing question {Question} couldn't be checked", question.Id);
                question.LastCheckedAt = time.GetUtcNow();
                question.LastWhy = "Couldn't check just now; it tries again shortly.";
                await db.SaveChangesAsync(ct);
                return false;
            }

            var (yes, why) = SentinelStandingQuestions.Read(answer);
            var wasYes = question.LastYes == true;
            question.LastCheckedAt = time.GetUtcNow();
            question.LastYes = yes;
            question.LastWhy = why.Length > 0 ? why : null;
            var fires = yes == true && !wasYes;
            if (fires)
            {
                question.FiredAt = question.LastCheckedAt;
                question.FiredId = Guid.NewGuid();
                if (!question.Repeat) question.IsActive = false;
            }
            await db.SaveChangesAsync(ct);
            if (fires)
            {
                try
                {
                    Ran?.Invoke(user.Username, QuestionNotice(question));
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    logger.LogWarning(ex, "Couldn't tell the bell a standing question fired");
                }
            }
            return fires;
        }
        finally
        {
            _one.Release();
        }
    }

    public static InboxItem QuestionNotice(SentinelStandingQuestion question) => new(
        "sentinelgpt", question.FiredId ?? question.Id, "It happened: " + question.Question,
        question.LastWhy ?? string.Empty, false, question.FiredAt ?? question.CreatedAt, SentinelStandingQuestions.Link);

    // This person's runs in the last day, newest first, for the bell. Its own scope, so the bell
    // (a layout island) never shares the page's DbContext.
    public async Task<IReadOnlyList<InboxItem>> RecentRunsAsync(string username, CancellationToken ct = default)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        await using var scope = scopes.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IAppDbContext>().SentinelRoutines.AsNoTracking()
            .Where(r => r.OwnerUsername == owner && r.LastRunId != null).OrderBy(r => r.Id).ToListAsync(ct);
        var since = time.GetUtcNow() - ShowFor;
        var fired = await scope.ServiceProvider.GetRequiredService<IAppDbContext>().SentinelStandingQuestions.AsNoTracking()
            .Where(question => question.OwnerUsername == owner && question.FiredId != null).OrderBy(question => question.Id).ToListAsync(ct);
        var triggered = await scope.ServiceProvider.GetRequiredService<IAppDbContext>().SentinelEventRules.AsNoTracking()
            .Where(rule => rule.OwnerUsername == owner && rule.LastRunId != null).OrderBy(rule => rule.Id).ToListAsync(ct);
        return rows.Where(r => r.LastRunAt >= since).Select(r => (At: r.LastRunAt!.Value, Item: Notice(r)))
            .Concat(fired.Where(q => q.FiredAt >= since).Select(q => (At: q.FiredAt!.Value, Item: QuestionNotice(q))))
            .Concat(triggered.Where(rule => rule.LastRunAt >= since).Select(rule => (At: rule.LastRunAt!.Value, Item: TriggerNotice(rule))))
            .Concat(await CommitmentNoticesAsync(owner, since, ct))
            .OrderByDescending(entry => entry.At.UtcTicks).Select(entry => entry.Item).ToList();
    }

    public static InboxItem Notice(SentinelRoutine routine) => new(
        "sentinelgpt", routine.LastRunId ?? routine.Id,
        (routine.LastFailed ? "Routine didn't finish: " : "Routine ran: ") + routine.Command,
        routine.LastOutcome ?? string.Empty, false, routine.LastRunAt ?? routine.CreatedAt,
        !routine.LastFailed && routine.PageId is { } page ? PageLink(page) : "/admin/sentinelgpt/commands");

    private static string Shorten(string text)
    {
        var flat = string.Join(' ', text.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= 300 ? flat : flat[..299] + "…";
    }

    public override void Dispose()
    {
        _one.Dispose();
        base.Dispose();
    }
}
