using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.ContentStudio;

public sealed partial class ContentStudioService
{
    private const string HeroArtDirectorSystemPrompt = """
        You are an editorial art director for grantwatson.dev, a senior software engineering blog.
        Your job is to convert a technical article's subject into ONE rich, concrete visual scene
        prompt for a local diffusion model (FLUX.2 Klein / Z-Image Turbo).

        Rules (strictly enforced):
        - Output ONLY the final image prompt (1 concise paragraph, 45 to 95 words). No quotes, no preamble, no labels, no markdown.
        - Translate abstract engineering concepts into a striking physical, architectural, or studio visual metaphor.
        - Describe concrete subjects, materials (anodized aluminum, smoked glass, brushed steel, matte slate), camera angle, lens/depth-of-field, and lighting direction.
        - Use natural color language (deep midnight slate navy, cool steel blue, subtle warm amber rim light) — NEVER output hex color codes like #17243A.
        - Leave calm, uncluttered dark negative space in the bottom-right corner so a small brand badge reads cleanly.
        - Strictly forbid any text, letters, words, logos, watermarks, UI labels, or numbers in the image.
        """;

    public async Task<string> CraftHeroImageBriefAsync(
        Guid draftId,
        string? stylePresetId,
        string? steeringInstruction,
        string? textModel,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);

