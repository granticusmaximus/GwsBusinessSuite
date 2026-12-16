using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.ContentStudio;

public sealed partial class ContentStudioService
{
    private static readonly Regex InlineMediaMarkdownPattern = new(
        @"!\[[^\]]*\]\((/media/[^)\s]+)\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Extracts top-level Markdown sections (delimited by <c>## </c> headings outside fenced code blocks)
    /// so AI Studio can run fast, surgical section-scoped revisions without touching the rest of the article.
    /// </summary>
    public static IReadOnlyList<MarkdownSectionSpan> ExtractMarkdownSections(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return Array.Empty<MarkdownSectionSpan>();
        }

        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        var headingPositions = new List<(string Heading, int StartIndex)>();
        var inCodeFence = false;
        var pos = 0;

        while (pos <= normalized.Length)
        {
            var nextNewline = normalized.IndexOf('\n', pos);
            var lineEnd = nextNewline < 0 ? normalized.Length : nextNewline;
            var line = normalized[pos..lineEnd];
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
            }
            else if (!inCodeFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                var heading = line[3..].Trim();
                if (!string.IsNullOrWhiteSpace(heading))
                {
                    headingPositions.Add((heading, pos));
                }
            }

            if (nextNewline < 0) break;
            pos = nextNewline + 1;
        }

        if (headingPositions.Count == 0)
        {
            return Array.Empty<MarkdownSectionSpan>();
        }

        var spans = new List<MarkdownSectionSpan>(headingPositions.Count);
        for (var i = 0; i < headingPositions.Count; i++)
        {
            var start = headingPositions[i].StartIndex;
            var end = i + 1 < headingPositions.Count ? headingPositions[i + 1].StartIndex : normalized.Length;
            var length = end - start;
            spans.Add(new MarkdownSectionSpan(
                headingPositions[i].Heading,
                start,
                length,
                normalized[start..end].TrimEnd()));
        }

