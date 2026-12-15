using GwsBusinessSuite.Application.ContentStudio;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class ContentStudioArticleFactCheckService(WorldNewsService worldNews) : IArticleFactCheckService
{
    public const int ClaimBudget = 3;

    public async Task<ArticleFactCheckResult> CheckAsync(
        string markdown,
        string username,
        CancellationToken cancellationToken = default)
    {
        var candidates = SelectRiskyClaims(markdown);
        var checks = new List<GwsBusinessSuite.WorldNewsKit.ClaimCheckResult>();
        foreach (var claim in candidates.Take(ClaimBudget))
        {
            checks.Add(await worldNews.CheckClaimLightAsync(claim, username, cancellationToken));
        }
        return new ArticleFactCheckResult(checks.Select(claim => new ArticleFactCheckFinding(
            claim.Claim,
            claim.Verdict.Leaning,
            claim.Verdict.Confidence,
            claim.Verdict.Reason,
            claim.Sources.Select(source => source.Url).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList()))
            .ToList(), candidates.Count, ClaimBudget);
    }

    internal static IReadOnlyList<string> SelectRiskyClaims(string markdown)
    {
        var plain = System.Text.RegularExpressions.Regex.Replace(markdown ?? string.Empty,
            @"```[\s\S]*?```|`[^`]+`|!?\[[^\]]*\]\([^)]*\)|[#>*_]", " ");
        return System.Text.RegularExpressions.Regex.Split(plain, @"(?<=[.!?])\s+|\r?\n+")
            .Select(sentence => sentence.Trim())
            .Where(sentence => sentence.Length is >= 30 and <= 600)
            .Select(sentence => new
            {
                Text = sentence,
                Score = (System.Text.RegularExpressions.Regex.IsMatch(sentence, @"\b\d+(?:\.\d+)?%?\b") ? 4 : 0)
                    + (System.Text.RegularExpressions.Regex.IsMatch(sentence, @"\b(?:19|20)\d{2}\b|\bv?\d+\.\d+\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 3 : 0)
                    + (System.Text.RegularExpressions.Regex.IsMatch(sentence, @"\b(always|never|all|none|only|guarantees?|prevents?|impossible|must)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 3 : 0)
                    + (System.Text.RegularExpressions.Regex.IsMatch(sentence, @"\b(security|vulnerability|performance|faster|slower|memory|supported|deprecated|removed|requires?)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 2 : 0)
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
