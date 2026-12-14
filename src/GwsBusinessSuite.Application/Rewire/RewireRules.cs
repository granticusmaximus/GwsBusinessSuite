using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Rewire;

// Project Rewire's pure rules: no database, no model, so each is tested directly.
public static partial class RewireTime
{
    public static TimeZoneInfo Zone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)) return zone;
        return TimeZoneInfo.Utc;
    }

    public static bool IsKnownZone(string? id) => !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);

    public static DateTimeOffset Local(DateTimeOffset utc, string? zoneId) => TimeZoneInfo.ConvertTime(utc, Zone(zoneId));

    public static DateOnly Today(DateTimeOffset utc, string? zoneId) => DateOnly.FromDateTime(Local(utc, zoneId).DateTime);

    // The Monday that starts the week holding this date.
    public static DateOnly WeekStart(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    public static string Minutes(int minuteOfDay) => $"{minuteOfDay / 60:00}:{minuteOfDay % 60:00}";

    public static bool TryParseMinutes(string? text, out int minuteOfDay)
    {
        minuteOfDay = 0;
        if (!TimeOnly.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var time)) return false;
        minuteOfDay = time.Hour * 60 + time.Minute;
        return true;
    }
}

public static class RewireProgramMath
{
    // The program day a date falls on: days since start, less the days spent paused. A pause freezes
    // the count at the day it began. Missed days never reset it.
    public static int DayOn(RewireEnrollment enrollment, DateOnly today, int totalDays)
    {
        var effective = enrollment.Status == RewireStatuses.Paused && enrollment.PausedOn is { } pausedOn ? pausedOn : today;
        var day = effective.DayNumber - enrollment.StartDate.DayNumber - enrollment.PausedDays + 1;
        return Math.Clamp(day, 0, totalDays);
    }
}

public sealed record DailyRecommendation(string Objective, string Exercise, string Intention, string Reinforcement)
{
    public string AsText() => $"Objective: {Objective}\nExercise: {Exercise}\nIf-then: {Intention}\nReminder: {Reinforcement}";
}

public static class RewireRecommendations
{
    public static DailyRecommendation Morning(RewireCheckIn checkIn, IReadOnlyList<RewireLoop> activeLoops, RewireAssignment? todaysExercise)
    {
        var loop = PickLoop(checkIn.AnticipatedLoops, activeLoops);
        var lowCapacity = checkIn.Energy is <= 3 || checkIn.Stress is >= 8;
        var objective = loop is null
            ? (string.IsNullOrWhiteSpace(checkIn.PrimaryObjective) ? "Make progress on one thing that matters today." : $"Make progress on: {checkIn.PrimaryObjective.Trim()}")
            : $"Notice \"{loop.Name}\" early and choose its replacement at least once.";
        var exercise = todaysExercise?.Title ?? (loop?.DefaultExercise is { Length: > 0 } e ? e : "Spend eight minutes producing something tangible before optional research.");
        if (lowCapacity) exercise = $"Keep it small today: a five-minute version of \"{exercise}\" is enough, and rest counts.";
        var trigger = FirstLine(loop?.Triggers) ?? "I notice myself delaying the next step";
        var replacement = loop?.ReplacementBehavior is { Length: > 0 } r ? LowerFirst(r.TrimEnd('.')) : "take the smallest useful action";
        var intention = $"If {LowerFirst(trigger)}, then I will {replacement}.";
        var reinforcement = loop?.Reinforcement is { Length: > 0 } s ? s : "Small, finished steps add up.";
        return new DailyRecommendation(objective, exercise, intention, reinforcement);
    }

