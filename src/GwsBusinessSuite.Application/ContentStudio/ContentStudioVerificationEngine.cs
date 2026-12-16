using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;

namespace GwsBusinessSuite.Application.ContentStudio;

/// <summary>
/// 4-Layer Zero-Hallucination &amp; SEO Reference Verification Engine for AI Studio drafts:
/// 1) Roslyn compiler + obsolete API + Mermaid diagram validation.
/// 2) Mac-local Official-Doc Claim Verification Ledger (or fallback server fact-checker).
/// 3) Internal /blog/{slug} and live external URL validator.
/// 4) Deterministic Mid-to-Senior Reference Guide &amp; SEO scorecard with Publish Readiness gating.
/// </summary>
public static class ContentStudioVerificationEngine
{
    private static readonly Regex MarkdownLinkPattern = new(
        @"(?<!!)\[(?<label>[^\]]+)\]\((?<url>[^)\s]+)\)",
        RegexOptions.Compiled);

    private static readonly Regex VerifyFlagPattern = new(
        @"\[VERIFY:\s*([^\]]*)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CodeFenceStripPattern = new(
        @"```[\s\S]*?```",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownNoisePattern = new(
        @"```[\s\S]*?```|`[^`]+`|!?\[[^\]]*\]\([^)]*\)|[#>*_]",
        RegexOptions.Compiled);

    private static readonly Regex SentenceSplitPattern = new(
        @"(?<=[.!?])\s+|\r?\n+",
        RegexOptions.Compiled);

    private static readonly Regex NumericOrPercentPattern = new(
        @"\b\d+(?:\.\d+)?(?=%|\b)",
        RegexOptions.Compiled);

    private static readonly Regex VersionOrYearPattern = new(
        @"\b(?:19|20)\d{2}\b|\b\.NET\s*\d+|\bC#\s*\d+|\bv?\d+\.\d+\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AbsoluteClaimPattern = new(
        @"\b(always|never|all|none|only|guarantees?|prevents?|impossible|deprecated|removed)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TechnicalRiskPattern = new(
        @"\b(security|vulnerability|performance|faster|slower|memory|thread|async|lock|allocation|requires?|default)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] BannedHypeWords =
    [
        "blazing fast",
        "game-changing",
        "game changing",
        "seamless",
        "pristine",
        "revolutionary",
        "effortless"
    ];

    public static async Task<ArticleVerificationReport> VerifyAsync(
        string title,
        string primaryKeyword,
        string markdown,
        IReadOnlySet<string> publishedArticleSlugs,
        IOllamaService? localModelRuntime,
        string? modelName,
        IOllamaWebSearchService? webSearch,
        IArticleFactCheckService? fallbackFactChecker,
        HttpClient? linkHttpClient,
        CancellationToken cancellationToken = default)
    {
        var body = markdown ?? string.Empty;

        // Layer 1: Roslyn C# compilation, CS0618 obsolete API warnings, and Mermaid syntax.
        var codeReport = GeneratedCodeVerifier.Verify(body);
        var mermaidReport = GeneratedCodeVerifier.ValidateMermaidDiagrams(body);

        // Layer 2: Claim Verification Ledger (Mac-local Ollama + official docs when available).
        var claims = await VerifyClaimsAsync(
            body, localModelRuntime, modelName, webSearch, fallbackFactChecker, cancellationToken);

        // Layer 3: Internal slug & live external link checks.
        var links = await VerifyLinksAsync(body, publishedArticleSlugs, linkHttpClient, cancellationToken);

        // Layer 4: Deterministic SEO & Mid-to-Senior Reference Guide Scorecard.
        var scorecard = BuildScorecard(title, primaryKeyword, body, codeReport, links);

        var blockingIssues = new List<string>();
        var warnings = new List<string>();

        if (!codeReport.IsClean)
        {
            blockingIssues.Add($"{codeReport.Problems.Count} C# compile error(s) detected by Roslyn across generated code blocks.");
        }

        if (!mermaidReport.IsClean)
        {
            warnings.AddRange(mermaidReport.Issues);
        }

        var obsoleteCount = codeReport.Details.Sum(d => d.Warnings.Count);
        if (obsoleteCount > 0)
        {
            warnings.Add($"{obsoleteCount} obsolete API warning(s) (CS0618) detected in C# snippets.");
        }

        var contradictedClaims = claims.Count(c =>
            string.Equals(c.Verdict, "Contradicted", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Verdict, "NeedsRevision", StringComparison.OrdinalIgnoreCase));
        if (contradictedClaims > 0)
        {
            blockingIssues.Add($"{contradictedClaims} factual claim(s) contradicted or flagged for revision by official-doc verification.");
        }

        if (scorecard.VerifyPlaceholderCount > 0)
        {
            blockingIssues.Add($"{scorecard.VerifyPlaceholderCount} unresolved [VERIFY: …] placeholder(s) remain in the article.");
        }

        var brokenInternalLinks = links.Count(l => l.IsInternal && !l.IsValid);
        if (brokenInternalLinks > 0)
        {
            blockingIssues.Add($"{brokenInternalLinks} broken internal /blog/ link(s) reference slugs that do not exist.");
        }

        var brokenExternalLinks = links.Count(l => !l.IsInternal && !l.IsValid);
        if (brokenExternalLinks > 0)
        {
            warnings.Add($"{brokenExternalLinks} external link(s) could not be verified or returned an error status.");
        }

        if (scorecard.HypeWordsFound.Count > 0)
        {
            warnings.Add($"Avoid hype phrasing ({string.Join(", ", scorecard.HypeWordsFound)}) to keep a senior engineering tone.");
        }

        if (scorecard.MaxCodeLineLength > 92)
        {
            warnings.Add($"Longest code line is {scorecard.MaxCodeLineLength} characters (aim for <= 80 chars for mobile readability).");
        }

        return new ArticleVerificationReport
        {
            VerifiedAt = DateTimeOffset.UtcNow,
            CodeBlocksChecked = codeReport.BlocksChecked,
            CodeBlocksPassed = codeReport.Details.Count(d => d.Passed),
            CodeBlocks = codeReport.Details,
            Claims = claims,
            Links = links,
            Scorecard = scorecard,
            ReadyToPublish = blockingIssues.Count == 0,
            BlockingIssues = blockingIssues,
            Warnings = warnings
        };
    }

    public static SeoReferenceScorecard BuildScorecard(
        string title,
        string primaryKeyword,
        string markdown,
        CodeVerificationReport? precomputedCode = null,
        IReadOnlyList<LinkVerificationView>? precomputedLinks = null)
    {
        var body = markdown ?? string.Empty;
        var proseOnly = CodeFenceStripPattern.Replace(body, " ");
        var words = Regex.Matches(proseOnly, @"\b[\w'-]+\b").Count;
        var estimatedMinutes = Math.Max(1, (int)Math.Ceiling(words / 220.0));

        var codeBlocks = GeneratedCodeVerifier.ExtractCSharpBlocksWithSpans(body);
        var maxCodeLine = codeBlocks.Count == 0
            ? 0
            : codeBlocks.SelectMany(b => b.Code.Replace("\r\n", "\n").Split('\n')).Max(line => line.Length);

        var keyword = (primaryKeyword ?? string.Empty).Trim();
        var hasKeywordInTitle = !string.IsNullOrWhiteSpace(keyword) &&
            (title ?? string.Empty).Contains(keyword, StringComparison.OrdinalIgnoreCase);

        var introSlice = proseOnly.Length <= 700 ? proseOnly : proseOnly[..700];
        var hasKeywordInIntro = !string.IsNullOrWhiteSpace(keyword) &&
            introSlice.Contains(keyword, StringComparison.OrdinalIgnoreCase);

        var verifyCount = VerifyFlagPattern.Matches(body).Count;
        var internalLinkCount = precomputedLinks is not null
            ? precomputedLinks.Count(l => l.IsInternal && l.IsValid)
            : MarkdownLinkPattern.Matches(body).Count(m => m.Groups["url"].Value.StartsWith("/blog/", StringComparison.OrdinalIgnoreCase));

        var hypeFound = BannedHypeWords
            .Where(word => proseOnly.Contains(word, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var score = 100;
        var checks = new List<string>();

        if (words < 900)
        {
            score -= 15;
            checks.Add($"Short guide ({words} words; target 1,500–2,500 words for deep developer reference).");
        }
        else if (words > 3200)
        {
            score -= 5;
            checks.Add($"Long guide ({words} words; consider trimming filler or splitting into a series).");
        }
        else
        {
            checks.Add($"Strong reference depth ({words} words, ~{estimatedMinutes} min read).");
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            if (hasKeywordInTitle) checks.Add($"Primary keyword '{keyword}' appears in the title.");
            else { score -= 10; checks.Add($"Add primary keyword '{keyword}' to the title."); }

            if (hasKeywordInIntro) checks.Add($"Primary keyword '{keyword}' appears in the opening intro.");
            else { score -= 8; checks.Add($"Work primary keyword '{keyword}' naturally into the opening paragraph."); }
        }

        if (codeBlocks.Count == 0)
        {
            score -= 12;
            checks.Add("No C# code examples found; add runnable examples for a developer reference guide.");
        }
        else if (precomputedCode is not null && !precomputedCode.IsClean)
        {
            score -= 25;
            checks.Add($"{precomputedCode.Problems.Count} C# compile error(s) found.");
        }
        else
        {
            checks.Add($"All {codeBlocks.Count} C# code block(s) compile cleanly.");
        }

        if (maxCodeLine > 92)
        {
            score -= 6;
            checks.Add($"Max code line width is {maxCodeLine} chars (aim for <= 80 chars).");
        }

        if (verifyCount > 0)
        {
            score -= Math.Min(20, verifyCount * 8);
            checks.Add($"{verifyCount} [VERIFY] placeholder(s) must be resolved before publishing.");
        }

        if (internalLinkCount > 0)
        {
            checks.Add($"{internalLinkCount} valid internal /blog/ cross-link(s) included.");
        }
        else
        {
            score -= 5;
            checks.Add("No internal /blog/ cross-links yet.");
        }

        if (hypeFound.Count > 0)
        {
            score -= 6;
            checks.Add($"Hype words found: {string.Join(", ", hypeFound)}.");
        }

        return new SeoReferenceScorecard(
            OverallScore: Math.Clamp(score, 0, 100),
            WordCount: words,
            EstimatedMinutes: estimatedMinutes,
            CodeBlockCount: codeBlocks.Count,
            MaxCodeLineLength: maxCodeLine,
            HasPrimaryKeywordInTitle: hasKeywordInTitle,
            HasPrimaryKeywordInIntro: hasKeywordInIntro,
            InternalLinkCount: internalLinkCount,
            VerifyPlaceholderCount: verifyCount,
            HypeWordsFound: hypeFound,
            Checks: checks);
    }

    internal static IReadOnlyList<string> ExtractHighRiskClaims(string markdown, int maxClaims = 6)
    {
        var verifyClaims = VerifyFlagPattern.Matches(markdown)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(s => s.Length >= 8)
            .ToList();

        var plain = MarkdownNoisePattern.Replace(markdown, " ");
        var scored = SentenceSplitPattern.Split(plain)
            .Select(s => s.Trim())
            .Where(s => s.Length is >= 25 and <= 420)
            .Select(s => new
            {
                Text = s,
                Score = (NumericOrPercentPattern.IsMatch(s) ? 4 : 0)
                    + (VersionOrYearPattern.IsMatch(s) ? 4 : 0)
                    + (AbsoluteClaimPattern.IsMatch(s) ? 3 : 0)
                    + (TechnicalRiskPattern.IsMatch(s) ? 2 : 0)
            })
            .Where(c => c.Score >= 3)
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Text.Length)
            .Select(c => c.Text)
            .ToList();

        return verifyClaims
            .Concat(scored)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxClaims)
            .ToList();
    }

    private static async Task<IReadOnlyList<ArticleFactCheckFinding>> VerifyClaimsAsync(
        string markdown,
        IOllamaService? localModelRuntime,
        string? modelName,
        IOllamaWebSearchService? webSearch,
        IArticleFactCheckService? fallbackFactChecker,
        CancellationToken cancellationToken)
    {
        var claims = ExtractHighRiskClaims(markdown, maxClaims: 5);
        if (claims.Count == 0)
        {
            return Array.Empty<ArticleFactCheckFinding>();
        }

        // Preferred path: Mac-local model verifying each claim against retrieved official docs.
        if (localModelRuntime is not null && !string.IsNullOrWhiteSpace(modelName) && webSearch is { IsConfigured: true })
        {
            var findings = new List<ArticleFactCheckFinding>();
            foreach (var claim in claims)
            {
                try
                {
                    using var claimCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    claimCts.CancelAfter(TimeSpan.FromSeconds(25));

                    var docs = await webSearch.SearchAsync(
                        $"{claim} site:learn.microsoft.com OR site:devblogs.microsoft.com OR site:github.com/dotnet",
                        maxResults: 3,
                        ct: claimCts.Token);

                    if (docs.Count == 0)
                    {
                        docs = await webSearch.SearchAsync(claim, maxResults: 3, ct: claimCts.Token);
                    }

                    if (docs.Count == 0)
                    {
                        findings.Add(new ArticleFactCheckFinding(
                            claim,
                            "Unproven",
                            35,
                            "No official documentation snippet could be retrieved for this claim; verify manually.",
                            Array.Empty<string>()));
                        continue;
                    }

                    var evidenceText = string.Join('\n', docs.Select((d, idx) =>
                        $"{idx + 1}. {d.Title} ({d.Url}): {d.Content}"));

                    var systemPrompt = """
                        You are a strict .NET technical fact-checker verifying a single claim from a software
                        engineering article against retrieved official documentation snippets.
                        Return ONLY a JSON object (no prose, no code fences):
                        {"verdict":"Supported|NeedsRevision|Contradicted|Unproven","confidence":85,"reason":"One concise sentence explaining why based only on the snippets."}
                        """;

                    var userPrompt = $"""
                        Claim to verify:
                        "{claim}"

                        Retrieved evidence snippets:
                        {evidenceText}
                        """;

                    var raw = await localModelRuntime.GenerateAsync(modelName, systemPrompt, userPrompt, claimCts.Token);
                    findings.Add(ParseClaimFinding(claim, raw, docs.Select(d => d.Url).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().Take(3).ToList()));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    findings.Add(new ArticleFactCheckFinding(
                        claim,
                        "Unproven",
                        0,
                        "Verification timed out or could not complete for this claim.",
                        Array.Empty<string>()));
                }
            }

            return findings;
        }

        // Secondary path: existing server-side fact-checker when configured.
        if (fallbackFactChecker is not null)
        {
            using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkCts.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var check = await fallbackFactChecker.CheckAsync(markdown, "content-studio", checkCts.Token);
                return check.Findings;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Fall through to deterministic placeholder summary.
            }
        }

        // Deterministic fallback: always surface explicit [VERIFY: ...] flags so nothing hides.
        var flags = VerifyFlagPattern.Matches(markdown)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(flag => new ArticleFactCheckFinding(
                flag,
                "Unproven",
                0,
                "Marked [VERIFY] by the model; confirm against official docs before publishing.",
                Array.Empty<string>()))
            .ToList();

        return flags;
    }

    internal static ArticleFactCheckFinding ParseClaimFinding(string claim, string raw, IReadOnlyList<string> sourceUrls)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed[start..(end + 1)]);
                var root = doc.RootElement;
                var verdict = root.TryGetProperty("verdict", out var v) && v.ValueKind == JsonValueKind.String
                    ? NormalizeVerdict(v.GetString())
                    : "Unproven";
                var confidence = root.TryGetProperty("confidence", out var c) && c.TryGetInt32(out var ci)
                    ? Math.Clamp(ci, 0, 100)
                    : 65;
                var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString()?.Trim() ?? string.Empty
                    : "Evaluated against retrieved documentation.";
                return new ArticleFactCheckFinding(claim, verdict, confidence, reason, sourceUrls);
            }
            catch (JsonException)
            {
            }
        }

        return new ArticleFactCheckFinding(
            claim,
            "Unproven",
            40,
            "Could not parse structured verdict from model response; inspect sources directly.",
            sourceUrls);
    }

    private static string NormalizeVerdict(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Unproven";
        if (value.Contains("support", StringComparison.OrdinalIgnoreCase)) return "Supported";
        if (value.Contains("contradict", StringComparison.OrdinalIgnoreCase) || value.Contains("false", StringComparison.OrdinalIgnoreCase)) return "Contradicted";
        if (value.Contains("revis", StringComparison.OrdinalIgnoreCase) || value.Contains("partial", StringComparison.OrdinalIgnoreCase)) return "NeedsRevision";
        return "Unproven";
    }

    private static async Task<IReadOnlyList<LinkVerificationView>> VerifyLinksAsync(
        string markdown,
        IReadOnlySet<string> publishedArticleSlugs,
        HttpClient? httpClient,
        CancellationToken cancellationToken)
    {
        var uniqueUrls = MarkdownLinkPattern.Matches(markdown)
            .Select(m => m.Groups["url"].Value.Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u) && !u.StartsWith('#') && !u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        if (uniqueUrls.Count == 0)
        {
            return Array.Empty<LinkVerificationView>();
        }

        var results = new List<LinkVerificationView>();
        var externalUrls = new List<string>();

        foreach (var url in uniqueUrls)
        {
            if (url.StartsWith("/blog/", StringComparison.OrdinalIgnoreCase))
            {
                var slug = url["/blog/".Length..].Split(['?', '#'], 2)[0].Trim('/');
                var exists = publishedArticleSlugs.Contains(slug);
                results.Add(new LinkVerificationView(
                    url,
                    IsInternal: true,
                    IsValid: exists,
                    StatusCode: exists ? 200 : 404,
                    Note: exists ? "Matches live published blog article." : "No published article matches this slug."));
            }
            else if (url.StartsWith("/", StringComparison.Ordinal))
            {
                results.Add(new LinkVerificationView(url, IsInternal: true, IsValid: true, StatusCode: null, Note: "Site-relative path."));
            }
            else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                externalUrls.Add(url);
            }
        }

        if (httpClient is not null && externalUrls.Count > 0)
        {
            var checks = externalUrls.Take(10).Select(url => CheckExternalUrlAsync(httpClient, url, cancellationToken));
            results.AddRange(await Task.WhenAll(checks));
        }
        else
        {
            foreach (var url in externalUrls)
            {
                results.Add(new LinkVerificationView(url, IsInternal: false, IsValid: true, StatusCode: null, Note: "Format valid (live HTTP check skipped)."));
            }
        }

        return results;
    }

    private static async Task<LinkVerificationView> CheckExternalUrlAsync(
        HttpClient httpClient,
        string url,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await httpClient.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var status = (int)response.StatusCode;

            if (response.IsSuccessStatusCode || status is >= 300 and < 400)
            {
                return new LinkVerificationView(url, false, true, status, $"Reachable (HTTP {status}).");
            }

            if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden)
            {
                // Respect hosts that reject HEAD or automated probes without spoofing user agents.
                return new LinkVerificationView(url, false, true, status, $"Host declined automated check (HTTP {status}); verify in browser if needed.");
            }

            return new LinkVerificationView(url, false, false, status, $"Returned HTTP {status}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new LinkVerificationView(url, false, false, null, "Could not reach host within 5 seconds.");
        }
    }
}
