using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Rewire;

public sealed record RewireProgramState(
    RewireEnrollment Enrollment,
    RewireSeed.ProgramDefinition? Definition,
    IReadOnlyList<RewireAssignment> Assignments,
    int ProgramDay,
    RewireAssignment? Today,
    IReadOnlyList<RewireAssignment> Overdue)
{
    public int TotalDays => Definition?.Days.Count ?? Assignments.Select(a => a.DayNumber).DefaultIfEmpty(0).Max();
    public int Completed => Assignments.Count(a => a.Status == RewireAssignmentStatuses.Completed);
}

// The training program (14-12-26). Enrolling copies each program day into an assignment row, so the
// person's history never changes when the program's text does. Only future pending rows ever move
// (resume, reschedule); completed, skipped and replaced rows are left exactly as they were.
public sealed class RewireProgramService(IAppDbContext db, RewireService rewire, TimeProvider time)
{
    public async Task<RewireProgramState?> GetCurrentAsync(string username, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var enrollment = await db.RewireEnrollments.AsNoTracking()
            .Where(e => e.Username == owner && (e.Status == RewireStatuses.Active || e.Status == RewireStatuses.Paused))
            .OrderByDescending(e => e.StartDate).ThenBy(e => e.Id).FirstOrDefaultAsync(ct);
        return enrollment is null ? null : await StateAsync(owner, enrollment, ct);
    }

    public async Task<IReadOnlyList<RewireEnrollment>> HistoryAsync(string username, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        return await db.RewireEnrollments.AsNoTracking().Where(e => e.Username == owner).OrderByDescending(e => e.StartDate).ThenBy(e => e.Id).ToListAsync(ct);
    }

    public async Task<RewireProgramState> EnrollAsync(string username, string programKey, DateOnly startDate, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var definition = RewireSeed.Program(programKey) ?? throw new ArgumentException("That program doesn't exist.");
        var today = await rewire.TodayAsync(owner, ct);
        if (startDate < today.AddDays(-30) || startDate > today.AddDays(90)) throw new ArgumentException("Choose a start date within the last 30 days or the next 90.");
        if (await db.RewireEnrollments.AnyAsync(e => e.Username == owner && (e.Status == RewireStatuses.Active || e.Status == RewireStatuses.Paused), ct))
            throw new InvalidOperationException("You're already enrolled in a program. End or complete it first.");
        var enrollment = new RewireEnrollment
        {
            Username = owner, CreatedBy = owner, ProgramKey = definition.Key, ProgramName = definition.Name, StartDate = startDate
        };
        db.RewireEnrollments.Add(enrollment);
        foreach (var day in definition.Days)
        {
            var date = startDate.AddDays(day.Day - 1);
            db.RewireAssignments.Add(new RewireAssignment
            {
                Username = owner, CreatedBy = owner, EnrollmentId = enrollment.Id, DayNumber = day.Day, Phase = day.Phase,
                PhaseName = definition.PhaseName(day.Phase), Title = day.Title, Instructions = day.Instructions, Category = day.Category,
                ScheduledDate = date, OriginalDate = date
            });
        }
        await db.SaveChangesAsync(ct);
        return await StateAsync(owner, enrollment, ct);
    }

    // Ends the current enrollment (kept in history) and starts the same program again from today.
    public async Task<RewireProgramState> RestartAsync(string username, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var current = await CurrentTrackedAsync(owner, ct) ?? throw new InvalidOperationException("You're not enrolled in a program.");
        var key = current.ProgramKey;
        await EndAsync(owner, ct);
        return await EnrollAsync(owner, key, await rewire.TodayAsync(owner, ct), ct);
    }

    public async Task EndAsync(string username, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var current = await CurrentTrackedAsync(owner, ct) ?? throw new InvalidOperationException("You're not enrolled in a program.");
        current.Status = RewireStatuses.Ended;
        current.EndedOn = await rewire.TodayAsync(owner, ct);
        rewire.Touch(current, owner);
        await db.SaveChangesAsync(ct);
    }

    public async Task PauseAsync(string username, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var current = await CurrentTrackedAsync(owner, ct) ?? throw new InvalidOperationException("You're not enrolled in a program.");
        if (current.Status == RewireStatuses.Paused) return;
        current.Status = RewireStatuses.Paused;
        current.PausedOn = await rewire.TodayAsync(owner, ct);
        rewire.Touch(current, owner);
        await db.SaveChangesAsync(ct);
    }

