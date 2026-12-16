using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Automation;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class SocialPublishingService(
    IAppDbContext db,
    ISecretProtector secretProtector,
    IOllamaService ollama,
    HttpClient http,
    ILogger<SocialPublishingService> logger,
    SocialPublishingNotifier? notifier = null,
    IAutomationTriggerService? automationTriggers = null) : ISocialPublishingService
{
    // A blind retry can't fix the common root cause (an expired OAuth token needs a human to
    // reconnect the account), but it does recover transient failures (a network blip, a brief
    // rate limit) without waiting for someone to notice and click Retry manually. Fixed delay
    // rather than exponential backoff - simplicity over precision for a 3-attempt ceiling.
    private const int MaxRetryAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15);

    public async Task<IReadOnlyList<SocialAccountView>> GetAccountsAsync(CancellationToken cancellationToken = default) =>
        await db.SocialAccounts.AsNoTracking()
            .OrderBy(item => item.Network)
            .ThenBy(item => item.DisplayName)
            .Select(item => new SocialAccountView(
                item.Id,
                item.Network,
                item.DisplayName,
                item.ExternalAccountId,
                item.IsEnabled,
                item.ProtectedAccessToken != string.Empty,
                item.LastPublishedAt,
                item.AuthMode,
                item.TokenExpiresAt))
            .ToListAsync(cancellationToken);

    public async Task SaveAccountAsync(SocialAccountInput input, CancellationToken cancellationToken = default)
    {
        if (!SocialNetworks.All.Contains(input.Network, StringComparer.Ordinal))
            throw new ArgumentException("Choose Facebook, X, or LinkedIn.", nameof(input));
        if (string.IsNullOrWhiteSpace(input.DisplayName) || string.IsNullOrWhiteSpace(input.ExternalAccountId))
            throw new ArgumentException("Account name and external account id are required.", nameof(input));

        var account = input.Id is { } id
            ? await db.SocialAccounts.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("Social account no longer exists.")
            : new SocialAccount
            {
                Network = input.Network,
                DisplayName = input.DisplayName.Trim(),
                ExternalAccountId = input.ExternalAccountId.Trim()
            };

        account.Network = input.Network;
        account.DisplayName = input.DisplayName.Trim();
        account.ExternalAccountId = input.ExternalAccountId.Trim();
        account.IsEnabled = input.IsEnabled;
        account.UpdatedAt = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(input.AccessToken))
            account.ProtectedAccessToken = secretProtector.Protect(input.AccessToken.Trim());
        if (input.Id is null) await db.SocialAccounts.AddAsync(account, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var account = await db.SocialAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken);
        if (account is null) return;
        var used = await db.SocialPostTargets.AnyAsync(item => item.SocialAccountId == accountId, cancellationToken);
        if (used)
        {
            account.IsEnabled = false;
            account.ProtectedAccessToken = string.Empty;
        }
        else
        {
            db.SocialAccounts.Remove(account);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SocialPostView>> GetPostsAsync(CancellationToken cancellationToken = default)
    {
        var posts = await db.SocialPosts.AsNoTracking()
            .Include(item => item.Targets)
            .ThenInclude(item => item.SocialAccount)
            .ToListAsync(cancellationToken);
        return posts.OrderByDescending(item => item.CreatedAt).Take(40).Select(Map).ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GenerateVariantsAsync(
        string topic,
        string sourceUrl,
        IReadOnlyCollection<Guid> accountIds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentException("Describe what the post should say.", nameof(topic));
        var accounts = await db.SocialAccounts.AsNoTracking()
            .Where(item => accountIds.Contains(item.Id) && item.IsEnabled)
            .ToListAsync(cancellationToken);
        if (accounts.Count == 0) return new Dictionary<Guid, string>();

        var model = (await db.SiteSettings.AsNoTracking()
            .Where(item => item.Id == SiteSettings.WellKnownId)
            .Select(item => item.OllamaModelOverride)
            .FirstOrDefaultAsync(cancellationToken)) ?? "sentinelgpt:latest";
        var networks = string.Join(", ", accounts.Select(item => item.Network).Distinct());
        var prompt = $$"""
            Create one polished social post for each requested network: {{networks}}.
            Subject: {{topic.Trim()}}
            Source link: {{sourceUrl.Trim()}}

            Requirements:
            - Sound like Grant Watson: direct, credible, useful, and human.
            - Do not invent facts, metrics, quotes, or personal experiences.
            - X must be at most 280 characters including the link.
            - Facebook may be conversational; LinkedIn should be professional but not corporate filler.
            - Use at most 3 relevant hashtags. Avoid emojis unless they add meaning.
            - Return strict JSON only, shaped as {"Facebook":"...","X":"...","LinkedIn":"..."}.
            """;
        var raw = await ollama.GenerateAsync(
            model,
            "You are SentinelGPT's social editor. Produce publication-ready copy, not marketing slop.",
            prompt,
            cancellationToken);
        var parsed = ParseVariants(raw);
        return accounts.ToDictionary(
            account => account.Id,
            account => parsed.GetValueOrDefault(account.Network, BuildFallback(topic, sourceUrl, account.Network)));
    }

    public Task<Guid> SaveDraftAsync(
        string title,
        string sourceUrl,
        IReadOnlyCollection<SocialTargetDraft> targets,
        DateTimeOffset? scheduledFor,
        CancellationToken cancellationToken = default) =>
        SaveDraftAsync(title, sourceUrl, targets, scheduledFor, null, cancellationToken);

    public async Task<Guid> SaveDraftAsync(
        string title,
        string sourceUrl,
        IReadOnlyCollection<SocialTargetDraft> targets,
        DateTimeOffset? scheduledFor,
        SocialPostOptions? options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("A working title is required.", nameof(title));
        if (targets.Count == 0 || targets.Any(target => string.IsNullOrWhiteSpace(target.Content)))
            throw new ArgumentException("Select at least one account and provide its post copy.", nameof(targets));

        var validAccounts = await db.SocialAccounts.AsNoTracking()
            .Where(item => targets.Select(target => target.SocialAccountId).Contains(item.Id) && item.IsEnabled)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        if (validAccounts.Count != targets.Select(item => item.SocialAccountId).Distinct().Count())
            throw new InvalidOperationException("One or more selected social accounts is unavailable.");

        var mediaUrl = NormalizeOptionalHttpUrl(options?.MediaUrl);
        var mediaType = NormalizeMediaType(options?.MediaType, mediaUrl);
        var initialStatus = options?.RequireApproval == true
            ? SocialPostStatuses.PendingApproval
            : scheduledFor.HasValue ? SocialPostStatuses.Scheduled : SocialPostStatuses.Draft;
        var builtSourceUrl = !string.IsNullOrWhiteSpace(options?.UtmSource)
            || !string.IsNullOrWhiteSpace(options?.UtmMedium)
            || !string.IsNullOrWhiteSpace(options?.UtmCampaign)
            ? SocialUtmBuilder.BuildUrl(sourceUrl, options?.UtmSource, options?.UtmMedium, options?.UtmCampaign)
            : sourceUrl.Trim();

        var post = new SocialPost
        {
            Title = title.Trim(),
            SourceUrl = builtSourceUrl,
            MediaUrl = mediaUrl,
            MediaAltText = (options?.MediaAltText ?? string.Empty).Trim(),
            MediaType = mediaType,
            UtmSource = (options?.UtmSource ?? string.Empty).Trim(),
            UtmMedium = (options?.UtmMedium ?? string.Empty).Trim(),
            UtmCampaign = (options?.UtmCampaign ?? string.Empty).Trim(),
            ApprovalRequestedBy = options?.RequireApproval == true ? (options.RequestedBy ?? "staff").Trim() : string.Empty,
            ScheduledFor = scheduledFor,
            Status = initialStatus,
            Targets = targets.Select(target =>
            {
                var account = validAccounts[target.SocialAccountId];
                var content = target.Content.Trim();
                if (account.Network == SocialNetworks.X && content.Length > 280)
                    throw new ArgumentException("X posts must be 280 characters or fewer.", nameof(targets));
                return new SocialPostTarget
                {
                    SocialAccountId = account.Id,
                    Network = account.Network,
                    Content = content,
                    Status = initialStatus
                };
            }).ToList()
        };
        await db.SocialPosts.AddAsync(post, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return post.Id;
    }

    public async Task SubmitForApprovalAsync(Guid postId, string requestedBy, CancellationToken cancellationToken = default)
    {
        var post = await db.SocialPosts.Include(p => p.Targets).OrderBy(p => p.Id).FirstOrDefaultAsync(p => p.Id == postId, cancellationToken)
            ?? throw new InvalidOperationException("Post no longer exists.");
        if (post.Status == SocialPostStatuses.Published)
            throw new InvalidOperationException("Published posts cannot be submitted for approval.");
        post.Status = SocialPostStatuses.PendingApproval;
        post.ApprovalRequestedBy = string.IsNullOrWhiteSpace(requestedBy) ? "staff" : requestedBy.Trim();
        post.ApprovedBy = string.Empty;
        post.ApprovedAt = null;
        post.ApprovalNotes = string.Empty;
        foreach (var t in post.Targets) t.Status = SocialPostStatuses.PendingApproval;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ApprovePostAsync(Guid postId, string approverUsername, string? notes = null, CancellationToken cancellationToken = default)
    {
        var post = await db.SocialPosts.Include(p => p.Targets).OrderBy(p => p.Id).FirstOrDefaultAsync(p => p.Id == postId, cancellationToken)
            ?? throw new InvalidOperationException("Post no longer exists.");
        var nextStatus = post.ScheduledFor.HasValue ? SocialPostStatuses.Scheduled : SocialPostStatuses.Approved;
        post.Status = nextStatus;
        post.ApprovedBy = string.IsNullOrWhiteSpace(approverUsername) ? "admin" : approverUsername.Trim();
        post.ApprovedAt = DateTimeOffset.UtcNow;
        post.ApprovalNotes = (notes ?? string.Empty).Trim();
        foreach (var t in post.Targets.Where(t => t.Status != SocialPostStatuses.Published))
            t.Status = nextStatus;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RejectPostAsync(Guid postId, string reviewerUsername, string notes, CancellationToken cancellationToken = default)
    {
        var post = await db.SocialPosts.Include(p => p.Targets).OrderBy(p => p.Id).FirstOrDefaultAsync(p => p.Id == postId, cancellationToken)
            ?? throw new InvalidOperationException("Post no longer exists.");
        post.Status = SocialPostStatuses.Rejected;
        post.ApprovedBy = string.IsNullOrWhiteSpace(reviewerUsername) ? "admin" : reviewerUsername.Trim();
        post.ApprovedAt = DateTimeOffset.UtcNow;
        post.ApprovalNotes = string.IsNullOrWhiteSpace(notes) ? "Changes requested." : notes.Trim();
        foreach (var t in post.Targets.Where(t => t.Status != SocialPostStatuses.Published))
            t.Status = SocialPostStatuses.Rejected;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RecordEngagementAsync(Guid targetId, SocialEngagementInput engagement, CancellationToken cancellationToken = default)
    {
        var target = await db.SocialPostTargets.OrderBy(t => t.Id).FirstOrDefaultAsync(t => t.Id == targetId, cancellationToken)
            ?? throw new InvalidOperationException("Post target no longer exists.");
        target.LikesCount = Math.Max(0, engagement.LikesCount);
        target.CommentsCount = Math.Max(0, engagement.CommentsCount);
        target.SharesCount = Math.Max(0, engagement.SharesCount);
        target.ImpressionsCount = Math.Max(0, engagement.ImpressionsCount);
        target.ClicksCount = Math.Max(0, engagement.ClicksCount);
        target.EngagementSyncedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> SyncEngagementAsync(Guid postId, CancellationToken cancellationToken = default)
    {
        var post = await db.SocialPosts.Include(p => p.Targets).ThenInclude(t => t.SocialAccount)
            .OrderBy(p => p.Id).FirstOrDefaultAsync(p => p.Id == postId, cancellationToken);
        if (post is null) return 0;

        var synced = 0;
        foreach (var target in post.Targets.Where(t =>
            t.Status == SocialPostStatuses.Published
            && !string.IsNullOrWhiteSpace(t.ExternalPostId)
            && t.SocialAccount is { IsEnabled: true }
            && !string.IsNullOrWhiteSpace(t.SocialAccount.ProtectedAccessToken)))
        {
            try
            {
                var token = secretProtector.Unprotect(target.SocialAccount!.ProtectedAccessToken);
                if (target.Network == SocialNetworks.Facebook)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get,
                        $"https://graph.facebook.com/v24.0/{Uri.EscapeDataString(target.ExternalPostId)}?fields=likes.summary(true),comments.summary(true),shares&access_token={Uri.EscapeDataString(token)}");
                    using var resp = await http.SendAsync(req, cancellationToken);
                    if (!resp.IsSuccessStatusCode) continue;
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
                    if (doc.RootElement.TryGetProperty("likes", out var likes) && likes.TryGetProperty("summary", out var ls) && ls.TryGetProperty("total_count", out var lc))
                        target.LikesCount = lc.GetInt32();
                    if (doc.RootElement.TryGetProperty("comments", out var comments) && comments.TryGetProperty("summary", out var cs) && cs.TryGetProperty("total_count", out var cc))
                        target.CommentsCount = cc.GetInt32();
                    if (doc.RootElement.TryGetProperty("shares", out var shares) && shares.TryGetProperty("count", out var sc))
                        target.SharesCount = sc.GetInt32();
                    target.EngagementSyncedAt = DateTimeOffset.UtcNow;
                    synced++;
                }
                else if (target.Network == SocialNetworks.X)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get,
                        $"https://api.x.com/2/tweets/{Uri.EscapeDataString(target.ExternalPostId)}?tweet.fields=public_metrics");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var resp = await http.SendAsync(req, cancellationToken);
                    if (!resp.IsSuccessStatusCode) continue;
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
                    if (doc.RootElement.TryGetProperty("data", out var d) && d.TryGetProperty("public_metrics", out var m))
                    {
                        if (m.TryGetProperty("like_count", out var l)) target.LikesCount = l.GetInt32();
                        if (m.TryGetProperty("reply_count", out var c)) target.CommentsCount = c.GetInt32();
                        if (m.TryGetProperty("retweet_count", out var s)) target.SharesCount = s.GetInt32();
                        if (m.TryGetProperty("impression_count", out var i)) target.ImpressionsCount = i.GetInt32();
                        target.EngagementSyncedAt = DateTimeOffset.UtcNow;
                        synced++;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                logger.LogWarning(ex, "Engagement sync failed for social target {TargetId} on {Network}.", target.Id, target.Network);
            }
        }
        if (synced > 0) await db.SaveChangesAsync(cancellationToken);
        return synced;
    }

    public async Task<IReadOnlyList<SocialCampaignTemplateView>> GetTemplatesAsync(CancellationToken cancellationToken = default) =>
        await db.SocialCampaignTemplates.AsNoTracking()
            .OrderBy(t => t.Category).ThenBy(t => t.Name)
            .Select(t => new SocialCampaignTemplateView(t.Id, t.Name, t.Category, t.DefaultPrompt, t.DefaultSourceUrl, t.DefaultUtmCampaign, t.DefaultNetworksCsv))
            .ToListAsync(cancellationToken);

    public async Task<Guid> SaveTemplateAsync(SocialCampaignTemplateInput input, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new ArgumentException("Template name is required.", nameof(input));
        var template = input.Id is { } id
            ? await db.SocialCampaignTemplates.OrderBy(x => x.Id).FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("Campaign template no longer exists.")
            : new SocialCampaignTemplate { Name = input.Name.Trim() };
        template.Name = input.Name.Trim();
        template.Category = string.IsNullOrWhiteSpace(input.Category) ? "General" : input.Category.Trim();
        template.DefaultPrompt = (input.DefaultPrompt ?? string.Empty).Trim();
        template.DefaultSourceUrl = (input.DefaultSourceUrl ?? string.Empty).Trim();
        template.DefaultUtmCampaign = (input.DefaultUtmCampaign ?? string.Empty).Trim();
        template.DefaultNetworksCsv = (input.DefaultNetworksCsv ?? string.Empty).Trim();
        template.UpdatedAt = DateTimeOffset.UtcNow;
        if (input.Id is null) await db.SocialCampaignTemplates.AddAsync(template, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return template.Id;
    }

    public async Task DeleteTemplateAsync(Guid templateId, CancellationToken cancellationToken = default)
    {
        var template = await db.SocialCampaignTemplates.OrderBy(x => x.Id).FirstOrDefaultAsync(x => x.Id == templateId, cancellationToken);
        if (template is null) return;
        db.SocialCampaignTemplates.Remove(template);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SocialInboxItemView>> GetInboxAsync(string? status = null, CancellationToken cancellationToken = default)
    {
        var query = db.SocialInboxItems.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(x => x.Status == status);
        var items = await query.OrderByDescending(x => x.ReceivedAtUnixSeconds).ThenByDescending(x => x.Id).Take(100).ToListAsync(cancellationToken);
        return items.Select(x => new SocialInboxItemView(
            x.Id, x.SocialAccountId, x.SocialPostTargetId, x.Network, x.ExternalItemId, x.AuthorName,
            x.Body, x.Status, x.ReplyText, x.RepliedAt, DateTimeOffset.FromUnixTimeSeconds(x.ReceivedAtUnixSeconds))).ToList();
    }

    public async Task<Guid> AddInboxItemAsync(SocialInboxItemInput input, CancellationToken cancellationToken = default)
    {
        if (!SocialNetworks.All.Contains(input.Network, StringComparer.Ordinal))
            throw new ArgumentException("Choose Facebook, X, or LinkedIn.", nameof(input));
        if (string.IsNullOrWhiteSpace(input.AuthorName) || string.IsNullOrWhiteSpace(input.Body))
            throw new ArgumentException("Author and message body are required.", nameof(input));

        var now = DateTimeOffset.UtcNow;
        var item = new SocialInboxItem
        {
            SocialAccountId = input.SocialAccountId,
            SocialPostTargetId = input.SocialPostTargetId,
            Network = input.Network,
            ExternalItemId = (input.ExternalItemId ?? string.Empty).Trim(),
            AuthorName = input.AuthorName.Trim(),
            Body = input.Body.Trim(),
            Status = SocialInboxStatuses.Open,
            CreatedAt = now,
            ReceivedAtUnixSeconds = now.ToUnixTimeSeconds()
        };
        await db.SocialInboxItems.AddAsync(item, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return item.Id;
    }

    public async Task ReplyInboxItemAsync(Guid itemId, string replyText, string repliedBy, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(replyText))
            throw new ArgumentException("Reply text is required.", nameof(replyText));
        var item = await db.SocialInboxItems.OrderBy(x => x.Id).FirstOrDefaultAsync(x => x.Id == itemId, cancellationToken)
            ?? throw new InvalidOperationException("Inbox item no longer exists.");
        item.ReplyText = replyText.Trim();
        item.Status = SocialInboxStatuses.Replied;
        item.RepliedAt = DateTimeOffset.UtcNow;
        item.UpdatedBy = string.IsNullOrWhiteSpace(repliedBy) ? "staff" : repliedBy.Trim();
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DismissInboxItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        var item = await db.SocialInboxItems.OrderBy(x => x.Id).FirstOrDefaultAsync(x => x.Id == itemId, cancellationToken);
        if (item is null) return;
        item.Status = SocialInboxStatuses.Dismissed;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<SocialPublishResult> PublishAsync(Guid postId, CancellationToken cancellationToken = default)
    {
        var post = await db.SocialPosts.Include(item => item.Targets).ThenInclude(item => item.SocialAccount)
            .FirstOrDefaultAsync(item => item.Id == postId, cancellationToken);
        if (post is null) return new(false, "Post no longer exists.");
        if (post.Targets.Count == 0) return new(false, "Post has no destinations.");
        if (post.Status is SocialPostStatuses.PendingApproval or SocialPostStatuses.Rejected)
            return new(false, $"Post cannot be published while status is {post.Status}. Approve it first.");

        post.Status = SocialPostStatuses.Publishing;
        await db.SaveChangesAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        // Manual "Retry" clicks re-run every non-Published target immediately; the scheduler's
        // automatic passes (PublishDueAsync) only include RetryPending targets whose backoff
        // has actually elapsed - both call this same method, so that distinction lives in which
        // targets are still eligible here rather than in two separate code paths.
        var eligible = post.Targets.Where(item =>
            item.Status != SocialPostStatuses.Published
            && (item.Status != SocialPostStatuses.RetryPending || item.NextRetryAt is null || item.NextRetryAt <= now));
        foreach (var target in eligible)
        {
            try
            {
                var account = target.SocialAccount;
                if (account is null || !account.IsEnabled || string.IsNullOrWhiteSpace(account.ProtectedAccessToken))
                    throw new InvalidOperationException("Account is disconnected or missing a credential.");
                var token = secretProtector.Unprotect(account.ProtectedAccessToken);
                target.ExternalPostId = await PublishTargetAsync(post, account, target.Content, token, cancellationToken);
                target.Status = SocialPostStatuses.Published;
                target.ErrorMessage = string.Empty;
                target.NextRetryAt = null;
                account.LastPublishedAt = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                target.ErrorMessage = ex.Message.Length <= 500 ? ex.Message : ex.Message[..500];
                target.RetryCount++;
                if (target.RetryCount < MaxRetryAttempts)
                {
                    logger.LogWarning(ex,
                        "Social publishing failed for target {TargetId} on {Network} (attempt {Attempt} of {MaxAttempts}); will retry.",
                        target.Id, target.Network, target.RetryCount, MaxRetryAttempts);
                    target.Status = SocialPostStatuses.RetryPending;
                    target.NextRetryAt = now.Add(RetryDelay);
                }
                else
                {
                    logger.LogError(ex,
                        "Social publishing permanently failed for target {TargetId} on {Network} after {Attempts} attempts.",
                        target.Id, target.Network, target.RetryCount);
                    target.Status = SocialPostStatuses.Failed;
                    target.NextRetryAt = null;
                    await RaiseAlertAsync(post, target, cancellationToken);
                }
            }
        }

        var publishedCount = post.Targets.Count(item => item.Status == SocialPostStatuses.Published);
        var retryPendingCount = post.Targets.Count(item => item.Status == SocialPostStatuses.RetryPending);
        if (publishedCount > 0 && post.PublishedAt is null) post.PublishedAt = DateTimeOffset.UtcNow;
        post.Status = publishedCount == post.Targets.Count
            ? SocialPostStatuses.Published
            : retryPendingCount > 0
                ? SocialPostStatuses.Scheduled
                : publishedCount > 0 ? SocialPostStatuses.PartiallyPublished : SocialPostStatuses.Failed;
        await db.SaveChangesAsync(cancellationToken);
        if (publishedCount > 0)
        {
            GwsTelemetry.SocialPostsPublished.Add(publishedCount);
            if (automationTriggers is not null)
            {
                foreach (var target in post.Targets.Where(t => t.Status == SocialPostStatuses.Published))
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        postId = post.Id,
                        title = post.Title,
                        network = target.Network,
                        externalPostId = target.ExternalPostId,
                        sourceUrl = post.SourceUrl,
                        publishedAt = post.PublishedAt
                    });
                    await automationTriggers.TriggerSocialPostPublishedAsync(target.Network, payload, cancellationToken);
                }
            }
        }
        return new(publishedCount == post.Targets.Count, $"{publishedCount} of {post.Targets.Count} destinations published.");
    }

    public async Task PublishDueAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        // SQLite/EF Core can't translate DateTimeOffset range filters server-side - materialize
        // the (small, scheduled-only) candidate set first and filter client-side, same pattern
        // used throughout this app.
        var posts = await db.SocialPosts.AsNoTracking()
            .Where(item => item.Status == SocialPostStatuses.Scheduled)
            .Include(item => item.Targets)
            .ToListAsync(cancellationToken);
        var due = posts.Where(item =>
            (item.ScheduledFor is { } scheduledFor && scheduledFor <= now)
            || item.Targets.Any(target => target.Status == SocialPostStatuses.RetryPending
                && (target.NextRetryAt is null || target.NextRetryAt <= now)));
        foreach (var post in due)
            await PublishAsync(post.Id, cancellationToken);
    }

    private async Task RaiseAlertAsync(SocialPost post, SocialPostTarget target, CancellationToken cancellationToken)
    {
        var alert = new SocialPostAlert
        {
            SocialPostId = post.Id,
            PostTitle = post.Title,
            Severity = SocialPostAlertSeverity.Error,
            Message = $"{target.Network} post \"{post.Title}\" failed after {target.RetryCount} attempts: {target.ErrorMessage}"
        };
        db.SocialPostAlerts.Add(alert);
        await db.SaveChangesAsync(cancellationToken);
        notifier?.Publish(ToAlertView(alert));
    }

    public async Task<IReadOnlyList<SocialPostAlertView>> ListAlertsAsync(bool unreadOnly, CancellationToken cancellationToken = default)
    {
        var query = db.SocialPostAlerts.AsNoTracking().AsQueryable();
        if (unreadOnly) query = query.Where(item => !item.IsRead);
        var alerts = await query.ToListAsync(cancellationToken);
        return alerts.OrderByDescending(item => item.CreatedAt).Take(50).Select(ToAlertView).ToList();
    }

    public async Task MarkAlertReadAsync(Guid alertId, CancellationToken cancellationToken = default)
    {
        var alert = await db.SocialPostAlerts.FirstOrDefaultAsync(item => item.Id == alertId, cancellationToken);
        if (alert is null) return;
        alert.IsRead = true;
        alert.UpdatedAt = DateTimeOffset.UtcNow;
        alert.UpdatedBy = "system";
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkAllAlertsReadAsync(CancellationToken cancellationToken = default)
    {
        var unread = await db.SocialPostAlerts.Where(item => !item.IsRead).ToListAsync(cancellationToken);
        if (unread.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var alert in unread)
        {
            alert.IsRead = true;
            alert.UpdatedAt = now;
            alert.UpdatedBy = "system";
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> CountUnreadAlertsAsync(CancellationToken cancellationToken = default) =>
        await db.SocialPostAlerts.CountAsync(item => !item.IsRead, cancellationToken);

    private static SocialPostAlertView ToAlertView(SocialPostAlert alert) => new(
        alert.Id, alert.SocialPostId, alert.PostTitle, alert.Severity, alert.Message, alert.IsRead, alert.CreatedAt);

    private async Task<string> PublishTargetAsync(
        SocialPost post,
        SocialAccount account,
        string content,
        string token,
        CancellationToken cancellationToken)
    {
        using var request = account.Network switch
        {
            SocialNetworks.Facebook => BuildFacebookRequest(post, account, content, token),
            SocialNetworks.X => BuildXRequest(content, token),
            SocialNetworks.LinkedIn => BuildLinkedInRequest(post, account, content, token),
            _ => throw new InvalidOperationException($"Unsupported social network: {account.Network}")
        };
        using var response = await http.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{account.Network} rejected the post ({(int)response.StatusCode}): {ReadApiError(payload)}");
        if (account.Network == SocialNetworks.LinkedIn)
            return response.Headers.TryGetValues("x-restli-id", out var values) ? values.FirstOrDefault() ?? string.Empty : string.Empty;
        using var json = JsonDocument.Parse(payload);
        return account.Network == SocialNetworks.X
            ? json.RootElement.GetProperty("data").GetProperty("id").GetString() ?? string.Empty
            : json.RootElement.GetProperty("id").GetString() ?? string.Empty;
    }

    private static HttpRequestMessage BuildFacebookRequest(SocialPost post, SocialAccount account, string content, string token)
    {
        if (post.MediaType == "image" && !string.IsNullOrWhiteSpace(post.MediaUrl))
        {
            return new HttpRequestMessage(HttpMethod.Post, $"https://graph.facebook.com/v24.0/{Uri.EscapeDataString(account.ExternalAccountId)}/photos")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["url"] = post.MediaUrl,
                    ["caption"] = content,
                    ["access_token"] = token
                })
            };
        }

        var fields = new Dictionary<string, string>
        {
            ["message"] = content,
            ["access_token"] = token
        };
        if (!string.IsNullOrWhiteSpace(post.SourceUrl))
            fields["link"] = post.SourceUrl;

        return new HttpRequestMessage(HttpMethod.Post, $"https://graph.facebook.com/v24.0/{Uri.EscapeDataString(account.ExternalAccountId)}/feed")
        {
            Content = new FormUrlEncodedContent(fields)
        };
    }

    private static HttpRequestMessage BuildXRequest(string content, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.x.com/2/tweets")
        {
            Content = JsonContent.Create(new { text = content })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static HttpRequestMessage BuildLinkedInRequest(SocialPost post, SocialAccount account, string content, string token)
    {
        var payload = new Dictionary<string, object>
        {
            ["author"] = account.ExternalAccountId,
            ["commentary"] = content,
            ["visibility"] = "PUBLIC",
            ["distribution"] = new
            {
                feedDistribution = "MAIN_FEED",
                targetEntities = Array.Empty<object>(),
                thirdPartyDistributionChannels = Array.Empty<object>()
            },
            ["lifecycleState"] = "PUBLISHED",
            ["isReshareDisabledByAuthor"] = false
        };
        if (!string.IsNullOrWhiteSpace(post.SourceUrl))
        {
            payload["content"] = new
            {
                article = new
                {
                    source = post.SourceUrl,
                    title = post.Title,
                    description = string.IsNullOrWhiteSpace(post.MediaAltText) ? post.Title : post.MediaAltText
                }
            };
        }

        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.linkedin.com/rest/posts")
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("X-Restli-Protocol-Version", "2.0.0");
        request.Headers.TryAddWithoutValidation("Linkedin-Version", "202605");
        return request;
    }

    private static string NormalizeOptionalHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        var trimmed = url.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : throw new ArgumentException("Media URL must be a valid HTTP(S) address.");
    }

    private static string NormalizeMediaType(string? mediaType, string mediaUrl)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl)) return string.Empty;
        var clean = (mediaType ?? string.Empty).Trim().ToLowerInvariant();
        return clean is "image" or "video" ? clean : "image";
    }

    private static IReadOnlyDictionary<string, string> ParseVariants(string raw)
    {
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start) return new Dictionary<string, string>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(raw[start..(end + 1)])
                ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private static string BuildFallback(string topic, string sourceUrl, string network)
    {
        var text = string.IsNullOrWhiteSpace(sourceUrl) ? topic.Trim() : $"{topic.Trim()}\n\n{sourceUrl.Trim()}";
        return network == SocialNetworks.X && text.Length > 280 ? text[..277] + "..." : text;
    }

    private static string ReadApiError(string payload)
    {
        if (payload.Length > 800) payload = payload[..800];
        return string.IsNullOrWhiteSpace(payload) ? "No error details returned." : payload;
    }

    private static SocialPostView Map(SocialPost post) => new(
        post.Id,
        post.Title,
        post.SourceUrl,
        post.Status,
        post.ScheduledFor,
        post.PublishedAt,
        post.Targets.Select(target => new SocialPostTargetView(
            target.Id,
            target.SocialAccountId,
            target.Network,
            target.SocialAccount?.DisplayName ?? "Disconnected account",
            target.Content,
            target.Status,
            target.ExternalPostId,
            target.ErrorMessage,
            target.RetryCount,
            target.NextRetryAt,
            target.LikesCount,
            target.CommentsCount,
            target.SharesCount,
            target.ImpressionsCount,
            target.ClicksCount,
            target.EngagementSyncedAt)).ToList(),
        post.MediaUrl,
        post.MediaAltText,
        post.MediaType,
        post.ApprovalRequestedBy,
        post.ApprovedBy,
        post.ApprovedAt,
        post.ApprovalNotes,
        post.UtmSource,
        post.UtmMedium,
        post.UtmCampaign);
}