    public static string Midday(RewireCheckIn checkIn)
    {
        var lines = new List<string>();
        if (checkIn.LoopRecognized == true && checkIn.InterruptionAttempted != true)
            lines.Add("You noticed a loop: that's the hard part. Try the quick interrupt now: name the trigger, then pick the smallest useful next action.");
        else if (checkIn.LoopRecognized == true)
            lines.Add("You noticed a loop and tried to interrupt it. Record how it went in the journal so the pattern is visible later.");
        if (!string.IsNullOrWhiteSpace(checkIn.Obstacles))
            lines.Add("For the obstacle you named, what's one step you could take in ten minutes or less?");
        if (checkIn.Stress is >= 8 || checkIn.Energy is <= 3)
            lines.Add("Your energy or stress suggests a short break before the next block. Rest is part of the work.");
        lines.Add(string.IsNullOrWhiteSpace(checkIn.CurrentFocus)
            ? "Choose one thing to finish before the end of the day."
            : $"For the rest of the day, keep \"{checkIn.CurrentFocus.Trim()}\" as the one thing to move forward.");
        return string.Join("\n", lines);
    }

    public static string Evening(RewireCheckIn checkIn)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(checkIn.WentWell)) lines.Add($"Went well: {checkIn.WentWell.Trim()}");
        if (!string.IsNullOrWhiteSpace(checkIn.LoopsOccurred)) lines.Add($"Loops noticed: {checkIn.LoopsOccurred.Trim()}");
        if (!string.IsNullOrWhiteSpace(checkIn.ReplacementsAttempted)) lines.Add($"Replacements tried: {checkIn.ReplacementsAttempted.Trim()}");
        if (!string.IsNullOrWhiteSpace(checkIn.DoDifferently)) lines.Add($"Next time: {checkIn.DoDifferently.Trim()}");
        lines.Add(checkIn.ExerciseCompleted switch
        {
            true => "You completed today's exercise.",
            false => "Today's exercise didn't happen, and that's fine: tomorrow is a fresh day, not a reset.",
            _ => "No exercise recorded today."
        });
        return string.Join("\n", lines);
    }

    private static RewireLoop? PickLoop(string? anticipated, IReadOnlyList<RewireLoop> loops)
    {
        if (!string.IsNullOrWhiteSpace(anticipated))
        {
            var named = loops.FirstOrDefault(l => anticipated.Contains(l.Name, StringComparison.OrdinalIgnoreCase));
            if (named is not null) return named;
        }
        return loops.FirstOrDefault();
    }

    private static string? FirstLine(string? text) =>
        text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private static string LowerFirst(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];
}

public sealed record CountItem(string Label, int Count);

public sealed record EffectivenessItem(string Label, double Average, int SampleSize);

public sealed record TrendPoint(DateOnly Date, double? Energy, double? Clarity, double? Stress);

public sealed record RewireMetrics(
    DateOnly From,
    DateOnly To,
    int EventCount,
    int RecognizedEvents,
    int NecessaryAnalysisEvents,
    int InterruptionAttempts,
    int Redirections,
    double? InterruptionRate,
    double? RedirectionRate,
    int ExercisesCompleted,
    int ExercisesSkipped,
    int ExercisesMissed,
    int ExercisesEligible,
    double? PracticeConsistency,
    double? MedianRecoveryMinutes,
    int RecoverySampleSize,
    IReadOnlyList<CountItem> LoopFrequency,
    IReadOnlyList<CountItem> TriggerFrequency,
    IReadOnlyList<EffectivenessItem> ExerciseEffectiveness,
    IReadOnlyList<TrendPoint> CheckInTrend,
    int CheckInsCompleted,
    int ProgramPending,
    int ProgramRescheduled);

public static partial class RewireAnalytics
{
    public const string InsufficientData = "Insufficient data";

