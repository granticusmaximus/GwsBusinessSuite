using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

// Sanitized incremental repository index entry for SentinelGPT code citations.
// Never stores secrets, build outputs, binaries, databases, or user-private data.
public sealed class SentinelRepoIndexEntry : AuditableEntity
{
    public required string RelativePath { get; set; }
    public required string ContentSha256 { get; set; }
    public int LineCount { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public string IndexedSummary { get; set; } = string.Empty;
    public string IndexedContent { get; set; } = string.Empty;
}

// Persisted run of the versioned GWS 1.0 SentinelGPT evaluation suite covering
// correctness, grounding, citation validity, assumption correction, refusal boundaries,
// first-token latency, and total response time.
public sealed class SentinelEvaluationRun : AuditableEntity
{
    public required string SuiteVersion { get; set; }
    public required string Model { get; set; }
    public int TotalCases { get; set; }
    public int PassedCases { get; set; }
    public decimal CorrectnessScore { get; set; }
    public decimal GroundingScore { get; set; }
    public decimal CitationValidityScore { get; set; }
    public decimal AssumptionCorrectionScore { get; set; }
    public decimal RefusalBoundaryScore { get; set; }
    public int AverageFirstTokenMs { get; set; }
    public int AverageTotalMs { get; set; }
    public string SummaryJson { get; set; } = "[]";
    public long RunAtUnixSeconds { get; set; }
}

public static class AnalyticsExclusionRuleTypes
{
    public const string UserAgentSubstring = "UserAgentSubstring";
    public const string ReferrerHost = "ReferrerHost";
    public const string PathPrefix = "PathPrefix";

    public static readonly string[] All = [UserAgentSubstring, ReferrerHost, PathPrefix];
}

public sealed class AnalyticsExclusionRule : AuditableEntity
{
    public required string RuleType { get; set; }
    public required string Pattern { get; set; }
    public string Reason { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public int HitCount { get; set; }
}

// Auditable log of dropped bot/referrer-spam events. Intentionally records zero IP addresses
// and zero raw user-agent strings to preserve Growth Studio's privacy guarantees.
public sealed class AnalyticsExclusionLog : AuditableEntity
{
    public Guid? RuleId { get; set; }
    public required string RuleType { get; set; }
    public required string MatchedPattern { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string ReferrerHost { get; set; } = string.Empty;
    public long OccurredAtUnixSeconds { get; set; }
}

public static class AnalyticsAttributionPlatforms
{
    public const string SearchConsole = "SearchConsole";
    public const string GoogleAds = "GoogleAds";
    public const string MetaAds = "MetaAds";
    public const string LinkedInAds = "LinkedInAds";
    public const string Custom = "Custom";

    public static readonly string[] All = [SearchConsole, GoogleAds, MetaAds, LinkedInAds, Custom];
}

public sealed class AnalyticsAttributionRecord : AuditableEntity
{
    public required string SourcePlatform { get; set; }
    public DateOnly Date { get; set; }
    public required string CampaignOrQuery { get; set; }
    public string LandingPath { get; set; } = string.Empty;
    public int Impressions { get; set; }
    public int Clicks { get; set; }
    public decimal Spend { get; set; }
    public int ReportedConversions { get; set; }
}

public sealed class AnalyticsDailyRollup : AuditableEntity
{
    public DateOnly Date { get; set; }
    public required string Path { get; set; }
    public string Source { get; set; } = string.Empty;
    public int Visitors { get; set; }
    public int PageViews { get; set; }
    public int Sessions { get; set; }
    public int EngagementSeconds { get; set; }
    public decimal RevenueAmount { get; set; }
    public int Orders { get; set; }
}

public sealed class SocialCampaignTemplate : AuditableEntity
{
    public required string Name { get; set; }
    public string Category { get; set; } = "General";
    public string DefaultPrompt { get; set; } = string.Empty;
    public string DefaultSourceUrl { get; set; } = string.Empty;
    public string DefaultUtmCampaign { get; set; } = string.Empty;
    public string DefaultNetworksCsv { get; set; } = string.Empty;
}

public static class SocialInboxStatuses
{
    public const string Open = "Open";
    public const string Replied = "Replied";
    public const string Dismissed = "Dismissed";

    public static readonly string[] All = [Open, Replied, Dismissed];
}

public sealed class SocialInboxItem : AuditableEntity
{
    public Guid? SocialAccountId { get; set; }
    public Guid? SocialPostTargetId { get; set; }
    public required string Network { get; set; }
    public string ExternalItemId { get; set; } = string.Empty;
    public required string AuthorName { get; set; }
    public required string Body { get; set; }
    public string Status { get; set; } = SocialInboxStatuses.Open;
    public string ReplyText { get; set; } = string.Empty;
    public DateTimeOffset? RepliedAt { get; set; }
    public long ReceivedAtUnixSeconds { get; set; }
}
