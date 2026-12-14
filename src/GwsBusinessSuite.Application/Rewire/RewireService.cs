using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Rewire;

// Project Rewire's records (14-12-26). Every method takes the signed-in person's username and only
// ever reads or writes that person's rows: an id from another person is treated as not found. Inputs
// are copied field by field onto the person's own row, so a posted Id or Username is never trusted.
public sealed class RewireService(IAppDbContext db, TimeProvider time)
{
    public const int MaxText = 4000;

    // ---- Settings and first visit -------------------------------------------------------------

    public async Task<RewireSettings> GetSettingsAsync(string username, CancellationToken ct = default)
    {
        var owner = Owner(username);
        var settings = await db.RewireSettings.FirstOrDefaultAsync(s => s.Username == owner, ct);
        if (settings is not null) return settings;
        settings = new RewireSettings { Username = owner, CreatedBy = owner };
        db.RewireSettings.Add(settings);
        await SeedAsync(owner, ct);
        await db.SaveChangesAsync(ct);
        return settings;
    }

    public async Task<RewireSettings> SaveSettingsAsync(string username, RewireSettings input, CancellationToken ct = default)
    {
        var settings = await GetSettingsAsync(username, ct);
        if (!RewireTime.IsKnownZone(input.TimeZoneId)) throw new ArgumentException("Choose a valid time zone.");
        foreach (var minute in new[] { input.MorningMinute, input.MiddayMinute, input.EveningMinute })
            if (minute is < 0 or >= 24 * 60) throw new ArgumentException("Reminder times must be within the day.");
        if (input.WeeklyReviewDay is < 0 or > 6) throw new ArgumentException("Choose a day for the weekly review.");
        settings.TimeZoneId = input.TimeZoneId;
        settings.MorningReminder = input.MorningReminder;
        settings.MorningMinute = input.MorningMinute;
        settings.MiddayReminder = input.MiddayReminder;
        settings.MiddayMinute = input.MiddayMinute;
        settings.EveningReminder = input.EveningReminder;
        settings.EveningMinute = input.EveningMinute;
        settings.ExerciseReminder = input.ExerciseReminder;
        settings.WeeklyReviewReminder = input.WeeklyReviewReminder;
        settings.WeeklyReviewDay = input.WeeklyReviewDay;
        settings.RemindOnWeekends = input.RemindOnWeekends;
        settings.AiEnabled = input.AiEnabled;
        settings.AiIncludeHistory = input.AiIncludeHistory;
        Touch(settings, settings.Username);
        await db.SaveChangesAsync(ct);
        return settings;
    }

    public async Task<DateOnly> TodayAsync(string username, CancellationToken ct = default) =>
        RewireTime.Today(time.GetUtcNow(), (await GetSettingsAsync(username, ct)).TimeZoneId);

    private async Task SeedAsync(string owner, CancellationToken ct)
    {
        if (!await db.RewireLoops.AnyAsync(l => l.Username == owner, ct))
        {
            var order = 0;
            foreach (var seed in RewireSeed.Loops)
                db.RewireLoops.Add(new RewireLoop
                {
                    Username = owner, CreatedBy = owner, SeedKey = seed.Key, Name = seed.Name, Description = seed.Description,
                    Triggers = string.Join("\n", seed.Triggers), Routine = seed.Routine, PerceivedReward = seed.Reward,
                    ReplacementBehavior = seed.Replacement, DefaultExercise = seed.Exercise, Reinforcement = seed.Reinforcement,
                    SortOrder = order++
                });
        }
        if (!await db.RewireExercises.AnyAsync(e => e.Username == owner, ct))
        {
            foreach (var seed in RewireSeed.Exercises)
                db.RewireExercises.Add(new RewireExercise
                {
                    Username = owner, CreatedBy = owner, SeedKey = seed.Key, Title = seed.Title, Description = seed.Objective,
                    Category = seed.Category, Instructions = seed.Instructions, EstimatedMinutes = seed.Minutes, Difficulty = seed.Difficulty,
                    Objective = seed.Objective, LoopTags = seed.LoopTags, CompletionCriteria = seed.CompletionCriteria,
                    ReflectionQuestions = seed.ReflectionQuestions
                });
        }
    }