    // Definitions (also in the user guide):
    // - Recognized events: events where the person recognized a loop, excluding ones they judged to be
    //   necessary analysis (security, health, legal, money and similar), which aren't loops to interrupt.
    // - Interruption rate: recognized events with an interruption attempt / recognized events.
    // - Redirection rate: attempts where the replacement was performed / attempts.
    // - Practice consistency: completed / eligible scheduled exercises. Eligible = scheduled in the range
    //   up to today, not replaced by an adaptation, and (for today) already completed or skipped. A
    //   skipped exercise counts as eligible but not completed; a past pending one counts as missed.
    //   Paused days hold no assignments (resume moves pending ones past the pause), so they're excluded.
    public static RewireMetrics Calculate(DateOnly from, DateOnly to, DateOnly today,
        IReadOnlyList<RewireEvent> events, IReadOnlyList<RewireAssignment> assignments,
        IReadOnlyList<RewireCheckIn> checkIns, IReadOnlyDictionary<Guid, string> loopNames)
    {
        var inRange = events.Where(e => e.LocalDate >= from && e.LocalDate <= to).ToList();
        var necessary = inRange.Count(e => e.AnalysisNecessary);
        var recognized = inRange.Where(e => e.Recognized && !e.AnalysisNecessary).ToList();
        var attempts = recognized.Where(e => e.InterruptionAttempted).ToList();
        var redirections = attempts.Count(e => e.ReplacementPerformed);

        var scheduled = assignments.Where(a => a.Status != RewireAssignmentStatuses.Replaced && a.ScheduledDate >= from && a.ScheduledDate <= to).ToList();
        var eligible = scheduled.Where(a => a.ScheduledDate < today
            || (a.ScheduledDate == today && a.Status != RewireAssignmentStatuses.Pending)).ToList();
        var completed = eligible.Count(a => a.Status == RewireAssignmentStatuses.Completed);
        var skipped = eligible.Count(a => a.Status == RewireAssignmentStatuses.Skipped);
        var missed = eligible.Count(a => a.Status == RewireAssignmentStatuses.Pending);

        var recoveries = inRange.Where(e => e.RecoveryMinutes is >= 0).Select(e => (double)e.RecoveryMinutes!.Value).ToList();

        var loopFrequency = inRange
            .GroupBy(e => e.LoopId is { } id && loopNames.TryGetValue(id, out var name) ? name : "No loop chosen")
            .Select(g => new CountItem(g.Key, g.Count())).OrderByDescending(c => c.Count).ThenBy(c => c.Label).ToList();
        var triggerFrequency = inRange.Where(e => !string.IsNullOrWhiteSpace(e.Trigger))
            .GroupBy(e => NormalizeTrigger(e.Trigger))
            .Select(g => new CountItem(g.Key, g.Count())).OrderByDescending(c => c.Count).ThenBy(c => c.Label).Take(10).ToList();
        var effectiveness = assignments
            .Where(a => a.Status == RewireAssignmentStatuses.Completed && a.Effectiveness is not null && a.ScheduledDate >= from && a.ScheduledDate <= to)
            .GroupBy(a => a.Category.Length > 0 ? a.Category : "Uncategorised")
            .Select(g => new EffectivenessItem(g.Key, Math.Round(g.Average(a => a.Effectiveness!.Value), 1), g.Count()))
            .OrderByDescending(x => x.SampleSize).ToList();
        var checksInRange = checkIns.Where(c => c.LocalDate >= from && c.LocalDate <= to).ToList();
        var trend = checksInRange.Where(c => c.Energy is not null || c.Clarity is not null || c.Stress is not null)
            .GroupBy(c => c.LocalDate).OrderBy(g => g.Key)
            .Select(g => new TrendPoint(g.Key, Avg(g.Select(c => c.Energy)), Avg(g.Select(c => c.Clarity)), Avg(g.Select(c => c.Stress)))).ToList();

        return new RewireMetrics(from, to, inRange.Count, recognized.Count, necessary, attempts.Count, redirections,
            Rate(attempts.Count, recognized.Count), Rate(redirections, attempts.Count),
            completed, skipped, missed, eligible.Count, Rate(completed, eligible.Count),
            Median(recoveries), recoveries.Count, loopFrequency, triggerFrequency, effectiveness, trend, checksInRange.Count,
            scheduled.Count(a => a.Status == RewireAssignmentStatuses.Pending),
            scheduled.Count(a => a.ScheduledDate != a.OriginalDate));
    }

    public static double? Rate(int numerator, int denominator) => denominator <= 0 ? null : (double)numerator / denominator;

    public static double? Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    public static string Percent(double? rate) => rate is null ? InsufficientData : $"{Math.Round(rate.Value * 100, MidpointRounding.AwayFromZero):0}%";

