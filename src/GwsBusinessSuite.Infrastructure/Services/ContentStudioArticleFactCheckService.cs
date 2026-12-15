using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class ContentStudioArticleFactCheckService : IArticleFactCheckService
{
    public const int ClaimBudget = 3;

    private static readonly Regex MarkdownNoisePattern = new(
        @"```[\s\S]*?```|`[^`]+`|!?\[[^\]]*\]\([^)]*\)|[#>*_]",
        RegexOptions.Compiled);
    private static readonly Regex SentenceSplitPattern = new(@"(?<=[.!?])\s+|\r?\n+", RegexOptions.Compiled);
    private static readonly Regex NumericOrPercentPattern = new(@"\b\d+(?:\.\d+)?(?=%|\b)", RegexOptions.Compiled);
    private static readonly Regex YearOrVersionPattern = new(@"\b(?:19|20)\d{2}\b|\bv?\d+\.\d+\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AbsoluteClaimPattern = new(
        @"\b(always|never|all|none|only|guarantees?|prevents?|impossible|must)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TechnicalRiskPattern = new(
        @"\b(security|vulnerability|performance|faster|slower|memory|supported|deprecated|removed|requires?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Func<string, string, CancellationToken, Task<ClaimCheckResult>> _checkClaim;

    public ContentStudioArticleFactCheckService(WorldNewsService worldNews)
        : this(worldNews.CheckClaimLightAsync)
    {
    }

    internal ContentStudioArticleFactCheckService(Func<string, string, CancellationToken, Task<ClaimCheckResult>> checkClaim)
    {
        _checkClaim = checkClaim;
    }

    public async Task<ArticleFactCheckResult> CheckAsync(
        string markdown,
        string username,
        CancellationToken cancellationToken = default)
    {
        var candidates = SelectRiskyClaims(markdown);
        var findings = new List<ArticleFactCheckFinding>();
        foreach (var claim in candidates.Take(ClaimBudget))
        {
            try
            {
                var checkedClaim = await _checkClaim(claim, username, cancellationToken);
                findings.Add(new ArticleFactCheckFinding(
                    checkedClaim.Claim,
                    checkedClaim.Verdict.Leaning,
                    checkedClaim.Verdict.Confidence,
                    checkedClaim.Verdict.Reason,
                    checkedClaim.Sources
                        .Select(source => source.Url)
                        .Where(url => !string.IsNullOrWhiteSpace(url))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(4)
                        .ToList()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                findings.Add(new ArticleFactCheckFinding(
                    claim,
                    ClaimCheck.Leanings.Unproven,
                    0,
                    "This claim could not be checked against retrieved sources right now.",
                    Array.Empty<string>()));
            }
        }

        return new ArticleFactCheckResult(findings, candidates.Count, ClaimBudget);
    }

    internal static IReadOnlyList<string> SelectRiskyClaims(string markdown)
    {
        var plain = MarkdownNoisePattern.Replace(markdown ?? string.Empty, " ");
        return SentenceSplitPattern.Split(plain)
            .Select(sentence => sentence.Trim())
            .Where(sentence => sentence.Length is >= 20 and <= 600)
            .Select(sentence => new
            {
                Text = sentence,
                Score = (NumericOrPercentPattern.IsMatch(sentence) ? 4 : 0)
                    + (YearOrVersionPattern.IsMatch(sentence) ? 3 : 0)
                    + (AbsoluteClaimPattern.IsMatch(sentence) ? 3 : 0)
                    + (TechnicalRiskPattern.IsMatch(sentence) ? 2 : 0)
            })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Text.Length)
            .Select(candidate => candidate.Text)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
    }
}
