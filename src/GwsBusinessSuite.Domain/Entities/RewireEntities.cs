using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

// Project Rewire (14-12-26): a private, per-person behavioural practice module. Every row belongs to
// one Username and is only ever read through it; there is no admin view and no sharing.

public static class RewireStatuses
{
    public const string Active = "Active";
    public const string Disabled = "Disabled";
    public const string Paused = "Paused";
    public const string Completed = "Completed";
    public const string Archived = "Archived";
    public const string Ended = "Ended";
}

public static class RewireCheckInKinds
{
    public const string Morning = "Morning";
    public const string Midday = "Midday";
    public const string Evening = "Evening";
    public static readonly IReadOnlyList<string> All = [Morning, Midday, Evening];
}

public static class RewireAssignmentStatuses
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Skipped = "Skipped";
    // Swapped for an adapted exercise the person accepted; the replacement is its own row.
    public const string Replaced = "Replaced";
}

public static class RewireGoalKinds
{
    public const string Goal = "Goal";
    public const string Habit = "Habit";
    public const string Intention = "Intention";
    public static readonly IReadOnlyList<string> All = [Goal, Habit, Intention];
}

public sealed class RewireSettings : AuditableEntity
{
    public required string Username { get; set; }
    // IANA zone; the person's "today" and reminder times are read in it.
    public string TimeZoneId { get; set; } = "America/New_York";
    public bool MorningReminder { get; set; } = true;
    public int MorningMinute { get; set; } = 7 * 60;
    public bool MiddayReminder { get; set; } = true;
    public int MiddayMinute { get; set; } = 12 * 60;
    public bool EveningReminder { get; set; } = true;
    public int EveningMinute { get; set; } = 20 * 60 + 30;
    public bool ExerciseReminder { get; set; } = true;
    public bool WeeklyReviewReminder { get; set; } = true;
    // 0 = Sunday, as DayOfWeek.
    public int WeeklyReviewDay { get; set; }
    public bool RemindOnWeekends { get; set; } = true;
    public bool AiEnabled { get; set; } = true;
    // Off by default: coaching sends only what the person typed unless they opt in.
    public bool AiIncludeHistory { get; set; }
}