    public static string NormalizeTrigger(string trigger)
    {
        var text = Whitespace().Replace(trigger.Trim().ToLowerInvariant(), " ").TrimEnd('.', '!', '?');
        return text.Length > 60 ? text[..60].TrimEnd() + "…" : text;
    }

    private static double? Avg(IEnumerable<int?> values)
    {
        var present = values.Where(v => v is not null).Select(v => (double)v!.Value).ToList();
        return present.Count == 0 ? null : Math.Round(present.Average(), 1);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

public static class RewireWeeklyText
{
    public static string Metrics(RewireMetrics m, int checkInsPossible)
    {
        var lines = new List<string>
        {
            $"Check-ins completed: {m.CheckInsCompleted} of {checkInsPossible} possible.",
            $"Recorded events: {m.EventCount} ({m.RecognizedEvents} recognized loops, {m.NecessaryAnalysisEvents} judged necessary analysis).",
            $"Interruption attempts: {m.InterruptionAttempts} ({RewireAnalytics.Percent(m.InterruptionRate)} of recognized).",
            $"Successful redirections: {m.Redirections} ({RewireAnalytics.Percent(m.RedirectionRate)} of attempts).",
            $"Exercises: {m.ExercisesCompleted} completed, {m.ExercisesSkipped} skipped, {m.ExercisesMissed} not done, of {m.ExercisesEligible} scheduled (consistency {RewireAnalytics.Percent(m.PracticeConsistency)})."
        };
        if (m.TriggerFrequency.Count > 0)
            lines.Add("Frequent triggers: " + string.Join("; ", m.TriggerFrequency.Take(3).Select(t => $"{t.Label} ({t.Count})")) + ".");
        if (m.LoopFrequency.Count > 0)
            lines.Add("Loops recorded: " + string.Join("; ", m.LoopFrequency.Select(t => $"{t.Label} ({t.Count})")) + ".");
        return string.Join("\n", lines);
    }

    // A rule-based reading, labelled as such. Says so when there's too little to go on.
    public static (string Interpretation, string Adjustments, string NextFocus) Interpret(RewireMetrics week, RewireMetrics? previous)
    {
        if (week.EventCount + week.CheckInsCompleted + week.ExercisesEligible < 3)
            return ("There isn't enough recorded this week to see patterns. Fewer records doesn't mean fewer loops; it just means less to go on.",
                "Try one quick journal entry when you notice a loop, even a one-line one.",
                "Record at least two real examples next week.");
        var notes = new List<string>();
        if (week.LoopFrequency.FirstOrDefault(l => l.Label != "No loop chosen") is { } top)
            notes.Add($"\"{top.Label}\" was recorded most often ({top.Count}). This shows what you recorded, not necessarily how often it happened.");
        if (week.InterruptionRate is { } ir)
            notes.Add(ir < 0.5 ? "Most recognized loops weren't interrupted. Recognition is the first skill; interruption tends to follow." : "You tried to interrupt most of the loops you recognized.");
        if (previous is { PracticeConsistency: { } before } && week.PracticeConsistency is { } now)
            notes.Add(now >= before ? "Practice consistency held or rose compared with the previous week." : "Practice consistency was lower than the previous week; a lighter load may help.");
        var adjustment = week.PracticeConsistency is < 0.5
            ? "Consider pausing the program or choosing smaller versions of the exercises."
            : week.RedirectionRate is < 0.5 ? "Make the replacement behaviours smaller so they're easier to carry out in the moment." : "Keep the current approach; it seems to be workable.";
        var focus = week.TriggerFrequency.FirstOrDefault() is { } trigger
            ? $"Prepare an if-then plan for \"{trigger.Label}\"."
            : "Notice one trigger each day before responding.";
        return (string.Join(" ", notes), adjustment, focus);
    }
}

public sealed record RewireReminder(Guid Id, string Kind, string Title, string Message, DateTimeOffset DueAt, string Link);

public sealed record RewireReminderState(IReadOnlySet<string> CheckInsDoneToday, bool ExercisePendingToday, bool WeeklyReviewDone);

public static class RewireReminders
{
    // Reminders due right now. Each is derived from settings and the person's own records, so nothing
    // is stored or sent twice: the id is fixed per person, kind and local date, the bell and Web Push
    // dedupe on it, and a restart computes the same list. DST is handled by reading wall-clock time
    // in the person's zone each time.
    public static IReadOnlyList<RewireReminder> Due(RewireSettings settings, DateTimeOffset nowUtc, RewireReminderState state)
    {
        var local = RewireTime.Local(nowUtc, settings.TimeZoneId);
        var today = DateOnly.FromDateTime(local.DateTime);
        var minute = local.Hour * 60 + local.Minute;
        var weekend = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var list = new List<RewireReminder>();
        DateTimeOffset At(int m) => new(local.Date.AddMinutes(m), local.Offset);

        void CheckIn(bool on, string kind, int start, int end, string title, string link)
        {
            if (on && minute >= start && minute < end && !state.CheckInsDoneToday.Contains(kind))
                list.Add(new(IdFor(settings.Username, kind, today), kind, title, "Takes a minute or two. Skipping is fine.", At(start), link));
        }

        if (!weekend || settings.RemindOnWeekends)
        {
            CheckIn(settings.MorningReminder, RewireCheckInKinds.Morning, settings.MorningMinute, Math.Max(settings.MiddayMinute, settings.MorningMinute + 60), "Morning check-in", "/admin/rewire/check-in?kind=Morning");
            CheckIn(settings.MiddayReminder, RewireCheckInKinds.Midday, settings.MiddayMinute, Math.Max(settings.EveningMinute, settings.MiddayMinute + 60), "Midday recalibration", "/admin/rewire/check-in?kind=Midday");
            CheckIn(settings.EveningReminder, RewireCheckInKinds.Evening, settings.EveningMinute, 24 * 60, "Evening reflection", "/admin/rewire/check-in?kind=Evening");
            if (settings.ExerciseReminder && state.ExercisePendingToday && minute >= settings.MiddayMinute)
                list.Add(new(IdFor(settings.Username, "Exercise", today), "Exercise", "Today's exercise", "Your program exercise for today is waiting.", At(settings.MiddayMinute), "/admin/rewire/program"));
        }
        if (settings.WeeklyReviewReminder && (int)local.DayOfWeek == settings.WeeklyReviewDay && !state.WeeklyReviewDone && minute >= settings.MiddayMinute)
            list.Add(new(IdFor(settings.Username, "Weekly", today), "Weekly", "Weekly review", "Look back at the week and choose one focus.", At(settings.MiddayMinute), "/admin/rewire/reviews"));
        return list;
    }

    public static Guid IdFor(string username, string kind, DateOnly date) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"rewire|{username.ToLowerInvariant()}|{kind}|{date:yyyy-MM-dd}")));
}

