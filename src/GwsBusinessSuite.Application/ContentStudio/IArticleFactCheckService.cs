namespace GwsBusinessSuite.Application.ContentStudio;

public sealed record ArticleFactCheckFinding(
    string Claim,
    string Verdict,
    int Confidence,
    string Reason,
    IReadOnlyList<string> SourceUrls);

public sealed record ArticleFactCheckResult(IReadOnlyList<ArticleFactCheckFinding> Findings, int CandidateCount, int Budget)
{
    public int SupportedCount => Findings.Count(x => x.Verdict == "Supported");
    public IReadOnlyList<ArticleFactCheckFinding> NeedsReview => Findings
        .Where(x => x.Verdict != "Supported")
        .ToList();
    public bool BudgetExhausted => CandidateCount > Budget;
}

public interface IArticleFactCheckService
{
    Task<ArticleFactCheckResult> CheckAsync(string markdown, string username, CancellationToken cancellationToken = default);
}