public sealed class RewireLoop : AuditableEntity
{
    public required string Username { get; set; }
    public string? SeedKey { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    // One trigger per line.
    public string Triggers { get; set; } = string.Empty;
    public string Routine { get; set; } = string.Empty;
    public string PerceivedReward { get; set; } = string.Empty;
    public string ReplacementBehavior { get; set; } = string.Empty;
    public string DefaultExercise { get; set; } = string.Empty;
    public string Reinforcement { get; set; } = string.Empty;
    public string Status { get; set; } = RewireStatuses.Active;
    public int SortOrder { get; set; }
}

// One table for the three check-ins: each kind fills its own columns and leaves the rest null.
public sealed class RewireCheckIn : AuditableEntity
{
    public required string Username { get; set; }
    public DateOnly LocalDate { get; set; }
    public string Kind { get; set; } = RewireCheckInKinds.Morning;
    public int? Energy { get; set; }
    public int? Clarity { get; set; }
    public int? Stress { get; set; }
    public string? Mood { get; set; }
    public string? PrimaryObjective { get; set; }
    public string? AnticipatedChallenges { get; set; }
    public string? AnticipatedLoops { get; set; }
    public string? CurrentFocus { get; set; }
    public string? Progress { get; set; }
    public bool? LoopRecognized { get; set; }
    public bool? InterruptionAttempted { get; set; }
    public string? Obstacles { get; set; }
    public string? WentWell { get; set; }
    public string? LoopsOccurred { get; set; }
    public string? ReplacementsAttempted { get; set; }
    public string? HelpfulInterventions { get; set; }
    public string? DoDifferently { get; set; }
    public bool? ExerciseCompleted { get; set; }
    public string? Gratitude { get; set; }
    public string? Notes { get; set; }
    // The recommendation or summary shown after saving (rule-based, or from the model).
    public string? Recommendation { get; set; }
}

// A recorded occurrence of a loop, and what the person did about it (the intervention).
public sealed class RewireEvent : AuditableEntity
{
    public required string Username { get; set; }
    public Guid? LoopId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    // SQLite can't compare or sort DateTimeOffset; filter and sort on these.
    public long OccurredAtUnixSeconds { get; set; }
    public DateOnly LocalDate { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public string? Context { get; set; }
    public string? OriginalResponse { get; set; }
    public string? PerceivedReward { get; set; }
    public string? Emotion { get; set; }
    public int? Intensity { get; set; }
    public bool Recognized { get; set; } = true;
    // The person judged the analysis necessary here (consequential: security, health, legal, money):
    // not treated as a loop to interrupt.
    public bool AnalysisNecessary { get; set; }
    public bool InterruptionAttempted { get; set; }
    public string? ReplacementBehavior { get; set; }
    public string? NextAction { get; set; }
    public bool ReplacementPerformed { get; set; }
    // 1-5, as the person rated it.
    public int? Effectiveness { get; set; }
    public int? RecoveryMinutes { get; set; }
    public string? Outcome { get; set; }
    public string? Notes { get; set; }
}

public sealed class RewireExercise : AuditableEntity
{
    public required string Username { get; set; }
    public string? SeedKey { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Instructions { get; set; } = string.Empty;
    public int EstimatedMinutes { get; set; } = 10;
    // 1 easy, 2 moderate, 3 stretching.
    public int Difficulty { get; set; } = 1;
    public string Objective { get; set; } = string.Empty;
    // Loop seed keys or names, comma separated.
    public string? LoopTags { get; set; }
    public string CompletionCriteria { get; set; } = string.Empty;
    public string ReflectionQuestions { get; set; } = string.Empty;
    public bool Archived { get; set; }
}

public sealed class RewireEnrollment : AuditableEntity
{
    public required string Username { get; set; }
    public string ProgramKey { get; set; } = string.Empty;
    public string ProgramName { get; set; } = string.Empty;
    public DateOnly StartDate { get; set; }
    public string Status { get; set; } = RewireStatuses.Active;
    public DateOnly? PausedOn { get; set; }
    public int PausedDays { get; set; }
    public DateOnly? EndedOn { get; set; }
}

// A program day's exercise for one enrollment. The text is a snapshot, so later edits to the
// program or library never rewrite what was assigned.
public sealed class RewireAssignment : AuditableEntity
{
    public required string Username { get; set; }
    public Guid EnrollmentId { get; set; }
    public int DayNumber { get; set; }
    public int Phase { get; set; }
    public string PhaseName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Instructions { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public DateOnly ScheduledDate { get; set; }
    public DateOnly OriginalDate { get; set; }
    public string Status { get; set; } = RewireAssignmentStatuses.Pending;
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Reflection { get; set; }
    public int? Effectiveness { get; set; }
    // The row this one replaced, and why (an accepted adaptation).
    public Guid? ReplacesId { get; set; }
    public string? AdaptationReason { get; set; }
}

public sealed class RewireGoal : AuditableEntity
{
    public required string Username { get; set; }
    public string Kind { get; set; } = RewireGoalKinds.Goal;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    // "If X, then I will Y."
    public string? IfThen { get; set; }
    public string? CompletionCriteria { get; set; }
    // Practices a week; null for a one-off goal.
    public int? TargetPerWeek { get; set; }
    public Guid? LoopId { get; set; }
    public string Status { get; set; } = RewireStatuses.Active;
}

public sealed class RewireGoalEntry : AuditableEntity
{
    public required string Username { get; set; }
    public Guid GoalId { get; set; }
    public DateOnly LocalDate { get; set; }
    public string? Note { get; set; }
}

public sealed class RewireCoachSession : AuditableEntity
{
    public required string Username { get; set; }
    public string Mode { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public Guid? EventId { get; set; }
    public long LastActivityUnixSeconds { get; set; }
}

public sealed class RewireCoachMessage : AuditableEntity
{
    public required string Username { get; set; }
    public Guid SessionId { get; set; }
    // "user" or "coach".
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
    // "model" or "rules": where a coach reply came from.
    public string? Source { get; set; }
    public bool Saved { get; set; }
    public int Sequence { get; set; }
}

public sealed class RewireWeeklyReview : AuditableEntity
{
    public required string Username { get; set; }
    public DateOnly WeekStart { get; set; }
    // Calculated from records; kept apart from interpretation.
    public string MetricsSummary { get; set; } = string.Empty;
    public string? Interpretation { get; set; }
    // "rules" or "model".
    public string InterpretationSource { get; set; } = "rules";
    public string? Successes { get; set; }
    public string? Obstacles { get; set; }
    public string? Adjustments { get; set; }
    public string? NextFocus { get; set; }
    public string? Notes { get; set; }
}