    // Moves pending exercises from the pause onwards forward by the days paused, so paused days hold
    // nothing and the program picks up where it stopped.
    public async Task ResumeAsync(string username, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var current = await CurrentTrackedAsync(owner, ct) ?? throw new InvalidOperationException("You're not enrolled in a program.");
        if (current.Status != RewireStatuses.Paused || current.PausedOn is not { } pausedOn) return;
        var today = await rewire.TodayAsync(owner, ct);
        var gap = Math.Max(0, today.DayNumber - pausedOn.DayNumber);
        if (gap > 0)
        {
            var toMove = await db.RewireAssignments
                .Where(a => a.EnrollmentId == current.Id && a.Username == owner && a.Status == RewireAssignmentStatuses.Pending && a.ScheduledDate >= pausedOn)
                .ToListAsync(ct);
            foreach (var assignment in toMove)
            {
                assignment.ScheduledDate = assignment.ScheduledDate.AddDays(gap);
                rewire.Touch(assignment, owner);
            }
        }
        current.PausedDays += gap;
        current.PausedOn = null;
        current.Status = RewireStatuses.Active;
        rewire.Touch(current, owner);
        await db.SaveChangesAsync(ct);
    }

    public async Task CompleteAsync(string username, Guid assignmentId, string? reflection, int? effectiveness, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        if (effectiveness is < 1 or > 5) throw new ArgumentException("Effectiveness runs from 1 to 5.");
        var assignment = await AssignmentAsync(owner, assignmentId, ct);
        if (assignment.Status == RewireAssignmentStatuses.Replaced) throw new InvalidOperationException("This exercise was replaced; complete its replacement instead.");
        assignment.Status = RewireAssignmentStatuses.Completed;
        assignment.CompletedAt = time.GetUtcNow();
        assignment.Reflection = RewireService.ClipOrNull(reflection);
        assignment.Effectiveness = effectiveness;
        rewire.Touch(assignment, owner);
        await db.SaveChangesAsync(ct);
        await CompleteEnrollmentIfDoneAsync(owner, assignment.EnrollmentId, ct);
    }

    public async Task SkipAsync(string username, Guid assignmentId, string? reason, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var assignment = await AssignmentAsync(owner, assignmentId, ct);
        if (assignment.Status != RewireAssignmentStatuses.Pending) throw new InvalidOperationException("Only a pending exercise can be skipped.");
        assignment.Status = RewireAssignmentStatuses.Skipped;
        assignment.Reflection = RewireService.ClipOrNull(reason);
        rewire.Touch(assignment, owner);
        await db.SaveChangesAsync(ct);
        await CompleteEnrollmentIfDoneAsync(owner, assignment.EnrollmentId, ct);
    }

    // Undo a completion or skip by mistake: back to pending, same date.
    public async Task ReopenAsync(string username, Guid assignmentId, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var assignment = await AssignmentAsync(owner, assignmentId, ct);
        if (assignment.Status is not (RewireAssignmentStatuses.Completed or RewireAssignmentStatuses.Skipped)) return;
        assignment.Status = RewireAssignmentStatuses.Pending;
        assignment.CompletedAt = null;
        assignment.Effectiveness = null;
        rewire.Touch(assignment, owner);
        await db.SaveChangesAsync(ct);
    }

    public async Task RescheduleAsync(string username, Guid assignmentId, DateOnly newDate, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var assignment = await AssignmentAsync(owner, assignmentId, ct);
        if (assignment.Status != RewireAssignmentStatuses.Pending) throw new InvalidOperationException("Only a pending exercise can be rescheduled.");
        var today = await rewire.TodayAsync(owner, ct);
        if (newDate < today || newDate > today.AddDays(60)) throw new ArgumentException("Choose a date from today up to 60 days ahead.");
        assignment.ScheduledDate = newDate;
        rewire.Touch(assignment, owner);
        await db.SaveChangesAsync(ct);
    }