    // ---- Loops --------------------------------------------------------------------------------

    public async Task<IReadOnlyList<RewireLoop>> ListLoopsAsync(string username, bool includeInactive = true, CancellationToken ct = default)
    {
        var owner = Owner(username);
        await GetSettingsAsync(owner, ct);
        var loops = await db.RewireLoops.AsNoTracking().Where(l => l.Username == owner).OrderBy(l => l.SortOrder).ThenBy(l => l.Id).ToListAsync(ct);
        return includeInactive ? loops : loops.Where(l => l.Status == RewireStatuses.Active).ToList();
    }

    public async Task<RewireLoop> SaveLoopAsync(string username, RewireLoop input, CancellationToken ct = default)
    {
        var owner = Owner(username);
        if (string.IsNullOrWhiteSpace(input.Name)) throw new ArgumentException("Give the loop a name.");
        if (input.Status is not (RewireStatuses.Active or RewireStatuses.Disabled or RewireStatuses.Archived)) throw new ArgumentException("Unknown status.");
        RewireLoop loop;
        if (input.Id != Guid.Empty && await db.RewireLoops.FirstOrDefaultAsync(l => l.Id == input.Id && l.Username == owner, ct) is { } existing)
        {
            loop = existing;
            Touch(loop, owner);
        }
        else
        {
            var next = await db.RewireLoops.Where(l => l.Username == owner).Select(l => (int?)l.SortOrder).MaxAsync(ct) ?? -1;
            loop = new RewireLoop { Username = owner, CreatedBy = owner, SortOrder = next + 1 };
            db.RewireLoops.Add(loop);
        }
        loop.Name = Clip(input.Name, 120);
        loop.Description = Clip(input.Description);
        loop.Triggers = Clip(input.Triggers);
        loop.Routine = Clip(input.Routine);
        loop.PerceivedReward = Clip(input.PerceivedReward);
        loop.ReplacementBehavior = Clip(input.ReplacementBehavior);
        loop.DefaultExercise = Clip(input.DefaultExercise);
        loop.Reinforcement = Clip(input.Reinforcement);
        loop.Status = input.Status;
        await db.SaveChangesAsync(ct);
        return loop;
    }

    // ---- Check-ins ----------------------------------------------------------------------------

    public async Task<RewireCheckIn?> GetCheckInAsync(string username, DateOnly date, string kind, CancellationToken ct = default)
    {
        var owner = Owner(username);
        return await db.RewireCheckIns.AsNoTracking().FirstOrDefaultAsync(c => c.Username == owner && c.LocalDate == date && c.Kind == kind, ct);
    }

    public async Task<IReadOnlyList<RewireCheckIn>> ListCheckInsAsync(string username, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var owner = Owner(username);
        return await db.RewireCheckIns.AsNoTracking().Where(c => c.Username == owner && c.LocalDate >= from && c.LocalDate <= to)
            .OrderByDescending(c => c.LocalDate).ThenBy(c => c.Kind).ToListAsync(ct);
    }

