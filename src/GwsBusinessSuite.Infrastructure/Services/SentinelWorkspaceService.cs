using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Application.SemanticSearch;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class SentinelWorkspaceService(
    IAppDbContext dbContext,
    TimeProvider timeProvider,
    ISentinelAccessService? accessService = null,
    IHybridSearchService? hybridSearchService = null,
    ISentinelAccessLog? accessLog = null) : ISentinelWorkspaceService
{
    // Every call here loads full row content (BlocksJson/PropertyValuesJson blobs, not just
    // a title) into memory, and search re-runs this on every keystroke of live search. These
    // caps are a circuit breaker against that growing unbounded as a workspace scales, not a
    // pagination UX - once a workspace has more matches/pages than the cap, results/backlinks
    // become best-effort rather than exhaustive, which is an acceptable tradeoff against the
    // alternative of every search loading the entire workspace's content into memory.
    private const int MaxSearchCandidatesPerType = 500;
    private const int MaxScanPages = 2000;

    // "#client" in the query (Sentinel item 21) limits results to pages tagged client (or a tag
    // under it); a query of only tags lists those pages.
    // Every search (Quick Find, the Developer API, SentinelGPT's search tool) shows titles and
    // snippets, so someone else's page in the results goes in its owner's log (12-12-26).
    public async Task<IReadOnlyList<SentinelSearchResult>> SearchAsync(
        string query,
        string username,
        int maxResults = 25,
        CancellationToken cancellationToken = default)
    {
        var results = await SearchVisibleAsync(query, username, maxResults, cancellationToken);
        if (accessLog is not null && results.Count > 0)
            await accessLog.RecordAsync(username, results.Select(result => new SentinelAccessTarget(result.Id, result.IsDatabase)).ToList(),
                SentinelAccessLogActions.Searched, cancellationToken);
        return results;
    }

    private async Task<IReadOnlyList<SentinelSearchResult>> SearchVisibleAsync(
        string query,
        string username,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var (tags, remainder) = SentinelTags.SplitQuery(query ?? string.Empty);
        if (tags.Count == 0) return await SearchCoreAsync(query ?? string.Empty, username, maxResults, cancellationToken);

        var tagRows = await dbContext.PageTags.AsNoTracking().Select(t => new { t.WikiPageId, t.Tag }).ToListAsync(cancellationToken);
        var tagged = tagRows.Where(r => tags.All(tag => tagRows.Any(o => o.WikiPageId == r.WikiPageId && SentinelTags.IsUnder(o.Tag, tag))))
            .Select(r => r.WikiPageId).ToHashSet();
        if (remainder.Length > 0)
        {
            return (await SearchCoreAsync(remainder, username, maxResults * 3, cancellationToken))
                .Where(r => !r.IsDatabase && tagged.Contains(r.Id)).Take(maxResults).ToList();
        }
        var ids = tagged.ToList();
        var pages = await dbContext.WikiPages.AsNoTracking().Where(p => ids.Contains(p.Id) && p.TrashedAt == null).ToListAsync(cancellationToken);
        var visible = await GetAccessibleTargetsAsync(pages.Select(p => new SentinelAccessTarget(p.Id, IsDatabase: false)), username, SentinelAccessLevels.View, cancellationToken);
        return pages.Where(p => visible.Contains(new SentinelAccessTarget(p.Id, IsDatabase: false)))
            .OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase).Take(maxResults)
            .Select(p => new SentinelSearchResult(p.Id, false, p.Title, string.Join(" ", tags.Select(t => "#" + t)), "Tag", 100, tags, p.CreatedBy, p.CreatedAt))
            .ToList();
    }

    private async Task<IReadOnlyList<SentinelSearchResult>> SearchCoreAsync(
        string query,
        string username,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var normalized = query.Trim();
        var terms = Tokenize(normalized);
        if (terms.Count == 0 || maxResults <= 0)
        {
            return [];
        }

        // Apply the broad token filter in SQLite before parsing/ranking rich JSON in
        // process. This keeps search responsive as a workspace grows while the final
        // Score pass below remains the source of truth for exact all-token matching.
        var pageQuery = dbContext.WikiPages.AsNoTracking();
        var databaseQuery = dbContext.WikiDatabases.AsNoTracking();
        foreach (var term in terms)
        {
            var loweredTerm = term.ToLower();
            pageQuery = pageQuery.Where(page =>
                page.Title.ToLower().Contains(loweredTerm)
                || page.Aliases.ToLower().Contains(loweredTerm)
                || page.BlocksJson.ToLower().Contains(loweredTerm));
            databaseQuery = databaseQuery.Where(database =>
                database.Title.ToLower().Contains(loweredTerm)
                || database.Properties.Any(property => property.Name.ToLower().Contains(loweredTerm))
                || database.Rows.Any(row =>
                    row.PropertyValuesJson.ToLower().Contains(loweredTerm)
                    || row.BlocksJson.ToLower().Contains(loweredTerm)));
        }

        var pages = await pageQuery.OrderBy(scanRow => scanRow.Id).Take(MaxSearchCandidatesPerType).ToListAsync(cancellationToken);
        var databases = await databaseQuery
            .Include(database => database.Properties)
            .Include(database => database.Rows)
            .OrderBy(scanRow => scanRow.Id).Take(MaxSearchCandidatesPerType)
            .ToListAsync(cancellationToken);
        var accessibleTargets = await GetAccessibleTargetsAsync(
            pages.Select(page => new SentinelAccessTarget(page.Id, IsDatabase: false))
                .Concat(databases.Select(database => new SentinelAccessTarget(database.Id, IsDatabase: true))),
            username,
            SentinelAccessLevels.View,
            cancellationToken);
        pages = pages
            .Where(page => accessibleTargets.Contains(new SentinelAccessTarget(page.Id, IsDatabase: false)))
            .ToList();
        databases = databases
            .Where(database => accessibleTargets.Contains(new SentinelAccessTarget(database.Id, IsDatabase: true)))
            .ToList();

        var results = new List<SentinelSearchResult>();
        foreach (var page in pages)
        {
            var blocks = WikiBlockJson.ParseBlocks(page.BlocksJson);
            var content = string.Join('\n', blocks.Select(SearchableBlockText));
            // An alias counts like the title: the best of the two is the page's score.
            var score = WikiPageAliases.Parse(page.Aliases)
                .Select(alias => Score(alias, content, normalized, terms))
                .Append(Score(page.Title, content, normalized, terms))
                .Max();
            if (score > 0)
            {
                results.Add(new SentinelSearchResult(
                    page.Id,
                    false,
                    page.Title,
                    BuildPreview(content, terms, "Page title match"),
                    terms.All(term => page.Title.Contains(term, StringComparison.OrdinalIgnoreCase)) ? "Page" : "Page content",
                    score,
                    terms,
                    page.CreatedBy,
                    page.CreatedAt));
            }
        }

        foreach (var database in databases)
        {
            // F-297: restricted properties never feed this person's search results.
            WikiDatabaseColumnAccess.Redact(database, username, database.CreatedBy);
            var contentParts = new List<string>();
            contentParts.AddRange(database.Properties.OrderBy(property => property.SortOrder).Select(property => property.Name));
            foreach (var row in database.Rows.OrderBy(row => row.SortOrder))
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                contentParts.Add(string.Join(" · ", database.Properties
                    .OrderBy(property => property.SortOrder)
                    .Select(property => WikiPropertyValues.GetDisplayText(property, values, row.CreatedAt))
                    .Where(value => !string.IsNullOrWhiteSpace(value))));
                contentParts.AddRange(WikiBlockJson.ParseBlocks(row.BlocksJson).Select(SearchableBlockText));
            }

            var content = string.Join('\n', contentParts);
            var score = Score(database.Title, content, normalized, terms);
            if (score > 0)
            {
                results.Add(new SentinelSearchResult(
                    database.Id,
                    true,
                    database.Title,
                    BuildPreview(content, terms, "Database title match"),
                    terms.All(term => database.Title.Contains(term, StringComparison.OrdinalIgnoreCase)) ? "Database" : "Database content",
                    score,
                    terms,
                    database.CreatedBy,
                    database.CreatedAt));
            }
        }

        // Discussion comments and SentinelGPT run history have no standalone identity in the
        // workspace tree, so both resolve Id/IsDatabase to their parent WikiPage for navigation
        // and access checks - the same pattern the semantic branch below uses to fold a
        // database-row hit back onto its parent database.
        var commentQuery = dbContext.SentinelDiscussionComments.AsNoTracking();
        foreach (var term in terms)
        {
            var loweredTerm = term.ToLower();
            commentQuery = commentQuery.Where(comment => comment.Body.ToLower().Contains(loweredTerm));
        }
        var comments = await commentQuery.OrderBy(scanRow => scanRow.Id).Take(MaxSearchCandidatesPerType).ToListAsync(cancellationToken);
        if (comments.Count > 0)
        {
            var discussionIds = comments.Select(comment => comment.SentinelDiscussionId).Distinct().ToList();
            var discussionPageIds = await dbContext.SentinelDiscussions.AsNoTracking()
                .Where(discussion => discussionIds.Contains(discussion.Id))
                .Select(discussion => new { discussion.Id, discussion.WikiPageId })
                .ToDictionaryAsync(discussion => discussion.Id, discussion => discussion.WikiPageId, cancellationToken);
            var commentPageIds = discussionPageIds.Values.Distinct().ToList();
            var commentAccessible = await GetAccessibleTargetsAsync(
                commentPageIds.Select(pageId => new SentinelAccessTarget(pageId, IsDatabase: false)),
                username, SentinelAccessLevels.View, cancellationToken);
            var commentPageTitles = await dbContext.WikiPages.AsNoTracking()
                .Where(page => commentPageIds.Contains(page.Id))
                .Select(page => new { page.Id, page.Title })
                .ToDictionaryAsync(page => page.Id, page => page.Title, cancellationToken);

            foreach (var comment in comments)
            {
                if (!discussionPageIds.TryGetValue(comment.SentinelDiscussionId, out var pageId)) continue;
                if (!commentAccessible.Contains(new SentinelAccessTarget(pageId, IsDatabase: false))) continue;
                if (!commentPageTitles.TryGetValue(pageId, out var pageTitle)) continue;

                var score = Score(pageTitle, comment.Body, normalized, terms);
                if (score <= 0) continue;

                results.Add(new SentinelSearchResult(
                    pageId,
                    false,
                    pageTitle,
                    BuildPreview(comment.Body, terms, "Comment match"),
                    "Comment",
                    score,
                    terms,
                    comment.CreatedBy,
                    comment.CreatedAt));
            }
        }

        // Runs with no WikiPageId have no page to check access against, so they're excluded
        // rather than treated as workspace-global.
        var aiRunQuery = dbContext.SentinelAiRuns.AsNoTracking().Where(run => run.WikiPageId != null);
        foreach (var term in terms)
        {
            var loweredTerm = term.ToLower();
            aiRunQuery = aiRunQuery.Where(run =>
                run.Instruction.ToLower().Contains(loweredTerm) || run.Output.ToLower().Contains(loweredTerm));
        }
        var aiRuns = await aiRunQuery.OrderBy(scanRow => scanRow.Id).Take(MaxSearchCandidatesPerType).ToListAsync(cancellationToken);
        if (aiRuns.Count > 0)
        {
            var aiRunPageIds = aiRuns.Select(run => run.WikiPageId!.Value).Distinct().ToList();
            var aiRunAccessible = await GetAccessibleTargetsAsync(
                aiRunPageIds.Select(pageId => new SentinelAccessTarget(pageId, IsDatabase: false)),
                username, SentinelAccessLevels.View, cancellationToken);
            var aiRunPageTitles = await dbContext.WikiPages.AsNoTracking()
                .Where(page => aiRunPageIds.Contains(page.Id))
                .Select(page => new { page.Id, page.Title })
                .ToDictionaryAsync(page => page.Id, page => page.Title, cancellationToken);

            foreach (var run in aiRuns)
            {
                var pageId = run.WikiPageId!.Value;
                if (!aiRunAccessible.Contains(new SentinelAccessTarget(pageId, IsDatabase: false))) continue;
                if (!aiRunPageTitles.TryGetValue(pageId, out var pageTitle)) continue;

                var content = $"{run.Instruction}\n{run.Output}";
                var score = Score(pageTitle, content, normalized, terms);
                if (score <= 0) continue;

                results.Add(new SentinelSearchResult(
                    pageId,
                    false,
                    pageTitle,
                    BuildPreview(content, terms, "AI run match"),
                    "AI run",
                    score,
                    terms,
                    run.CreatedBy,
                    run.CreatedAt));
            }
        }

        if (hybridSearchService is not null)
        {
            var semanticHits = await hybridSearchService.SearchAsync(
                normalized,
                [SemanticSourceTypes.WikiPage, SemanticSourceTypes.WikiDatabaseRow],
                Math.Max(maxResults * 2, 10),
                cancellationToken);
            var semanticTargets = semanticHits.Select(hit => hit.SourceType == SemanticSourceTypes.WikiDatabaseRow
                ? new SentinelAccessTarget(hit.ParentId ?? Guid.Empty, IsDatabase: true)
                : new SentinelAccessTarget(hit.SourceId, IsDatabase: false))
                .Where(target => target.TargetId != Guid.Empty)
                .Distinct()
                .ToList();
            var semanticAccessible = await GetAccessibleTargetsAsync(
                semanticTargets, username, SentinelAccessLevels.View, cancellationToken);
            var semanticPageIds = semanticAccessible.Where(target => !target.IsDatabase).Select(target => target.TargetId).ToList();
            var semanticDatabaseIds = semanticAccessible.Where(target => target.IsDatabase).Select(target => target.TargetId).ToList();
            var pageMetadata = await dbContext.WikiPages.AsNoTracking()
                .Where(item => semanticPageIds.Contains(item.Id) && item.TrashedAt == null && item.NotionArchivedAt == null)
                .Select(item => new { item.Id, item.CreatedBy, item.CreatedAt })
                .ToDictionaryAsync(item => item.Id, cancellationToken);
            var databaseMetadata = await dbContext.WikiDatabases.AsNoTracking()
                .Where(item => semanticDatabaseIds.Contains(item.Id) && item.TrashedAt == null && item.NotionArchivedAt == null)
                .Select(item => new { item.Id, item.Title, item.CreatedBy, item.CreatedAt })
                .ToDictionaryAsync(item => item.Id, cancellationToken);

            foreach (var hit in semanticHits)
            {
                var isDatabase = hit.SourceType == SemanticSourceTypes.WikiDatabaseRow;
                var targetId = isDatabase ? hit.ParentId ?? Guid.Empty : hit.SourceId;
                var target = new SentinelAccessTarget(targetId, isDatabase);
                if (targetId == Guid.Empty || !semanticAccessible.Contains(target)) continue;

                string createdBy;
                DateTimeOffset createdAt;
                string title;
                if (isDatabase)
                {
                    if (!databaseMetadata.TryGetValue(targetId, out var metadata)) continue;
                    (createdBy, createdAt, title) = (metadata.CreatedBy, metadata.CreatedAt, hit.Title);
                }
                else
                {
                    if (!pageMetadata.TryGetValue(targetId, out var metadata)) continue;
                    (createdBy, createdAt, title) = (metadata.CreatedBy, metadata.CreatedAt, hit.Title);
                }

                var semanticScore = Math.Max(1, (int)Math.Round(hit.Score * 200));
                var existingIndex = results.FindIndex(item => item.Id == targetId && item.IsDatabase == isDatabase);
                var semanticResult = new SentinelSearchResult(
                    targetId,
                    isDatabase,
                    title,
                    hit.Preview,
                    isDatabase ? "Semantic database row" : "Semantic page",
                    semanticScore,
                    terms,
                    createdBy,
                    createdAt,
                    isDatabase ? hit.SourceId : null);
                if (existingIndex >= 0)
                {
                    var existing = results[existingIndex];
                    results[existingIndex] = existing with
                    {
                        Score = existing.Score + Math.Max(20, semanticScore / 3),
                        MatchKind = $"{existing.MatchKind} + semantic"
                    };
                }
                else
                {
                    results.Add(semanticResult);
                }
            }
        }

        // Currently-verified pages win near-ties (SentinelPageVerificationRules.SearchBoost),
        // while expired verifications are deprioritized (F-633).
        var pageResultIds = results.Where(result => !result.IsDatabase).Select(result => result.Id).Distinct().ToList();
        if (pageResultIds.Count > 0)
        {
            var nowUnix = timeProvider.GetUtcNow().ToUnixTimeSeconds();
            var verificationStates = (await dbContext.WikiPages.AsNoTracking()
                    .Where(page => pageResultIds.Contains(page.Id) && page.VerifiedUntilUnix != null)
                    .Select(page => new { page.Id, page.VerifiedUntilUnix })
                    .ToListAsync(cancellationToken))
                .ToDictionary(page => page.Id, page => page.VerifiedUntilUnix!.Value);
            for (var index = 0; index < results.Count; index++)
            {
                var result = results[index];
                if (result.IsDatabase || !verificationStates.TryGetValue(result.Id, out var verifiedUntil)) continue;
                if (verifiedUntil > nowUnix)
                {
                    results[index] = result with
                    {
                        Score = result.Score + SentinelPageVerificationRules.SearchBoost,
                        MatchKind = $"{result.MatchKind} · verified"
                    };
                }
                else
                {
                    results[index] = result with
                    {
                        Score = Math.Max(1, result.Score - SentinelPageVerificationRules.ExpiredSearchPenalty),
                        MatchKind = $"{result.MatchKind} · expired"
                    };
                }
            }
        }

        return results
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.Title, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    public async Task<IReadOnlyList<SentinelBacklink>> GetBacklinksAsync(
        Guid targetPageId,
        string username,
        CancellationToken cancellationToken = default)
    {
        if (!await CanAccessTargetAsync(targetPageId, false, username, cancellationToken))
        {
            return [];
        }
        var target = await dbContext.WikiPages.AsNoTracking()
            .FirstOrDefaultAsync(page => page.Id == targetPageId, cancellationToken);
        if (target is null)
        {
            return [];
        }

        var expectedLink = $"wikilink:{targetPageId}";
        // Legacy Markdown blocks link by name: the title or any of the page's aliases.
        var legacyLinks = WikiPageAliases.Parse(target.Aliases).Prepend(target.Title).Select(name => $"[[{name}]]").ToList();
        var backlinks = new List<SentinelBacklink>();
        // Only pages whose content could hold a link to this one (10-12-26): its id, or a legacy
        // [[name]] link. LIKE is case-insensitive for ASCII, like the match below.
        var idPattern = $"%{targetPageId}%";
        var pages = await dbContext.WikiPages.AsNoTracking()
            .Where(page => EF.Functions.Like(page.BlocksJson, idPattern) || EF.Functions.Like(page.BlocksJson, "%[[%"))
            .OrderBy(scanRow => scanRow.Id).Take(MaxScanPages).ToListAsync(cancellationToken);
        var accessibleTargets = await GetAccessibleTargetsAsync(
            pages.Select(page => new SentinelAccessTarget(page.Id, IsDatabase: false)),
            username,
            SentinelAccessLevels.View,
            cancellationToken);
        pages = pages.Where(page => accessibleTargets.Contains(
            new SentinelAccessTarget(page.Id, IsDatabase: false))).ToList();

        foreach (var source in pages.Where(page => page.Id != targetPageId))
        {
            foreach (var block in WikiBlockJson.ParseBlocks(source.BlocksJson))
            {
                var hasStructuredLink = block.RichText.Any(span =>
                    string.Equals(span.Link, expectedLink, StringComparison.OrdinalIgnoreCase));
                var hasLegacyLink = block.Type == WikiBlockTypes.Markdown
                    && legacyLinks.Any(link => block.Props.GetValueOrDefault("content", string.Empty)
                        .Contains(link, StringComparison.OrdinalIgnoreCase));

                if (!hasStructuredLink && !hasLegacyLink)
                {
                    continue;
                }

                backlinks.Add(new SentinelBacklink(
                    source.Id,
                    source.Title,
                    WikiBlockHtmlRenderer.PlainTextPreview(block, 140)));
                break;
            }
        }

        return backlinks.OrderBy(link => link.SourcePageTitle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<SentinelPageGraph> GetPageGraphAsync(
        Guid pageId,
        string username,
        CancellationToken cancellationToken = default)
    {
        if (!await CanAccessTargetAsync(pageId, false, username, cancellationToken))
        {
            return new SentinelPageGraph([], []);
        }
        var center = await dbContext.WikiPages.AsNoTracking()
            .FirstOrDefaultAsync(page => page.Id == pageId, cancellationToken);
        if (center is null)
        {
            return new SentinelPageGraph([], []);
        }

        // Inbound edges reuse the existing, already access-checked, already-defined notion of
        // "a link between two pages" rather than re-scanning the wiki with a second definition.
        var backlinks = await GetBacklinksAsync(pageId, username, cancellationToken);

        // Outbound edges only need this one page's own content - unlike a backlink scan, this
        // is a single-row read regardless of wiki size, which is what keeps this whole feature
        // independent of MaxScanPages's cost concern.
        var forwardTargetIds = WikiBlockJson.ParseBlocks(center.BlocksJson)
            .SelectMany(block => block.RichText)
            .Select(span => span.Link)
            .Where(link => link is not null && link.StartsWith("wikilink:", StringComparison.OrdinalIgnoreCase))
            .Select(link => link!["wikilink:".Length..])
            .Select(idText => Guid.TryParse(idText, out var id) ? id : (Guid?)null)
            .Where(id => id is not null && id != pageId)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        var neighborIds = backlinks.Select(link => link.SourcePageId)
            .Concat(forwardTargetIds)
            .Distinct()
            .Where(id => id != pageId)
            .ToList();

        // A forward link can point to a page this viewer cannot see (it was written by someone
        // with broader access) - the same access boundary GetBacklinksAsync already enforces
        // for inbound links must hold for outbound ones too, or the graph would leak the
        // existence and title of a page the viewer has no permission on.
        IReadOnlySet<SentinelAccessTarget> accessibleNeighbors = neighborIds.Count == 0
            ? new HashSet<SentinelAccessTarget>()
            : await GetAccessibleTargetsAsync(
                neighborIds.Select(id => new SentinelAccessTarget(id, IsDatabase: false)),
                username,
                SentinelAccessLevels.View,
                cancellationToken);
        var accessibleNeighborIds = accessibleNeighbors.Select(target => target.TargetId).ToHashSet();

        var neighborPages = accessibleNeighborIds.Count == 0
            ? new List<WikiPage>()
            : await dbContext.WikiPages.AsNoTracking()
                .Where(page => accessibleNeighborIds.Contains(page.Id))
                .ToListAsync(cancellationToken);

        var nodes = new List<SentinelPageGraphNode> { new(center.Id, center.Title, center.Icon, IsCenter: true) };
        nodes.AddRange(neighborPages.Select(page => new SentinelPageGraphNode(page.Id, page.Title, page.Icon, IsCenter: false)));

        var edges = new List<SentinelPageGraphEdge>();
        edges.AddRange(backlinks
            .Where(link => accessibleNeighborIds.Contains(link.SourcePageId))
            .Select(link => new SentinelPageGraphEdge(link.SourcePageId, pageId)));
        edges.AddRange(forwardTargetIds
            .Where(accessibleNeighborIds.Contains)
            .Select(targetId => new SentinelPageGraphEdge(pageId, targetId)));

        return new SentinelPageGraph(nodes, edges);
    }

    public async Task<IReadOnlyList<SentinelBacklink>> GetRowMentionsAsync(
        Guid wikiDatabaseId,
        Guid rowId,
        string username,
        CancellationToken cancellationToken = default)
    {
        if (!await CanAccessTargetAsync(wikiDatabaseId, true, username, cancellationToken))
        {
            return [];
        }
        // Same scan scope as GetBacklinksAsync (WikiPages only, not other rows' bodies) -
        // a page-mentions-page or page-mentions-row link is found; a row-mentions-row link
        // written inside another row's page body is not, matching that existing limitation
        // rather than quietly having two different backlink scan depths in the same app.
        var expectedLink = $"rowmention:{wikiDatabaseId}:{rowId}";
        var linkPattern = $"%{expectedLink}%";
        var pages = await dbContext.WikiPages.AsNoTracking()
            .Where(page => EF.Functions.Like(page.BlocksJson, linkPattern))
            .OrderBy(scanRow => scanRow.Id).Take(MaxScanPages).ToListAsync(cancellationToken);
        var accessibleTargets = await GetAccessibleTargetsAsync(
            pages.Select(page => new SentinelAccessTarget(page.Id, IsDatabase: false)),
            username,
            SentinelAccessLevels.View,
            cancellationToken);
        pages = pages.Where(page => accessibleTargets.Contains(
            new SentinelAccessTarget(page.Id, IsDatabase: false))).ToList();
        var mentions = new List<SentinelBacklink>();

        foreach (var page in pages)
        {
            var matchingBlock = WikiBlockJson.ParseBlocks(page.BlocksJson).FirstOrDefault(block =>
                block.RichText.Any(span => string.Equals(span.Link, expectedLink, StringComparison.OrdinalIgnoreCase)));
            if (matchingBlock is null) continue;
            mentions.Add(new SentinelBacklink(page.Id, page.Title, WikiBlockHtmlRenderer.PlainTextPreview(matchingBlock, 140)));
        }

        return mentions.OrderBy(mention => mention.SourcePageTitle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<SentinelSavedSearchView>> ListSavedSearchesAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = NormalizeUsername(username);
        var entries = await dbContext.SentinelSavedSearches.AsNoTracking()
            .Where(item => item.Username == normalizedUser)
            .ToListAsync(cancellationToken);
        return entries
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => new SentinelSavedSearchView(item.Id, item.Query, item.CreatedAt))
            .ToList();
    }

    public async Task<SentinelSavedSearchView> SaveSearchAsync(
        string username,
        string query,
        CancellationToken cancellationToken = default)
    {
        var trimmedQuery = query?.Trim() ?? string.Empty;
        if (trimmedQuery.Length == 0)
        {
            throw new ArgumentException("A saved search needs a non-empty query.", nameof(query));
        }

        var normalizedUser = NormalizeUsername(username);
        var existing = await dbContext.SentinelSavedSearches.FirstOrDefaultAsync(item =>
            item.Username == normalizedUser && item.Query == trimmedQuery, cancellationToken);
        if (existing is not null)
        {
            return new SentinelSavedSearchView(existing.Id, existing.Query, existing.CreatedAt);
        }

        var now = timeProvider.GetUtcNow();
        var saved = new SentinelSavedSearch
        {
            Username = normalizedUser,
            Query = trimmedQuery,
            CreatedAt = now,
            CreatedBy = normalizedUser
        };
        await dbContext.SentinelSavedSearches.AddAsync(saved, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new SentinelSavedSearchView(saved.Id, saved.Query, saved.CreatedAt);
    }

    public async Task DeleteSavedSearchAsync(
        string username,
        Guid savedSearchId,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = NormalizeUsername(username);
        var saved = await dbContext.SentinelSavedSearches.FirstOrDefaultAsync(item =>
            item.Id == savedSearchId && item.Username == normalizedUser, cancellationToken);
        if (saved is null) return;
        dbContext.SentinelSavedSearches.Remove(saved);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<SentinelNavigationState> GetNavigationAsync(
        string username,
        int maxRecents = 8,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = NormalizeUsername(username);
        var entries = await dbContext.SentinelNavigationEntries
            .Where(entry => entry.Username == normalizedUser)
            .ToListAsync(cancellationToken);
        entries = entries.OrderByDescending(entry => entry.LastOpenedAt).ToList();
        var accessibleTargets = await GetAccessibleTargetsAsync(
            entries.Select(entry => new SentinelAccessTarget(entry.TargetId, entry.IsDatabase)),
            username,
            SentinelAccessLevels.View,
            cancellationToken);
        entries = entries.Where(entry => accessibleTargets.Contains(
            new SentinelAccessTarget(entry.TargetId, entry.IsDatabase))).ToList();
        var pages = await dbContext.WikiPages.AsNoTracking()
            .Where(page => entries.Select(entry => entry.TargetId).Contains(page.Id))
            .ToDictionaryAsync(page => page.Id, cancellationToken);
        var databases = await dbContext.WikiDatabases.AsNoTracking()
            .Where(database => entries.Select(entry => entry.TargetId).Contains(database.Id))
            .ToDictionaryAsync(database => database.Id, cancellationToken);

        var items = new List<SentinelNavigationItem>();
        var staleEntries = new List<SentinelNavigationEntry>();
        foreach (var entry in entries)
        {
            if (entry.IsDatabase && databases.TryGetValue(entry.TargetId, out var database))
            {
                items.Add(new SentinelNavigationItem(entry.TargetId, true, database.Title, database.Icon,
                    entry.IsFavorite, entry.LastOpenedAt));
            }
            else if (!entry.IsDatabase && pages.TryGetValue(entry.TargetId, out var page))
            {
                items.Add(new SentinelNavigationItem(entry.TargetId, false, page.Title, page.Icon,
                    entry.IsFavorite, entry.LastOpenedAt));
            }
            else
            {
                staleEntries.Add(entry);
            }
        }

        if (staleEntries.Count > 0)
        {
            dbContext.SentinelNavigationEntries.RemoveRange(staleEntries);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return new SentinelNavigationState(
            items.Where(item => item.IsFavorite).OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            items.OrderByDescending(item => item.LastOpenedAt).Take(Math.Max(0, maxRecents)).ToList());
    }

    public async Task RecordOpenedAsync(
        string username,
        Guid targetId,
        bool isDatabase,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = NormalizeUsername(username);
        if (!await CanAccessTargetAsync(targetId, isDatabase, username, cancellationToken))
        {
            throw new UnauthorizedAccessException("You don't have access to this Sentinel item.");
        }
        var entry = await FindNavigationEntryAsync(normalizedUser, targetId, isDatabase, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (entry is null)
        {
            await dbContext.SentinelNavigationEntries.AddAsync(new SentinelNavigationEntry
            {
                Username = normalizedUser,
                TargetId = targetId,
                IsDatabase = isDatabase,
                LastOpenedAt = now,
                CreatedAt = now,
                CreatedBy = normalizedUser
            }, cancellationToken);
        }
        else
        {
            entry.LastOpenedAt = now;
            entry.UpdatedAt = now;
            entry.UpdatedBy = normalizedUser;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> ToggleFavoriteAsync(
        string username,
        Guid targetId,
        bool isDatabase,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = NormalizeUsername(username);
        if (!await CanAccessTargetAsync(targetId, isDatabase, username, cancellationToken))
        {
            throw new UnauthorizedAccessException("You don't have access to this Sentinel item.");
        }
        var entry = await FindNavigationEntryAsync(normalizedUser, targetId, isDatabase, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (entry is null)
        {
            entry = new SentinelNavigationEntry
            {
                Username = normalizedUser,
                TargetId = targetId,
                IsDatabase = isDatabase,
                IsFavorite = true,
                LastOpenedAt = now,
                CreatedAt = now,
                CreatedBy = normalizedUser
            };
            await dbContext.SentinelNavigationEntries.AddAsync(entry, cancellationToken);
        }
        else
        {
            entry.IsFavorite = !entry.IsFavorite;
            entry.UpdatedAt = now;
            entry.UpdatedBy = normalizedUser;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return entry.IsFavorite;
    }

    public async Task<IReadOnlyList<string>> ListActiveUsernamesAsync(CancellationToken cancellationToken = default)
    {
        var usernames = await dbContext.AppUsers.AsNoTracking()
            .Where(user => user.IsActive)
            .Select(user => user.Username)
            .ToListAsync(cancellationToken);
        return usernames.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<SentinelMentionSuggestion>> SearchMentionSuggestionsAsync(
        string query,
        string username,
        int maxResults = 8,
        CancellationToken cancellationToken = default)
    {
        if (maxResults <= 0) return [];
        var normalized = query.Trim().TrimStart('@');
        var users = await dbContext.AppUsers.AsNoTracking()
            .Where(user => user.IsActive)
            .Select(user => user.Username)
            .ToListAsync(cancellationToken);
        var suggestions = users
            .Where(username => username.Contains(normalized, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(username => username.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
            .ThenBy(username => username, StringComparer.OrdinalIgnoreCase)
            .Select(username => new SentinelMentionSuggestion("user", username, $"@{username}", "Person"))
            .ToList();

        // Dates: the common words while typing, plus whatever the phrase itself means
        // ("next friday 3pm", "in 3 days", "oct 16"). The chip's text is the absolute date
        // (SentinelDateExpressions), so it never goes stale; the editor shows how far away it is.
        var now = timeProvider.GetUtcNow();
        var zone = timeProvider.LocalTimeZone;
        foreach (var token in new[] { "today", "tomorrow", "yesterday", "next week" })
        {
            if (token.StartsWith(normalized, StringComparison.OrdinalIgnoreCase)
                && SentinelDateExpressions.TryParse(token, now, zone, out var common, out _))
            {
                suggestions.Add(new SentinelMentionSuggestion("date", common!.MentionValue, common.Label, char.ToUpperInvariant(token[0]) + token[1..]));
            }
        }
        if (SentinelDateExpressions.TryParse(normalized, now, zone, out var phrase, out _)
            && suggestions.All(item => item.Kind != "date" || item.Value != phrase!.MentionValue))
        {
            suggestions.Add(new SentinelMentionSuggestion("date", phrase!.MentionValue, phrase.Label,
                phrase.Time is null ? "Date" : "Date and time"));
        }

        // A phrase with spaces is only ever a date; people and rows are matched on single words.
        if (normalized.Length > 0 && !normalized.Contains(' '))
        {
            var databases = await dbContext.WikiDatabases.AsNoTracking()
                .Include(database => database.Properties)
                .Include(database => database.Rows)
                .AsSplitQuery() // every database's properties x rows would multiply in one query
                .ToListAsync(cancellationToken);
            var accessibleTargets = await GetAccessibleTargetsAsync(
                databases.Select(database => new SentinelAccessTarget(database.Id, IsDatabase: true)),
                username,
                SentinelAccessLevels.View,
                cancellationToken);
            databases = databases.Where(database => accessibleTargets.Contains(
                new SentinelAccessTarget(database.Id, IsDatabase: true))).ToList();
            foreach (var database in databases)
            {
                var titleProperty = database.Properties.FirstOrDefault(property => property.Type == WikiDatabasePropertyTypes.Title);
                if (titleProperty is null) continue;

                foreach (var row in database.Rows)
                {
                    var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                    var title = WikiPropertyValues.GetText(values, titleProperty.Id);
                    if (string.IsNullOrWhiteSpace(title) || !title.Contains(normalized, StringComparison.OrdinalIgnoreCase)) continue;
                    // insertMention (wiki-block-editor.js) builds the anchor href as
                    // `${kind}mention:${value}`, so "row" + ":" + this Value literally
                    // produces "rowmention:{databaseId}:{rowId}" with no JS changes needed.
                    suggestions.Add(new SentinelMentionSuggestion("row", $"{database.Id}:{row.Id}", title, $"Row in {database.Title}"));
                }
            }
        }

        return suggestions.Take(maxResults).ToList();
    }

    public async Task<IReadOnlyList<SentinelMention>> GetMentionsAsync(
        string username,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        var expectedLink = $"usermention:{NormalizeUsername(username)}";
        // Only pages with a mention of anyone (10-12-26). Not the username itself: stored JSON
        // may escape some of its characters (a "+" is \u002B).
        var pages = await dbContext.WikiPages.AsNoTracking()
            .Where(page => EF.Functions.Like(page.BlocksJson, "%usermention:%"))
            .OrderBy(scanRow => scanRow.Id).Take(MaxScanPages)
            .ToListAsync(cancellationToken);
        var accessibleTargets = await GetAccessibleTargetsAsync(
            pages.Select(page => new SentinelAccessTarget(page.Id, IsDatabase: false)),
            username,
            SentinelAccessLevels.View,
            cancellationToken);
        pages = pages.Where(page => accessibleTargets.Contains(
            new SentinelAccessTarget(page.Id, IsDatabase: false))).ToList();
        pages = pages.OrderByDescending(page => page.UpdatedAt ?? page.CreatedAt).ToList();
        var mentions = new List<SentinelMention>();
        foreach (var page in pages)
        {
            var matchingBlock = WikiBlockJson.ParseBlocks(page.BlocksJson).FirstOrDefault(block =>
                block.RichText.Any(span => string.Equals(span.Link, expectedLink, StringComparison.OrdinalIgnoreCase)));
            if (matchingBlock is null) continue;
            mentions.Add(new SentinelMention(page.Id, page.Title,
                WikiBlockHtmlRenderer.PlainTextPreview(matchingBlock, 140), page.UpdatedAt ?? page.CreatedAt));
            if (mentions.Count >= maxResults) break;
        }

        return mentions;
    }

    public async Task<IReadOnlyList<SentinelMyWorkItem>> GetMyWorkAsync(
        string username, CancellationToken cancellationToken = default)
    {
        var items = new List<SentinelMyWorkItem>();
        var normalizedUsername = NormalizeUsername(username);

        // Open to-dos that mention this user - same bounded, access-filtered page scan as GetMentionsAsync.
        // Only pages with a to-do block (10-12-26); the rest can't hold one.
        var toDoPattern = $"%{WikiBlockTypes.ToDo}%";
        var pages = await dbContext.WikiPages.AsNoTracking()
            .Where(page => page.TrashedAt == null && EF.Functions.Like(page.BlocksJson, toDoPattern))
            .OrderBy(scanRow => scanRow.Id).Take(MaxScanPages)
            .ToListAsync(cancellationToken);
        var accessiblePages = await GetAccessibleTargetsAsync(
            pages.Select(page => new SentinelAccessTarget(page.Id, IsDatabase: false)),
            username, SentinelAccessLevels.View, cancellationToken);
        pages = pages.Where(page => accessiblePages.Contains(
            new SentinelAccessTarget(page.Id, IsDatabase: false))).ToList();
        foreach (var page in pages)
        {
            foreach (var block in WikiBlockJson.ParseBlocks(page.BlocksJson))
            {
                if (block.Type != WikiBlockTypes.ToDo) continue;
                if (block.Props.GetValueOrDefault("checked") == "true") continue;
                if (!ToDoMentionsUser(block, normalizedUsername)) continue;
                items.Add(new SentinelMyWorkItem(page.Id, false, page.Title, block.PlainText, SentinelMyWorkItem.OpenTask,
                    SourceBlockId: block.Id));
            }
        }

        // Rows with a Person property naming this user - Person values are stored the same way
        // as MultiSelect (usernames from the picker, or older free text), matched the same way
        // the editor's picker does (WikiPersonValues).
        // Only databases with a Person property, and only the row fields the match reads - not
        // every row's page body (10-12-26: that loaded all ~5,000 rows on every Sentinel load).
        var databases = await dbContext.WikiDatabases.AsNoTracking()
            .Where(database => database.TrashedAt == null
                && database.Properties.Any(property => property.Type == WikiDatabasePropertyTypes.Person))
            .Include(database => database.Properties)
            .OrderBy(scanRow => scanRow.Id).Take(MaxScanPages)
            .ToListAsync(cancellationToken);
        var accessibleDatabases = await GetAccessibleTargetsAsync(
            databases.Select(database => new SentinelAccessTarget(database.Id, IsDatabase: true)),
            username, SentinelAccessLevels.View, cancellationToken);
        databases = databases.Where(database => accessibleDatabases.Contains(
            new SentinelAccessTarget(database.Id, IsDatabase: true))).ToList();
        var databaseIds = databases.Select(database => database.Id).ToList();
        var rowsByDatabase = (await dbContext.WikiDatabaseRows.AsNoTracking()
                .Where(row => databaseIds.Contains(row.WikiDatabaseId) && row.TrashedAt == null)
                .OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.WikiDatabaseId, row.PropertyValuesJson })
                .ToListAsync(cancellationToken))
            .ToLookup(row => row.WikiDatabaseId);

        foreach (var database in databases)
        {
            var personProperties = database.Properties
                .Where(property => property.Type == WikiDatabasePropertyTypes.Person)
                .ToList();
            if (personProperties.Count == 0) continue;

            var titleProperty = database.Properties.FirstOrDefault(property => property.Type == WikiDatabasePropertyTypes.Title);
            foreach (var row in rowsByDatabase[database.Id])
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                var isAssignedToMe = personProperties.Any(property =>
                    WikiPersonValues.IsAssigned(WikiPropertyValues.GetMultiSelect(values, property.Id), normalizedUsername));
                if (!isAssignedToMe) continue;

                var title = titleProperty is null ? "Untitled" : WikiPropertyValues.GetText(values, titleProperty.Id) ?? "Untitled";
                items.Add(new SentinelMyWorkItem(database.Id, true, title, database.Title, SentinelMyWorkItem.AssignedRow, row.Id));
            }
        }

        return items;
    }

    private static string SearchableBlockText(WikiBlock block)
    {
        var propsText = string.Join(' ', block.Props.Values);
        return string.IsNullOrWhiteSpace(propsText) ? block.PlainText : $"{block.PlainText} {propsText}";
    }

    private static int Score(string title, string content, string query, IReadOnlyList<string> terms)
    {
        var searchable = $"{title}\n{content}";
        if (!terms.All(term => searchable.Contains(term, StringComparison.OrdinalIgnoreCase))) return 0;

        var score = 0;
        if (string.Equals(title, query, StringComparison.OrdinalIgnoreCase)) score += 240;
        else if (title.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 120;
        if (content.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 60;

        foreach (var term in terms)
        {
            if (string.Equals(title, term, StringComparison.OrdinalIgnoreCase)) score += 60;
            else if (title.StartsWith(term, StringComparison.OrdinalIgnoreCase)) score += 40;
            else if (title.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 25;
            score += Math.Min(Occurrences(content, term), 5) * 8;
        }
        return score;
    }

    private static string BuildPreview(string content, IReadOnlyList<string> terms, string titleFallback)
    {
        if (string.IsNullOrWhiteSpace(content)) return titleFallback;

        var singleLine = string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        // Regression guard for a real bug: FirstOrDefault() on an empty sequence of
        // (string Term, int Index) value tuples returns (null, 0) - not a negative sentinel -
        // so the old "if (index < 0)" guard below never caught a title-only match (content has
        // no term at all) and fell through to firstMatch.Term.Length, a NullReferenceException.
        // Passing an explicit default with Index -1 makes the "no match" case detectable.
        var firstMatch = terms
            .Select(term => (Term: term, Index: singleLine.IndexOf(term, StringComparison.OrdinalIgnoreCase)))
            .Where(match => match.Index >= 0)
            .OrderBy(match => match.Index)
            .FirstOrDefault((Term: string.Empty, Index: -1));
        var index = firstMatch.Index;
        if (index < 0) return titleFallback;

        const int context = 55;
        var start = Math.Max(0, index - context);
        var length = Math.Min(singleLine.Length - start, firstMatch.Term.Length + context * 2);
        var preview = singleLine.Substring(start, length);
        return $"{(start > 0 ? "…" : string.Empty)}{preview}{(start + length < singleLine.Length ? "…" : string.Empty)}";
    }

    private async Task<IReadOnlySet<SentinelAccessTarget>> GetAccessibleTargetsAsync(
        IEnumerable<SentinelAccessTarget> targets,
        string username,
        string requiredAccessLevel,
        CancellationToken cancellationToken)
    {
        var distinctTargets = targets.Distinct().ToList();
        return accessService is null
            ? distinctTargets.ToHashSet()
            : await accessService.GetAccessibleTargetsAsync(
                distinctTargets, username, requiredAccessLevel, cancellationToken);
    }

    private async Task<bool> CanAccessTargetAsync(
        Guid targetId,
        bool isDatabase,
        string username,
        CancellationToken cancellationToken) => accessService is null
            || await accessService.CanAccessAsync(
                targetId, isDatabase, username, SentinelAccessLevels.View, cancellationToken);

    private Task<SentinelNavigationEntry?> FindNavigationEntryAsync(
        string username, Guid targetId, bool isDatabase, CancellationToken cancellationToken) =>
        dbContext.SentinelNavigationEntries.FirstOrDefaultAsync(entry =>
            entry.Username == username && entry.TargetId == targetId && entry.IsDatabase == isDatabase,
            cancellationToken);

    // A to-do is "my work" only when it names this user - meeting notes are full of other
    // people's action items. Matches a real @mention span, or plain text like "@Grant Watson"
    // (Notion imports and pasted notes) by allowing a space between the username's letters.
    private static bool ToDoMentionsUser(WikiBlock block, string normalizedUsername)
    {
        var expectedLink = $"usermention:{normalizedUsername}";
        if (block.RichText.Any(span => string.Equals(span.Link, expectedLink, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var pattern = "@" + string.Join(@"\s?", normalizedUsername.Select(c => Regex.Escape(c.ToString()))) + @"\b";
        return Regex.IsMatch(block.PlainText, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string NormalizeUsername(string username) =>
        string.IsNullOrWhiteSpace(username) ? "unknown" : username.Trim().ToLowerInvariant();

    private static List<string> Tokenize(string value) => Regex.Matches(value, @"[\p{L}\p{N}_-]+")
        .Select(match => match.Value.ToLowerInvariant())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static int Occurrences(string value, string term)
    {
        var count = 0;
        var offset = 0;
        while ((offset = value.IndexOf(term, offset, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            offset += term.Length;
        }
        return count;
    }
}
