using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Growth;

public sealed class GrowthAnalyticsService(
    IAppDbContext db,
    IAnalyticsGeoLocationResolver? geoLocationResolver = null) : IGrowthAnalyticsService
{
    private static readonly HashSet<string> ReservedEvents =
        new([WebAnalyticsEventNames.PageView, WebAnalyticsEventNames.Engagement, WebAnalyticsEventNames.Purchase], StringComparer.OrdinalIgnoreCase);

    // Every reporting query below pulls the full matching WebAnalyticsEvents range into memory
    // (Trend/Breakdown/Funnel/Goal aggregation all run in-process over the materialized list) -
    // there's no row cap the way AffiliateAnalytics has, because capping rows here would
    // silently corrupt the aggregate numbers rather than just shorten a list. Clamping the
    // *range width* instead keeps the query genuinely bounded without that correctness risk.
    // 400 days matches the "Web analytics" PrivacyRetentionPolicy default, so this also never
    // asks for more history than the stated retention policy keeps around anyway.
    private const int MaxDashboardRangeDays = 400;

    private static (long FromUnix, long ToUnix) ClampRange(DateTimeOffset from, DateTimeOffset to)
    {
        var toUnix = to.ToUnixTimeSeconds();
        var fromUnix = from.ToUnixTimeSeconds();
        var minFromUnix = toUnix - (long)TimeSpan.FromDays(MaxDashboardRangeDays).TotalSeconds;
        return (Math.Max(fromUnix, minFromUnix), toUnix);
    }

    public async Task RecordAsync(
        WebAnalyticsEventInput input,
        string? userAgent,
        System.Net.IPAddress? remoteAddress = null,
        CancellationToken cancellationToken = default)
    {
        var eventName = Clean(input.EventName, 64).ToLowerInvariant();
        if (eventName.Length == 0 || (!ReservedEvents.Contains(eventName) && !IsValidCustomEvent(eventName)))
        {
            throw new ArgumentException("Invalid analytics event name.", nameof(input));
        }
        if (string.IsNullOrWhiteSpace(input.VisitorKey) || string.IsNullOrWhiteSpace(input.SessionKey))
        {
            throw new ArgumentException("Analytics session identifiers are required.", nameof(input));
        }

        var path = NormalizePath(input.Path);
        if (path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var referrerHost = string.Empty;
        if (Uri.TryCreate(input.Referrer, UriKind.Absolute, out var referrer))
        {
            referrerHost = Clean(referrer.Host, 160);
        }

        // Auditable bot & referrer-spam exclusion rules (GWS 1.0 Analytics Phase 3).
        // Zero raw IP or raw user-agent is persisted in the exclusion log.
        var enabledRules = await db.AnalyticsExclusionRules
            .Where(r => r.IsEnabled)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
        var matchedRule = enabledRules.FirstOrDefault(rule => MatchesExclusionRule(rule, userAgent, referrerHost, path));
        if (matchedRule is not null)
        {
            var excludedAt = DateTimeOffset.UtcNow;
            matchedRule.HitCount++;
            matchedRule.UpdatedAt = excludedAt;
            await db.AnalyticsExclusionLogs.AddAsync(new AnalyticsExclusionLog
            {
                RuleId = matchedRule.Id,
                RuleType = matchedRule.RuleType,
                MatchedPattern = matchedRule.Pattern,
                EventName = eventName,
                Path = path,
                ReferrerHost = referrerHost,
                CreatedAt = excludedAt,
                OccurredAtUnixSeconds = excludedAt.ToUnixTimeSeconds(),
                CreatedBy = "public-analytics"
            }, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var conversionId = Clean(input.ConversionId, 120);
        if (conversionId.Length > 0)
        {
            var duplicate = await db.WebAnalyticsEvents.AsNoTracking()
                .AnyAsync(item => item.ConversionId == conversionId, cancellationToken);
            if (duplicate) return;
        }

        decimal? revenueAmount = input.RevenueAmount is { } rawAmount && rawAmount > 0
            ? Math.Round(Math.Clamp(rawAmount, 0m, 10_000_000m), 2)
            : null;
        var currencyCode = revenueAmount.HasValue
            ? NormalizeCurrency(input.CurrencyCode)
            : string.Empty;

        var (device, browser) = Classify(userAgent);
        // Geography is a page-view dimension. Avoid repeating the transient lookup for
        // engagement pings and custom events that never participate in the geo reports.
        var location = eventName == WebAnalyticsEventNames.PageView
            ? geoLocationResolver?.Resolve(remoteAddress)
            : null;
        var now = DateTimeOffset.UtcNow;
        await db.WebAnalyticsEvents.AddAsync(new WebAnalyticsEvent
        {
            EventName = eventName,
            VisitorKey = Clean(input.VisitorKey, 64),
            SessionKey = Clean(input.SessionKey, 64),
            Path = path,
            PageTitle = Clean(input.PageTitle, 180),
            ReferrerHost = referrerHost,
            Source = Clean(input.Source, 100),
            Medium = Clean(input.Medium, 100),
            Campaign = Clean(input.Campaign, 120),
            DeviceType = device,
            BrowserFamily = browser,
            CountryCode = Clean(location?.CountryCode, 8).ToUpperInvariant(),
            CountryName = Clean(location?.CountryName, 100),
            RegionCode = Clean(location?.RegionCode, 16).ToUpperInvariant(),
            RegionName = Clean(location?.RegionName, 120),
            EngagementSeconds = Math.Clamp(input.EngagementSeconds, 0, 86_400),
            RevenueAmount = revenueAmount,
            CurrencyCode = currencyCode,
            ConversionId = conversionId,
            CreatedAt = now,
            OccurredAtUnixSeconds = now.ToUnixTimeSeconds(),
            CreatedBy = "public-analytics"
        }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<GrowthAnalyticsDashboard> GetDashboardAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        Guid? segmentId = null,
        int breakdownLimit = 12,
        CancellationToken cancellationToken = default)
    {
        var (fromUnix, toUnix) = ClampRange(from, to);
        var rangeSeconds = Math.Max(1, toUnix - fromUnix);
        var comparisonFromUnix = fromUnix - rangeSeconds;
        var reportEvents = await db.WebAnalyticsEvents.AsNoTracking()
            .Where(item => item.OccurredAtUnixSeconds >= comparisonFromUnix && item.OccurredAtUnixSeconds < toUnix)
            .ToListAsync(cancellationToken);
        var events = reportEvents
            .Where(item => item.OccurredAtUnixSeconds >= fromUnix)
            .ToList();
        var comparisonEvents = reportEvents
            .Where(item => item.OccurredAtUnixSeconds < fromUnix)
            .ToList();
        if (segmentId is { } selectedSegmentId)
        {
            var segment = await db.AnalyticsSegments.AsNoTracking()
                .Include(item => item.Rules)
                .FirstOrDefaultAsync(item => item.Id == selectedSegmentId, cancellationToken)
                ?? throw new InvalidOperationException("The selected audience segment no longer exists.");
            events = ApplySegment(events, segment);
            comparisonEvents = ApplySegment(comparisonEvents, segment);
        }
        var pageViews = events.Where(item => item.EventName == WebAnalyticsEventNames.PageView).ToList();
        var sessions = pageViews.GroupBy(item => item.SessionKey).ToList();
        var journeyReport = BuildJourneyReport(pageViews, breakdownLimit);
        var sessionKeys = sessions.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var engagement = events.Where(item => item.EventName == WebAnalyticsEventNames.Engagement).ToList();
        var visitors = pageViews.Select(item => item.VisitorKey).Distinct(StringComparer.Ordinal).Count();
        var bounceRate = BounceRate(sessions);
        var averageEngagement = AverageEngagement(engagement);
        var comparisonMetrics = BuildHeadlineMetrics(comparisonEvents);
        var nowCutoff = DateTimeOffset.UtcNow.AddMinutes(-5);
        var goalDefinitions = await db.AnalyticsGoals.AsNoTracking()
            .OrderBy(item => item.Name)
            .ToListAsync(cancellationToken);
        var goalReport = BuildGoalReport(goalDefinitions, events, sessionKeys);
        var activeGoals = goalReport.Goals.Where(item => item.IsActive).ToList();
        var funnelDefinitions = await db.AnalyticsFunnels.AsNoTracking()
            .Include(item => item.Steps)
            .OrderBy(item => item.Name)
            .ToListAsync(cancellationToken);
        var annotationFrom = DateOnly.FromDateTime(from.UtcDateTime);
        var annotationThrough = DateOnly.FromDateTime(to.AddTicks(-1).UtcDateTime);
        var annotationFromUnix = AnnotationDateToUnix(annotationFrom);
        var annotationToUnix = AnnotationDateToUnix(annotationThrough.AddDays(1));
        var annotationRows = await db.AnalyticsAnnotations.AsNoTracking()
            .Where(item => item.OccurredOnUnixSeconds >= annotationFromUnix
                && item.OccurredOnUnixSeconds < annotationToUnix)
            .ToListAsync(cancellationToken);
        var annotations = annotationRows
            .OrderBy(item => item.OccurredOnUnixSeconds)
            .ThenBy(item => item.CreatedAt)
            .Select(item => new AnalyticsAnnotationView(
                item.Id,
                AnnotationDateFromUnix(item.OccurredOnUnixSeconds),
                item.Note))
            .ToList();
        var retention = await BuildRetentionAsync(pageViews, from, to, cancellationToken);
        var revenueEvents = events.Where(item => item.RevenueAmount is > 0m).ToList();
        var totalRevenue = revenueEvents.Sum(item => item.RevenueAmount ?? 0m);
        var orderCount = revenueEvents.Count;
        var averageOrderValue = orderCount == 0 ? 0m : Math.Round(totalRevenue / orderCount, 2);
        var revenueBySource = revenueEvents
            .GroupBy(item => !string.IsNullOrWhiteSpace(item.Source)
                ? item.Source
                : string.IsNullOrWhiteSpace(item.ReferrerHost) ? "Direct" : item.ReferrerHost,
                StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var sum = group.Sum(x => x.RevenueAmount ?? 0m);
                var count = group.Count();
                return new AnalyticsRevenueRow(group.Key, sum, count, count == 0 ? 0m : Math.Round(sum / count, 2));
            })
            .OrderByDescending(row => row.Revenue)
            .ThenBy(row => row.Label, StringComparer.OrdinalIgnoreCase)
            .Take(breakdownLimit)
            .ToList();
        var excludedEventsCount = await db.AnalyticsExclusionLogs.AsNoTracking()
            .CountAsync(item => item.OccurredAtUnixSeconds >= fromUnix && item.OccurredAtUnixSeconds < toUnix, cancellationToken);
        var attributionSummary = await BuildAttributionSummaryAsync(annotationFrom, annotationThrough, pageViews, revenueEvents, cancellationToken);
        var retentionDays = await GetRetentionDaysAsync(cancellationToken);

        return new GrowthAnalyticsDashboard
        {
            Visitors = visitors,
            PageViews = pageViews.Count,
            Sessions = sessions.Count,
            BounceRate = bounceRate,
            ViewsPerSession = sessions.Count == 0 ? 0 : Math.Round(pageViews.Count / (decimal)sessions.Count, 2),
            AverageEngagement = averageEngagement,
            VisitorsNow = pageViews
                .Where(item => item.CreatedAt >= nowCutoff)
                .Select(item => item.VisitorKey)
                .Distinct(StringComparer.Ordinal)
                .Count(),
            TotalConversions = activeGoals.Sum(item => item.Conversions),
            OverallConversionRate = sessions.Count == 0
                ? 0
                : Math.Round(goalReport.ActiveConvertingSessions.Count * 100m / sessions.Count, 1),
            NewVisitors = retention.NewVisitors,
            ReturningVisitors = retention.ReturningVisitors,
            ReturningVisitorRate = retention.ReturningVisitorRate,
            VisitorsComparison = Compare(visitors, comparisonMetrics.Visitors),
            PageViewsComparison = Compare(pageViews.Count, comparisonMetrics.PageViews),
            BounceRateComparison = Compare(bounceRate, comparisonMetrics.BounceRate),
            AverageEngagementComparison = Compare(
                (decimal)averageEngagement.TotalSeconds,
                (decimal)comparisonMetrics.AverageEngagement.TotalSeconds),
            GeoLocationConfigured = geoLocationResolver?.IsConfigured == true,
            GeoAttribution = geoLocationResolver?.Attribution,
            RetentionPeriodLabel = retention.PeriodLabel,
            RetentionCohorts = retention.Cohorts,
            Trend = BuildTrend(pageViews, from, to),
            PreviousTrend = BuildTrend(comparisonEvents.Where(item => item.EventName == WebAnalyticsEventNames.PageView).ToList(),
                DateTimeOffset.FromUnixTimeSeconds(comparisonFromUnix), DateTimeOffset.FromUnixTimeSeconds(fromUnix)),
            TopPages = Breakdown(pageViews, item => item.Path, breakdownLimit),
            TopSources = Breakdown(pageViews, item =>
                !string.IsNullOrWhiteSpace(item.Source)
                    ? item.Source
                    : string.IsNullOrWhiteSpace(item.ReferrerHost) ? "Direct" : item.ReferrerHost, breakdownLimit),
            Campaigns = Breakdown(pageViews.Where(item => !string.IsNullOrWhiteSpace(item.Campaign)), item => item.Campaign, breakdownLimit),
            Devices = Breakdown(pageViews, item => item.DeviceType, breakdownLimit),
            Browsers = Breakdown(pageViews, item => item.BrowserFamily, breakdownLimit),
            Countries = Breakdown(
                pageViews.Where(item =>
                    !string.IsNullOrWhiteSpace(item.CountryCode)
                    || !string.IsNullOrWhiteSpace(item.CountryName)),
                item => CountryLabel(item), breakdownLimit),
            Regions = Breakdown(
                pageViews.Where(item =>
                    !string.IsNullOrWhiteSpace(item.RegionCode)
                    || !string.IsNullOrWhiteSpace(item.RegionName)),
                item => RegionLabel(item), breakdownLimit),
            EntryPages = journeyReport.EntryPages,
            ExitPages = journeyReport.ExitPages,
            JourneyTransitions = journeyReport.Transitions,
            Journeys = journeyReport.Journeys,
            Annotations = annotations,
            Goals = goalReport.Goals,
            Funnels = BuildFunnelReport(funnelDefinitions, events),
            TotalRevenue = totalRevenue,
            Orders = orderCount,
            AverageOrderValue = averageOrderValue,
            RevenueBySource = revenueBySource,
            AttributionSummary = attributionSummary,
            ExcludedEventsCount = excludedEventsCount,
            RetentionDays = retentionDays
        };
    }

    public async Task<IReadOnlyList<AnalyticsGoalView>> GetGoalsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var (fromUnix, toUnix) = ClampRange(from, to);
        var events = await db.WebAnalyticsEvents.AsNoTracking()
            .Where(item => item.OccurredAtUnixSeconds >= fromUnix && item.OccurredAtUnixSeconds < toUnix)
            .ToListAsync(cancellationToken);
        var definitions = await db.AnalyticsGoals.AsNoTracking()
            .OrderBy(item => item.Name)
            .ToListAsync(cancellationToken);
        var sessionKeys = events
            .Where(item => item.EventName == WebAnalyticsEventNames.PageView)
            .Select(item => item.SessionKey)
            .ToHashSet(StringComparer.Ordinal);
        return BuildGoalReport(definitions, events, sessionKeys).Goals;
    }

    public async Task SaveGoalAsync(AnalyticsGoalInput input, CancellationToken cancellationToken = default)
    {
        var name = Clean(input.Name, 120);
        var matchType = Clean(input.MatchType, 24);
        var matchValue = Clean(input.MatchValue, 500);
        if (name.Length == 0) throw new ArgumentException("Goal name is required.", nameof(input));
        if (!AnalyticsGoalMatchTypes.All.Contains(matchType, StringComparer.Ordinal))
            throw new ArgumentException("Choose an event or page-path goal.", nameof(input));
        if (matchValue.Length == 0)
            throw new ArgumentException("Enter an event name or public page path.", nameof(input));
        matchValue = matchType == AnalyticsGoalMatchTypes.Event
            ? matchValue.ToLowerInvariant()
            : NormalizeGoalPath(matchValue);
        if ((matchType == AnalyticsGoalMatchTypes.Event && !IsValidCustomEvent(matchValue))
            || (matchType == AnalyticsGoalMatchTypes.PagePath
                && matchValue.StartsWith("/admin", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Enter a valid event name or public page path.", nameof(input));

        var duplicateName = await db.AnalyticsGoals.AsNoTracking().AnyAsync(
            item => item.Name.ToLower() == name.ToLower() && (!input.Id.HasValue || item.Id != input.Id.Value),
            cancellationToken);
        if (duplicateName) throw new InvalidOperationException("A goal with that name already exists.");
        var duplicateMatch = await db.AnalyticsGoals.AsNoTracking().AnyAsync(
            item => item.MatchType == matchType
                && item.MatchValue == matchValue
                && (!input.Id.HasValue || item.Id != input.Id.Value),
            cancellationToken);
        if (duplicateMatch) throw new InvalidOperationException("A goal already tracks that event or page path.");

        var goal = input.Id is { } id
            ? await db.AnalyticsGoals.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("Goal no longer exists.")
            : new AnalyticsGoal { Name = name, MatchValue = matchValue };
        goal.Name = name;
        goal.MatchType = matchType;
        goal.MatchValue = matchValue;
        goal.IsActive = input.IsActive;
        goal.UpdatedAt = DateTimeOffset.UtcNow;
        if (input.Id is null) await db.AnalyticsGoals.AddAsync(goal, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteGoalAsync(Guid goalId, CancellationToken cancellationToken = default)
    {
        var goal = await db.AnalyticsGoals.FirstOrDefaultAsync(item => item.Id == goalId, cancellationToken);
        if (goal is null) return;
        db.AnalyticsGoals.Remove(goal);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AnalyticsFunnelView>> GetFunnelsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var (fromUnix, toUnix) = ClampRange(from, to);
        var events = await db.WebAnalyticsEvents.AsNoTracking()
            .Where(item => item.OccurredAtUnixSeconds >= fromUnix && item.OccurredAtUnixSeconds < toUnix)
            .ToListAsync(cancellationToken);
        var definitions = await db.AnalyticsFunnels.AsNoTracking()
            .Include(item => item.Steps)
            .OrderBy(item => item.Name)
            .ToListAsync(cancellationToken);
        return BuildFunnelReport(definitions, events);
    }

    public async Task SaveFunnelAsync(AnalyticsFunnelInput input, CancellationToken cancellationToken = default)
    {
        var name = Clean(input.Name, 120);
        if (name.Length == 0) throw new ArgumentException("Funnel name is required.", nameof(input));
        if (input.Steps.Count is < 2 or > 8)
            throw new ArgumentException("A funnel must contain between 2 and 8 ordered steps.", nameof(input));

        var steps = input.Steps.Select((step, index) =>
        {
            var stepName = Clean(step.Name, 120);
            if (stepName.Length == 0) throw new ArgumentException($"Step {index + 1} needs a name.", nameof(input));
            var (matchType, matchValue) = NormalizeMatchRule(step.MatchType, step.MatchValue, input);
            return new AnalyticsFunnelStep
            {
                Name = stepName,
                MatchType = matchType,
                MatchValue = matchValue,
                SortOrder = index
            };
        }).ToList();

        var duplicateName = await db.AnalyticsFunnels.AsNoTracking().AnyAsync(
            item => item.Name.ToLower() == name.ToLower() && (!input.Id.HasValue || item.Id != input.Id.Value),
            cancellationToken);
        if (duplicateName) throw new InvalidOperationException("A funnel with that name already exists.");

        await using var transaction = input.Id.HasValue
            ? await db.BeginTransactionAsync(cancellationToken)
            : null;
        AnalyticsFunnel funnel;
        if (input.Id is { } id)
        {
            funnel = await db.AnalyticsFunnels
                .FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("Funnel no longer exists.");
            await db.AnalyticsFunnelSteps
                .Where(item => item.AnalyticsFunnelId == id)
                .ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            funnel = new AnalyticsFunnel { Name = name };
            await db.AnalyticsFunnels.AddAsync(funnel, cancellationToken);
        }

        funnel.Name = name;
        funnel.IsActive = input.IsActive;
        funnel.UpdatedAt = DateTimeOffset.UtcNow;
        foreach (var step in steps)
        {
            step.AnalyticsFunnelId = funnel.Id;
            await db.AnalyticsFunnelSteps.AddAsync(step, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteFunnelAsync(Guid funnelId, CancellationToken cancellationToken = default)
    {
        var funnel = await db.AnalyticsFunnels.FirstOrDefaultAsync(item => item.Id == funnelId, cancellationToken);
        if (funnel is null) return;
        db.AnalyticsFunnels.Remove(funnel);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AnalyticsSegmentView>> GetSegmentsAsync(
        CancellationToken cancellationToken = default)
    {
        var segments = await db.AnalyticsSegments.AsNoTracking()
            .Include(item => item.Rules)
            .OrderBy(item => item.Name)
            .ToListAsync(cancellationToken);
        return segments.Select(ToView).ToList();
    }

    public async Task<Guid> SaveSegmentAsync(
        AnalyticsSegmentInput input,
        CancellationToken cancellationToken = default)
    {
        var name = Clean(input.Name, 120);
        if (name.Length == 0) throw new ArgumentException("Segment name is required.", nameof(input));
        if (input.Rules.Count is < 1 or > 5)
            throw new ArgumentException("A segment must contain between 1 and 5 rules.", nameof(input));

        var rules = input.Rules.Select((rule, index) =>
        {
            var dimension = AnalyticsSegmentDimensions.All.FirstOrDefault(
                item => string.Equals(item, Clean(rule.Dimension, 24), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Rule {index + 1} has an unsupported dimension.", nameof(input));
            var matchOperator = AnalyticsSegmentOperators.All.FirstOrDefault(
                item => string.Equals(item, Clean(rule.Operator, 24), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Rule {index + 1} has an unsupported operator.", nameof(input));
            var value = Clean(rule.Value, 500);
            if (value.Length == 0) throw new ArgumentException($"Rule {index + 1} needs a value.", nameof(input));
            if (dimension == AnalyticsSegmentDimensions.PagePath)
            {
                value = NormalizePath(value);
                if (value.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Segments cannot target authenticated admin routes.", nameof(input));
            }
            else if (dimension == AnalyticsSegmentDimensions.Event)
            {
                value = value.ToLowerInvariant();
                if (!ReservedEvents.Contains(value) && !IsValidCustomEvent(value))
                    throw new ArgumentException($"Rule {index + 1} has an invalid event name.", nameof(input));
            }

            return new AnalyticsSegmentRule
            {
                Dimension = dimension,
                Operator = matchOperator,
                Value = value,
                SortOrder = index
            };
        }).ToList();

        var duplicateName = await db.AnalyticsSegments.AsNoTracking().AnyAsync(
            item => item.Name.ToLower() == name.ToLower() && (!input.Id.HasValue || item.Id != input.Id.Value),
            cancellationToken);
        if (duplicateName) throw new InvalidOperationException("A segment with that name already exists.");

        await using var transaction = input.Id.HasValue
            ? await db.BeginTransactionAsync(cancellationToken)
            : null;
        AnalyticsSegment segment;
        if (input.Id is { } id)
        {
            segment = await db.AnalyticsSegments.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("Segment no longer exists.");
            await db.AnalyticsSegmentRules
                .Where(item => item.AnalyticsSegmentId == id)
                .ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            segment = new AnalyticsSegment { Name = name };
            await db.AnalyticsSegments.AddAsync(segment, cancellationToken);
        }

        segment.Name = name;
        segment.UpdatedAt = DateTimeOffset.UtcNow;
        foreach (var rule in rules)
        {
            rule.AnalyticsSegmentId = segment.Id;
            await db.AnalyticsSegmentRules.AddAsync(rule, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return segment.Id;
    }

    public async Task DeleteSegmentAsync(Guid segmentId, CancellationToken cancellationToken = default)
    {
        var segment = await db.AnalyticsSegments.FirstOrDefaultAsync(item => item.Id == segmentId, cancellationToken);
        if (segment is null) return;
        db.AnalyticsSegments.Remove(segment);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Guid> SaveAnnotationAsync(
        AnalyticsAnnotationInput input,
        CancellationToken cancellationToken = default)
    {
        var note = Clean(input.Note, 500);
        if (note.Length == 0) throw new ArgumentException("Annotation note is required.", nameof(input));

        var annotation = input.Id is { } id
            ? await db.AnalyticsAnnotations.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("Annotation no longer exists.")
            : new AnalyticsAnnotation { Note = note };
        annotation.OccurredOnUnixSeconds = AnnotationDateToUnix(input.Date);
        annotation.Note = note;
        annotation.UpdatedAt = DateTimeOffset.UtcNow;
        if (input.Id is null) await db.AnalyticsAnnotations.AddAsync(annotation, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return annotation.Id;
    }

    public async Task DeleteAnnotationAsync(Guid annotationId, CancellationToken cancellationToken = default)
    {
        var annotation = await db.AnalyticsAnnotations
            .FirstOrDefaultAsync(item => item.Id == annotationId, cancellationToken);
        if (annotation is null) return;
        db.AnalyticsAnnotations.Remove(annotation);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static List<WebAnalyticsEvent> ApplySegment(
        IReadOnlyCollection<WebAnalyticsEvent> events,
        AnalyticsSegment segment)
    {
        var rules = segment.Rules.OrderBy(rule => rule.SortOrder).ToList();
        if (rules.Count == 0) return [];
        var matchingSessions = events
            .GroupBy(item => item.SessionKey, StringComparer.Ordinal)
            .Where(session => rules.All(rule => session.Any(item => Matches(rule, item))))
            .Select(session => session.Key)
            .ToHashSet(StringComparer.Ordinal);
        return events.Where(item => matchingSessions.Contains(item.SessionKey)).ToList();
    }

    private static HeadlineMetrics BuildHeadlineMetrics(IReadOnlyCollection<WebAnalyticsEvent> events)
    {
        var pageViews = events.Where(item => item.EventName == WebAnalyticsEventNames.PageView).ToList();
        var sessions = pageViews.GroupBy(item => item.SessionKey).ToList();
        var engagement = events.Where(item => item.EventName == WebAnalyticsEventNames.Engagement).ToList();
        return new(
            pageViews.Select(item => item.VisitorKey).Distinct(StringComparer.Ordinal).Count(),
            pageViews.Count,
            BounceRate(sessions),
            AverageEngagement(engagement));
    }

    private static decimal BounceRate(IReadOnlyCollection<IGrouping<string, WebAnalyticsEvent>> sessions) =>
        sessions.Count == 0
            ? 0
            : Math.Round(sessions.Count(group => group.Count() == 1) * 100m / sessions.Count, 1);

    private static TimeSpan AverageEngagement(IReadOnlyCollection<WebAnalyticsEvent> engagement) =>
        engagement.Count == 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(engagement.Average(item => item.EngagementSeconds));

    private static AnalyticsPeriodComparison Compare(decimal current, decimal previous) =>
        new(
            previous,
            previous == 0
                ? current == 0 ? 0 : null
                : Math.Round((current - previous) * 100m / previous, 1));

    private async Task<RetentionReport> BuildRetentionAsync(
        IReadOnlyCollection<WebAnalyticsEvent> pageViews,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var visitorKeys = pageViews
            .Select(item => item.VisitorKey)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (visitorKeys.Count == 0) return new(0, 0, 0, "Day", []);

        var firstVisits = await db.WebAnalyticsEvents.AsNoTracking()
            .Where(item => item.EventName == WebAnalyticsEventNames.PageView
                && visitorKeys.Contains(item.VisitorKey))
            .GroupBy(item => item.VisitorKey)
            .Select(group => new
            {
                VisitorKey = group.Key,
                FirstVisitUnixSeconds = group.Min(item => item.OccurredAtUnixSeconds)
            })
            .ToDictionaryAsync(
                item => item.VisitorKey,
                item => item.FirstVisitUnixSeconds,
                StringComparer.Ordinal,
                cancellationToken);

        var fromUnix = from.ToUnixTimeSeconds();
        var newVisitorKeys = visitorKeys
            .Where(key => firstVisits.GetValueOrDefault(key, long.MaxValue) >= fromUnix)
            .ToHashSet(StringComparer.Ordinal);
        var returningVisitors = visitorKeys.Count - newVisitorKeys.Count;
        var rangeDays = Math.Max(1, (int)Math.Round((to - from).TotalDays, MidpointRounding.AwayFromZero));
        var periodDays = rangeDays <= 14 ? 1 : 7;
        var periodLabel = periodDays == 1 ? "Day" : "Week";
        var periodCount = Math.Min(8, (int)Math.Ceiling(rangeDays / (double)periodDays));
        var reportStart = DateOnly.FromDateTime(from.UtcDateTime);
        var reportEnd = DateOnly.FromDateTime(to.AddTicks(-1).UtcDateTime);
        var activityByVisitor = pageViews
            .GroupBy(item => item.VisitorKey, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => DateOnly.FromDateTime(
                        DateTimeOffset.FromUnixTimeSeconds(item.OccurredAtUnixSeconds).UtcDateTime))
                    .Distinct()
                    .ToList(),
                StringComparer.Ordinal);

        var cohorts = newVisitorKeys
            .Select(key =>
            {
                var firstDate = DateOnly.FromDateTime(
                    DateTimeOffset.FromUnixTimeSeconds(firstVisits[key]).UtcDateTime);
                var bucket = Math.Max(0, (firstDate.DayNumber - reportStart.DayNumber) / periodDays);
                return new { VisitorKey = key, CohortStart = reportStart.AddDays(bucket * periodDays) };
            })
            .GroupBy(item => item.CohortStart)
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var cohortKeys = group.Select(item => item.VisitorKey).ToHashSet(StringComparer.Ordinal);
                var cells = Enumerable.Range(0, periodCount)
                    .Select(periodIndex =>
                    {
                        var periodStart = group.Key.AddDays(periodIndex * periodDays);
                        if (periodStart > reportEnd)
                            return new AnalyticsRetentionCell(periodIndex, null, null);
                        var periodEnd = periodStart.AddDays(periodDays);
                        var activeVisitors = cohortKeys.Count(key =>
                            activityByVisitor.GetValueOrDefault(key, [])
                                .Any(date => date >= periodStart && date < periodEnd));
                        return new AnalyticsRetentionCell(
                            periodIndex,
                            activeVisitors,
                            cohortKeys.Count == 0
                                ? 0
                                : Math.Round(activeVisitors * 100m / cohortKeys.Count, 1));
                    })
                    .ToList();
                return new AnalyticsRetentionCohort(group.Key, cohortKeys.Count, cells);
            })
            .ToList();

        return new(
            newVisitorKeys.Count,
            returningVisitors,
            visitorKeys.Count == 0 ? 0 : Math.Round(returningVisitors * 100m / visitorKeys.Count, 1),
            periodLabel,
            cohorts);
    }

    private static bool Matches(AnalyticsSegmentRule rule, WebAnalyticsEvent item)
    {
        var value = rule.Dimension switch
        {
            AnalyticsSegmentDimensions.PagePath when item.EventName == WebAnalyticsEventNames.PageView => item.Path,
            AnalyticsSegmentDimensions.Event => item.EventName,
            AnalyticsSegmentDimensions.Source when item.EventName == WebAnalyticsEventNames.PageView => SourceLabel(item),
            AnalyticsSegmentDimensions.Medium when item.EventName == WebAnalyticsEventNames.PageView =>
                string.IsNullOrWhiteSpace(item.Medium) ? "Direct" : item.Medium,
            AnalyticsSegmentDimensions.Campaign when item.EventName == WebAnalyticsEventNames.PageView => item.Campaign,
            AnalyticsSegmentDimensions.Referrer when item.EventName == WebAnalyticsEventNames.PageView =>
                string.IsNullOrWhiteSpace(item.ReferrerHost) ? "Direct" : item.ReferrerHost,
            AnalyticsSegmentDimensions.Device when item.EventName == WebAnalyticsEventNames.PageView => item.DeviceType,
            AnalyticsSegmentDimensions.Browser when item.EventName == WebAnalyticsEventNames.PageView => item.BrowserFamily,
            _ => null
        };
        if (value is null) return false;
        return rule.Operator switch
        {
            AnalyticsSegmentOperators.Is => string.Equals(value, rule.Value, StringComparison.OrdinalIgnoreCase),
            AnalyticsSegmentOperators.Contains => value.Contains(rule.Value, StringComparison.OrdinalIgnoreCase),
            AnalyticsSegmentOperators.StartsWith => value.StartsWith(rule.Value, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static AnalyticsSegmentView ToView(AnalyticsSegment segment) =>
        new(
            segment.Id,
            segment.Name,
            segment.Rules
                .OrderBy(rule => rule.SortOrder)
                .Select(rule => new AnalyticsSegmentRuleView(
                    rule.Id,
                    rule.Dimension,
                    rule.Operator,
                    rule.Value,
                    rule.SortOrder))
                .ToList());

    private static IReadOnlyList<AnalyticsPoint> BuildTrend(
        IReadOnlyCollection<WebAnalyticsEvent> pageViews,
        DateTimeOffset from,
        DateTimeOffset to)
    {
        var byDay = pageViews
            .GroupBy(item => DateOnly.FromDateTime(item.CreatedAt.UtcDateTime))
            .ToDictionary(
                group => group.Key,
                group => new AnalyticsPoint(
                    group.Key,
                    group.Select(item => item.VisitorKey).Distinct(StringComparer.Ordinal).Count(),
                    group.Count()));

        var result = new List<AnalyticsPoint>();
        for (var day = DateOnly.FromDateTime(from.UtcDateTime);
             day <= DateOnly.FromDateTime(to.AddTicks(-1).UtcDateTime);
             day = day.AddDays(1))
        {
            result.Add(byDay.GetValueOrDefault(day) ?? new AnalyticsPoint(day, 0, 0));
        }
        return result;
    }

    private static IReadOnlyList<AnalyticsBreakdownRow> Breakdown(
        IEnumerable<WebAnalyticsEvent> source,
        Func<WebAnalyticsEvent, string> keySelector,
        int take = 12)
    {
        var rows = source.ToList();
        if (rows.Count == 0) return [];

        return rows
            .GroupBy(item => string.IsNullOrWhiteSpace(keySelector(item)) ? "Unknown" : keySelector(item))
            .Select(group => new AnalyticsBreakdownRow(
                group.Key,
                group.Select(item => item.VisitorKey).Distinct(StringComparer.Ordinal).Count(),
                group.Count(),
                Math.Round(group.Count() * 100m / rows.Count, 1)))
            .OrderByDescending(item => item.Views)
            .ThenBy(item => item.Label)
            .Take(take)
            .ToList();
    }

    private static JourneyReport BuildJourneyReport(
        IReadOnlyCollection<WebAnalyticsEvent> pageViews,
        int take)
    {
        var sessions = pageViews
            .GroupBy(item => item.SessionKey, StringComparer.Ordinal)
            .Select(group =>
            {
                var ordered = group
                    .OrderBy(item => item.OccurredAtUnixSeconds)
                    .ThenBy(item => item.CreatedAt)
                    .ThenBy(item => item.Id)
                    .ToList();
                var paths = new List<string>();
                foreach (var pageView in ordered)
                {
                    if (paths.Count == 0 || !string.Equals(paths[^1], pageView.Path, StringComparison.Ordinal))
                        paths.Add(pageView.Path);
                }
                return new SessionJourney(group.Key, ordered[0].VisitorKey, paths);
            })
            .Where(item => item.Paths.Count > 0)
            .ToList();
        if (sessions.Count == 0) return new([], [], [], []);

        var limit = Math.Clamp(take, 1, 1000);
        var entries = BuildJourneyEndpointBreakdown(sessions, item => item.Paths[0], limit);
        var exits = BuildJourneyEndpointBreakdown(sessions, item => item.Paths[^1], limit);

        var transitionRows = sessions
            .SelectMany(session => session.Paths
                .Zip(session.Paths.Skip(1), (from, to) => new { session.SessionKey, From = from, To = to })
                .DistinctBy(item => (item.From, item.To)))
            .ToList();
        var transitions = transitionRows.Count == 0
            ? []
            : transitionRows
                .GroupBy(item => (item.From, item.To))
                .Select(group => new AnalyticsJourneyTransition(
                    group.Key.From,
                    group.Key.To,
                    group.Count(),
                    Math.Round(group.Count() * 100m / transitionRows.Count, 1)))
                .OrderByDescending(item => item.Sessions)
                .ThenBy(item => item.FromPath)
                .ThenBy(item => item.ToPath)
                .Take(limit)
                .ToList();

        var journeys = sessions
            .Select(session =>
            {
                var visiblePaths = session.Paths.Take(5).ToList();
                if (session.Paths.Count > 5) visiblePaths.Add("…");
                return new { Path = string.Join(" → ", visiblePaths), Steps = session.Paths.Count };
            })
            .GroupBy(item => (item.Path, item.Steps))
            .Select(group => new AnalyticsJourneyRow(
                group.Key.Path,
                group.Count(),
                Math.Round(group.Count() * 100m / sessions.Count, 1),
                group.Key.Steps))
            .OrderByDescending(item => item.Sessions)
            .ThenByDescending(item => item.Steps)
            .ThenBy(item => item.Path)
            .Take(limit)
            .ToList();

        return new(entries, exits, transitions, journeys);
    }

    private static IReadOnlyList<AnalyticsBreakdownRow> BuildJourneyEndpointBreakdown(
        IReadOnlyCollection<SessionJourney> sessions,
        Func<SessionJourney, string> pathSelector,
        int take) =>
        sessions
            .GroupBy(pathSelector, StringComparer.Ordinal)
            .Select(group => new AnalyticsBreakdownRow(
                group.Key,
                group.Select(item => item.VisitorKey).Distinct(StringComparer.Ordinal).Count(),
                group.Count(),
                Math.Round(group.Count() * 100m / sessions.Count, 1)))
            .OrderByDescending(item => item.Views)
            .ThenBy(item => item.Label)
            .Take(take)
            .ToList();

    private static GoalReport BuildGoalReport(
        IReadOnlyCollection<AnalyticsGoal> definitions,
        IReadOnlyCollection<WebAnalyticsEvent> events,
        IReadOnlySet<string> sessionKeys)
    {
        var activeConvertingSessions = new HashSet<string>(StringComparer.Ordinal);
        var goals = definitions.Select(goal =>
        {
            var matches = events.Where(item => Matches(goal, item)).ToList();
            var convertingSessions = matches
                .Where(item => sessionKeys.Contains(item.SessionKey))
                .Select(item => item.SessionKey)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (goal.IsActive) activeConvertingSessions.UnionWith(convertingSessions);
            var topSource = matches
                .Select(SourceLabel)
                .GroupBy(label => label, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key)
                .Select(group => group.Key)
                .FirstOrDefault() ?? "—";
            return new AnalyticsGoalView(
                goal.Id,
                goal.Name,
                goal.MatchType,
                goal.MatchValue,
                goal.IsActive,
                matches.Count,
                matches.Select(item => item.VisitorKey).Distinct(StringComparer.Ordinal).Count(),
                sessionKeys.Count == 0 ? 0 : Math.Round(convertingSessions.Count * 100m / sessionKeys.Count, 1),
                matches.Count == 0 ? null : matches.Max(item => item.CreatedAt),
                topSource);
        }).ToList();
        return new(goals, activeConvertingSessions);
    }

    private static IReadOnlyList<AnalyticsFunnelView> BuildFunnelReport(
        IReadOnlyCollection<AnalyticsFunnel> definitions,
        IReadOnlyCollection<WebAnalyticsEvent> events)
    {
        var sessions = events
            .GroupBy(item => item.SessionKey, StringComparer.Ordinal)
            .Select(group => group
                .OrderBy(item => item.OccurredAtUnixSeconds)
                .ThenBy(item => item.CreatedAt)
                .ThenBy(item => item.Id)
                .ToList())
            .ToList();

        return definitions.Select(funnel =>
        {
            var orderedSteps = funnel.Steps.OrderBy(step => step.SortOrder).ToList();
            var reached = new int[orderedSteps.Count];
            foreach (var session in sessions)
            {
                var nextStep = 0;
                foreach (var analyticsEvent in session)
                {
                    if (nextStep >= orderedSteps.Count) break;
                    var step = orderedSteps[nextStep];
                    if (!Matches(step.MatchType, step.MatchValue, analyticsEvent)) continue;
                    reached[nextStep]++;
                    nextStep++;
                }
            }

            var stepViews = orderedSteps.Select((step, index) =>
            {
                var previous = index == 0 ? reached[index] : reached[index - 1];
                var next = index + 1 < reached.Length ? reached[index + 1] : reached[index];
                var dropOff = reached[index] - next;
                return new AnalyticsFunnelStepView(
                    step.Id,
                    step.Name,
                    step.MatchType,
                    step.MatchValue,
                    step.SortOrder,
                    reached[index],
                    dropOff,
                    previous == 0 ? 0 : Math.Round(reached[index] * 100m / previous, 1),
                    reached[index] == 0 ? 0 : Math.Round(dropOff * 100m / reached[index], 1));
            }).ToList();
            var started = reached.Length == 0 ? 0 : reached[0];
            var completed = reached.Length == 0 ? 0 : reached[^1];
            return new AnalyticsFunnelView(
                funnel.Id,
                funnel.Name,
                funnel.IsActive,
                started,
                completed,
                started == 0 ? 0 : Math.Round(completed * 100m / started, 1),
                stepViews);
        }).ToList();
    }

    private static bool Matches(AnalyticsGoal goal, WebAnalyticsEvent item) =>
        Matches(goal.MatchType, goal.MatchValue, item);

    private static bool Matches(string matchType, string matchValue, WebAnalyticsEvent item)
    {
        if (matchType == AnalyticsGoalMatchTypes.Event)
            return string.Equals(item.EventName, matchValue, StringComparison.OrdinalIgnoreCase);
        if (item.EventName != WebAnalyticsEventNames.PageView) return false;
        var prefix = matchValue.EndsWith('*');
        var expected = prefix ? matchValue[..^1] : matchValue;
        return prefix
            ? item.Path.StartsWith(expected, StringComparison.OrdinalIgnoreCase)
            : string.Equals(item.Path, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static (string MatchType, string MatchValue) NormalizeMatchRule(
        string? rawMatchType,
        string? rawMatchValue,
        object input)
    {
        var matchType = Clean(rawMatchType, 24);
        var matchValue = Clean(rawMatchValue, 500);
        if (!AnalyticsGoalMatchTypes.All.Contains(matchType, StringComparer.Ordinal))
            throw new ArgumentException("Choose an event or page-path match for every step.", nameof(input));
        if (matchValue.Length == 0)
            throw new ArgumentException("Every step needs an event name or public page path.", nameof(input));
        matchValue = matchType == AnalyticsGoalMatchTypes.Event
            ? matchValue.ToLowerInvariant()
            : NormalizeGoalPath(matchValue);
        if ((matchType == AnalyticsGoalMatchTypes.Event && !IsValidCustomEvent(matchValue))
            || (matchType == AnalyticsGoalMatchTypes.PagePath
                && matchValue.StartsWith("/admin", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Enter a valid event name or public page path for every step.", nameof(input));
        return (matchType, matchValue);
    }

    private static string SourceLabel(WebAnalyticsEvent item) =>
        !string.IsNullOrWhiteSpace(item.Source)
            ? item.Source
            : string.IsNullOrWhiteSpace(item.ReferrerHost) ? "Direct" : item.ReferrerHost;

    private static string CountryLabel(WebAnalyticsEvent item) =>
        string.IsNullOrWhiteSpace(item.CountryName) ? item.CountryCode : item.CountryName;

    private static string RegionLabel(WebAnalyticsEvent item)
    {
        var region = string.IsNullOrWhiteSpace(item.RegionName) ? item.RegionCode : item.RegionName;
        return string.IsNullOrWhiteSpace(item.CountryCode) ? region : $"{region}, {item.CountryCode}";
    }

    private static long AnnotationDateToUnix(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToUnixTimeSeconds();

    private static DateOnly AnnotationDateFromUnix(long unixSeconds) =>
        DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime);

    private static string NormalizePath(string? value)
    {
        var path = Clean(value, 500);
        if (!path.StartsWith('/')) path = $"/{path}";
        var queryIndex = path.IndexOf('?');
        return queryIndex < 0 ? path : path[..queryIndex];
    }

    private static string NormalizeGoalPath(string? value)
    {
        var clean = Clean(value, 500);
        var wildcard = clean.EndsWith('*');
        var path = NormalizePath(wildcard ? clean[..^1] : clean);
        return wildcard ? $"{path}*" : path;
    }

    private static bool IsValidCustomEvent(string eventName) =>
        eventName.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.');

    // These values (Path/PageTitle/Source/Medium/Campaign/etc.) come straight from an
    // anonymous, unauthenticated endpoint (/api/analytics/events) and are stored as-is, not
    // HTML-encoded - correct today only because every current renderer (Growth Studio's
    // dashboard) uses plain Razor text interpolation, which always auto-encodes. HTML-encoding
    // at ingestion would be wrong (Razor would then double-encode it on render), so the actual
    // safety net is "never render one of these fields via MarkupString" - stripping control
    // characters here is real hardening that doesn't conflict with that; it's not a substitute
    // for it.
    public async Task<IReadOnlyList<AnalyticsExclusionRuleView>> GetExclusionRulesAsync(CancellationToken cancellationToken = default) =>
        await db.AnalyticsExclusionRules.AsNoTracking()
            .OrderBy(item => item.RuleType)
            .ThenBy(item => item.Pattern)
            .Select(item => new AnalyticsExclusionRuleView(item.Id, item.RuleType, item.Pattern, item.Reason, item.IsEnabled, item.HitCount))
            .ToListAsync(cancellationToken);

    public async Task<Guid> SaveExclusionRuleAsync(AnalyticsExclusionRuleInput input, CancellationToken cancellationToken = default)
    {
        if (!AnalyticsExclusionRuleTypes.All.Contains(input.RuleType, StringComparer.Ordinal))
            throw new ArgumentException("Choose UserAgentSubstring, ReferrerHost, or PathPrefix.", nameof(input));
        var pattern = Clean(input.Pattern, 240);
        if (pattern.Length < 2)
            throw new ArgumentException("Exclusion pattern must be at least 2 characters.", nameof(input));

        var rule = input.Id is { } id
            ? await db.AnalyticsExclusionRules.OrderBy(x => x.Id).FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("Exclusion rule no longer exists.")
            : new AnalyticsExclusionRule { RuleType = input.RuleType, Pattern = pattern };

        rule.RuleType = input.RuleType;
        rule.Pattern = pattern;
        rule.Reason = Clean(input.Reason, 300);
        rule.IsEnabled = input.IsEnabled;
        rule.UpdatedAt = DateTimeOffset.UtcNow;
        if (input.Id is null) await db.AnalyticsExclusionRules.AddAsync(rule, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return rule.Id;
    }

    public async Task DeleteExclusionRuleAsync(Guid ruleId, CancellationToken cancellationToken = default)
    {
        var rule = await db.AnalyticsExclusionRules.OrderBy(x => x.Id).FirstOrDefaultAsync(x => x.Id == ruleId, cancellationToken);
        if (rule is null) return;
        db.AnalyticsExclusionRules.Remove(rule);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AnalyticsExclusionLogView>> GetExclusionLogsAsync(int take = 50, CancellationToken cancellationToken = default)
    {
        var rows = await db.AnalyticsExclusionLogs.AsNoTracking()
            .OrderByDescending(item => item.OccurredAtUnixSeconds)
            .ThenByDescending(item => item.Id)
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync(cancellationToken);
        return rows.Select(item => new AnalyticsExclusionLogView(
            item.Id,
            item.RuleId,
            item.RuleType,
            item.MatchedPattern,
            item.EventName,
            item.Path,
            item.ReferrerHost,
            DateTimeOffset.FromUnixTimeSeconds(item.OccurredAtUnixSeconds))).ToList();
    }

    public async Task<int> ImportAttributionAsync(IReadOnlyCollection<AnalyticsAttributionInput> records, CancellationToken cancellationToken = default)
    {
        if (records.Count == 0) return 0;
        var imported = 0;
        foreach (var item in records)
        {
            if (!AnalyticsAttributionPlatforms.All.Contains(item.SourcePlatform, StringComparer.Ordinal))
                throw new ArgumentException($"Unsupported attribution platform '{item.SourcePlatform}'.", nameof(records));
            var campaign = Clean(item.CampaignOrQuery, 240);
            if (campaign.Length == 0) continue;
            var landing = string.IsNullOrWhiteSpace(item.LandingPath) ? "/" : NormalizePath(item.LandingPath);

            var existing = await db.AnalyticsAttributionRecords
                .OrderBy(x => x.Id)
                .FirstOrDefaultAsync(x =>
                    x.SourcePlatform == item.SourcePlatform
                    && x.Date == item.Date
                    && x.CampaignOrQuery == campaign
                    && x.LandingPath == landing, cancellationToken);
            if (existing is not null)
            {
                existing.Impressions = Math.Max(0, item.Impressions);
                existing.Clicks = Math.Max(0, item.Clicks);
                existing.Spend = Math.Round(Math.Max(0m, item.Spend), 2);
                existing.ReportedConversions = Math.Max(0, item.ReportedConversions);
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                await db.AnalyticsAttributionRecords.AddAsync(new AnalyticsAttributionRecord
                {
                    SourcePlatform = item.SourcePlatform,
                    Date = item.Date,
                    CampaignOrQuery = campaign,
                    LandingPath = landing,
                    Impressions = Math.Max(0, item.Impressions),
                    Clicks = Math.Max(0, item.Clicks),
                    Spend = Math.Round(Math.Max(0m, item.Spend), 2),
                    ReportedConversions = Math.Max(0, item.ReportedConversions)
                }, cancellationToken);
            }
            imported++;
        }
        await db.SaveChangesAsync(cancellationToken);
        return imported;
    }

    public async Task<int> ImportAttributionCsvAsync(string sourcePlatform, string csv, CancellationToken cancellationToken = default)
    {
        if (!AnalyticsAttributionPlatforms.All.Contains(sourcePlatform, StringComparer.Ordinal))
            throw new ArgumentException("Choose SearchConsole, GoogleAds, MetaAds, LinkedInAds, or Custom.", nameof(sourcePlatform));
        if (string.IsNullOrWhiteSpace(csv)) return 0;

        var records = new List<AnalyticsAttributionInput>();
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("date,", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split(',');
            if (parts.Length < 5) continue;
            if (!DateOnly.TryParse(parts[0].Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
                continue;
            var campaign = parts[1].Trim().Trim('"');
            var landingPath = parts[2].Trim().Trim('"');
            _ = int.TryParse(parts[3].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var impressions);
            _ = int.TryParse(parts[4].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var clicks);
            decimal spend = 0m;
            if (parts.Length > 5) _ = decimal.TryParse(parts[5].Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out spend);
            int conversions = 0;
            if (parts.Length > 6) _ = int.TryParse(parts[6].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out conversions);
            records.Add(new AnalyticsAttributionInput(sourcePlatform, date, campaign, landingPath, impressions, clicks, spend, conversions));
        }
        return await ImportAttributionAsync(records, cancellationToken);
    }

    public async Task<IReadOnlyList<AnalyticsAttributionSummaryRow>> GetAttributionSummaryAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var (fromUnix, toUnix) = ClampRange(from, to);
        var events = await db.WebAnalyticsEvents.AsNoTracking()
            .Where(item => item.OccurredAtUnixSeconds >= fromUnix && item.OccurredAtUnixSeconds < toUnix)
            .ToListAsync(cancellationToken);
        var pageViews = events.Where(item => item.EventName == WebAnalyticsEventNames.PageView).ToList();
        var revenueEvents = events.Where(item => item.RevenueAmount is > 0m).ToList();
        return await BuildAttributionSummaryAsync(
            DateOnly.FromDateTime(from.UtcDateTime),
            DateOnly.FromDateTime(to.AddTicks(-1).UtcDateTime),
            pageViews,
            revenueEvents,
            cancellationToken);
    }

    public async Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken = default)
    {
        var days = await db.SiteSettings.AsNoTracking()
            .OrderBy(x => x.Id)
            .Where(x => x.Id == SiteSettings.WellKnownId)
            .Select(x => x.AnalyticsRetentionDays)
            .FirstOrDefaultAsync(cancellationToken);
        return days <= 0 ? 365 : Math.Clamp(days, 7, 1095);
    }

    public async Task SetRetentionDaysAsync(int retentionDays, CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(retentionDays, 7, 1095);
        var settings = await db.SiteSettings.OrderBy(x => x.Id)
            .FirstOrDefaultAsync(x => x.Id == SiteSettings.WellKnownId, cancellationToken);
        if (settings is null)
        {
            settings = new SiteSettings { Id = SiteSettings.WellKnownId, AnalyticsRetentionDays = clamped };
            await db.SiteSettings.AddAsync(settings, cancellationToken);
        }
        else
        {
            settings.AnalyticsRetentionDays = clamped;
            settings.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<AnalyticsRollupResult> RollupAndPruneAsync(int? retentionDaysOverride = null, CancellationToken cancellationToken = default)
    {
        var retentionDays = retentionDaysOverride is { } ov ? Math.Clamp(ov, 7, 1095) : await GetRetentionDaysAsync(cancellationToken);
        var cutoffUnix = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeSeconds();

        var expiredEvents = await db.WebAnalyticsEvents
            .Where(item => item.OccurredAtUnixSeconds < cutoffUnix)
            .OrderBy(item => item.OccurredAtUnixSeconds)
            .ToListAsync(cancellationToken);

        var rolledDays = new HashSet<DateOnly>();
        if (expiredEvents.Count > 0)
        {
            var groups = expiredEvents.GroupBy(item => (
                Date: DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(item.OccurredAtUnixSeconds).UtcDateTime),
                item.Path,
                Source: !string.IsNullOrWhiteSpace(item.Source)
                    ? item.Source
                    : string.IsNullOrWhiteSpace(item.ReferrerHost) ? "Direct" : item.ReferrerHost));

            foreach (var group in groups)
            {
                rolledDays.Add(group.Key.Date);
                var pageViews = group.Where(x => x.EventName == WebAnalyticsEventNames.PageView).ToList();
                var visitors = pageViews.Select(x => x.VisitorKey).Distinct(StringComparer.Ordinal).Count();
                var sessions = pageViews.Select(x => x.SessionKey).Distinct(StringComparer.Ordinal).Count();
                var engagementSec = group.Where(x => x.EventName == WebAnalyticsEventNames.Engagement).Sum(x => x.EngagementSeconds);
                var revenueEvents = group.Where(x => x.RevenueAmount is > 0m).ToList();
                var revenueSum = revenueEvents.Sum(x => x.RevenueAmount ?? 0m);

                var existing = await db.AnalyticsDailyRollups
                    .OrderBy(x => x.Id)
                    .FirstOrDefaultAsync(x =>
                        x.Date == group.Key.Date
                        && x.Path == group.Key.Path
                        && x.Source == group.Key.Source, cancellationToken);
                if (existing is not null)
                {
                    existing.Visitors += visitors;
                    existing.PageViews += pageViews.Count;
                    existing.Sessions += sessions;
                    existing.EngagementSeconds += engagementSec;
                    existing.RevenueAmount += revenueSum;
                    existing.Orders += revenueEvents.Count;
                    existing.UpdatedAt = DateTimeOffset.UtcNow;
                }
                else
                {
                    await db.AnalyticsDailyRollups.AddAsync(new AnalyticsDailyRollup
                    {
                        Date = group.Key.Date,
                        Path = group.Key.Path,
                        Source = group.Key.Source,
                        Visitors = visitors,
                        PageViews = pageViews.Count,
                        Sessions = sessions,
                        EngagementSeconds = engagementSec,
                        RevenueAmount = revenueSum,
                        Orders = revenueEvents.Count
                    }, cancellationToken);
                }
            }

            db.WebAnalyticsEvents.RemoveRange(expiredEvents);
        }

        var expiredLogs = await db.AnalyticsExclusionLogs
            .Where(item => item.OccurredAtUnixSeconds < cutoffUnix)
            .OrderBy(item => item.OccurredAtUnixSeconds)
            .ToListAsync(cancellationToken);
        if (expiredLogs.Count > 0)
            db.AnalyticsExclusionLogs.RemoveRange(expiredLogs);

        if (expiredEvents.Count > 0 || expiredLogs.Count > 0)
            await db.SaveChangesAsync(cancellationToken);

        return new AnalyticsRollupResult(rolledDays.Count, expiredEvents.Count, expiredLogs.Count, retentionDays);
    }

    private async Task<IReadOnlyList<AnalyticsAttributionSummaryRow>> BuildAttributionSummaryAsync(
        DateOnly from,
        DateOnly through,
        List<WebAnalyticsEvent> pageViews,
        List<WebAnalyticsEvent> revenueEvents,
        CancellationToken cancellationToken)
    {
        var records = await db.AnalyticsAttributionRecords.AsNoTracking()
            .Where(item => item.Date >= from && item.Date <= through)
            .OrderBy(item => item.Date)
            .ToListAsync(cancellationToken);
        if (records.Count == 0) return [];

        return records
            .GroupBy(item => item.SourcePlatform, StringComparer.Ordinal)
            .Select(group =>
            {
                var campaigns = group.Select(x => x.CampaignOrQuery).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var landingPaths = group.Select(x => x.LandingPath).Where(p => p.Length > 1).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var matchedVisits = pageViews.Count(v =>
                    (!string.IsNullOrWhiteSpace(v.Campaign) && campaigns.Contains(v.Campaign))
                    || MatchesPlatformSource(group.Key, v.Source, v.ReferrerHost)
                    || landingPaths.Contains(v.Path));
                var matchedRevenue = revenueEvents
                    .Where(v =>
                        (!string.IsNullOrWhiteSpace(v.Campaign) && campaigns.Contains(v.Campaign))
                        || MatchesPlatformSource(group.Key, v.Source, v.ReferrerHost)
                        || landingPaths.Contains(v.Path))
                    .Sum(v => v.RevenueAmount ?? 0m);

                return new AnalyticsAttributionSummaryRow(
                    group.Key,
                    group.Sum(x => x.Impressions),
                    group.Sum(x => x.Clicks),
                    group.Sum(x => x.Spend),
                    group.Sum(x => x.ReportedConversions),
                    matchedVisits,
                    matchedRevenue);
            })
            .OrderByDescending(row => row.Clicks)
            .ThenBy(row => row.SourcePlatform, StringComparer.Ordinal)
            .ToList();
    }

    private static bool MatchesPlatformSource(string platform, string source, string referrerHost) =>
        platform switch
        {
            AnalyticsAttributionPlatforms.SearchConsole => source.Contains("google", StringComparison.OrdinalIgnoreCase) || referrerHost.Contains("google.", StringComparison.OrdinalIgnoreCase),
            AnalyticsAttributionPlatforms.GoogleAds => source.Contains("google", StringComparison.OrdinalIgnoreCase),
            AnalyticsAttributionPlatforms.MetaAds => source.Contains("facebook", StringComparison.OrdinalIgnoreCase) || source.Contains("meta", StringComparison.OrdinalIgnoreCase) || referrerHost.Contains("facebook.com", StringComparison.OrdinalIgnoreCase),
            AnalyticsAttributionPlatforms.LinkedInAds => source.Contains("linkedin", StringComparison.OrdinalIgnoreCase) || referrerHost.Contains("linkedin.com", StringComparison.OrdinalIgnoreCase),
            _ => false
        };

    private static bool MatchesExclusionRule(AnalyticsExclusionRule rule, string? userAgent, string referrerHost, string path) =>
        rule.RuleType switch
        {
            AnalyticsExclusionRuleTypes.UserAgentSubstring =>
                !string.IsNullOrEmpty(userAgent) && userAgent.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase),
            AnalyticsExclusionRuleTypes.ReferrerHost =>
                !string.IsNullOrEmpty(referrerHost)
                && (referrerHost.Equals(rule.Pattern, StringComparison.OrdinalIgnoreCase)
                    || referrerHost.EndsWith("." + rule.Pattern, StringComparison.OrdinalIgnoreCase)),
            AnalyticsExclusionRuleTypes.PathPrefix =>
                path.StartsWith(rule.Pattern, StringComparison.OrdinalIgnoreCase),
            _ => false
        };

    private static string NormalizeCurrency(string? currency)
    {
        var cleaned = Clean(currency, 8).ToUpperInvariant();
        return cleaned.Length == 3 && cleaned.All(char.IsLetter) ? cleaned : "USD";
    }

    private static string Clean(string? value, int maxLength)
    {
        var withoutControlCharacters = new string((value ?? string.Empty)
            .Where(character => !char.IsControl(character))
            .ToArray());
        var clean = withoutControlCharacters.Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength];
    }

    private static (string Device, string Browser) Classify(string? userAgent)
    {
        var ua = userAgent ?? string.Empty;
        var device = ua.Contains("Mobile", StringComparison.OrdinalIgnoreCase)
            ? "Mobile"
            : ua.Contains("Tablet", StringComparison.OrdinalIgnoreCase)
                || ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)
                ? "Tablet"
                : "Desktop";
        var browser = ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase) ? "Edge"
            : ua.Contains("OPR/", StringComparison.OrdinalIgnoreCase) ? "Opera"
            : ua.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) ? "Firefox"
            : ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) ? "Chrome"
            : ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase) ? "Safari"
            : "Other";
        return (device, browser);
    }

    private sealed record GoalReport(
        IReadOnlyList<AnalyticsGoalView> Goals,
        HashSet<string> ActiveConvertingSessions);

    private sealed record SessionJourney(
        string SessionKey,
        string VisitorKey,
        IReadOnlyList<string> Paths);

    private sealed record JourneyReport(
        IReadOnlyList<AnalyticsBreakdownRow> EntryPages,
        IReadOnlyList<AnalyticsBreakdownRow> ExitPages,
        IReadOnlyList<AnalyticsJourneyTransition> Transitions,
        IReadOnlyList<AnalyticsJourneyRow> Journeys);

    private sealed record RetentionReport(
        int NewVisitors,
        int ReturningVisitors,
        decimal ReturningVisitorRate,
        string PeriodLabel,
        IReadOnlyList<AnalyticsRetentionCohort> Cohorts);

    private sealed record HeadlineMetrics(
        int Visitors,
        int PageViews,
        decimal BounceRate,
        TimeSpan AverageEngagement);
}