    // Creates or updates the person's check-in for that date and kind, then records a rule-based
    // recommendation. Works without any model.
    public async Task<RewireCheckIn> SaveCheckInAsync(string username, RewireCheckIn input, CancellationToken ct = default)
    {
        var owner = Owner(username);
        if (!RewireCheckInKinds.All.Contains(input.Kind)) throw new ArgumentException("Unknown check-in.");
        foreach (var rating in new[] { input.Energy, input.Clarity, input.Stress })
            if (rating is < 1 or > 10) throw new ArgumentException("Ratings run from 1 to 10.");
        var checkIn = await db.RewireCheckIns.FirstOrDefaultAsync(c => c.Username == owner && c.LocalDate == input.LocalDate && c.Kind == input.Kind, ct);
        if (checkIn is null)
        {
            checkIn = new RewireCheckIn { Username = owner, CreatedBy = owner, LocalDate = input.LocalDate, Kind = input.Kind };
            db.RewireCheckIns.Add(checkIn);
        }
        else Touch(checkIn, owner);
        checkIn.Energy = input.Energy;
        checkIn.Clarity = input.Clarity;
        checkIn.Stress = input.Stress;
        checkIn.Mood = ClipOrNull(input.Mood, 200);
        checkIn.PrimaryObjective = ClipOrNull(input.PrimaryObjective);
        checkIn.AnticipatedChallenges = ClipOrNull(input.AnticipatedChallenges);
        checkIn.AnticipatedLoops = ClipOrNull(input.AnticipatedLoops);
        checkIn.CurrentFocus = ClipOrNull(input.CurrentFocus);
        checkIn.Progress = ClipOrNull(input.Progress);
        checkIn.LoopRecognized = input.LoopRecognized;
        checkIn.InterruptionAttempted = input.InterruptionAttempted;
        checkIn.Obstacles = ClipOrNull(input.Obstacles);
        checkIn.WentWell = ClipOrNull(input.WentWell);
        checkIn.LoopsOccurred = ClipOrNull(input.LoopsOccurred);
        checkIn.ReplacementsAttempted = ClipOrNull(input.ReplacementsAttempted);
        checkIn.HelpfulInterventions = ClipOrNull(input.HelpfulInterventions);
        checkIn.DoDifferently = ClipOrNull(input.DoDifferently);
        checkIn.ExerciseCompleted = input.ExerciseCompleted;
        checkIn.Gratitude = ClipOrNull(input.Gratitude);
        checkIn.Notes = ClipOrNull(input.Notes);
        checkIn.Recommendation = input.Kind switch
        {
            RewireCheckInKinds.Morning => RewireRecommendations.Morning(checkIn, await ListLoopsAsync(owner, includeInactive: false, ct),
                await db.RewireAssignments.AsNoTracking().Where(a => a.Username == owner && a.ScheduledDate == input.LocalDate && a.Status != RewireAssignmentStatuses.Replaced)
                    .OrderBy(a => a.DayNumber).FirstOrDefaultAsync(ct)).AsText(),
            RewireCheckInKinds.Midday => RewireRecommendations.Midday(checkIn),
            _ => RewireRecommendations.Evening(checkIn)
        };
        await db.SaveChangesAsync(ct);
        return checkIn;
    }

    // ---- Journal (behavioural events and interventions) ---------------------------------------

    public async Task<IReadOnlyList<RewireEvent>> ListEventsAsync(string username, DateOnly? from = null, DateOnly? to = null, Guid? loopId = null, int limit = 200, CancellationToken ct = default)
    {
        var owner = Owner(username);
        var query = db.RewireEvents.AsNoTracking().Where(e => e.Username == owner);
        if (from is { } f) query = query.Where(e => e.LocalDate >= f);
        if (to is { } t) query = query.Where(e => e.LocalDate <= t);
        if (loopId is { } l) query = query.Where(e => e.LoopId == l);
        return await query.OrderByDescending(e => e.OccurredAtUnixSeconds).ThenBy(e => e.Id).Take(Math.Clamp(limit, 1, 2000)).ToListAsync(ct);
    }

