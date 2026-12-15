using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Rewire;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

public sealed class RewireTests
{
    private const string Grant = "grant";
    private const string Other = "someone-else";

    // ---- Settings, seeding, loops -------------------------------------------------------------

    [Fact]
    public async Task FirstVisit_ShouldSeedThreeEditableLoopsAndTheLibrary_ForThatPersonOnly()
    {
        await using var f = await Fixture.CreateAsync();

        var loops = await f.Rewire.ListLoopsAsync(Grant);

        loops.Select(l => l.SeedKey).Should().Equal(RewireSeed.PreparationKey, RewireSeed.ScopeKey, RewireSeed.CertaintyKey);
        loops[0].Reinforcement.Should().Be("I do not need to understand the entire system to take the next useful step.");
        (await f.Rewire.ListExercisesAsync(Grant)).Should().HaveCount(RewireSeed.Exercises.Count);
        (await f.Db.RewireLoops.CountAsync(l => l.Username == Other)).Should().Be(0);
        (await f.Rewire.ListLoopsAsync(Grant)).Should().HaveCount(3, "seeding happens once");
    }

    [Fact]
    public async Task Loops_ShouldBeModifiedArchivedAndCreated_AndAnotherPersonsIdNeverEditsTheOriginal()
    {
        await using var f = await Fixture.CreateAsync();
        var seeded = (await f.Rewire.ListLoopsAsync(Grant))[0];

        var edited = await f.Rewire.SaveLoopAsync(Grant, new RewireLoop { Id = seeded.Id, Username = "ignored", Name = "Over-preparing", Status = RewireStatuses.Archived });
        edited.Id.Should().Be(seeded.Id);
        edited.Username.Should().Be(Grant, "the posted username is never trusted");
        (await f.Rewire.ListLoopsAsync(Grant, includeInactive: false)).Should().HaveCount(2);

        var created = await f.Rewire.SaveLoopAsync(Grant, new RewireLoop { Username = Grant, Name = "Late-night tinkering" });
        created.SortOrder.Should().Be(3);

        var attempt = await f.Rewire.SaveLoopAsync(Other, new RewireLoop { Id = seeded.Id, Username = Grant, Name = "Hijacked" });
        attempt.Id.Should().NotBe(seeded.Id, "someone else's id is treated as not found");
        (await f.Db.RewireLoops.AsNoTracking().SingleAsync(l => l.Id == seeded.Id)).Name.Should().Be("Over-preparing");
        await FluentActions.Awaiting(() => f.Rewire.SaveLoopAsync(Grant, new RewireLoop { Username = Grant, Name = " " })).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Settings_ShouldRejectUnknownZonesAndTimes()
    {
        await using var f = await Fixture.CreateAsync();
        var s = await f.Rewire.GetSettingsAsync(Grant);
        s.MorningMinute.Should().Be(7 * 60);
        s.EveningMinute.Should().Be(20 * 60 + 30);
        s.AiIncludeHistory.Should().BeFalse("history isn't shared with the model by default");

        await FluentActions.Awaiting(() => f.Rewire.SaveSettingsAsync(Grant, new RewireSettings { Username = Grant, TimeZoneId = "Mars/Olympus" })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => f.Rewire.SaveSettingsAsync(Grant, new RewireSettings { Username = Grant, MorningMinute = 24 * 60 })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => f.Rewire.GetSettingsAsync("unknown")).Should().ThrowAsync<UnauthorizedAccessException>();
    }

    // ---- Check-ins and local dates ------------------------------------------------------------

    [Fact]
    public async Task CheckIn_ShouldSaveOnePerKindAndDay_WithARuleBasedRecommendation()
    {
        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);
        var scope = (await f.Rewire.ListLoopsAsync(Grant))[1];

        var morning = await f.Rewire.SaveCheckInAsync(Grant, new RewireCheckIn
        {
            Username = Grant, Kind = RewireCheckInKinds.Morning, LocalDate = today, Energy = 6, Clarity = 7, Stress = 4,
            PrimaryObjective = "Ship the invoice fix", AnticipatedLoops = scope.Name
        });
        morning.Recommendation.Should().Contain("Ambition-driven scope expansion").And.Contain("If discovering a new feature, then I will")
            .And.Contain(scope.Reinforcement);

        var again = await f.Rewire.SaveCheckInAsync(Grant, new RewireCheckIn { Username = Grant, Kind = RewireCheckInKinds.Morning, LocalDate = today, Energy = 2 });
        again.Id.Should().Be(morning.Id, "editing keeps the same check-in");
        again.Recommendation.Should().Contain("Keep it small today", "low energy scales the exercise down");
        (await f.Db.RewireCheckIns.CountAsync()).Should().Be(1);

        await FluentActions.Awaiting(() => f.Rewire.SaveCheckInAsync(Grant, new RewireCheckIn { Username = Grant, Kind = "Night", LocalDate = today })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => f.Rewire.SaveCheckInAsync(Grant, new RewireCheckIn { Username = Grant, Kind = RewireCheckInKinds.Midday, LocalDate = today, Stress = 11 })).Should().ThrowAsync<ArgumentException>();

        var evening = await f.Rewire.SaveCheckInAsync(Grant, new RewireCheckIn { Username = Grant, Kind = RewireCheckInKinds.Evening, LocalDate = today, ExerciseCompleted = false, WentWell = "Finished the fix" });
        evening.Recommendation.Should().Contain("Went well: Finished the fix").And.Contain("not a reset");
        (await f.Rewire.GetCheckInAsync(Other, today, RewireCheckInKinds.Evening)).Should().BeNull();
    }