public sealed record ExerciseDraft(string Title, string Instructions, int Minutes, string Category, string Reason);

// Structured model output is parsed and validated here before anything is saved.
public static partial class RewireAiParsing
{
    public static string StripThinking(string text) => Thinking().Replace(text ?? string.Empty, string.Empty).Trim();

    public static bool TryParseExercise(string? raw, out ExerciseDraft draft)
    {
        draft = null!;
        var json = ExtractJson(StripThinking(raw ?? string.Empty));
        if (json is null) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var title = Text(root, "title", 200);
            var instructions = Text(root, "instructions", 2000);
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(instructions)) return false;
            var minutes = root.TryGetProperty("minutes", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var mins) ? mins : 10;
            if (minutes is < 1 or > 120) return false;
            var category = Text(root, "category", 64);
            if (!RewireSeed.Categories.Contains(category, StringComparer.OrdinalIgnoreCase)) category = "Habit reinforcement";
            else category = RewireSeed.Categories.First(c => c.Equals(category, StringComparison.OrdinalIgnoreCase));
            draft = new ExerciseDraft(title, instructions, minutes, category, Text(root, "reason", 500));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Text(JsonElement root, string name, int max)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return string.Empty;
        var text = (value.GetString() ?? string.Empty).Trim();
        return text.Length > max ? text[..max] : text;
    }

    private static string? ExtractJson(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Thinking();
}
