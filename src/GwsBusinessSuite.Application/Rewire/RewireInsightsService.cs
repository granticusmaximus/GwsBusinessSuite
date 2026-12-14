using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Rewire;

// Analytics and weekly reviews from the person's own records (14-12-26). Nothing here is estimated or
// filled in: a metric without enough records says so.
public sealed class RewireInsightsService(IAppDbContext db, RewireService rewire)
{
    public async Task<RewireMetrics> MetricsAsync(string username, DateOnly from, DateOnly to, Guid? loopId = null, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        if (to < from) (from, to) = (to, from);
        var today = await rewire.TodayAsync(owner, ct);
        var events = await db.RewireEvents.AsNoTracking().Where(e => e.Username == owner && e.LocalDate >= from && e.LocalDate <= to).ToListAsync(ct);
        if (loopId is { } id) events = events.Where(e => e.LoopId == id).ToList();
        var assignments = await db.RewireAssignments.AsNoTracking().Where(a => a.Username == owner && a.ScheduledDate >= from && a.ScheduledDate <= to).ToListAsync(ct);
        var checkIns = await db.RewireCheckIns.AsNoTracking().Where(c => c.Username == owner && c.LocalDate >= from && c.LocalDate <= to).ToListAsync(ct);
        var loopNames = await db.RewireLoops.AsNoTracking().Where(l => l.Username == owner).ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        return RewireAnalytics.Calculate(from, to, today, events, assignments, checkIns, loopNames);
    }

    public async Task<IReadOnlyList<RewireWeeklyReview>> ListReviewsAsync(string username, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        return await db.RewireWeeklyReviews.AsNoTracking().Where(r => r.Username == owner).OrderByDescending(r => r.WeekStart).ToListAsync(ct);
    }

    // Builds an unsaved review for the week: calculated metrics plus a rule-based reading. The page
    // shows it for editing; SaveReviewAsync keeps it.
    public async Task<RewireWeeklyReview> DraftReviewAsync(string username, DateOnly weekStart, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        weekStart = RewireTime.WeekStart(weekStart);
        var week = await MetricsAsync(owner, weekStart, weekStart.AddDays(6), ct: ct);
        var previous = await MetricsAsync(owner, weekStart.AddDays(-7), weekStart.AddDays(-1), ct: ct);
        var today = await rewire.TodayAsync(owner, ct);
        var daysSoFar = Math.Clamp(today.DayNumber - weekStart.DayNumber + 1, 0, 7);
        var (interpretation, adjustments, focus) = RewireWeeklyText.Interpret(week, previous);
        var evenings = await db.RewireCheckIns.AsNoTracking()
            .Where(c => c.Username == owner && c.Kind == RewireCheckInKinds.Evening && c.LocalDate >= weekStart && c.LocalDate <= weekStart.AddDays(6))
            .OrderBy(c => c.LocalDate).ToListAsync(ct);
        var middays = await db.RewireCheckIns.AsNoTracking()
            .Where(c => c.Username == owner && c.Kind == RewireCheckInKinds.Midday && c.LocalDate >= weekStart && c.LocalDate <= weekStart.AddDays(6) && c.Obstacles != null)
            .OrderBy(c => c.LocalDate).ToListAsync(ct);
        var existing = await db.RewireWeeklyReviews.AsNoTracking().FirstOrDefaultAsync(r => r.Username == owner && r.WeekStart == weekStart, ct);
        return new RewireWeeklyReview
        {
            Id = existing?.Id ?? Guid.Empty,
            Username = owner,
            WeekStart = weekStart,
            MetricsSummary = RewireWeeklyText.Metrics(week, daysSoFar * 3),
            Interpretation = interpretation,
            InterpretationSource = "rules",
            Successes = Join(evenings.Select(e => e.WentWell)),
            Obstacles = Join(middays.Select(m => m.Obstacles)),
            Adjustments = adjustments,
            NextFocus = focus,
            Notes = existing?.Notes
        };
    }

    public async Task<RewireWeeklyReview> SaveReviewAsync(string username, RewireWeeklyReview input, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var weekStart = RewireTime.WeekStart(input.WeekStart);
        var review = await db.RewireWeeklyReviews.FirstOrDefaultAsync(r => r.Username == owner && r.WeekStart == weekStart, ct);
        if (review is null)
        {
            review = new RewireWeeklyReview { Username = owner, CreatedBy = owner, WeekStart = weekStart };
            db.RewireWeeklyReviews.Add(review);
        }
        else rewire.Touch(review, owner);
        review.MetricsSummary = RewireService.Clip(input.MetricsSummary);
        review.Interpretation = RewireService.ClipOrNull(input.Interpretation);
        review.InterpretationSource = input.InterpretationSource == "model" ? "model" : "rules";
        review.Successes = RewireService.ClipOrNull(input.Successes);
        review.Obstacles = RewireService.ClipOrNull(input.Obstacles);
        review.Adjustments = RewireService.ClipOrNull(input.Adjustments);
        review.NextFocus = RewireService.ClipOrNull(input.NextFocus);
        review.Notes = RewireService.ClipOrNull(input.Notes);
        await db.SaveChangesAsync(ct);
        return review;
    }

    public async Task<bool> DeleteReviewAsync(string username, Guid id, CancellationToken ct = default)
    {
        var owner = RewireService.Owner(username);
        var review = await db.RewireWeeklyReviews.FirstOrDefaultAsync(r => r.Id == id && r.Username == owner, ct);
        if (review is null) return false;
        db.RewireWeeklyReviews.Remove(review);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string? Join(IEnumerable<string?> parts)
    {
        var list = parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToList();
        return list.Count == 0 ? null : string.Join("\n", list.Select(p => "• " + p));
    }
}
