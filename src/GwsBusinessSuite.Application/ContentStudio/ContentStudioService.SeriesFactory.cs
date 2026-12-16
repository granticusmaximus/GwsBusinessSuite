using System.Text;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.ContentStudio;

public sealed partial class ContentStudioService
{
    public async Task<SeriesPlan> PlanSeriesAsync(
        SeriesPlanRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TopicOrPremise);
        ArgumentNullException.ThrowIfNull(modelRuntime);

        var partCount = Math.Clamp(request.PartCount, 2, 8);
        var cadenceDays = Math.Clamp(request.DefaultCadenceDays, 1, 30);
        var audience = string.IsNullOrWhiteSpace(request.TargetAudience)
            ? "Mid-to-senior C# and .NET developers"
            : request.TargetAudience.Trim();

        var model = !string.IsNullOrWhiteSpace(request.Model)
            ? request.Model.Trim()
            : await GetEffectiveModelAsync(cancellationToken);

        var researchBlock = BuildResearchPromptContext(request.ResearchContext);
        var systemPrompt = """
            You are a principal .NET software architect and technical editor planning a cohesive multi-part
            reference article series for grantwatson.dev.
            Return ONLY valid JSON matching the requested schema (no prose, no markdown fences).
            Every installment must have a distinct, non-overlapping primary SEO keyword so the parts rank
            for complementary queries instead of cannibalizing one another.
            """;

        var userPrompt = $$"""
            Design a {{partCount}}-part engineering reference series on:
            - Core topic / premise: {{request.TopicOrPremise.Trim()}}
            - Target audience: {{audience}}
            - Release cadence: every {{cadenceDays}} day(s)
            {{researchBlock}}

            Respond with ONE valid JSON object matching this exact schema:
            {
              "seriesTitle": "Series title in sentence case",
              "premise": "Clear 2-sentence promise of what readers will build and master across all {{partCount}} parts",
              "sharedSampleDomain": "Concrete realistic .NET sample project domain reused across all parts (e.g. OrderFulfillment service with YARP + EF Core)",
              "targetAudience": "{{audience}}",
              "defaultCadenceDays": {{cadenceDays}},
              "parts": [
                {
                  "order": 1,
                  "title": "Specific Part 1 reference guide title",
                  "primaryKeyword": "distinct primary SEO keyword for part 1",
                  "secondaryKeywords": "comma, separated, keywords",
                  "goal": "Exact architectural outcome for this installment",
                  "keyApisAndCode": "Concrete C#/.NET types, APIs, and code patterns demonstrated",
                  "continuityBridge": "How this part hands off cleanly to the next part"
                }
              ]
            }
            Produce exactly {{partCount}} ordered parts numbered 1 through {{partCount}}.
            """;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

        string raw;
        try
        {
            raw = (await modelRuntime.GenerateAsync(model, systemPrompt, userPrompt, timeoutCts.Token)).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Series planning fell back to deterministic plan for '{Topic}'.", request.TopicOrPremise);
            return BuildFallbackSeriesPlan(request.TopicOrPremise, audience, partCount, cadenceDays);
        }