    // An accepted adaptation: the original row is kept as Replaced, and a new row takes its day.
    public async Task<RewireAssignment> ReplaceAsync(string username, Guid assignmentId, ExerciseDraft draft, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        if (string.IsNullOrWhiteSpace(draft.Title) || string.IsNullOrWhiteSpace(draft.Instructions)) throw new ArgumentException("An adapted exercise needs a title and instructions.");
        var original = await AssignmentAsync(owner, assignmentId, ct);
        if (original.Status != RewireAssignmentStatuses.Pending) throw new InvalidOperationException("Only a pending exercise can be adapted.");
        original.Status = RewireAssignmentStatuses.Replaced;
        rewire.Touch(original, owner);
        var replacement = new RewireAssignment
        {
            Username = owner, CreatedBy = owner, EnrollmentId = original.EnrollmentId, DayNumber = original.DayNumber, Phase = original.Phase,
            PhaseName = original.PhaseName, Title = RewireService.Clip(draft.Title, 200), Instructions = RewireService.Clip(draft.Instructions),
            Category = RewireService.Clip(draft.Category, 64), ScheduledDate = original.ScheduledDate, OriginalDate = original.OriginalDate,
            ReplacesId = original.Id, AdaptationReason = RewireService.ClipOrNull(draft.Reason, 500)
        };
        db.RewireAssignments.Add(replacement);
        await db.SaveChangesAsync(ct);
        return replacement;
    }

    // A rule-based lighter version, for when the model is off or its answer doesn't validate.
    public static ExerciseDraft EasierVersion(RewireAssignment assignment, string? circumstances) =>
        new($"Smaller step: {assignment.Title}",
            $"Do a five-minute version of this: {assignment.Instructions} Stopping after five minutes still counts.",
            5, assignment.Category,
            string.IsNullOrWhiteSpace(circumstances) ? "A lighter version for a full or low-energy day." : $"Adjusted for: {RewireService.Clip(circumstances, 200)}");

    private async Task CompleteEnrollmentIfDoneAsync(string owner, Guid enrollmentId, CancellationToken ct)
    {
        if (await db.RewireAssignments.AnyAsync(a => a.EnrollmentId == enrollmentId && a.Username == owner && a.Status == RewireAssignmentStatuses.Pending, ct)) return;
        var enrollment = await db.RewireEnrollments.FirstOrDefaultAsync(e => e.Id == enrollmentId && e.Username == owner, ct);
        if (enrollment is null || enrollment.Status is RewireStatuses.Completed or RewireStatuses.Ended) return;
        enrollment.Status = RewireStatuses.Completed;
        enrollment.EndedOn = await rewire.TodayAsync(owner, ct);
        rewire.Touch(enrollment, owner);
        await db.SaveChangesAsync(ct);
    }

    private async Task<RewireAssignment> AssignmentAsync(string owner, Guid id, CancellationToken ct) =>
        await db.RewireAssignments.FirstOrDefaultAsync(a => a.Id == id && a.Username == owner, ct)
        ?? throw new KeyNotFoundException("That exercise wasn't found.");

    private Task<RewireEnrollment?> CurrentTrackedAsync(string owner, CancellationToken ct) =>
        db.RewireEnrollments.Where(e => e.Username == owner && (e.Status == RewireStatuses.Active || e.Status == RewireStatuses.Paused))
            .OrderByDescending(e => e.StartDate).ThenBy(e => e.Id).FirstOrDefaultAsync(ct);

    private async Task<RewireProgramState> StateAsync(string owner, RewireEnrollment enrollment, CancellationToken ct)
    {
        var assignments = await db.RewireAssignments.AsNoTracking().Where(a => a.EnrollmentId == enrollment.Id && a.Username == owner)
            .OrderBy(a => a.DayNumber).ThenBy(a => a.ScheduledDate).ToListAsync(ct);
        var definition = RewireSeed.Program(enrollment.ProgramKey);
        var today = await rewire.TodayAsync(owner, ct);
        var total = definition?.Days.Count ?? assignments.Select(a => a.DayNumber).DefaultIfEmpty(0).Max();
        var live = assignments.Where(a => a.Status != RewireAssignmentStatuses.Replaced).ToList();
        var todays = enrollment.Status == RewireStatuses.Paused ? null : live.FirstOrDefault(a => a.ScheduledDate == today);
        var overdue = live.Where(a => a.Status == RewireAssignmentStatuses.Pending && a.ScheduledDate < today).ToList();
        return new RewireProgramState(enrollment, definition, assignments, RewireProgramMath.DayOn(enrollment, today, total), todays, overdue);
    }
}
