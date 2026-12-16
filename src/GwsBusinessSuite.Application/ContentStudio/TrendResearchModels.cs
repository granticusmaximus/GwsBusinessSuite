namespace GwsBusinessSuite.Application.ContentStudio;

public sealed class TrendResearchRequest
{
    public string FocusArea { get; init; } = string.Empty;
    public bool ForceRefresh { get; init; }
}

public sealed class TrendSignal
{
    public string Title { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Tier { get; init; } = "Community";
    public string Excerpt { get; init; } = string.Empty;
    public int Score { get; init; }
    public int CommentCount { get; init; }
}

public sealed record ExistingBlogOverlap(string Title, string Slug, string Reason);

public sealed class TrendTopicSuggestion
{
    public string Topic { get; init; } = string.Empty;
    public string PrimaryKeyword { get; init; } = string.Empty;
    public string SecondaryKeywords { get; init; } = string.Empty;
    public string Rationale { get; init; } = string.Empty;
    public string PositiveTake { get; init; } = string.Empty;
    public string NegativeTake { get; init; } = string.Empty;
    public string GapAddressed { get; init; } = string.Empty;
    public string TargetLevel { get; init; } = "Mid-to-Senior";
    public string SearchIntent { get; init; } = "Reference Guide";
    public int OpportunityScore { get; init; }
    public IReadOnlyList<string> SourceUrls { get; init; } = Array.Empty<string>();
}

public sealed record TrendResearchResult
{
    public DateTimeOffset GeneratedAt { get; init; }
    public string FocusArea { get; init; } = string.Empty;
    public string OverallSummary { get; init; } = string.Empty;
    public string ModelUsed { get; init; } = string.Empty;
    public IReadOnlyList<string> WhatsBeingSaid { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> WhatsBeingMissed { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Controversies { get; init; } = Array.Empty<string>();
    public IReadOnlyList<ExistingBlogOverlap> ExistingBlogOverlaps { get; init; } = Array.Empty<ExistingBlogOverlap>();
    public IReadOnlyList<TrendSignal> Signals { get; init; } = Array.Empty<TrendSignal>();
    public IReadOnlyList<TrendTopicSuggestion> Suggestions { get; init; } = Array.Empty<TrendTopicSuggestion>();
    public bool FromCache { get; init; }
}