    [Fact]
    public async Task Events_ShouldTakeTheirLocalDateFromThePersonsZone()
    {
        await using var f = await Fixture.CreateAsync();
        // 03:00 UTC on the 15th is 22:00 on the 14th in New York.
        var entry = await f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "late idea", OccurredAt = new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero) });
        entry.LocalDate.Should().Be(new DateOnly(2026, 12, 14));
        RewireTime.Today(new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero), "Not/AZone").Should().Be(new DateOnly(2026, 12, 15), "an unknown zone falls back to UTC");
    }

    // ---- Journal and interventions ------------------------------------------------------------

    [Fact]
    public async Task Intervention_ShouldRecordTheOutcome_AndNecessaryAnalysisIsNeverAnAttempt()
    {
        await using var f = await Fixture.CreateAsync();
        var loop = (await f.Rewire.ListLoopsAsync(Grant))[2];

        var redirected = await f.Rewire.SaveEventAsync(Grant, new RewireEvent
        {
            Username = Grant, LoopId = loop.Id, Trigger = "Two libraries look equally good", InterruptionAttempted = true,
            ReplacementBehavior = loop.ReplacementBehavior, NextAction = "Pick the first one", ReplacementPerformed = true, Effectiveness = 4, RecoveryMinutes = 5
        });
        redirected.ReplacementPerformed.Should().BeTrue();
        redirected.OccurredAtUnixSeconds.Should().Be(f.Clock.GetUtcNow().ToUnixTimeSeconds());

        var necessary = await f.Rewire.SaveEventAsync(Grant, new RewireEvent
        {
            Username = Grant, LoopId = loop.Id, Trigger = "Reviewing a contract", AnalysisNecessary = true, InterruptionAttempted = true, ReplacementPerformed = true
        });
        necessary.InterruptionAttempted.Should().BeFalse();
        necessary.ReplacementPerformed.Should().BeFalse();

        var noAttempt = await f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "x", ReplacementPerformed = true });
        noAttempt.ReplacementPerformed.Should().BeFalse("a replacement is only performed as part of an attempt");

        await FluentActions.Awaiting(() => f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "" })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "x", Effectiveness = 6 })).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Journal_ShouldBeInvisibleAndUntouchableToAnyoneElse()
    {
        await using var f = await Fixture.CreateAsync();
        var mine = await f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "private" });
        var othersLoop = (await f.Rewire.ListLoopsAsync(Other))[0];

        (await f.Rewire.GetEventAsync(Other, mine.Id)).Should().BeNull();
        (await f.Rewire.ListEventsAsync(Other)).Should().BeEmpty();
        (await f.Rewire.DeleteEventAsync(Other, mine.Id)).Should().BeFalse();
        await f.Rewire.SaveEventAsync(Other, new RewireEvent { Id = mine.Id, Username = Grant, Trigger = "overwritten" });
        (await f.Rewire.GetEventAsync(Grant, mine.Id))!.Trigger.Should().Be("private");
        await FluentActions.Awaiting(() => f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "x", LoopId = othersLoop.Id }))
            .Should().ThrowAsync<ArgumentException>("another person's loop can't be linked");
        await FluentActions.Awaiting(() => f.Coach.StartAsync(Other, "Debug", mine.Id)).Should().ThrowAsync<ArgumentException>();
        (await f.Rewire.DeleteEventAsync(Grant, mine.Id)).Should().BeTrue();
    }

    // ---- Program ------------------------------------------------------------------------------

    [Fact]
    public async Task Program_ShouldEnrollThirtyDays_AndCountDaysFromTheStart()
    {
        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);

        var state = await f.Programs.EnrollAsync(Grant, RewireSeed.ThirtyDay.Key, today.AddDays(-2));

        state.Assignments.Should().HaveCount(30);
        state.ProgramDay.Should().Be(3);
        state.Today!.DayNumber.Should().Be(3);
        state.Today.Title.Should().Be("Eight minutes of action before research");
        state.Today.PhaseName.Should().Be("Self-awareness and baseline");
        state.Overdue.Should().HaveCount(2, "missed days stay open; nothing resets");
        state.Assignments.Single(a => a.DayNumber == 30).ScheduledDate.Should().Be(today.AddDays(27));

        await FluentActions.Awaiting(() => f.Programs.EnrollAsync(Grant, RewireSeed.ThirtyDay.Key, today)).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => f.Programs.EnrollAsync(Grant, "nope", today)).Should().ThrowAsync<ArgumentException>();
        (await f.Programs.GetCurrentAsync(Other)).Should().BeNull();
    }

    [Fact]
    public async Task PauseAndResume_ShouldFreezeTheDay_AndMoveOnlyPendingExercisesPastThePause()
    {
        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);
        var state = await f.Programs.EnrollAsync(Grant, RewireSeed.ThirtyDay.Key, today);
        await f.Programs.CompleteAsync(Grant, state.Today!.Id, "did it", 4);

        f.Clock.Advance(TimeSpan.FromDays(1));
        await f.Programs.PauseAsync(Grant);
        f.Clock.Advance(TimeSpan.FromDays(3));
        (await f.Programs.GetCurrentAsync(Grant))!.ProgramDay.Should().Be(2, "a pause freezes the count");
        (await f.Programs.GetCurrentAsync(Grant))!.Today.Should().BeNull("nothing is due while paused");

        await f.Programs.ResumeAsync(Grant);
        var resumed = (await f.Programs.GetCurrentAsync(Grant))!;
        resumed.Enrollment.PausedDays.Should().Be(3);
        resumed.ProgramDay.Should().Be(2);
        resumed.Today!.DayNumber.Should().Be(2);
        resumed.Assignments.Single(a => a.DayNumber == 1).ScheduledDate.Should().Be(today, "completed history never moves");
        resumed.Assignments.Single(a => a.DayNumber == 2).OriginalDate.Should().Be(today.AddDays(1));
        resumed.Assignments.Single(a => a.DayNumber == 30).ScheduledDate.Should().Be(today.AddDays(32));
        RewireProgramMath.DayOn(resumed.Enrollment, today.AddDays(4), 30).Should().Be(2);
    }

    [Fact]
    public async Task Exercises_ShouldCompleteSkipRescheduleAndAdapt_WithoutRewritingHistory()
    {
        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);
        var state = await f.Programs.EnrollAsync(Grant, RewireSeed.ThirtyDay.Key, today);
        var day1 = state.Assignments[0];
        var day2 = state.Assignments[1];
        var day3 = state.Assignments[2];

        await f.Programs.SkipAsync(Grant, day1.Id, "busy");
        await f.Programs.RescheduleAsync(Grant, day2.Id, today.AddDays(5));
        await FluentActions.Awaiting(() => f.Programs.RescheduleAsync(Grant, day3.Id, today.AddDays(-1))).Should().ThrowAsync<ArgumentException>();
        var replacement = await f.Programs.ReplaceAsync(Grant, day3.Id, RewireProgramService.EasierVersion(day3, "low energy"));
        await FluentActions.Awaiting(() => f.Programs.CompleteAsync(Other, replacement.Id, null, null)).Should().ThrowAsync<KeyNotFoundException>();
        await f.Programs.CompleteAsync(Grant, replacement.Id, "small but done", 5);

        var after = (await f.Programs.GetCurrentAsync(Grant))!;
        after.Assignments.Single(a => a.Id == day1.Id).Status.Should().Be(RewireAssignmentStatuses.Skipped);
        after.Assignments.Single(a => a.Id == day2.Id).ScheduledDate.Should().Be(today.AddDays(5));
        var original = after.Assignments.Single(a => a.Id == day3.Id);
        original.Status.Should().Be(RewireAssignmentStatuses.Replaced);
        original.Title.Should().Be(day3.Title, "the original exercise is kept as it was");
        after.Assignments.Single(a => a.Id == replacement.Id).ReplacesId.Should().Be(day3.Id);
        after.Assignments.Single(a => a.Id == replacement.Id).Effectiveness.Should().Be(5);
    }

    [Fact]
    public async Task FinishingEveryExercise_ShouldCompleteTheProgram_AndRestartKeepsHistory()
    {
        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);
        var state = await f.Programs.EnrollAsync(Grant, RewireSeed.Maintenance.Key, today);
        foreach (var a in state.Assignments) await f.Programs.CompleteAsync(Grant, a.Id, null, null);

        (await f.Programs.GetCurrentAsync(Grant)).Should().BeNull();
        (await f.Programs.HistoryAsync(Grant)).Single().Status.Should().Be(RewireStatuses.Completed);

        await f.Programs.EnrollAsync(Grant, RewireSeed.ThirtyDay.Key, today);
        var restarted = await f.Programs.RestartAsync(Grant);
        restarted.ProgramDay.Should().Be(1);
        (await f.Programs.HistoryAsync(Grant)).Select(e => e.Status).Should().BeEquivalentTo([RewireStatuses.Completed, RewireStatuses.Ended, RewireStatuses.Active]);
    }

    // ---- Analytics ----------------------------------------------------------------------------

    [Fact]
    public void Analytics_ShouldReportInsufficientData_ForZeroDenominators()
    {
        var day = new DateOnly(2026, 12, 14);
        var m = RewireAnalytics.Calculate(day.AddDays(-6), day, day, [], [], [], new Dictionary<Guid, string>());

        m.InterruptionRate.Should().BeNull();
        m.RedirectionRate.Should().BeNull();
        m.PracticeConsistency.Should().BeNull();
        m.MedianRecoveryMinutes.Should().BeNull();
        RewireAnalytics.Percent(m.InterruptionRate).Should().Be("Insufficient data");
        m.LoopFrequency.Should().BeEmpty();
        RewireWeeklyText.Interpret(m, null).Interpretation.Should().Contain("isn't enough recorded").And.Contain("doesn't mean fewer loops");
    }

    [Fact]
    public void Analytics_ShouldFollowTheDocumentedDefinitions()
    {
        var today = new DateOnly(2026, 12, 14);
        var loop = Guid.NewGuid();
        RewireEvent E(bool recognized, bool attempted, bool performed, bool necessary = false, int? recovery = null, string trigger = "New Feature") =>
            new() { Username = Grant, LoopId = loop, LocalDate = today, Recognized = recognized, InterruptionAttempted = attempted, ReplacementPerformed = performed, AnalysisNecessary = necessary, RecoveryMinutes = recovery, Trigger = trigger };
        var events = new[]
        {
            E(true, true, true, recovery: 10), E(true, true, false, recovery: 20), E(true, false, false, trigger: "new feature."),
            E(true, false, false), E(false, false, false), E(true, false, false, necessary: true, recovery: 400)
        };
        RewireAssignment A(int offset, string status, string category = "Execution", int? effect = null, bool moved = false) =>
            new() { Username = Grant, ScheduledDate = today.AddDays(offset), OriginalDate = moved ? today.AddDays(offset - 2) : today.AddDays(offset), Status = status, Category = category, Effectiveness = effect };
        var assignments = new[]
        {
            A(-3, RewireAssignmentStatuses.Completed, effect: 4), A(-2, RewireAssignmentStatuses.Skipped), A(-1, RewireAssignmentStatuses.Pending, moved: true),
            A(-1, RewireAssignmentStatuses.Replaced), A(0, RewireAssignmentStatuses.Pending), A(1, RewireAssignmentStatuses.Pending)
        };
        var checkIns = new[]
        {
            new RewireCheckIn { Username = Grant, LocalDate = today, Kind = RewireCheckInKinds.Morning, Energy = 6, Stress = 4 },
            new RewireCheckIn { Username = Grant, LocalDate = today, Kind = RewireCheckInKinds.Midday, Energy = 4 }
        };

        var m = RewireAnalytics.Calculate(today.AddDays(-6), today.AddDays(1), today, events, assignments, checkIns, new Dictionary<Guid, string> { [loop] = "Scope" });

        m.RecognizedEvents.Should().Be(4, "unrecognized and necessary-analysis events aren't recognized loops");
        m.NecessaryAnalysisEvents.Should().Be(1);
        m.InterruptionRate.Should().Be(0.5);
        m.RedirectionRate.Should().Be(0.5);
        m.ExercisesEligible.Should().Be(3, "replaced, today's pending and future rows aren't eligible");
        m.PracticeConsistency.Should().BeApproximately(1 / 3.0, 1e-9);
        m.ExercisesSkipped.Should().Be(1);
        m.ExercisesMissed.Should().Be(1);
        m.ProgramRescheduled.Should().Be(1);
        m.MedianRecoveryMinutes.Should().Be(20);
        m.TriggerFrequency[0].Should().Be(new CountItem("new feature", 6), "triggers are normalized before counting");
        m.LoopFrequency.Single().Should().Be(new CountItem("Scope", 6));
        m.ExerciseEffectiveness.Single().Should().Be(new EffectivenessItem("Execution", 4, 1));
        m.CheckInTrend.Single().Energy.Should().Be(5);
        RewireAnalytics.Median([1, 2, 3, 4]).Should().Be(2.5);
    }

    [Fact]
    public async Task WeeklyReview_ShouldSeparateMetricsFromInterpretation_AndSaveOncePerWeek()
    {
        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);
        await f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "new framework", InterruptionAttempted = true, ReplacementPerformed = true });

        var draft = await f.Insights.DraftReviewAsync(Grant, today);
        draft.WeekStart.DayOfWeek.Should().Be(DayOfWeek.Monday);
        draft.MetricsSummary.Should().Contain("Recorded events: 1").And.Contain("Frequent triggers: new framework (1)");
        draft.InterpretationSource.Should().Be("rules");

        draft.Notes = "first try";
        var saved = await f.Insights.SaveReviewAsync(Grant, draft);
        draft.Notes = "edited";
        (await f.Insights.SaveReviewAsync(Grant, draft)).Id.Should().Be(saved.Id);
        (await f.Insights.ListReviewsAsync(Grant)).Single().Notes.Should().Be("edited");
        (await f.Insights.ListReviewsAsync(Other)).Should().BeEmpty();
        (await f.Insights.DeleteReviewAsync(Other, saved.Id)).Should().BeFalse();
    }

    // ---- Reminders ----------------------------------------------------------------------------

    [Fact]
    public void Reminders_ShouldBeDueInTheirWindow_OncePerDay_AndHonourDaylightSaving()
    {
        var settings = new RewireSettings { Username = Grant, TimeZoneId = "America/New_York" };
        var none = new RewireReminderState(new HashSet<string>(), false, true);

        // 14-12-26 is a Monday; 07:00 in New York is 12:00 UTC in winter.
        RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 14, 11, 59, 0, TimeSpan.Zero), none).Should().BeEmpty();
        var morning = RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero), none).Single();
        morning.Kind.Should().Be(RewireCheckInKinds.Morning);
        RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 14, 13, 30, 0, TimeSpan.Zero), none).Single().Id
            .Should().Be(morning.Id, "the same reminder has the same id all day, so it's never delivered twice");
        RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero), none).Single().Id.Should().NotBe(morning.Id);
        RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero),
            new RewireReminderState(new HashSet<string> { RewireCheckInKinds.Morning }, false, true)).Should().BeEmpty("done check-ins aren't reminded");

        // After the spring change (14-03-27), 07:00 New York is 11:00 UTC.
        RewireReminders.Due(settings, new DateTimeOffset(2027, 3, 15, 11, 0, 0, TimeSpan.Zero), none).Should().ContainSingle(r => r.Kind == RewireCheckInKinds.Morning);

        settings.RemindOnWeekends = false;
        RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero), none).Should().BeEmpty("Saturday, weekends off");
        settings.MorningReminder = false;
        RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero), none).Should().BeEmpty();

        var sunday = new RewireReminderState(new HashSet<string>(), true, false);
        settings.RemindOnWeekends = true;
        RewireReminders.Due(settings, new DateTimeOffset(2026, 12, 20, 17, 0, 0, TimeSpan.Zero), sunday).Select(r => r.Kind)
            .Should().BeEquivalentTo([RewireCheckInKinds.Midday, "Exercise", "Weekly"]);
    }

    // 15-12-26: reminders reach the phone. The sweep raises a reminder in the 15 minutes after it
    // comes due (once per run; WebPushDispatcher pushes each id once), never for an inactive account
    // or someone who hasn't opened Rewire, and not again for an old one after a restart.
    [Fact]
    public async Task ReminderSweep_ShouldRaiseFreshReminders_ForActivePeopleWhoUseRewire()
    {
        await using var f = await Fixture.CreateAsync();
        f.Db.AppUsers.Add(new AppUser { Username = Grant, Role = AppRoles.Admin, PasswordHash = "x", CreatedBy = "system" });
        f.Db.AppUsers.Add(new AppUser { Username = Other, Role = AppRoles.Admin, PasswordHash = "x", CreatedBy = "system", IsActive = false });
        await f.Db.SaveChangesAsync();
        await f.Rewire.GetSettingsAsync(Grant);
        await f.Rewire.GetSettingsAsync(Other);
        var services = new ServiceCollection().AddSingleton<IAppDbContext>(f.Db).AddSingleton(f.Rewire).BuildServiceProvider();
        var sweep = new GwsBusinessSuite.Infrastructure.Services.RewireReminderSweep(services.GetRequiredService<IServiceScopeFactory>(),
            f.Clock, NullLogger<GwsBusinessSuite.Infrastructure.Services.RewireReminderSweep>.Instance);
        var raised = new List<(string Who, GwsBusinessSuite.Application.AdminPortal.InboxItem Item)>();
        sweep.Due += (who, item) => raised.Add((who, item));

        f.Clock.Set(new DateTimeOffset(2026, 12, 14, 12, 5, 0, TimeSpan.Zero)); // 07:05 in New York: morning just due
        (await sweep.SweepAsync()).Should().Be(1);
        raised.Should().ContainSingle();
        raised[0].Who.Should().Be(Grant, "an inactive account gets nothing");
        raised[0].Item.Kind.Should().Be("rewire");
        raised[0].Item.NavigateTo.Should().Be("/admin/rewire/check-in?kind=Morning");

        f.Clock.Set(new DateTimeOffset(2026, 12, 14, 12, 40, 0, TimeSpan.Zero)); // still due, but 40 minutes old
        (await sweep.SweepAsync()).Should().Be(0, "an old reminder isn't pushed again after a restart; the bell still has it");
    }

    [Fact]
    public async Task DueReminders_ShouldBeEmptyUntilThePersonHasOpenedRewire()
    {
        await using var f = await Fixture.CreateAsync();
        f.Clock.Set(new DateTimeOffset(2026, 12, 14, 12, 30, 0, TimeSpan.Zero));
        (await f.Rewire.DueRemindersAsync(Grant)).Should().BeEmpty();
        (await f.Db.RewireSettings.CountAsync()).Should().Be(0, "the bell never creates Rewire data");

        await f.Rewire.GetSettingsAsync(Grant);
        (await f.Rewire.DueRemindersAsync(Grant)).Should().ContainSingle(r => r.Kind == RewireCheckInKinds.Morning);
        await f.Rewire.SaveCheckInAsync(Grant, new RewireCheckIn { Username = Grant, Kind = RewireCheckInKinds.Morning, LocalDate = await f.Rewire.TodayAsync(Grant) });
        (await f.Rewire.DueRemindersAsync(Grant)).Should().BeEmpty();
    }

    // ---- Coaching and AI ----------------------------------------------------------------------

    [Fact]
    public async Task Coach_ShouldFallBackToTheBuiltInGuide_WhenTheModelIsUnavailable()
    {
        await using var f = await Fixture.CreateAsync();
        f.Ollama.Throw = true;
        var session = await f.Coach.StartAsync(Grant, "Interrupt");

        var reply = await f.Coach.SendAsync(Grant, session.Id, "I keep comparing frameworks", includeHistory: false);

        reply.UsedModel.Should().BeFalse();
        reply.Message.Source.Should().Be("rules");
        reply.Message.Content.Should().Contain("smallest useful next action");
        reply.Notice.Should().Contain("couldn't be reached");
        (await f.Coach.MessagesAsync(Grant, session.Id)).Select(m => m.Role).Should().Equal("user", "coach");
        (await f.Coach.MessagesAsync(Other, session.Id)).Should().BeEmpty();
        await FluentActions.Awaiting(() => f.Coach.SendAsync(Other, session.Id, "hi", false)).Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task Coach_ShouldNotCallTheModelWhenAiIsOff_AndShareHistoryOnlyWhenAllowedAndAsked()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "secret trigger text" });
        var settings = await f.Rewire.GetSettingsAsync(Grant);
        var session = await f.Coach.StartAsync(Grant, "Report");

        await f.Coach.SendAsync(Grant, session.Id, "How am I doing?", includeHistory: true);
        f.Ollama.LastPrompt.Should().NotContain("secret trigger text", "history sharing is off in settings by default");
        f.Ollama.LastSystem.Should().Contain("Do not diagnose psychological or neurological conditions");

        settings.AiIncludeHistory = true;
        await f.Rewire.SaveSettingsAsync(Grant, settings);
        await f.Coach.SendAsync(Grant, session.Id, "And now?", includeHistory: false);
        f.Ollama.LastPrompt.Should().NotContain("secret trigger text", "not asked for this message");
        var withHistory = await f.Coach.SendAsync(Grant, session.Id, "With history?", includeHistory: true);
        f.Ollama.LastPrompt.Should().Contain("secret trigger text").And.Contain("<user_records>");
        withHistory.UsedModel.Should().BeTrue();

        settings.AiEnabled = false;
        await f.Rewire.SaveSettingsAsync(Grant, settings);
        var calls = f.Ollama.Calls;
        var off = await f.Coach.SendAsync(Grant, session.Id, "Offline?", includeHistory: true);
        f.Ollama.Calls.Should().Be(calls);
        off.Message.Source.Should().Be("rules");
    }

    [Fact]
    public async Task StructuredModelOutput_ShouldBeValidatedBeforeItIsOffered()
    {
        RewireAiParsing.TryParseExercise("<think>hmm</think>```json\n{\"title\":\"Two-minute start\",\"instructions\":\"Start for two minutes.\",\"minutes\":2,\"category\":\"execution\",\"reason\":\"small\"}\n```", out var ok).Should().BeTrue();
        ok.Category.Should().Be("Execution");
        RewireAiParsing.TryParseExercise("{\"title\":\"\",\"instructions\":\"x\"}", out _).Should().BeFalse();
        RewireAiParsing.TryParseExercise("{\"title\":\"x\",\"instructions\":\"y\",\"minutes\":500}", out _).Should().BeFalse();
        RewireAiParsing.TryParseExercise("not json at all", out _).Should().BeFalse();
        RewireAiParsing.TryParseExercise("{\"title\": 3, \"instructions\": \"y\"}", out _).Should().BeFalse();

        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);
        var assignment = (await f.Programs.EnrollAsync(Grant, RewireSeed.ThirtyDay.Key, today)).Today!;
        f.Ollama.Reply = "Sure! Here's an idea: do less.";
        var (fallback, fromModel) = await f.Coach.SuggestAdaptationAsync(Grant, assignment, "low energy");
        fromModel.Should().BeFalse("an invalid answer falls back to the built-in rule");
        fallback.Title.Should().StartWith("Smaller step:");

        f.Ollama.Reply = "{\"title\":\"Four minutes of action\",\"instructions\":\"Set a timer for four minutes and build something.\",\"minutes\":4,\"category\":\"Execution\",\"reason\":\"Low energy\"}";
        var (adapted, modelUsed) = await f.Coach.SuggestAdaptationAsync(Grant, assignment, "low energy");
        modelUsed.Should().BeTrue();
        adapted.Minutes.Should().Be(4);
        (await f.Programs.GetCurrentAsync(Grant))!.Today!.Id.Should().Be(assignment.Id, "a suggestion changes nothing until accepted");
    }

    // ---- Export and deletion ------------------------------------------------------------------

    [Fact]
    public async Task ExportAndDelete_ShouldCoverOnlyThePersonsOwnRecords()
    {
        await using var f = await Fixture.CreateAsync();
        var today = await f.Rewire.TodayAsync(Grant);
        await f.Rewire.SaveEventAsync(Grant, new RewireEvent { Username = Grant, Trigger = "grant trigger" });
        await f.Rewire.SaveEventAsync(Other, new RewireEvent { Username = Other, Trigger = "other trigger" });
        await f.Programs.EnrollAsync(Grant, RewireSeed.ThirtyDay.Key, today);
        var goal = await f.Rewire.SaveGoalAsync(Grant, new RewireGoal { Username = Grant, Kind = RewireGoalKinds.Habit, Title = "Backlog ideas", TargetPerWeek = 5 });
        (await f.Rewire.TogglePracticeAsync(Grant, goal.Id)).Should().BeTrue();
        var session = await f.Coach.StartAsync(Grant, "Reflect");
        await f.Coach.SendAsync(Grant, session.Id, "today", false);

        var json = await f.Rewire.ExportJsonAsync(Grant);
        json.Should().Contain("grant trigger").And.Contain("Backlog ideas").And.Contain("\"assignments\"").And.NotContain("other trigger");

        var removed = await f.Rewire.DeleteAllAsync(Grant);
        removed.Should().BeGreaterThan(40);
        (await f.Db.RewireEvents.Where(e => e.Username == Grant).CountAsync()).Should().Be(0);
        (await f.Db.RewireAssignments.CountAsync()).Should().Be(0);
        (await f.Db.RewireCoachMessages.CountAsync()).Should().Be(0);
        (await f.Db.RewireSettings.CountAsync(s => s.Username == Grant)).Should().Be(0);
        (await f.Rewire.ListEventsAsync(Other)).Single().Trigger.Should().Be("other trigger");
    }

    [Fact]
    public async Task Goals_ShouldLogPracticeOncePerDay_AndRejectAnotherPersonsGoal()
    {
        await using var f = await Fixture.CreateAsync();
        var goal = await f.Rewire.SaveGoalAsync(Grant, new RewireGoal { Username = Grant, Title = "One low-risk decision daily" });

        (await f.Rewire.TogglePracticeAsync(Grant, goal.Id)).Should().BeTrue();
        (await f.Rewire.TogglePracticeAsync(Grant, goal.Id)).Should().BeFalse("pressing again for the same day removes it");
        await FluentActions.Awaiting(() => f.Rewire.TogglePracticeAsync(Other, goal.Id)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => f.Rewire.SaveGoalAsync(Grant, new RewireGoal { Username = Grant, Title = "x", TargetPerWeek = 0 })).Should().ThrowAsync<ArgumentException>();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private SqliteConnection _connection = null!;
        public ApplicationDbContext Db { get; private set; } = null!;
        // 14:00 UTC = 09:00 in New York (the default zone), Monday 14-12-26.
        public Clock Clock { get; } = new(new DateTimeOffset(2026, 12, 14, 14, 0, 0, TimeSpan.Zero));
        public FakeOllama Ollama { get; } = new();
        public RewireService Rewire { get; private set; } = null!;
        public RewireProgramService Programs { get; private set; } = null!;
        public RewireInsightsService Insights { get; private set; } = null!;
        public RewireCoachService Coach { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture { _connection = new SqliteConnection("Data Source=:memory:") };
            await f._connection.OpenAsync();
            f.Db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(f._connection).Options);
            await f.Db.Database.EnsureCreatedAsync();
            f.Rewire = new RewireService(f.Db, f.Clock);
            f.Programs = new RewireProgramService(f.Db, f.Rewire, f.Clock);
            f.Insights = new RewireInsightsService(f.Db, f.Rewire);
            f.Coach = new RewireCoachService(f.Db, f.Rewire, f.Ollama, Options.Create(new ContentStudioOptions()),
                Options.Create(new ServerAiOptions()), f.Clock, NullLogger<RewireCoachService>.Instance);
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
        public void Set(DateTimeOffset value) => _now = value;
    }

    private sealed class FakeOllama : IOllamaService
    {
        public bool Throw { get; set; }
        public string Reply { get; set; } = "Name the trigger, then take one small step.";
        public string LastPrompt { get; private set; } = string.Empty;
        public string LastSystem { get; private set; } = string.Empty;
        public int Calls { get; private set; }

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            Calls++;
            LastSystem = systemPrompt;
            LastPrompt = userPrompt;
            if (Throw) throw new HttpRequestException("connection refused");
            return Task.FromResult(Reply);
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return await GenerateAsync(model, systemPrompt, userPrompt, ct);
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => Task.FromResult(string.Empty);
    }
}
