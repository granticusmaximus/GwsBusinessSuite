using System.Globalization;
using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed partial class SentinelOperatorService
{
    public const string MissionPagePrefix = "sentinelgpt-mission-";

    // ---- Phase 4: missions ----

    public async Task<SentinelMission> AddMissionAsync(SentinelAgentUser user, string goal, string measureKey, double target, bool atMost, CancellationToken ct)
    {
        var measure = SentinelMissions.Find(measureKey) ?? throw new InvalidOperationException("Pick one of the measures.");
        if (measure.AdminOnly && !user.IsAdmin) throw new InvalidOperationException("That measure is business data, for admins only.");
        if (string.IsNullOrWhiteSpace(goal)) throw new InvalidOperationException("Say what the goal is.");
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (await db.SentinelMissions.CountAsync(row => row.OwnerUsername == user.Username && row.IsActive, ct) >= SentinelMissions.MaxPerPerson)
            throw new InvalidOperationException($"You have {SentinelMissions.MaxPerPerson} missions already; stop one first.");
        var at = _time.GetUtcNow();
        var mission = new SentinelMission
        {
            OwnerUsername = user.Username, Goal = SentinelNightShift.Clip(goal.Trim(), 300), Measure = measure.Key, Target = target, AtMost = atMost,
            NextReviewAtUnixMs = at.ToUnixTimeMilliseconds(), CreatedAt = at, CreatedBy = user.Username
        };
        db.SentinelMissions.Add(mission);
        await db.SaveChangesAsync(ct);
        return mission;
    }

    public async Task<IReadOnlyList<(SentinelMission Mission, IReadOnlyList<SentinelMissionReading> Readings)>> MissionsAsync(SentinelAgentUser user, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var missions = await db.SentinelMissions.AsNoTracking().Where(row => row.OwnerUsername == user.Username).OrderBy(row => row.Id).ToListAsync(ct);
        var ids = missions.Select(mission => mission.Id).ToList();
        var readings = (await db.SentinelMissionReadings.AsNoTracking().Where(row => ids.Contains(row.MissionId)).OrderBy(row => row.Id).ToListAsync(ct))
            .GroupBy(row => row.MissionId).ToDictionary(group => group.Key, group => (IReadOnlyList<SentinelMissionReading>)group.OrderBy(row => row.AtUnixMs).ToList());
        return missions.OrderByDescending(mission => mission.IsActive).ThenBy(mission => mission.Goal, StringComparer.OrdinalIgnoreCase)
            .Select(mission => (mission, readings.GetValueOrDefault(mission.Id) ?? [])).ToList();
    }

    public async Task StopMissionAsync(SentinelAgentUser user, Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var mission = await db.SentinelMissions.FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == user.Username, ct)
            ?? throw new InvalidOperationException("That mission isn't there any more.");
        mission.IsActive = false;
        await db.SaveChangesAsync(ct);
    }

    // Each active mission due a review (or all, when asked): measure, plan, stage the steps as cards, report.
    public async Task<int> ReviewMissionsAsync(SentinelAgentUser user, bool force, CancellationToken ct, Guid? only = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetService<BusinessPictureService>() is not { } pictures) return 0;
        await using var db = await contexts.CreateDbContextAsync(ct);
        var now = _time.GetUtcNow();
        var due = await db.SentinelMissions.Where(row => row.OwnerUsername == user.Username && row.IsActive
            && (force || row.NextReviewAtUnixMs <= now.ToUnixTimeMilliseconds())).OrderBy(row => row.Id).ToListAsync(ct);
        if (only is { } one) due = due.Where(mission => mission.Id == one).ToList();
        if (due.Count == 0) return 0;
        var picture = await pictures.GetAsync(user.Username, ct);
        Planner? planner = null;
        var reviewed = 0;
        foreach (var mission in due)
        {
            if (SentinelMissions.Find(mission.Measure) is not { } measure || (measure.AdminOnly && !user.IsAdmin) || measure.Read(picture) is not { } value) continue;
            db.SentinelMissionReadings.Add(new SentinelMissionReading { MissionId = mission.Id, Value = value, AtUnixMs = now.ToUnixTimeMilliseconds(), CreatedAt = now, CreatedBy = user.Username });
            await db.SaveChangesAsync(ct);
            var readings = await db.SentinelMissionReadings.AsNoTracking().Where(row => row.MissionId == mission.Id).OrderBy(row => row.Id).ToListAsync(ct);
            var values = readings.OrderBy(row => row.AtUnixMs).Select(row => row.Value).ToList();
            var met = SentinelMissions.Met(mission, value);
            var report = new StringBuilder()
                .AppendLine($"# {mission.Goal}").AppendLine()
                .AppendLine($"**{measure.Label}:** {value.ToString("0.##", CultureInfo.InvariantCulture)} {measure.Unit} " +
                    $"(goal: {(mission.AtMost ? "at most" : "at least")} {mission.Target.ToString("0.##", CultureInfo.InvariantCulture)}). " +
                    $"{(met ? "On target." : "Not there yet.")} {SentinelMissions.Trend(values, mission.AtMost)}.").AppendLine();
            if (!met)
            {
                planner ??= await PlannerAsync(services, ct);
                var json = SentinelNightShift.Json(await AskAsync(services, planner, SentinelMissions.PlanSystem,
                    SentinelMissions.PlanUser(mission, measure, readings, picture), ct));
                var assessment = SentinelNightShift.Text(json, "assessment");
                mission.Plan = assessment;
                if (assessment is not null) report.AppendLine(assessment).AppendLine();
                if (json is { ValueKind: JsonValueKind.Object } plan && plan.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
                {
                    report.AppendLine("## This week's steps");
                    var deck = SentinelNightShift.Deck(_time.GetLocalNow());
                    foreach (var step in steps.EnumerateArray().Take(3))
                    {
                        if (SentinelNightShift.Text(step, "title") is not { } title) continue;
                        var detail = SentinelNightShift.Text(step, "detail") ?? string.Empty;
                        report.AppendLine($"- {title}: {detail}");
                        var key = $"mission:{mission.Id:N}:{deck}:{title}";
                        if (await db.SentinelDecisions.AnyAsync(row => row.OwnerUsername == user.Username && row.DedupeKey == key, ct)) continue;
                        // A step is a card to decide on; the person asks SentinelGPT to do it once approved.
                        db.SentinelDecisions.Add(Card(user, deck, SentinelDecisionKinds.MissionStep, $"{mission.Goal}: {title}", detail, null, null, null,
                            "/admin/sentinelgpt/operator", key) is var card ? WithMission(card, mission.Id) : null!);
                    }
                }
            }
            mission.LastValue = value;
            mission.LastMeasuredAtUnixMs = now.ToUnixTimeMilliseconds();
            mission.NextReviewAtUnixMs = now.Add(SentinelMissions.ReviewEvery).ToUnixTimeMilliseconds();
            try
            {
                mission.PageId = await SentinelPersonalPages.WriteAsync(db, services.GetRequiredService<IWikiService>(),
                    MissionPagePrefix + mission.Id.ToString("N"), user.Username, "Mission: " + mission.Goal, "🎯", report.ToString(), ct);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogInformation(ex, "Mission page for {User} not written", user.Username);
            }
            await db.SaveChangesAsync(ct);
            reviewed++;
            notifier.Publish(user.Username, new InboxItem("missions", mission.Id, $"Mission: {mission.Goal}",
                $"{measure.Label} {value.ToString("0.##", CultureInfo.InvariantCulture)} ({(met ? "on target" : SentinelMissions.Trend(values, mission.AtMost))})",
                false, now, mission.PageId is { } page ? SentinelRoutineRunner.PageLink(page) : "/admin/sentinelgpt/operator"));
        }
        return reviewed;
    }

    private static SentinelDecision WithMission(SentinelDecision card, Guid missionId)
    {
        card.MissionId = missionId;
        return card;
    }

    // ---- Phase 5: the nightly playbook rewrite ----

    // Null when there was nothing to do; otherwise what happened.
    public async Task<string?> RewritePlaybookAsync(SentinelAgentUser user, CancellationToken ct, bool force = false)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var lessons = await db.SentinelLessons.Where(row => row.OwnerUsername == user.Username && !row.Folded).OrderBy(row => row.Id).ToListAsync(ct);
        if (lessons.Count == 0 || (!force && lessons.Count < SentinelPlaybooks.LessonsForRewrite)) return null;
        lessons = lessons.OrderBy(row => row.AtUnixMs).TakeLast(SentinelPlaybooks.LessonsPerRewrite).ToList();
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var planner = await PlannerAsync(services, ct);
        var current = await SentinelPlaybooks.CurrentTextAsync(db, user.Username, ct);
        var candidate = SentinelPlaybooks.ParseRules(await AskAsync(services, planner, SentinelPlaybooks.RewriteSystem,
            SentinelPlaybooks.RewriteUser(current, lessons), ct));
        if (candidate is null) return "rewrite unusable";
        var at = _time.GetUtcNow();
        string outcome;
        if (replay is null)
        {
            await SentinelPlaybooks.SaveAsync(db, user.Username, candidate, current: true, null, $"from {lessons.Count} lessons (no replay set here)", at, ct);
            outcome = "adopted";
        }
        else
        {
            var before = await replay.TrialAsync(user, current ?? string.Empty, ct);
            var after = await replay.TrialAsync(user, candidate, ct);
            if (before is not { } old || after is not { } next) return "trial skipped (no model answered)";
            var adopt = SentinelPlaybooks.Adopts(next, old);
            await SentinelPlaybooks.SaveAsync(db, user.Username, candidate, adopt, next,
                $"from {lessons.Count} lessons; replay {next.Passed}/{next.Total} against {old.Passed}/{old.Total} before" + (adopt ? "" : ", so not adopted"), at, ct);
            outcome = adopt ? "adopted" : "kept the old one";
        }
        foreach (var lesson in lessons) lesson.Folded = true;
        await db.SaveChangesAsync(ct);
        return outcome;
    }

    // ---- Phase 6: the incident lead ----

    public async Task<IReadOnlyList<SentinelIncidents.Incident>> IncidentsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<ILogIssueService>() is not { } issues) return [];
        var list = await issues.ListAsync(new LogIssueQuery(Status: LogIssueStatuses.Open, Take: 200), ct);
        return SentinelIncidents.Find(list, release?.Name ?? "dev", _time.GetUtcNow());
    }

    // Every quarter hour: a new incident reaches admins' bells once, with the trace ready to copy.
    private async Task CheckIncidentsAsync(CancellationToken ct)
    {
        foreach (var incident in await IncidentsAsync(ct))
        {
            if (!_incidentsSeen.Add(SentinelIncidents.Key(incident))) continue;
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<ISentinelEventBus>() is { } bus)
                await bus.PublishAsync(new SentinelEventInput("incident", SentinelIncidents.Key(incident), null, "Incident: " + incident.Issue.Title,
                    incident.Why, $"/admin/logs?issue={incident.Issue.Id}"), ct);
            notifier.Publish(null, new InboxItem("incident", incident.Issue.Id, "Incident: " + SentinelNightShift.Clip(incident.Issue.Title, 120),
                incident.Why + ". Open it for the trace and Copy for Claude.", false, _time.GetUtcNow(), $"/admin/logs?issue={incident.Issue.Id}"));
        }
    }

    // The incident, with its latest trace, as the Copy for Claude bundle.
    public async Task<string?> IncidentBundleAsync(Guid issueId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetService<ILogIssueService>() is not { } issues || await issues.GetAsync(issueId, ct) is not { } detail) return null;
        var trace = detail.Occurrences.FirstOrDefault(occurrence => occurrence.TraceId is not null)?.TraceId;
        var lines = trace is null || services.GetService<ILogTraceReader>() is not { } reader ? [] : await reader.ReadTraceAsync(trace, 200, ct);
        return LogIssueBundle.ToMarkdown(detail, lines, release?.Name);
    }

    // ---- Phase 6: rehearsals ----

    // The job runs as the person on a copy of the database; nothing reaches the real one. The result lists
    // every row it would add, change or remove, and the exact calls to replay when they approve it.
    public async Task<SentinelRehearsal> RehearseAsync(SentinelAgentUser user, string job, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job)) throw new InvalidOperationException("Say what the job is.");
        var source = await DatabasePathAsync(ct);
        if (source is null || !File.Exists(source)) throw new InvalidOperationException("Rehearsals need the app's SQLite database file.");
        if (new FileInfo(source).Length > SentinelRehearsals.MaxDatabaseBytes) throw new InvalidOperationException("The database is too big to copy for a rehearsal.");
        var copy = Path.Combine(Path.GetTempPath(), $"gws-rehearsal-{Guid.NewGuid():N}.db");
        var at = _time.GetUtcNow();
        var rehearsal = new SentinelRehearsal { OwnerUsername = user.Username, ConversationId = Guid.NewGuid(), Summary = SentinelNightShift.Clip(job.Trim(), 500), AtUnixMs = at.ToUnixTimeMilliseconds(), CreatedAt = at, CreatedBy = user.Username };
        try
        {
            await CopyDatabaseAsync(source, copy, ct);
            var run = new SentinelRehearsalRun(copy);
            using (run.Begin())
            {
                await using var scope = scopes.CreateAsyncScope();
                var ollama = scope.ServiceProvider.GetRequiredService<IOllamaService>();
                var request = new SentinelAgentRequest(rehearsal.ConversationId, user, job.Trim(), null, ollama, SentinelGptDefaults.Model);
                var turn = await runner.RunAsync(request, _ => Task.CompletedTask, ct);
                // A job big enough to need a plan: the rehearsal presses Go itself, on the copy.
                if (turn.Actions.Any(action => action.Tool == SentinelAgentRunner.PlanToolName && action.Status == SentinelAgentActionStatuses.AwaitingConfirm))
                {
                    var plan = turn.Actions.Last(action => action.Tool == SentinelAgentRunner.PlanToolName);
                    await runner.ConfirmAsync(plan.Id, user, approve: true, ct);
                    await runner.RunAsync(request with { Message = SentinelAgentRunner.GoMessage }, _ => Task.CompletedTask, ct);
                }
            }
            rehearsal.StepsJson = JsonSerializer.Serialize(await StepsAsync(copy, rehearsal.ConversationId, user.Username, ct));
            rehearsal.ChangesJson = SentinelRehearsals.Serialize(run.Changes);
            if (run.Stopped.Count > 0)
                rehearsal.Problem = SentinelNightShift.Clip($"{run.Stopped.Count} write(s) to the real database were stopped during the rehearsal: " +
                    string.Join("; ", run.Stopped.Distinct().Take(5)), 1000);
            rehearsal.Status = "ready";
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or SqliteException or IOException or ServerAiUnavailableException && !ct.IsCancellationRequested)
        {
            rehearsal.Status = "failed";
            rehearsal.Problem = SentinelNightShift.Clip(ex.Message, 1000);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { copy, copy + "-wal", copy + "-shm" })
            {
                try { File.Delete(file); }
                catch (IOException) { }
            }
        }
        await using var db = await contexts.CreateDbContextAsync(ct);
        db.SentinelRehearsals.Add(rehearsal);
        await db.SaveChangesAsync(ct);
        return rehearsal;
    }

    // The rehearsal's exact calls, for real, in order; a later step that names something an earlier one
    // made gets the real id. Calls that wait for a Confirm are left for the person to ask for again.
    public async Task<string> ApplyRehearsalAsync(SentinelAgentUser user, Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var rehearsal = await db.SentinelRehearsals.FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == user.Username, ct)
            ?? throw new InvalidOperationException("That rehearsal isn't there any more.");
        if (rehearsal.Status != "ready") throw new InvalidOperationException($"That rehearsal is {rehearsal.Status}.");
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var done = new List<string>();
        var waiting = 0;
        foreach (var step in SentinelRehearsals.ReadSteps(rehearsal.StepsJson))
        {
            if (step.Status != SentinelAgentActionStatuses.Done) { waiting++; continue; }
            var run = await runner.RunApprovedAsync(user, ConversationFor(user.Username), step.Tool, SentinelRehearsals.Substitute(step.ArgumentsJson, ids), ct);
            if (step.ObjectId is { Length: > 0 } made && run.ObjectId is { Length: > 0 } real) ids[made] = real;
            done.Add(run.Action.Summary);
        }
        rehearsal.Status = "applied";
        await db.SaveChangesAsync(ct);
        return $"Done for real: {(done.Count == 0 ? "nothing" : string.Join("; ", done))}." +
            (waiting > 0 ? $" {waiting} step(s) need your Confirm: ask SentinelGPT for them in chat." : string.Empty);
    }

    public async Task DiscardRehearsalAsync(SentinelAgentUser user, Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (await db.SentinelRehearsals.FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == user.Username, ct) is { } rehearsal)
        {
            rehearsal.Status = "discarded";
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task<IReadOnlyList<SentinelRehearsal>> RehearsalsAsync(SentinelAgentUser user, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return (await db.SentinelRehearsals.AsNoTracking().Where(row => row.OwnerUsername == user.Username).OrderBy(row => row.Id).ToListAsync(ct))
            .OrderByDescending(row => row.AtUnixMs).Take(20).ToList();
    }

    private async Task<string?> DatabasePathAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return db is DbContext context && context.Database.GetConnectionString() is { } connection
            ? new SqliteConnectionStringBuilder(connection).DataSource is { Length: > 0 } path && path != ":memory:" ? Path.GetFullPath(path) : null
            : null;
    }

    // A consistent copy of the live database (VACUUM INTO works while others read and write).
    private async Task CopyDatabaseAsync(string source, string copy, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "VACUUM INTO $path";
        command.Parameters.AddWithValue("$path", copy);
        await command.ExecuteNonQueryAsync(ct);
    }

    // The rehearsal's calls as the copy recorded them.
    private static async Task<IReadOnlyList<SentinelRehearsalStep>> StepsAsync(string copy, Guid conversationId, string username, CancellationToken ct)
    {
        var steps = new List<SentinelRehearsalStep>();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Tool, ArgumentsJson, Summary, Status, ObjectId, CreatedAt FROM SentinelAgentActions WHERE lower(ConversationId) = $conversation AND CreatedBy = $user";
        command.Parameters.AddWithValue("$conversation", conversationId.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$user", username);
        var rows = new List<(SentinelRehearsalStep Step, string At)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var tool = reader.GetString(0);
            if (tool is SentinelAgentRunner.PlanToolName or SentinelAgentRunner.UndoToolName) continue;
            rows.Add((new SentinelRehearsalStep(tool, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)),
                reader.IsDBNull(5) ? string.Empty : reader.GetString(5)));
        }
        steps.AddRange(rows.OrderBy(row => row.At, StringComparer.Ordinal).Select(row => row.Step));
        return steps;
    }
}