        return spans;
    }

    public static string ReplaceMarkdownSection(string markdown, string targetHeading, string revisedSectionMarkdown)
    {
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        var sections = ExtractMarkdownSections(normalized);
        var target = sections.FirstOrDefault(s =>
            string.Equals(s.Heading, targetHeading.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return normalized;
        }

        var cleanSection = revisedSectionMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (!cleanSection.StartsWith("## ", StringComparison.Ordinal))
        {
            cleanSection = $"## {target.Heading}\n\n{cleanSection}";
        }

        var suffix = target.StartIndex + target.Length < normalized.Length
            ? "\n\n" + normalized[(target.StartIndex + target.Length)..].TrimStart('\n')
            : string.Empty;

        return string.Concat(
            normalized.AsSpan(0, target.StartIndex),
            cleanSection,
            suffix).TrimEnd();
    }

    internal static string PreserveInlineMediaLinks(string originalMarkdown, string revisedMarkdown)
    {
        if (string.IsNullOrWhiteSpace(originalMarkdown)) return revisedMarkdown;
        var result = revisedMarkdown.TrimEnd();
        foreach (Match match in InlineMediaMarkdownPattern.Matches(originalMarkdown))
        {
            var url = match.Groups[1].Value;
            if (!result.Contains(url, StringComparison.OrdinalIgnoreCase))
            {
                result += "\n\n" + match.Value;
            }
        }
        return result;
    }

    public static double ComputeEditDistanceRatio(string before, string after)
    {
        if (string.IsNullOrWhiteSpace(before) && string.IsNullOrWhiteSpace(after)) return 0.0;
        if (string.IsNullOrWhiteSpace(before) || string.IsNullOrWhiteSpace(after)) return 1.0;
        if (string.Equals(before.Trim(), after.Trim(), StringComparison.Ordinal)) return 0.0;

        var beforeLines = before.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var afterLines = after.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var maxLines = Math.Max(beforeLines.Length, afterLines.Length);
        if (maxLines == 0) return 0.0;

        var diff = BuildLineDiff(before, after);
        var changed = diff.Count(line => line.Kind is "added" or "removed");
        return Math.Clamp((double)changed / (maxLines * 2.0), 0.0, 1.0);
    }

    internal static string ClassifyTopicCategory(string topic, string primaryKeyword)
    {
        var text = $"{topic} {primaryKeyword}";
        if (text.Contains("C#", StringComparison.OrdinalIgnoreCase)
            || text.Contains("EF Core", StringComparison.OrdinalIgnoreCase)
            || text.Contains("SQL", StringComparison.OrdinalIgnoreCase)
            || text.Contains("LINQ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("async", StringComparison.OrdinalIgnoreCase)
            || text.Contains("API", StringComparison.OrdinalIgnoreCase))
        {
            return "CodeHeavy";
        }
        if (text.Contains("Architecture", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Microservice", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Clean", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Pattern", StringComparison.OrdinalIgnoreCase))
        {
            return "Architecture";
        }
        return "Reference";
    }

    public async Task<IReadOnlyList<ModelOutcomeSummary>> GetModelLeaderboardAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.ContentStudioModelOutcomes
            .AsNoTracking()
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        return rows
            .Where(x => !string.IsNullOrWhiteSpace(x.ModelName))
            .GroupBy(x => x.ModelName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var total = group.Count();
                var approved = group.Count(x => x.OutcomeStatus is ContentStudioOutcomeStatuses.Approved or ContentStudioOutcomeStatuses.Published);
                var rejected = group.Count(x => x.OutcomeStatus == ContentStudioOutcomeStatuses.Rejected);
                var decided = approved + rejected;
                var approvalRate = decided > 0 ? (double)approved / decided : 0.7;
                var roslynRate = (double)group.Count(x => x.FirstPassRoslynClean) / total;
                var avgSeo = group.Average(x => x.SeoScore);
                var avgEdit = group.Average(x => x.EditDistanceRatio);

                // Composite score 0..100: rewards clean first-pass Roslyn compilation, high SEO
                // reference score, low manual rewrite distance, and high editorial approval rate.
                var composite = Math.Clamp(
                    roslynRate * 32.0
                    + (avgSeo / 100.0) * 30.0
                    + approvalRate * 23.0
                    + (1.0 - Math.Clamp(avgEdit, 0.0, 1.0)) * 15.0,
                    0.0,
                    100.0);

                return new ModelOutcomeSummary(
                    ModelName: group.First().ModelName.Trim(),
                    DraftsGenerated: total,
                    ApprovedCount: approved,
                    RejectedCount: rejected,
                    ApprovalRate: approvalRate,
                    FirstPassRoslynRate: roslynRate,
                    AverageSeoScore: avgSeo,
                    AverageEditDistance: avgEdit,
                    CompositeScore: Math.Round(composite, 1));
            })
            .OrderByDescending(x => x.CompositeScore)
            .ThenByDescending(x => x.DraftsGenerated)
            .ToList();
    }

    public async Task<IReadOnlyList<EditorialMemoryView>> ListEditorialMemoriesAsync(CancellationToken cancellationToken = default)
    {
        var items = await db.ContentStudioEditorialMemories
            .AsNoTracking()
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        return items
            .OrderByDescending(x => x.IsPinned)
            .ThenByDescending(x => x.IsActive)
            .ThenByDescending(x => x.QualityScore)
            .ThenByDescending(x => x.CreatedAt)
            .Select(MapMemory)
            .ToList();
    }

    public async Task<EditorialMemoryView> AddEditorialRuleAsync(
        CreateEditorialRuleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Content);
        var title = string.IsNullOrWhiteSpace(request.Title)
            ? request.Content.Trim()[..Math.Min(request.Content.Trim().Length, 64)]
            : request.Title.Trim();

        var entity = new ContentStudioEditorialMemory
        {
            Kind = ContentStudioMemoryKinds.Rule,
            Title = title,
            TopicTags = request.TopicTags?.Trim() ?? string.Empty,
            Content = request.Content.Trim(),
            SourceModel = "Editorial",
            QualityScore = 95,
            IsPinned = request.IsPinned,
            IsActive = true,
            CreatedBy = string.IsNullOrWhiteSpace(request.PerformedBy) ? "content-studio" : request.PerformedBy.Trim()
        };

        db.ContentStudioEditorialMemories.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return MapMemory(entity);
    }

    public async Task<EditorialMemoryView?> UpdateEditorialMemoryAsync(
        Guid memoryId,
        bool? isActive,
        bool? isPinned,
        CancellationToken cancellationToken = default)
    {
        var item = await db.ContentStudioEditorialMemories.FirstOrDefaultAsync(x => x.Id == memoryId, cancellationToken);
        if (item is null) return null;

        if (isActive.HasValue) item.IsActive = isActive.Value;
        if (isPinned.HasValue) item.IsPinned = isPinned.Value;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return MapMemory(item);
    }

    public async Task<bool> DeleteEditorialMemoryAsync(Guid memoryId, CancellationToken cancellationToken = default)
    {
        var item = await db.ContentStudioEditorialMemories.FirstOrDefaultAsync(x => x.Id == memoryId, cancellationToken);
        if (item is null) return false;
        db.ContentStudioEditorialMemories.Remove(item);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<TrainingDatasetExportResult> ExportApprovedTrainingDatasetJsonlAsync(CancellationToken cancellationToken = default)
    {
        var approvedDrafts = await db.SeoArticleDrafts
            .AsNoTracking()
            .Where(d => d.Status == SeoArticleDraftStatuses.Approved)
            .OrderBy(d => d.Id)
            .ToListAsync(cancellationToken);

        var lines = new List<string>();
        var systemPrompt = BuildSystemPrompt();

        foreach (var draft in approvedDrafts.OrderByDescending(d => d.ApprovedAt ?? d.UpdatedAt ?? d.CreatedAt))
        {
            if (string.IsNullOrWhiteSpace(draft.ArticleMarkdown)) continue;
            // Only export drafts whose C# snippets compile cleanly so SentinelGPT never trains on hallucinations.
            if (!GeneratedCodeVerifier.Verify(draft.ArticleMarkdown).IsClean) continue;

            var research = ContentStudioJson.Deserialize<ArticleResearchContext>(draft.ResearchContextJson);
            var userPrompt = BuildPrompt(new ArticleGenerationRequest
            {
                Topic = draft.Topic,
                TargetAudience = draft.TargetAudience,
                PrimaryKeyword = draft.PrimaryKeyword,
                SecondaryKeywords = draft.SecondaryKeywords,
                ResearchContext = research
            });

            var record = new
            {
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt },
                    new { role = "assistant", content = draft.ArticleMarkdown }
                },
                metadata = new
                {
                    draftId = draft.Id,
                    slug = draft.Slug,
                    sourceModel = draft.WriterModelUsed,
                    approvedAt = draft.ApprovedAt
                }
            };
            lines.Add(JsonSerializer.Serialize(record));
        }

        return new TrainingDatasetExportResult(
            SampleCount: lines.Count,
            JsonlContent: string.Join('\n', lines),
            FileName: $"sentinelgpt-editorial-training-{DateTimeOffset.UtcNow:yyyyMMdd}.jsonl");
    }

    private async Task<string> BuildEditorialLearningPromptContextAsync(
        ArticleGenerationRequest request,
        string writerModel,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var activeMemories = await context.ContentStudioEditorialMemories
                .Where(m => m.IsActive)
                .OrderBy(m => m.Id)
                .ToListAsync(cancellationToken);

            if (activeMemories.Count == 0)
            {
                return string.Empty;
            }

            var topicTokens = ExtractTopicTokens($"{request.Topic} {request.PrimaryKeyword} {request.SecondaryKeywords}");

            var selectedRules = activeMemories
                .Where(m => m.Kind == ContentStudioMemoryKinds.Rule)
                .OrderByDescending(m => m.IsPinned)
                .ThenByDescending(m => TokenOverlapScore(m.TopicTags + " " + m.Content, topicTokens))
                .ThenByDescending(m => m.QualityScore)
                .Take(8)
                .ToList();

            var selectedExemplars = activeMemories
                .Where(m => m.Kind == ContentStudioMemoryKinds.GoldenExemplar)
                .OrderByDescending(m => m.IsPinned)
                .ThenByDescending(m => TokenOverlapScore($"{m.Title} {m.TopicTags} {m.Content}", topicTokens))
                .ThenByDescending(m => m.QualityScore)
                .Take(2)
                .ToList();

            if (selectedRules.Count == 0 && selectedExemplars.Count == 0)
            {
                return string.Empty;
            }

            foreach (var applied in selectedRules.Concat(selectedExemplars))
            {
                applied.TimesApplied += 1;
            }
            await context.SaveChangesAsync(cancellationToken);

            var sb = new StringBuilder();
            sb.AppendLine("Editorial Playbook & Learned Patterns (apply these house standards and verified teacher exemplars):");

            if (selectedRules.Count > 0)
            {
                sb.AppendLine("Learned Editorial Rules from past reviews:");
                foreach (var rule in selectedRules)
                {
                    sb.AppendLine($"- {rule.Content}");
                }
            }

            if (selectedExemplars.Count > 0)
            {
                var studentNote = writerModel.Contains("sentinelgpt", StringComparison.OrdinalIgnoreCase)
                    ? " (adopt this exact depth, technical rigor, and structural voice)"
                    : string.Empty;
                sb.AppendLine($"Verified Approved Reference Exemplars{studentNote}:");
                foreach (var ex in selectedExemplars)
                {
                    var fromLabel = string.IsNullOrWhiteSpace(ex.SourceModel) ? "approved post" : $"from {ex.SourceModel}, SEO {ex.QualityScore}/100";
                    sb.AppendLine($"- [{ex.Title} — {fromLabel}] {ex.Content}");
                }
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not load editorial learning context; continuing without playbook injection.");
            return string.Empty;
        }
    }

    private async Task RecordDecisionOutcomeAndDistillAsync(
        SeoArticleDraft draft,
        string outcomeStatus,
        string performedBy,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var outcome = (await context.ContentStudioModelOutcomes
                .Where(x => x.DraftId == draft.Id)
                .OrderBy(x => x.Id)
                .ToListAsync(cancellationToken))
                .OrderByDescending(x => x.CreatedAt)
                .FirstOrDefault();

            var report = ContentStudioJson.Deserialize<ArticleVerificationReport>(draft.VerificationReportJson);
            var seoScore = report?.Scorecard?.OverallScore
                ?? ContentStudioVerificationEngine.BuildScorecard(draft.Title, draft.PrimaryKeyword, draft.ArticleMarkdown).OverallScore;
            var editRatio = string.IsNullOrWhiteSpace(draft.InitialMarkdownSnapshot)
                ? 0.0
                : ComputeEditDistanceRatio(draft.InitialMarkdownSnapshot, draft.ArticleMarkdown);

            if (outcome is not null)
            {
                outcome.OutcomeStatus = outcomeStatus;
                outcome.SeoScore = seoScore;
                outcome.EditDistanceRatio = editRatio;
                if (report is { Claims.Count: > 0 })
                {
                    var supported = report.Claims.Count(c => string.Equals(c.Verdict, "Supported", StringComparison.OrdinalIgnoreCase));
                    outcome.ClaimPassRate = (double)supported / report.Claims.Count;
                }
                outcome.UpdatedAt = DateTimeOffset.UtcNow;
                outcome.UpdatedBy = performedBy;
            }
            else if (!string.IsNullOrWhiteSpace(draft.WriterModelUsed))
            {
                context.ContentStudioModelOutcomes.Add(new ContentStudioModelOutcome
                {
                    DraftId = draft.Id,
                    ModelName = draft.WriterModelUsed,
                    TopicCategory = ClassifyTopicCategory(draft.Topic, draft.PrimaryKeyword),
                    FirstPassRoslynClean = draft.InitialRoslynPassed,
                    SeoScore = seoScore,
                    EditDistanceRatio = editRatio,
                    RevisionCount = draft.RevisionNumber,
                    OutcomeStatus = outcomeStatus,
                    CreatedBy = performedBy
                });
            }

            // Teacher-to-Student Distillation: whenever a clean draft is Approved or Published,
            // capture a compact Golden Exemplar so SentinelGPT and other models learn from it!
            if (outcomeStatus is ContentStudioOutcomeStatuses.Approved or ContentStudioOutcomeStatuses.Published)
            {
                var codeReport = GeneratedCodeVerifier.Verify(draft.ArticleMarkdown);
                if (codeReport.IsClean)
                {
                    var exemplarContent = BuildGoldenExemplarSummary(draft);
                    var existing = await context.ContentStudioEditorialMemories
                        .FirstOrDefaultAsync(m => m.Kind == ContentStudioMemoryKinds.GoldenExemplar && m.SourceDraftId == draft.Id, cancellationToken);

                    if (existing is null)
                    {
                        context.ContentStudioEditorialMemories.Add(new ContentStudioEditorialMemory
                        {
                            Kind = ContentStudioMemoryKinds.GoldenExemplar,
                            Title = draft.Title,
                            TopicTags = string.Join(", ", new[] { draft.PrimaryKeyword, draft.SecondaryKeywords }.Where(s => !string.IsNullOrWhiteSpace(s))),
                            Content = exemplarContent,
                            SourceModel = string.IsNullOrWhiteSpace(draft.WriterModelUsed) ? "ApprovedDraft" : draft.WriterModelUsed,
                            SourceDraftId = draft.Id,
                            QualityScore = Math.Max(75, seoScore),
                            IsPinned = false,
                            IsActive = true,
                            CreatedBy = performedBy
                        });
                    }
                    else
                    {
                        existing.Title = draft.Title;
                        existing.Content = exemplarContent;
                        existing.QualityScore = Math.Max(75, seoScore);
                        existing.UpdatedAt = DateTimeOffset.UtcNow;
                        existing.UpdatedBy = performedBy;
                    }
                }
            }

            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to record outcome telemetry or distill golden exemplar for draft {DraftId}.", draft.Id);
        }
    }

    private static string BuildGoldenExemplarSummary(SeoArticleDraft draft)
    {
        var sections = ExtractMarkdownSections(draft.ArticleMarkdown)
            .Select(s => s.Heading)
            .Take(6)
            .ToList();
        var declaredTypes = GeneratedCodeVerifier.ExtractDeclaredTypeSignatures(draft.ArticleMarkdown)
            .Take(8)
            .ToList();

        var introLines = draft.ArticleMarkdown
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('#') && !l.StartsWith("```", StringComparison.Ordinal))
            .Take(2)
            .ToList();

        var parts = new List<string>();
        if (sections.Count > 0) parts.Add($"Sections: {string.Join(" → ", sections)}.");
        if (declaredTypes.Count > 0) parts.Add($"Verified C# types: {string.Join(", ", declaredTypes)}.");
        if (introLines.Count > 0)
        {
            var hook = string.Join(' ', introLines);
            if (hook.Length > 240) hook = hook[..239].TrimEnd() + "…";
            parts.Add($"Opening voice: \"{hook}\"");
        }
        return string.Join(' ', parts);
    }

    private static List<string> ExtractTopicTokens(string text) =>
        Regex.Matches(text ?? string.Empty, @"[A-Za-z0-9#+.]{2,}")
            .Select(m => m.Value.Trim('.'))
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int TokenOverlapScore(string haystack, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0 || string.IsNullOrWhiteSpace(haystack)) return 0;
        return tokens.Count(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static EditorialMemoryView MapMemory(ContentStudioEditorialMemory m) => new(
        Id: m.Id,
        Kind: m.Kind,
        Title: m.Title,
        TopicTags: m.TopicTags,
        Content: m.Content,
        SourceModel: m.SourceModel,
        SourceDraftId: m.SourceDraftId,
        QualityScore: m.QualityScore,
        IsPinned: m.IsPinned,
        IsActive: m.IsActive,
        TimesApplied: m.TimesApplied,
        CreatedAt: m.CreatedAt);
}
