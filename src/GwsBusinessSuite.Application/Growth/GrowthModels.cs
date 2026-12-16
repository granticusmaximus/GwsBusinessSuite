namespace GwsBusinessSuite.Application.Growth;

public sealed record WebAnalyticsEventInput(
    string EventName,
    string VisitorKey,
    string SessionKey,
    string Path,
    string? PageTitle,
    string? Referrer,
    string? Source,
    string? Medium,
    string? Campaign,
    int EngagementSeconds,
    decimal? RevenueAmount = null,
    string? CurrencyCode = null,
    string? ConversionId = null);

public sealed record AnalyticsRevenueRow(string Label, decimal Revenue, int Orders, decimal AverageOrderValue);

public sealed record AnalyticsExclusionRuleInput(
    Guid? Id,
    string RuleType,
    string Pattern,
    string Reason,
    bool IsEnabled);

public sealed record AnalyticsExclusionRuleView(
    Guid Id,
    string RuleType,
    string Pattern,
    string Reason,
    bool IsEnabled,
    int HitCount);

public sealed record AnalyticsExclusionLogView(
    Guid Id,
    Guid? RuleId,
    string RuleType,
    string MatchedPattern,
    string EventName,
    string Path,
    string ReferrerHost,
    DateTimeOffset OccurredAt);

public sealed record AnalyticsAttributionInput(
    string SourcePlatform,
    DateOnly Date,
    string CampaignOrQuery,
    string LandingPath,
    int Impressions,
    int Clicks,
    decimal Spend,
    int ReportedConversions);

public sealed record AnalyticsAttributionSummaryRow(
    string SourcePlatform,
    int Impressions,
    int Clicks,
    decimal Spend,
    int ReportedConversions,
    int FirstPartyVisits,
    decimal FirstPartyRevenue);

public sealed record AnalyticsRollupResult(int RolledUpDays, int PrunedEvents, int PrunedExclusionLogs, int RetentionDays);

public sealed record AnalyticsMetric(string Label, int Value, decimal ChangePercent = 0);
public sealed record AnalyticsPoint(DateOnly Date, int Visitors, int PageViews);
public sealed record AnalyticsBreakdownRow(string Label, int Visitors, int Views, decimal Share);
public sealed record AnalyticsJourneyTransition(
    string FromPath,
    string ToPath,
    int Sessions,
    decimal Share);
public sealed record AnalyticsJourneyRow(
    string Path,
    int Sessions,
    decimal Share,
    int Steps);
public sealed record AnalyticsPeriodComparison(decimal PreviousValue, decimal? ChangePercent);
public sealed record AnalyticsAnnotationInput(Guid? Id, DateOnly Date, string Note);
public sealed record AnalyticsAnnotationView(Guid Id, DateOnly Date, string Note);
public sealed record AnalyticsReportScheduleInput(
    Guid? Id,
    string Name,
    string RecipientEmail,
    string Frequency,
    int RangeDays,
    int DeliveryDay,
    int DeliveryHourUtc,
    bool IsActive);
public sealed record AnalyticsReportScheduleView(
    Guid Id,
    string Name,
    string RecipientEmail,
    string Frequency,
    int RangeDays,
    int DeliveryDay,
    int DeliveryHourUtc,
    bool IsActive,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastDeliveredAt,
    string LastStatus,
    string LastError);
public sealed record GrowthReportEmail(
    string RecipientEmail,
    string Subject,
    string PlainTextBody,
    string HtmlBody);
public sealed record GrowthReportDeliveryConfiguration(bool IsConfigured, string Message);
public sealed record AnalyticsGoalInput(
    Guid? Id,
    string Name,
    string MatchType,
    string MatchValue,
    bool IsActive);

public sealed record AnalyticsGoalView(
    Guid Id,
    string Name,
    string MatchType,
    string MatchValue,
    bool IsActive,
    int Conversions,
    int ConvertingVisitors,
    decimal ConversionRate,
    DateTimeOffset? LastConvertedAt,
    string TopSource);

public sealed record AnalyticsFunnelStepInput(
    string Name,
    string MatchType,
    string MatchValue);

public sealed record AnalyticsFunnelInput(
    Guid? Id,
    string Name,
    bool IsActive,
    IReadOnlyList<AnalyticsFunnelStepInput> Steps);

public sealed record AnalyticsFunnelStepView(
    Guid Id,
    string Name,
    string MatchType,
    string MatchValue,
    int SortOrder,
    int ReachedSessions,
    int DropOffSessions,
    decimal StepConversionRate,
    decimal DropOffRate);

public sealed record AnalyticsFunnelView(
    Guid Id,
    string Name,
    bool IsActive,
    int StartedSessions,
    int CompletedSessions,
    decimal CompletionRate,
    IReadOnlyList<AnalyticsFunnelStepView> Steps);

public sealed record AnalyticsSegmentRuleInput(
    string Dimension,
    string Operator,
    string Value);

public sealed record AnalyticsSegmentInput(
    Guid? Id,
    string Name,
    IReadOnlyList<AnalyticsSegmentRuleInput> Rules);

public sealed record AnalyticsSegmentRuleView(
    Guid Id,
    string Dimension,
    string Operator,
    string Value,
    int SortOrder);