        var draft = await db.SeoArticleDrafts
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken)
            ?? throw new InvalidOperationException("Article draft not found.");

        var preset = HeroImageStudioPresets.GetStyle(stylePresetId);
        var fallback = BuildDefaultHeroImagePrompt(draft.Title, draft.PrimaryKeyword, preset.Id, steeringInstruction);

        if (string.IsNullOrWhiteSpace(textModel))
        {
            return fallback;
        }

        var headings = ExtractTopHeadings(draft.ArticleMarkdown, 6);
        var summary = string.IsNullOrWhiteSpace(draft.MetaDescription)
            ? ExtractLeadExcerpt(draft.ArticleMarkdown, 360)
            : draft.MetaDescription.Trim();

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine($"Article title: {draft.Title}");
        if (!string.IsNullOrWhiteSpace(draft.PrimaryKeyword))
            userPrompt.AppendLine($"Primary technical focus: {draft.PrimaryKeyword}");
        if (!string.IsNullOrWhiteSpace(summary))
            userPrompt.AppendLine($"Summary: {summary}");
        if (headings.Count > 0)
            userPrompt.AppendLine($"Key sections: {string.Join(" | ", headings)}");
        userPrompt.AppendLine($"Visual style preset: {preset.Label} — {preset.ArtDirectionClause}");
        if (!string.IsNullOrWhiteSpace(steeringInstruction))
            userPrompt.AppendLine($"Creative adjustment requested by author: {steeringInstruction.Trim()}");
        userPrompt.AppendLine("Write the single diffusion prompt now (no text/letters in image, no hex codes, calm bottom-right negative space).");

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(45));
            var raw = await modelRuntime.GenerateAsync(textModel.Trim(), HeroArtDirectorSystemPrompt, userPrompt.ToString(), cts.Token);
            var cleaned = SanitizeDiffusionPrompt(raw);
            return cleaned.Length >= 32 ? cleaned : fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Art Director brief generation failed on model '{Model}'; using deterministic preset brief.", textModel);
            return fallback;
        }
    }

    public async Task<IReadOnlyList<HeroImageConceptDraft>> CraftHeroConceptSetAsync(
        Guid draftId,
        string? textModel,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);

        var draft = await db.SeoArticleDrafts
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken)
            ?? throw new InvalidOperationException("Article draft not found.");

        HeroImageStylePreset[] triad =
        [
            HeroImageStudioPresets.GetStyle("editorial-architectural"),
            HeroImageStudioPresets.GetStyle("dark-studio-hardware"),
            HeroImageStudioPresets.GetStyle("minimalist-geometry")
        ];

        var rng = Random.Shared;
        var fallback = triad.Select(style => new HeroImageConceptDraft(
            style.Label,
            style.Id,
            BuildDefaultHeroImagePrompt(draft.Title, draft.PrimaryKeyword, style.Id),
            rng.Next(1000, 999_999_999),
            style.Summary)).ToList();

        if (string.IsNullOrWhiteSpace(textModel))
        {
            return fallback;
        }

        var headings = ExtractTopHeadings(draft.ArticleMarkdown, 5);
        var summary = string.IsNullOrWhiteSpace(draft.MetaDescription)
            ? ExtractLeadExcerpt(draft.ArticleMarkdown, 300)
            : draft.MetaDescription.Trim();

        const string systemPrompt = """
            You are an editorial art director for a senior software engineering blog (grantwatson.dev).
            Return ONLY valid JSON with a top-level "concepts" array of exactly 3 genuinely distinct
            hero image concepts for a local diffusion model (FLUX.2 Klein / Z-Image Turbo).
            Each concept object must have:
            - "label": short 2-4 word concept title
            - "stylePresetId": one of "editorial-architectural", "dark-studio-hardware", "minimalist-geometry" (use each once)
            - "rationale": one concise sentence explaining the visual metaphor
            - "prompt": concrete 45-90 word scene prompt using natural color words (midnight slate navy, brushed steel blue, warm amber rim light), NEVER hex codes, calm dark bottom-right negative space, strictly zero text, letters, logos, or watermarks.
            """;

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine($"Article title: {draft.Title}");
        if (!string.IsNullOrWhiteSpace(draft.PrimaryKeyword))
            userPrompt.AppendLine($"Primary topic: {draft.PrimaryKeyword}");
        if (!string.IsNullOrWhiteSpace(summary))
            userPrompt.AppendLine($"Summary: {summary}");
        if (headings.Count > 0)
            userPrompt.AppendLine($"Sections: {string.Join(" | ", headings)}");
        userPrompt.AppendLine("Return JSON only.");

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var raw = await modelRuntime.GenerateAsync(textModel.Trim(), systemPrompt, userPrompt.ToString(), cts.Token);
            var json = ExtractJsonObject(raw);
            if (!string.IsNullOrWhiteSpace(json))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("concepts", out var conceptsEl) && conceptsEl.ValueKind == JsonValueKind.Array)
                {
                    var results = new List<HeroImageConceptDraft>();
                    var idx = 0;
                    foreach (var item in conceptsEl.EnumerateArray())
                    {
                        if (results.Count >= 3) break;
                        var styleId = item.TryGetProperty("stylePresetId", out var sp) ? sp.GetString() : triad[idx % triad.Length].Id;
                        var preset = HeroImageStudioPresets.GetStyle(styleId);
                        var promptText = SanitizeDiffusionPrompt(item.TryGetProperty("prompt", out var pr) ? pr.GetString() : null);
                        if (promptText.Length < 32)
                        {
                            promptText = BuildDefaultHeroImagePrompt(draft.Title, draft.PrimaryKeyword, preset.Id);
                        }
                        var label = item.TryGetProperty("label", out var lb) && !string.IsNullOrWhiteSpace(lb.GetString())
                            ? lb.GetString()!.Trim()
                            : preset.Label;
                        var rationale = item.TryGetProperty("rationale", out var rt) && !string.IsNullOrWhiteSpace(rt.GetString())
                            ? rt.GetString()!.Trim()
                            : preset.Summary;
                        results.Add(new HeroImageConceptDraft(label, preset.Id, promptText, rng.Next(1000, 999_999_999), rationale));
                        idx++;
                    }
                    if (results.Count == 3)
                    {
                        return results;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Art Director 3-concept set failed on model '{Model}'; using deterministic style triad.", textModel);
        }

        return fallback;
    }

    public async Task<HeroImageVisionQaReport> EvaluateHeroImageQualityAsync(
        string base64OrDataUri,
        string articleTitle,
        string? visionModel,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);
        var cleanBase64 = ArticleImageBrandingService.StripDataUriPrefix(base64OrDataUri);
        if (string.IsNullOrWhiteSpace(cleanBase64) || string.IsNullOrWhiteSpace(visionModel))
        {
            return new HeroImageVisionQaReport(false, true, 0, false, true, "Vision QA skipped (no local vision model selected).", string.Empty, string.Empty);
        }

        var qaPrompt = $$"""
            Inspect this candidate hero banner image for the technical blog article "{{articleTitle}}".
            Return ONLY valid JSON with these exact keys:
            {
              "score": 0 to 100 integer overall editorial quality score,
              "hasUnwantedText": true if any accidental/garbled text, letters, gibberish UI labels, or watermarks appear (ignore a tiny clean GW monogram badge in the corner),
              "badgeCornerClear": true if the bottom-right corner is visually calm and readable behind a small corner badge,
              "summary": "1 concise sentence evaluating composition, lighting, and relevance",
              "suggestedFix": "empty string if score >= 80 and no unwanted text, otherwise 1 short prompt tweak to improve it"
            }
            """;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(40));
            var response = await modelRuntime.ChatAsync(
                visionModel.Trim(),
                [new OllamaChatMessage("user", qaPrompt, Images: [cleanBase64])],
                tools: null,
                cts.Token);

            var json = ExtractJsonObject(response.Content);
            if (!string.IsNullOrWhiteSpace(json))
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var score = root.TryGetProperty("score", out var sc) && sc.TryGetInt32(out var s) ? Math.Clamp(s, 0, 100) : 78;
                var hasText = root.TryGetProperty("hasUnwantedText", out var ht) && ht.ValueKind == JsonValueKind.True;
                var cornerClear = !root.TryGetProperty("badgeCornerClear", out var bc) || bc.ValueKind != JsonValueKind.False;
                var summary = root.TryGetProperty("summary", out var sm) && !string.IsNullOrWhiteSpace(sm.GetString())
                    ? sm.GetString()!.Trim()
                    : "Visual inspection completed.";
                var fix = root.TryGetProperty("suggestedFix", out var fx) && !string.IsNullOrWhiteSpace(fx.GetString())
                    ? fx.GetString()!.Trim()
                    : string.Empty;
                var passed = score >= 75 && !hasText;
                return new HeroImageVisionQaReport(true, passed, score, hasText, cornerClear, summary, fix, visionModel.Trim());
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Local Vision QA skipped on model '{Model}'.", visionModel);
        }

        return new HeroImageVisionQaReport(false, true, 0, false, true, $"Vision QA unavailable on {visionModel}.", string.Empty, visionModel.Trim());
    }

    public static string SanitizeDiffusionPrompt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = text.IndexOf('\n');
            if (nl >= 0) text = text[(nl + 1)..];
            var fence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0) text = text[..fence];
        }
        text = text.Trim().Trim('"', '\'');
        // Strip markdown formatting artifacts and hex color codes that confuse diffusion models.
        text = Regex.Replace(text, @"#(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{3})\b", string.Empty);
        text = Regex.Replace(text, @"\(\s*\)", string.Empty);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length > 900)
        {
            text = text[..900].Trim();
        }
        return text;
    }

    private static List<string> ExtractTopHeadings(string? markdown, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        var matches = Regex.Matches(markdown, @"^#{2,3}\s+(.+)$", RegexOptions.Multiline);
        return matches
            .Select(m => m.Groups[1].Value.Trim())
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    private static string ExtractLeadExcerpt(string? markdown, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;
        var withoutCode = Regex.Replace(markdown, @"```[\s\S]*?```", " ");
        var withoutHeadings = Regex.Replace(withoutCode, @"^#+\s+.*$", " ", RegexOptions.Multiline);
        var clean = Regex.Replace(withoutHeadings, @"\s+", " ").Trim();
        return clean.Length <= maxChars ? clean : clean[..maxChars].Trim();
    }
}