    public async Task<RewireEvent?> GetEventAsync(string username, Guid id, CancellationToken ct = default)
    {
        var owner = Owner(username);
        return await db.RewireEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && e.Username == owner, ct);
    }

    public async Task<RewireEvent> SaveEventAsync(string username, RewireEvent input, CancellationToken ct = default)
    {
        var owner = Owner(username);
        if (string.IsNullOrWhiteSpace(input.Trigger)) throw new ArgumentException("Say what triggered it, even in a few words.");
        if (input.Intensity is < 1 or > 10) throw new ArgumentException("Intensity runs from 1 to 10.");
        if (input.Effectiveness is < 1 or > 5) throw new ArgumentException("Effectiveness runs from 1 to 5.");
        if (input.RecoveryMinutes is < 0 or > 7 * 24 * 60) throw new ArgumentException("Recovery time must be between 0 minutes and a week.");
        if (input.LoopId is { } loopId && !await db.RewireLoops.AnyAsync(l => l.Id == loopId && l.Username == owner, ct))
            throw new ArgumentException("That loop wasn't found.");
        var settings = await GetSettingsAsync(owner, ct);
        RewireEvent entry;
        if (input.Id != Guid.Empty && await db.RewireEvents.FirstOrDefaultAsync(e => e.Id == input.Id && e.Username == owner, ct) is { } existing)
        {
            entry = existing;
            Touch(entry, owner);
        }
        else
        {
            entry = new RewireEvent { Username = owner, CreatedBy = owner };
            db.RewireEvents.Add(entry);
        }
        var occurred = input.OccurredAt == default ? time.GetUtcNow() : input.OccurredAt;
        entry.OccurredAt = occurred;
        entry.OccurredAtUnixSeconds = occurred.ToUnixTimeSeconds();
        entry.LocalDate = RewireTime.Today(occurred, settings.TimeZoneId);
        entry.LoopId = input.LoopId;
        entry.Trigger = Clip(input.Trigger, 500);
        entry.Context = ClipOrNull(input.Context);
        entry.OriginalResponse = ClipOrNull(input.OriginalResponse);
        entry.PerceivedReward = ClipOrNull(input.PerceivedReward);
        entry.Emotion = ClipOrNull(input.Emotion, 200);
        entry.Intensity = input.Intensity;
        entry.Recognized = input.Recognized;
        entry.AnalysisNecessary = input.AnalysisNecessary;
        // Necessary analysis isn't a loop to interrupt, so it never counts as an attempt.
        entry.InterruptionAttempted = input.InterruptionAttempted && !input.AnalysisNecessary;
        entry.ReplacementBehavior = ClipOrNull(input.ReplacementBehavior);
        entry.NextAction = ClipOrNull(input.NextAction);
        entry.ReplacementPerformed = input.ReplacementPerformed && entry.InterruptionAttempted;
        entry.Effectiveness = input.Effectiveness;
        entry.RecoveryMinutes = input.RecoveryMinutes;
        entry.Outcome = ClipOrNull(input.Outcome);
        entry.Notes = ClipOrNull(input.Notes);
        await db.SaveChangesAsync(ct);
        return entry;
    }

    public async Task<bool> DeleteEventAsync(string username, Guid id, CancellationToken ct = default)
    {
        var owner = Owner(username);
        var entry = await db.RewireEvents.FirstOrDefaultAsync(e => e.Id == id && e.Username == owner, ct);
        if (entry is null) return false;
        db.RewireEvents.Remove(entry);
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ---- Exercise library ---------------------------------------------------------------------

    public async Task<IReadOnlyList<RewireExercise>> ListExercisesAsync(string username, bool includeArchived = false, CancellationToken ct = default)
    {
        var owner = Owner(username);
        await GetSettingsAsync(owner, ct);
        var query = db.RewireExercises.AsNoTracking().Where(e => e.Username == owner);
        if (!includeArchived) query = query.Where(e => !e.Archived);
        return await query.OrderBy(e => e.Category).ThenBy(e => e.Title).ToListAsync(ct);
    }

    public async Task<RewireExercise> SaveExerciseAsync(string username, RewireExercise input, CancellationToken ct = default)
    {
        var owner = Owner(username);
        if (string.IsNullOrWhiteSpace(input.Title)) throw new ArgumentException("Give the exercise a title.");
        if (string.IsNullOrWhiteSpace(input.Instructions)) throw new ArgumentException("Add instructions.");
        if (input.EstimatedMinutes is < 1 or > 240) throw new ArgumentException("Estimated time must be 1 to 240 minutes.");
        if (input.Difficulty is < 1 or > 3) throw new ArgumentException("Difficulty is 1, 2 or 3.");
        RewireExercise exercise;
        if (input.Id != Guid.Empty && await db.RewireExercises.FirstOrDefaultAsync(e => e.Id == input.Id && e.Username == owner, ct) is { } existing)
        {
            exercise = existing;
            Touch(exercise, owner);
        }
        else
        {
            exercise = new RewireExercise { Username = owner, CreatedBy = owner };
            db.RewireExercises.Add(exercise);
        }
        exercise.Title = Clip(input.Title, 200);
        exercise.Description = Clip(input.Description);
        exercise.Category = Clip(string.IsNullOrWhiteSpace(input.Category) ? "Habit reinforcement" : input.Category, 64);
        exercise.Instructions = Clip(input.Instructions);
        exercise.EstimatedMinutes = input.EstimatedMinutes;
        exercise.Difficulty = input.Difficulty;
        exercise.Objective = Clip(input.Objective);
        exercise.LoopTags = ClipOrNull(input.LoopTags, 500);
        exercise.CompletionCriteria = Clip(input.CompletionCriteria);
        exercise.ReflectionQuestions = Clip(input.ReflectionQuestions);
        exercise.Archived = input.Archived;
        await db.SaveChangesAsync(ct);
        return exercise;
    }

    // ---- Goals and habits ---------------------------------------------------------------------

    public async Task<IReadOnlyList<RewireGoal>> ListGoalsAsync(string username, CancellationToken ct = default)
    {
        var owner = Owner(username);
        return await db.RewireGoals.AsNoTracking().Where(g => g.Username == owner).OrderBy(g => g.Status).ThenBy(g => g.Title).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<RewireGoalEntry>> ListGoalEntriesAsync(string username, DateOnly from, CancellationToken ct = default)
    {
        var owner = Owner(username);
        return await db.RewireGoalEntries.AsNoTracking().Where(e => e.Username == owner && e.LocalDate >= from).OrderByDescending(e => e.LocalDate).ToListAsync(ct);
    }

    public async Task<RewireGoal> SaveGoalAsync(string username, RewireGoal input, CancellationToken ct = default)
    {
        var owner = Owner(username);
        if (string.IsNullOrWhiteSpace(input.Title)) throw new ArgumentException("Give it a title.");
        if (!RewireGoalKinds.All.Contains(input.Kind)) throw new ArgumentException("Unknown kind.");
        if (input.Status is not (RewireStatuses.Active or RewireStatuses.Paused or RewireStatuses.Completed or RewireStatuses.Archived)) throw new ArgumentException("Unknown status.");
        if (input.TargetPerWeek is < 1 or > 14) throw new ArgumentException("A weekly target is 1 to 14.");
        if (input.LoopId is { } loopId && !await db.RewireLoops.AnyAsync(l => l.Id == loopId && l.Username == owner, ct))
            throw new ArgumentException("That loop wasn't found.");
        RewireGoal goal;
        if (input.Id != Guid.Empty && await db.RewireGoals.FirstOrDefaultAsync(g => g.Id == input.Id && g.Username == owner, ct) is { } existing)
        {
            goal = existing;
            Touch(goal, owner);
        }
        else
        {
            goal = new RewireGoal { Username = owner, CreatedBy = owner };
            db.RewireGoals.Add(goal);
        }
        goal.Kind = input.Kind;
        goal.Title = Clip(input.Title, 200);
        goal.Description = ClipOrNull(input.Description);
        goal.IfThen = ClipOrNull(input.IfThen);
        goal.CompletionCriteria = ClipOrNull(input.CompletionCriteria);
        goal.TargetPerWeek = input.TargetPerWeek;
        goal.LoopId = input.LoopId;
        goal.Status = input.Status;
        await db.SaveChangesAsync(ct);
        return goal;
    }

    // Marks practice for today (once a day per goal); calling again for the same day removes it.
    public async Task<bool> TogglePracticeAsync(string username, Guid goalId, string? note = null, CancellationToken ct = default)
    {
        var owner = Owner(username);
        if (!await db.RewireGoals.AnyAsync(g => g.Id == goalId && g.Username == owner, ct)) throw new ArgumentException("That goal wasn't found.");
        var today = await TodayAsync(owner, ct);
        var entry = await db.RewireGoalEntries.FirstOrDefaultAsync(e => e.GoalId == goalId && e.Username == owner && e.LocalDate == today, ct);
        if (entry is not null)
        {
            db.RewireGoalEntries.Remove(entry);
            await db.SaveChangesAsync(ct);
            return false;
        }
        db.RewireGoalEntries.Add(new RewireGoalEntry { Username = owner, CreatedBy = owner, GoalId = goalId, LocalDate = today, Note = ClipOrNull(note, 500) });
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ---- Reminders ----------------------------------------------------------------------------

    public async Task<IReadOnlyList<RewireReminder>> DueRemindersAsync(string username, CancellationToken ct = default)
    {
        var owner = Owner(username);
        // No settings row = never opened Rewire: no reminders, and don't create one from the bell.
        var settings = await db.RewireSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Username == owner, ct);
        if (settings is null) return [];
        var now = time.GetUtcNow();
        var today = RewireTime.Today(now, settings.TimeZoneId);
        var done = (await db.RewireCheckIns.AsNoTracking().Where(c => c.Username == owner && c.LocalDate == today).Select(c => c.Kind).ToListAsync(ct)).ToHashSet();
        var pending = await db.RewireAssignments.AnyAsync(a => a.Username == owner && a.ScheduledDate == today && a.Status == RewireAssignmentStatuses.Pending, ct);
        var weekStart = RewireTime.WeekStart(today);
        var reviewed = await db.RewireWeeklyReviews.AnyAsync(r => r.Username == owner && r.WeekStart == weekStart, ct);
        return RewireReminders.Due(settings, now, new RewireReminderState(done, pending, reviewed));
    }

    // ---- Export and deletion ------------------------------------------------------------------

    public async Task<string> ExportJsonAsync(string username, CancellationToken ct = default)
    {
        var owner = Owner(username);
        var export = new
        {
            exportedAt = time.GetUtcNow(),
            username = owner,
            settings = await db.RewireSettings.AsNoTracking().Where(x => x.Username == owner).ToListAsync(ct),
            loops = await db.RewireLoops.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.SortOrder).ToListAsync(ct),
            checkIns = await db.RewireCheckIns.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.LocalDate).ToListAsync(ct),
            events = await db.RewireEvents.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.OccurredAtUnixSeconds).ToListAsync(ct),
            exercises = await db.RewireExercises.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.Title).ToListAsync(ct),
            enrollments = await db.RewireEnrollments.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.StartDate).ToListAsync(ct),
            assignments = await db.RewireAssignments.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.ScheduledDate).ToListAsync(ct),
            goals = await db.RewireGoals.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.Title).ToListAsync(ct),
            goalEntries = await db.RewireGoalEntries.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.LocalDate).ToListAsync(ct),
            coachSessions = await db.RewireCoachSessions.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.LastActivityUnixSeconds).ToListAsync(ct),
            coachMessages = await db.RewireCoachMessages.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.SessionId).ThenBy(x => x.Sequence).ToListAsync(ct),
            weeklyReviews = await db.RewireWeeklyReviews.AsNoTracking().Where(x => x.Username == owner).OrderBy(x => x.WeekStart).ToListAsync(ct)
        };
        return JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true });
    }

    // Deletes every Project Rewire record the person has, settings included. Returns rows removed.
    public async Task<int> DeleteAllAsync(string username, CancellationToken ct = default)
    {
        var owner = Owner(username);
        // Tracked removal (not ExecuteDelete), so a page's long-lived context holds no stale rows.
        var removed = 0;
        removed += Remove(db.RewireCoachMessages, await db.RewireCoachMessages.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireCoachSessions, await db.RewireCoachSessions.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireGoalEntries, await db.RewireGoalEntries.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireGoals, await db.RewireGoals.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireAssignments, await db.RewireAssignments.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireEnrollments, await db.RewireEnrollments.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireWeeklyReviews, await db.RewireWeeklyReviews.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireEvents, await db.RewireEvents.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireCheckIns, await db.RewireCheckIns.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireExercises, await db.RewireExercises.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireLoops, await db.RewireLoops.Where(x => x.Username == owner).ToListAsync(ct));
        removed += Remove(db.RewireSettings, await db.RewireSettings.Where(x => x.Username == owner).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        return removed;
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private static int Remove<T>(DbSet<T> set, List<T> rows) where T : class
    {
        set.RemoveRange(rows);
        return rows.Count;
    }

    internal static string Owner(string username)
    {
        var owner = username?.Trim() ?? string.Empty;
        if (owner.Length == 0 || owner == "unknown") throw new UnauthorizedAccessException("Sign in to use Project Rewire.");
        return owner;
    }

    internal void Touch(Domain.Common.AuditableEntity entity, string owner)
    {
        entity.UpdatedAt = time.GetUtcNow();
        entity.UpdatedBy = owner;
    }

    internal static string Clip(string? text, int max = MaxText)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length > max ? value[..max] : value;
    }

    internal static string? ClipOrNull(string? text, int max = MaxText) => string.IsNullOrWhiteSpace(text) ? null : Clip(text, max);
}