        return ParseSeriesPlan(raw, request.TopicOrPremise, audience, partCount, cadenceDays);
    }

    internal static SeriesPlan ParseSeriesPlan(
        string raw,
        string topicOrPremise,
        string audience,
        int partCount,
        int cadenceDays)
    {
        var json = ExtractJsonObject(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            var parsed = ContentStudioJson.Deserialize<SeriesPlan>(json);
            if (parsed is not null && parsed.Parts.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(parsed.SeriesTitle)) parsed.SeriesTitle = topicOrPremise.Trim();
                if (string.IsNullOrWhiteSpace(parsed.Premise)) parsed.Premise = $"A {parsed.Parts.Count}-part mid-to-senior .NET reference series on {topicOrPremise.Trim()}.";
                if (string.IsNullOrWhiteSpace(parsed.TargetAudience)) parsed.TargetAudience = audience;
                parsed.DefaultCadenceDays = parsed.DefaultCadenceDays > 0 ? parsed.DefaultCadenceDays : cadenceDays;
                for (var i = 0; i < parsed.Parts.Count; i++)
                {
                    parsed.Parts[i].Order = i + 1;
                    if (string.IsNullOrWhiteSpace(parsed.Parts[i].Title))
                    {
                        parsed.Parts[i].Title = $"{parsed.SeriesTitle}: Part {i + 1}";
                    }
                }
                return parsed;
            }
        }

        return BuildFallbackSeriesPlan(topicOrPremise, audience, partCount, cadenceDays);
    }

    private static SeriesPlan BuildFallbackSeriesPlan(string topicOrPremise, string audience, int partCount, int cadenceDays)
    {
        var subject = topicOrPremise.Trim();
        var stages = new[]
        {
            ("Architecture Foundations and Boundaries", "architecture boundaries", "Define service contracts, project structure, and core domain types."),
            ("Core Implementation Patterns in C#", "C# implementation patterns", "Implement the core workflows with dependency injection, cancellation, and error handling."),
            ("Resilience, Failure Modes, and Concurrency", "resilience failure modes", "Handle timeouts, retries, idempotency, and real production edge cases."),
            ("Observability, Telemetry, and Diagnostics", "OpenTelemetry observability", "Instrument structured logs, distributed traces, and actionable health probes."),
            ("Automated Integration Testing Strategy", "integration testing", "Build fast deterministic test harnesses covering key invariants."),
            ("Deployment, Security Hardening, and Scaling", "production deployment security", "Lock down auth boundaries, container packaging, and rollout safety."),
            ("Performance Profiling and Memory Tuning", "performance profiling", "Benchmark allocations, query plans, and hot-path bottlenecks."),
            ("Migration Playbook and Production Operations", "production operations playbook", "Roll out incrementally with feature flags and rollback runbooks.")
        };

        var parts = new List<SeriesPlanPart>();
        for (var i = 0; i < partCount; i++)
        {
            var (suffix, kwSuffix, goal) = stages[i % stages.Length];
            parts.Add(new SeriesPlanPart
            {
                Order = i + 1,
                Title = $"{subject}: {suffix}",
                PrimaryKeyword = $"{subject} {kwSuffix}",
                SecondaryKeywords = $"C#, .NET 10, ASP.NET Core, {subject}",
                Goal = goal,
                KeyApisAndCode = "Runnable .NET 10 / C# 14 patterns with explicit error handling",
                ContinuityBridge = i + 1 < partCount
                    ? $"Sets up the contracts and baseline used in Part {i + 2}."
                    : "Wraps the series with a cohesive production adoption checklist."
            });
        }

        return new SeriesPlan
        {
            SeriesTitle = $"{subject} Reference Series",
            Premise = $"A {partCount}-part mid-to-senior .NET reference series taking {subject} from clean boundaries to production operations.",
            SharedSampleDomain = $"OrderFulfillment .NET 10 reference workspace demonstrating {subject}",
            TargetAudience = audience,
            DefaultCadenceDays = cadenceDays,
            Parts = parts
        };
    }

    public async Task<ContentStudioSeriesView> SaveSeriesPlanAsync(
        Guid? existingSeriesId,
        SeriesPlan plan,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(plan.SeriesTitle);

        for (var i = 0; i < plan.Parts.Count; i++)
        {
            plan.Parts[i].Order = i + 1;
        }

        SeoArticleSeries series;
        if (existingSeriesId is { } id && id != Guid.Empty)
        {
            series = await db.SeoArticleSeries
                .Include(x => x.Drafts)
                .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("The selected article series no longer exists.");
            series.Title = plan.SeriesTitle.Trim();
            series.Premise = string.IsNullOrWhiteSpace(plan.Premise) ? series.Premise : plan.Premise.Trim();
            series.SeriesBibleJson = ContentStudioJson.Serialize(plan);
            series.DefaultCadenceDays = Math.Clamp(plan.DefaultCadenceDays, 1, 30);
            series.UpdatedAt = DateTimeOffset.UtcNow;
            series.UpdatedBy = performedBy;
        }
        else
        {
            series = new SeoArticleSeries
            {
                Title = plan.SeriesTitle.Trim(),
                Premise = string.IsNullOrWhiteSpace(plan.Premise)
                    ? $"Multi-part technical reference series on {plan.SeriesTitle.Trim()}."
                    : plan.Premise.Trim(),
                SeriesBibleJson = ContentStudioJson.Serialize(plan),
                DefaultCadenceDays = Math.Clamp(plan.DefaultCadenceDays, 1, 30),
                CreatedBy = string.IsNullOrWhiteSpace(performedBy) ? "content-studio" : performedBy.Trim()
            };
            db.SeoArticleSeries.Add(series);
        }

        await db.SaveChangesAsync(cancellationToken);
        return MapSeries(series);
    }

    public async Task<ContentStudioJobView> StartSeriesBatchJobAsync(
        Guid seriesId,
        string? writerModel,
        string? coderModel,
        string? fastModel,
        string? imageModel,
        bool generateHeroImages,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var series = await context.SeoArticleSeries
            .AsNoTracking()
            .Include(x => x.Drafts)
            .FirstOrDefaultAsync(x => x.Id == seriesId, cancellationToken)
            ?? throw new InvalidOperationException("The selected article series no longer exists.");

        var plan = ContentStudioJson.Deserialize<SeriesPlan>(series.SeriesBibleJson);
        if (plan is null || plan.Parts.Count == 0)
        {
            throw new InvalidOperationException("Save a Series Plan with at least one planned part before starting batch generation.");
        }

        var existingOrders = series.Drafts
            .Where(d => d.SeriesOrder.HasValue)
            .Select(d => d.SeriesOrder!.Value)
            .ToHashSet();

        var pendingTextOrders = plan.Parts
            .OrderBy(p => p.Order)
            .Where(p => !existingOrders.Contains(p.Order))
            .Select(p => p.Order)
            .ToList();

        var existingWithoutHero = generateHeroImages && !string.IsNullOrWhiteSpace(imageModel)
            ? series.Drafts
                .OrderBy(d => d.SeriesOrder)
                .Where(d => string.IsNullOrWhiteSpace(d.HeroImageDataUri))
                .Select(d => d.Id)
                .ToList()
            : new List<Guid>();

        var wantImages = generateHeroImages && !string.IsNullOrWhiteSpace(imageModel);
        var totalSteps = pendingTextOrders.Count + (wantImages ? pendingTextOrders.Count + existingWithoutHero.Count : 0);

        if (totalSteps == 0)
        {
            throw new InvalidOperationException("All planned parts in this series already have drafts and hero images.");
        }

        var state = new SeriesBatchJobState
        {
            SeriesId = series.Id,
            WriterModel = writerModel?.Trim() ?? string.Empty,
            CoderModel = coderModel?.Trim() ?? string.Empty,
            FastModel = fastModel?.Trim() ?? string.Empty,
            ImageModel = imageModel?.Trim() ?? string.Empty,
            GenerateHeroImages = wantImages,
            PerformedBy = string.IsNullOrWhiteSpace(performedBy) ? "content-studio" : performedBy.Trim(),
            PendingTextPartOrders = pendingTextOrders,
            PendingImageDraftIds = existingWithoutHero
        };

        var job = new ContentStudioJob
        {
            Kind = ContentStudioJobKinds.Series,
            Status = ContentStudioJobStatuses.Running,
            Title = $"Batch Series: {series.Title}",
            SeriesId = series.Id,
            PlanJson = ContentStudioJson.Serialize(state),
            CompletedSteps = 0,
            TotalSteps = totalSteps,
            CurrentStage = pendingTextOrders.Count > 0
                ? $"Phase A (Text): Queued {pendingTextOrders.Count} part(s) on {(string.IsNullOrWhiteSpace(writerModel) ? "default model" : writerModel)}"
                : $"Phase B (Images): Queued {existingWithoutHero.Count} branded hero image(s) on {imageModel}",
            CreatedBy = state.PerformedBy
        };

        context.ContentStudioJobs.Add(job);
        await context.SaveChangesAsync(cancellationToken);
        return MapJob(job);
    }

    public async Task<ContentStudioJobView?> AdvanceSeriesBatchJobStepAsync(
        Guid jobId,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);

        await using var loadContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var job = await loadContext.ContentStudioJobs.FirstOrDefaultAsync(x => x.Id == jobId, cancellationToken);
        if (job is null)
        {
            return null;
        }

        if (job.Status == ContentStudioJobStatuses.Completed)
        {
            return MapJob(job);
        }

        var state = ContentStudioJson.Deserialize<SeriesBatchJobState>(job.PlanJson);
        if (state is null)
        {
            job.Status = ContentStudioJobStatuses.Failed;
            job.ErrorMessage = "Batch job checkpoint state was unreadable.";
            await loadContext.SaveChangesAsync(cancellationToken);
            return MapJob(job);
        }

        var series = await loadContext.SeoArticleSeries
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == state.SeriesId, cancellationToken);
        var plan = series is null ? null : ContentStudioJson.Deserialize<SeriesPlan>(series.SeriesBibleJson);
        if (series is null || plan is null)
        {
            job.Status = ContentStudioJobStatuses.Failed;
            job.ErrorMessage = "The target article series or its Series Bible no longer exists.";
            await loadContext.SaveChangesAsync(cancellationToken);
            return MapJob(job);
        }

        job.Status = ContentStudioJobStatuses.Running;
        job.ErrorMessage = string.Empty;

        try
        {
            // RAM-Batched Phase A: keep the text model hot in Apple Silicon unified memory across
            // every installment before switching once to the image model in Phase B.
            if (state.PendingTextPartOrders.Count > 0)
            {
                var nextOrder = state.PendingTextPartOrders[0];
                var part = plan.Parts.FirstOrDefault(p => p.Order == nextOrder);
                if (part is null)
                {
                    state.PendingTextPartOrders.RemoveAt(0);
                }
                else
                {
                    job.CurrentStage = $"Phase A (Text): Writing Part {part.Order} of {plan.Parts.Count} — {part.Title}";
                    await loadContext.SaveChangesAsync(cancellationToken);

                    var blueprint = new ArticleBlueprint
                    {
                        Title = part.Title,
                        TargetDotNetVersion = ".NET 10 / C# 14",
                        TargetAudience = plan.TargetAudience,
                        PrimaryKeyword = part.PrimaryKeyword,
                        SecondaryKeywords = part.SecondaryKeywords,
                        PlannedHeroImagePrompt = BuildSeriesHeroPrompt(series.Title, plan.SharedSampleDomain, part),
                        Sections =
                        [
                            new ArticleBlueprintSection
                            {
                                Heading = $"Part {part.Order} architectural goal",
                                KeyPoints = part.Goal,
                                PlannedCodeExample = part.KeyApisAndCode,
                                PlannedVisualKind = "Mermaid"
                            },
                            new ArticleBlueprintSection
                            {
                                Heading = "Implementation and production tradeoffs",
                                KeyPoints = $"Advance {plan.SharedSampleDomain} without repeating earlier installments.",
                                PlannedCodeExample = part.KeyApisAndCode,
                                PlannedVisualKind = "None"
                            },
                            new ArticleBlueprintSection
                            {
                                Heading = "Bridge to next installment",
                                KeyPoints = part.ContinuityBridge,
                                PlannedCodeExample = "Verification checklist or xUnit test",
                                PlannedVisualKind = "None"
                            }
                        ]
                    };

                    var genRequest = new ArticleGenerationRequest
                    {
                        SeriesId = series.Id,
                        Topic = part.Title,
                        TargetAudience = plan.TargetAudience,
                        PrimaryKeyword = part.PrimaryKeyword,
                        SecondaryKeywords = part.SecondaryKeywords,
                        Model = string.IsNullOrWhiteSpace(state.WriterModel) ? null : state.WriterModel,
                        CoderModel = string.IsNullOrWhiteSpace(state.CoderModel) ? null : state.CoderModel,
                        FastModel = string.IsNullOrWhiteSpace(state.FastModel) ? null : state.FastModel,
                        ImageModel = string.IsNullOrWhiteSpace(state.ImageModel) ? null : state.ImageModel,
                        Blueprint = blueprint,
                        IncludeSourceBasisOnPublish = true
                    };

                    ArticleGenerationResult? created = null;
                    await foreach (var chunk in GenerateArticleStreamAsync(genRequest, modelRuntime, cancellationToken))
                    {
                        if (chunk.CompletedDraft is not null)
                        {
                            created = chunk.CompletedDraft;
                        }
                    }

                    if (created is null)
                    {
                        throw new InvalidOperationException($"Part {part.Order} did not produce a persisted draft.");
                    }

                    // Ensure exact SeriesOrder matches planned part order.
                    await using (var orderFixCtx = await dbContextFactory.CreateDbContextAsync(cancellationToken))
                    {
                        var draftEntity = await orderFixCtx.SeoArticleDrafts.FirstOrDefaultAsync(d => d.Id == created.DraftId, cancellationToken);
                        if (draftEntity is not null && draftEntity.SeriesOrder != part.Order)
                        {
                            draftEntity.SeriesOrder = part.Order;
                            await orderFixCtx.SaveChangesAsync(cancellationToken);
                        }
                    }

                    state.PendingTextPartOrders.RemoveAt(0);
                    if (state.GenerateHeroImages && !string.IsNullOrWhiteSpace(state.ImageModel))
                    {
                        state.PendingImageDraftIds.Add(created.DraftId);
                    }
                    job.DraftId = created.DraftId;
                    job.CompletedSteps++;
                }
            }
            // RAM-Batched Phase B: single model switch on Mac to Z-Image Turbo for all hero visuals.
            else if (state.PendingImageDraftIds.Count > 0 && !string.IsNullOrWhiteSpace(state.ImageModel))
            {
                var nextDraftId = state.PendingImageDraftIds[0];
                var draftMeta = await loadContext.SeoArticleDrafts
                    .AsNoTracking()
                    .Where(d => d.Id == nextDraftId)
                    .Select(d => new { d.Id, d.Title, d.PrimaryKeyword, d.SeriesOrder })
                    .FirstOrDefaultAsync(cancellationToken);

                if (draftMeta is not null)
                {
                    var matchingPart = plan.Parts.FirstOrDefault(p => p.Order == draftMeta.SeriesOrder);
                    var heroPrompt = matchingPart is not null
                        ? BuildSeriesHeroPrompt(series.Title, plan.SharedSampleDomain, matchingPart)
                        : BuildDefaultHeroImagePrompt(draftMeta.Title, draftMeta.PrimaryKeyword);

                    job.CurrentStage = $"Phase B (Images): Generating branded hero for Part {draftMeta.SeriesOrder ?? 0} on {state.ImageModel}";
                    await loadContext.SaveChangesAsync(cancellationToken);

                    await GenerateHeroImageAsync(
                        new DraftHeroImageGenerationRequest
                        {
                            DraftId = draftMeta.Id,
                            Prompt = heroPrompt,
                            Model = state.ImageModel,
                            BrandStamp = true,
                            PerformedBy = state.PerformedBy
                        },
                        modelRuntime,
                        cancellationToken);
                }

                state.PendingImageDraftIds.RemoveAt(0);
                job.DraftId = nextDraftId;
                job.CompletedSteps++;
            }

            await using var saveContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var freshJob = await saveContext.ContentStudioJobs.FirstOrDefaultAsync(x => x.Id == jobId, cancellationToken);
            if (freshJob is null) return null;

            freshJob.PlanJson = ContentStudioJson.Serialize(state);
            freshJob.CompletedSteps = job.CompletedSteps;
            freshJob.DraftId = job.DraftId;
            freshJob.UpdatedAt = DateTimeOffset.UtcNow;

            if (state.PendingTextPartOrders.Count == 0 && state.PendingImageDraftIds.Count == 0)
            {
                freshJob.Status = ContentStudioJobStatuses.Completed;
                freshJob.CompletedAt = DateTimeOffset.UtcNow;
                freshJob.CurrentStage = $"Completed {freshJob.CompletedSteps}/{freshJob.TotalSteps} step(s). Ready to review and schedule.";
            }
            else if (state.PendingTextPartOrders.Count > 0)
            {
                freshJob.Status = ContentStudioJobStatuses.Running;
                freshJob.CurrentStage = $"Phase A (Text): {state.PendingTextPartOrders.Count} part(s) remaining…";
            }
            else
            {
                freshJob.Status = ContentStudioJobStatuses.Running;
                freshJob.CurrentStage = $"Phase B (Images): {state.PendingImageDraftIds.Count} branded hero image(s) remaining…";
            }

            await saveContext.SaveChangesAsync(cancellationToken);
            return MapJob(freshJob);
        }
        catch (OperationCanceledException)
        {
            await using var pauseContext = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
            var freshJob = await pauseContext.ContentStudioJobs.FirstOrDefaultAsync(x => x.Id == jobId, CancellationToken.None);
            if (freshJob is not null)
            {
                freshJob.Status = ContentStudioJobStatuses.Paused;
                freshJob.CurrentStage = $"Paused at step {freshJob.CompletedSteps}/{freshJob.TotalSteps}. Click Resume to continue.";
                freshJob.UpdatedAt = DateTimeOffset.UtcNow;
                await pauseContext.SaveChangesAsync(CancellationToken.None);
                return MapJob(freshJob);
            }
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Series batch job {JobId} encountered an error at step {Step}.", jobId, job.CompletedSteps);
            await using var errContext = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
            var freshJob = await errContext.ContentStudioJobs.FirstOrDefaultAsync(x => x.Id == jobId, CancellationToken.None);
            if (freshJob is not null)
            {
                freshJob.Status = ContentStudioJobStatuses.Failed;
                freshJob.ErrorMessage = ex.Message;
                freshJob.CurrentStage = $"Paused on error at step {freshJob.CompletedSteps}/{freshJob.TotalSteps}. Fix and click Resume.";
                freshJob.UpdatedAt = DateTimeOffset.UtcNow;
                await errContext.SaveChangesAsync(CancellationToken.None);
                return MapJob(freshJob);
            }
            throw;
        }
    }

    public async Task<IReadOnlyList<ContentStudioJobView>> ListJobsAsync(CancellationToken cancellationToken = default)
    {
        var jobs = await db.ContentStudioJobs
            .AsNoTracking()
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        return jobs
            .OrderByDescending(x => x.CreatedAt)
            .Take(15)
            .Select(MapJob)
            .ToList();
    }

    public async Task<IReadOnlyList<SeriesSchedulePreviewItem>> PreviewSeriesScheduleAsync(
        SeriesSchedulePublishRequest request,
        CancellationToken cancellationToken = default)
    {
        var series = await db.SeoArticleSeries
            .AsNoTracking()
            .Include(x => x.Drafts)
            .FirstOrDefaultAsync(x => x.Id == request.SeriesId, cancellationToken)
            ?? throw new InvalidOperationException("The selected article series no longer exists.");

        var selectedIds = request.DraftIds is { Count: > 0 } ids
            ? ids.ToHashSet()
            : null;

        var drafts = series.Drafts
            .Where(d => selectedIds is null || selectedIds.Contains(d.Id))
            .OrderBy(d => d.SeriesOrder ?? int.MaxValue)
            .ThenBy(d => d.CreatedAt)
            .ToList();

        var dates = ComputeStaggeredDates(request.StartAt, drafts.Count, request.CadencePreset, request.CustomCadenceDays);
        var items = new List<SeriesSchedulePreviewItem>(drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            var eligible = string.Equals(draft.Status, SeoArticleDraftStatuses.Approved, StringComparison.OrdinalIgnoreCase)
                || (request.IncludePendingDrafts && string.Equals(draft.Status, SeoArticleDraftStatuses.PendingReview, StringComparison.OrdinalIgnoreCase));

            items.Add(new SeriesSchedulePreviewItem(
                DraftId: draft.Id,
                SeriesOrder: draft.SeriesOrder ?? (i + 1),
                Title: draft.Title,
                Status: draft.Status,
                ScheduledPublishAt: dates[i],
                WillPublish: eligible));
        }

        return items;
    }

    public async Task<SeriesSchedulePublishResult> ScheduleSeriesPublishAsync(
        SeriesSchedulePublishRequest request,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewSeriesScheduleAsync(request, cancellationToken);
        var scheduledCount = 0;
        var socialCount = 0;

        foreach (var item in preview.Where(p => p.WillPublish))
        {
            if (!string.Equals(item.Status, SeoArticleDraftStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            {
                await ApproveDraftAsync(new DraftDecisionRequest
                {
                    DraftId = item.DraftId,
                    Notes = "Auto-approved during staggered series scheduling.",
                    PerformedBy = request.PerformedBy
                }, cancellationToken);
            }

            var published = await PublishDraftToSiteAsync(new DraftPublishRequest
            {
                DraftId = item.DraftId,
                Notes = $"Scheduled as Part {item.SeriesOrder} for {item.ScheduledPublishAt.ToLocalTime():dd-MM-yy HH:mm}.",
                PerformedBy = request.PerformedBy,
                PublishAt = item.ScheduledPublishAt,
                QueueSocialPosts = request.QueueSocialPosts
            }, cancellationToken);

            if (published is not null)
            {
                scheduledCount++;
                if (request.QueueSocialPosts && socialPublishingService is not null)
                {
                    socialCount++;
                }
            }
        }

        return new SeriesSchedulePublishResult(
            SeriesId: request.SeriesId,
            ScheduledCount: scheduledCount,
            SocialDraftsQueued: socialCount,
            Items: preview);
    }

    public static IReadOnlyList<DateTimeOffset> ComputeStaggeredDates(
        DateTimeOffset startAt,
        int count,
        string cadencePreset,
        int customCadenceDays = 3)
    {
        if (count <= 0) return Array.Empty<DateTimeOffset>();

        var result = new List<DateTimeOffset>(count);
        var preset = (cadencePreset ?? "Every3Days").Trim();

        if (string.Equals(preset, "TueThu", StringComparison.OrdinalIgnoreCase))
        {
            var cursor = startAt;
            // Snap the very first slot to Tuesday or Thursday if not already on one.
            while (cursor.DayOfWeek is not (DayOfWeek.Tuesday or DayOfWeek.Thursday))
            {
                cursor = cursor.AddDays(1);
            }
            for (var i = 0; i < count; i++)
            {
                result.Add(cursor);
                cursor = cursor.AddDays(cursor.DayOfWeek == DayOfWeek.Tuesday ? 2 : 5);
            }
            return result;
        }

        var stepDays = preset.ToLowerInvariant() switch
        {
            "every2days" => 2,
            "every3days" => 3,
            "weekly" => 7,
            _ => Math.Clamp(customCadenceDays, 1, 60)
        };

        for (var i = 0; i < count; i++)
        {
            result.Add(startAt.AddDays(i * stepDays));
        }

        return result;
    }

    private static string BuildSeriesHeroPrompt(string seriesTitle, string sharedDomain, SeriesPlanPart part)
    {
        var domainHint = string.IsNullOrWhiteSpace(sharedDomain) ? seriesTitle : sharedDomain;
        return $"Clean editorial isometric software architecture illustration for '{part.Title}' (Part {part.Order} of '{seriesTitle}', domain: {domainHint}), " +
               "consistent deep slate-navy (#17243A) and steel-blue (#4F72A8) visual identity with warm amber (#F59E0B) highlights, " +
               "crisp modern developer diagram style, generous negative space in bottom-right corner, strictly no text, no letters, no watermarks.";
    }

    private static ContentStudioJobView MapJob(ContentStudioJob job) => new()
    {
        JobId = job.Id,
        Kind = job.Kind,
        Status = job.Status,
        Title = job.Title,
        SeriesId = job.SeriesId,
        DraftId = job.DraftId,
        CompletedSteps = job.CompletedSteps,
        TotalSteps = job.TotalSteps,
        CurrentStage = job.CurrentStage,
        ErrorMessage = job.ErrorMessage,
        CreatedAt = job.CreatedAt,
        CompletedAt = job.CompletedAt
    };

    private sealed class SeriesBatchJobState
    {
        public Guid SeriesId { get; set; }
        public string WriterModel { get; set; } = string.Empty;
        public string CoderModel { get; set; } = string.Empty;
        public string FastModel { get; set; } = string.Empty;
        public string ImageModel { get; set; } = string.Empty;
        public bool GenerateHeroImages { get; set; }
        public string PerformedBy { get; set; } = "content-studio";
        public List<int> PendingTextPartOrders { get; set; } = new();
        public List<Guid> PendingImageDraftIds { get; set; } = new();
    }
}