public sealed record AnalyticsSegmentView(
    Guid Id,
    string Name,
    IReadOnlyList<AnalyticsSegmentRuleView> Rules);

public sealed record AnalyticsRetentionCell(
    int PeriodIndex,
    int? Visitors,
    decimal? Rate);

public sealed record AnalyticsRetentionCohort(
    DateOnly CohortStart,
    int Visitors,
    IReadOnlyList<AnalyticsRetentionCell> Periods);

public sealed class GrowthAnalyticsDashboard
{
    public int Visitors { get; init; }
    public int PageViews { get; init; }
    public int Sessions { get; init; }
    public decimal BounceRate { get; init; }
    public decimal ViewsPerSession { get; init; }
    public TimeSpan AverageEngagement { get; init; }
    public int VisitorsNow { get; init; }
    public int TotalConversions { get; init; }
    public decimal OverallConversionRate { get; init; }
    public int NewVisitors { get; init; }
    public int ReturningVisitors { get; init; }
    public decimal ReturningVisitorRate { get; init; }
    public AnalyticsPeriodComparison VisitorsComparison { get; init; } = new(0, 0);
    public AnalyticsPeriodComparison PageViewsComparison { get; init; } = new(0, 0);
    public AnalyticsPeriodComparison BounceRateComparison { get; init; } = new(0, 0);
    public AnalyticsPeriodComparison AverageEngagementComparison { get; init; } = new(0, 0);
    public bool GeoLocationConfigured { get; init; }
    // Non-null whenever the loaded location database carries a credit obligation - rendered by
    // GrowthGeoPanel. See AnalyticsGeoAttribution for why this is data rather than fixed markup.
    public AnalyticsGeoAttribution? GeoAttribution { get; init; }
    public string RetentionPeriodLabel { get; init; } = "Day";
    public IReadOnlyList<AnalyticsRetentionCohort> RetentionCohorts { get; init; } = [];
    public IReadOnlyList<AnalyticsPoint> Trend { get; init; } = [];
    // The same days of the period before (T5, 06-11-26), for the comparison lines.
    public IReadOnlyList<AnalyticsPoint> PreviousTrend { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> TopPages { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> TopSources { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> Campaigns { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> Devices { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> Browsers { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> Countries { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> Regions { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> EntryPages { get; init; } = [];
    public IReadOnlyList<AnalyticsBreakdownRow> ExitPages { get; init; } = [];
    public IReadOnlyList<AnalyticsJourneyTransition> JourneyTransitions { get; init; } = [];
    public IReadOnlyList<AnalyticsJourneyRow> Journeys { get; init; } = [];
    public IReadOnlyList<AnalyticsAnnotationView> Annotations { get; init; } = [];
    public IReadOnlyList<AnalyticsGoalView> Goals { get; init; } = [];
    public IReadOnlyList<AnalyticsFunnelView> Funnels { get; init; } = [];
    public decimal TotalRevenue { get; init; }
    public int Orders { get; init; }
    public decimal AverageOrderValue { get; init; }
    public IReadOnlyList<AnalyticsRevenueRow> RevenueBySource { get; init; } = [];
    public IReadOnlyList<AnalyticsAttributionSummaryRow> AttributionSummary { get; init; } = [];
    public int ExcludedEventsCount { get; init; }
    public int RetentionDays { get; init; } = 365;
}

public sealed record SocialAccountView(
    Guid Id,
    string Network,
    string DisplayName,
    string ExternalAccountId,
    bool IsEnabled,
    bool HasCredential,
    DateTimeOffset? LastPublishedAt,
    string AuthMode = "ManualToken",
    DateTimeOffset? TokenExpiresAt = null);

public sealed record SocialAccountInput(
    Guid? Id,
    string Network,
    string DisplayName,
    string ExternalAccountId,
    string AccessToken,
    bool IsEnabled);

public sealed record SocialTargetDraft(Guid SocialAccountId, string Content);

public sealed record SocialPostView(
    Guid Id,
    string Title,
    string SourceUrl,
    string Status,
    DateTimeOffset? ScheduledFor,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<SocialPostTargetView> Targets,
    string MediaUrl = "",
    string MediaAltText = "",
    string MediaType = "",
    string ApprovalRequestedBy = "",
    string ApprovedBy = "",
    DateTimeOffset? ApprovedAt = null,
    string ApprovalNotes = "",
    string UtmSource = "",
    string UtmMedium = "",
    string UtmCampaign = "");

public sealed record SocialPostTargetView(
    Guid Id,
    Guid SocialAccountId,
    string Network,
    string AccountName,
    string Content,
    string Status,
    string ExternalPostId,
    string ErrorMessage,
    int RetryCount,
    DateTimeOffset? NextRetryAt,
    int LikesCount = 0,
    int CommentsCount = 0,
    int SharesCount = 0,
    int ImpressionsCount = 0,
    int ClicksCount = 0,
    DateTimeOffset? EngagementSyncedAt = null);

public sealed record SocialPublishResult(bool IsSuccess, string Message);

public sealed record SocialPostAlertView(
    Guid Id,
    Guid SocialPostId,
    string PostTitle,
    string Severity,
    string Message,
    bool IsRead,
    DateTimeOffset CreatedAt);
