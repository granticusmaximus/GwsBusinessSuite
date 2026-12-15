using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed partial class WorldNewsService
{
    // How long one search or read may take before the engine goes on without it (tests shorten it).
    internal TimeSpan ClaimStepLimit { get; set; } = TimeSpan.FromSeconds(45);
    private const int WebResultsPerQuery = 8;
    private const int PagesToRead = 6;
    public const string StoryCheckUser = "world-news";

    // Check a claim or research a topic (06-12-26, the evidence engine; see ClaimCheck). SentinelGPT splits
    // it into searches; World News' own reports, worldwide coverage, the web and official records are
    // searched together, the top reports and pages are read, and the report is written and saved for
    // the person. Runs as their own request (the Mac first). Throws when no AI answered the report.
    public Task<ClaimCheckResult> CheckClaimAsync(string claim, string username, CancellationToken ct = default) =>
        InvestigateAsync(claim, username, ClaimCheck.Modes.Claim, null, [], ct);

    // Budgeted callers already chose the claim. Skip the model search-planning pass, read at most
    // three pages, then use one verdict call against the retrieved evidence.
    public Task<ClaimCheckResult> CheckClaimLightAsync(string claim, string username, CancellationToken ct = default) =>
        InvestigateAsync(claim, username, ClaimCheck.Modes.Claim, null, [], ct, light: true);

    public Task<ClaimCheckResult> ResearchAsync(string topic, string username, CancellationToken ct = default) =>
        InvestigateAsync(topic, username, ClaimCheck.Modes.Research, null, [], ct);

    // A story's evidence check: its headline as the claim, its own reports as evidence too. Shared by
    // everyone who opens the story.
    public async Task<ClaimCheckResult?> CheckStoryAsync(string eventId, CancellationToken ct = default)
    {
        if (Store.Event(eventId) is not { } story) return null;
        var headline = story.Headline is { Length: > 0 } h && h != HeadlineTranslator.Pending ? h : story.Title;
        var reports = OverwatchBrief.Voices(Store.ArticlesForEvent(eventId), 10).Where(a => a.IsReadable).ToList();
        return await InvestigateAsync(headline, StoryCheckUser, ClaimCheck.Modes.Claim, eventId, reports, ct);
    }

    // Fact-check a text or a page (06-12-26): its checkable claims, each checked (a lighter check: no
    // search planning, fewer pages read), three at a time, then SentinelGPT's summary of how it holds up.
    public sealed record TextCheck(ClaimCheckResult Summary, IReadOnlyList<ClaimCheckResult> Claims);

    public async Task<TextCheck> FactCheckTextAsync(string input, string username, CancellationToken ct = default)
    {
        var text = (input ?? string.Empty).Trim();
        if (text.Length < 20 && !IsLink(text)) throw new ArgumentException("Paste a text of a sentence or more, or a link to a page.", nameof(input));
        await using var scope = _scopes.CreateAsyncScope();
        var ollama = scope.ServiceProvider.GetRequiredService<IOllamaService>();
        var title = text.Length > 160 ? text[..159] + "…" : text;
        if (IsLink(text))
        {
            var web = scope.ServiceProvider.GetService<IOllamaWebSearchService>() is { IsConfigured: true } w ? w
                : throw new ArgumentException("This server can't read pages yet (web search isn't set up); paste the text instead.", nameof(input));
            using var readLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readLimit.CancelAfter(ClaimStepLimit);
            var page = await web.FetchAsync(text, readLimit.Token);
            if (string.IsNullOrWhiteSpace(page.Content) || page.Content.Length < 100)
                throw new ArgumentException("That page couldn't be read (it may block automated reading); paste the text instead.", nameof(input));
            title = string.IsNullOrWhiteSpace(page.Title) ? text : page.Title.Trim();
            text = page.Content.Length > 6000 ? page.Content[..6000] : page.Content;
        }
        else if (text.Length > 6000) text = text[..6000];

        using var extractLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        extractLimit.CancelAfter(TimeSpan.FromMinutes(2));
        var claims = ClaimCheck.ParseQueries(await ollama.GenerateAsync(_model, ClaimCheck.ExtractClaimsPrompt, text, extractLimit.Token), ClaimCheck.MaxClaimsInText)
            .Where(c => c.Length >= 12).ToList();
        var now = DateTimeOffset.UtcNow;
        if (claims.Count == 0)
        {
            var none = new ClaimCheckResult(title, [], null, ClaimCheck.Overall([]), "SentinelGPT found no checkable factual claims in it.", now, Mode: ClaimCheck.Modes.Text);
            return new TextCheck(Store.SaveClaimCheck(none, username), []);
        }

        using var gate = new SemaphoreSlim(3);
        var checks = await Task.WhenAll(claims.Select(async claim =>
        {
            await gate.WaitAsync(ct);
            try { return await InvestigateAsync(claim, username, ClaimCheck.Modes.Claim, null, [], ct, light: true); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogInformation(ex, "Fact-check of one claim failed");
                return new ClaimCheckResult(claim, [], null, new ClaimVerdict(ClaimCheck.Leanings.Unproven, 0, "This claim couldn't be checked just now."),
                    null, DateTimeOffset.UtcNow, Mode: ClaimCheck.Modes.Claim);
            }
            finally { gate.Release(); }
        }));

        string? summary = null;
        try
        {
            using var summaryLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            summaryLimit.CancelAfter(TimeSpan.FromMinutes(3));
            summary = (await ollama.GenerateAsync(_model, ClaimCheck.TextSummarySystemPrompt, ClaimCheck.TextSummaryPrompt(text, checks), summaryLimit.Token)).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Fact-check summary failed");
        }
        var result = new ClaimCheckResult(title, checks.SelectMany(c => c.Sources).DistinctBy(s => s.Url).Take(ClaimCheck.MaxSources)
                .Select((source, i) => source with { Number = i + 1 }).ToList(),
            string.IsNullOrWhiteSpace(summary) ? null : summary, ClaimCheck.Overall(checks), null, now,
            SubQuestions: claims, Mode: ClaimCheck.Modes.Text);
        return new TextCheck(Store.SaveClaimCheck(result, username, checks), checks);
    }

    private static bool IsLink(string text) =>
        !text.Contains(' ') && Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private async Task<ClaimCheckResult> InvestigateAsync(string subject, string username, string mode, string? eventId,
        IReadOnlyList<WorldArticle> seedReports, CancellationToken ct, bool light = false)
    {
        var text = (subject ?? string.Empty).Trim();
        if (text.Length < 8) throw new ArgumentException("Describe it in a few words or more.", nameof(subject));
        if (text.Length > 600) text = text[..600];
        var now = DateTimeOffset.UtcNow;
        var research = mode == ClaimCheck.Modes.Research;
        var notes = new List<string>();
        await using var scope = _scopes.CreateAsyncScope();
        var ollama = scope.ServiceProvider.GetRequiredService<IOllamaService>();
        var web = scope.ServiceProvider.GetService<IOllamaWebSearchService>() is { IsConfigured: true } configured ? configured : null;

        // 1. The searches that would find evidence either way (SentinelGPT plans them; the subject itself
        //    and, for a claim, a fact-check search are always included).
        var planned = light ? [] : await Safe(async limitCt => ClaimCheck.ParseQueries(await ollama.GenerateAsync(_model,
            research ? ClaimCheck.DecomposeResearchPrompt : ClaimCheck.DecomposeClaimPrompt, text, limitCt), research ? 6 : 4), "search planning") ?? [];
        var queries = new[] { text }.Concat(planned).Concat(research ? [] : [text + " fact check"])
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(research ? 7 : 6).ToList();

        // 2. Every search at once: World News, worldwide coverage, the web for each query, and official records.
        var findTask = Safe(limitCt => FindAsync(text, 30, ct: limitCt), "World News search");
        var worldwideTask = Safe(limitCt => WorldwideAsync(text, 90, limitCt), "worldwide coverage");
        var webTasks = web is null ? [] : queries.Select(query => Safe(limitCt => web.SearchAsync(query, WebResultsPerQuery, limitCt), "web search")).ToList();
        var officialTask = web is null ? Task.FromResult<IReadOnlyList<OllamaWebSearchResult>?>(null)
            : Safe(limitCt => web.SearchAsync(text + " site:.gov OR official statement OR record", WebResultsPerQuery, limitCt), "official records search");
        await Task.WhenAll(webTasks.Cast<Task>().Append(findTask).Append(worldwideTask).Append(officialTask));
        if (web is null) notes.Add("Web search isn't set up on this server, so only news sources were searched.");

        var reports = seedReports.ToList();
        foreach (var story in (findTask.Result?.Stories ?? []).Where(s => s.IsStrong && s.Event.Id != eventId).Take(5))
            reports.AddRange(OverwatchBrief.Voices(Store.ArticlesForEvent(story.Event.Id), 4).Where(a => a.IsReadable));
        var worldwide = (worldwideTask.Result?.Reports ?? []).Select(r => r.Report).Where(a => a.IsReadable).Take(8).ToList();
        var webResults = webTasks.SelectMany(task => task.Result ?? []).Concat(officialTask.Result ?? []).ToList();

        var candidates = reports.Select(a => new ClaimEvidence(0, ClaimCheck.Kinds.Report, a.Outlet, a.DisplayTitle, a.Url, a.SeenAt, a.DisplayDescription, ClaimCheck.Classify(a.Url, a.Outlet)))
            .Concat(worldwide.Select(a => new ClaimEvidence(0, ClaimCheck.Kinds.Worldwide, a.Outlet, a.DisplayTitle, a.Url, a.SeenAt, a.DisplayDescription, ClaimCheck.Classify(a.Url, a.Outlet))))
            .Concat(webResults.Select(r => new ClaimEvidence(0, ClaimCheck.Kinds.Web, ClaimCheck.HostOf(r.Url), r.Title, r.Url, null, r.Content, ClaimCheck.Classify(r.Url, ClaimCheck.HostOf(r.Url)))));
        var sources = ClaimCheck.Merge(candidates).ToList();

        // 3. Read the top sources in full: World News reports through the article reader (kept), web pages
        //    through the server's safe page fetcher.
        var reportUrls = sources.Where(s => s.Kind != ClaimCheck.Kinds.Web).Take(ClaimCheck.SourcesWithText).Select(s => s.Url).ToHashSet(StringComparer.Ordinal);
        var toRead = reports.Concat(worldwide).Where(a => reportUrls.Contains(a.Url)).DistinctBy(a => a.Id).ToList();
        if (_articleReader is not null && toRead.Count > 0
            && await Safe(limitCt => _articleReader.ReadAsync(Store, toRead, limitCt), "reading reports") is { } excerpts)
        {
            var byUrl = toRead.Where(a => excerpts.ContainsKey(a.Id)).DistinctBy(a => a.Url, StringComparer.Ordinal)
                .ToDictionary(a => a.Url, a => excerpts[a.Id], StringComparer.Ordinal);
            sources = sources.Select(s => byUrl.TryGetValue(s.Url, out var body) ? s with { Text = body } : s).ToList();
        }
        if (web is not null)
        {
            var pages = sources.Where(s => s.Kind == ClaimCheck.Kinds.Web && s.Class != ClaimCheck.Classes.Forum).Take(light ? 3 : PagesToRead).ToList();
            var fetched = await Task.WhenAll(pages.Select(page => Safe(limitCt => web.FetchAsync(page.Url, limitCt), "page reading", quiet: true)));
            var byUrl = pages.Zip(fetched).Where(p => p.Second?.Content is { Length: > 200 }).ToDictionary(p => p.First.Url, p => p.Second!.Content, StringComparer.Ordinal);
            sources = sources.Select(s => byUrl.TryGetValue(s.Url, out var body) ? s with { Text = body } : s).ToList();
        }

        var strength = ClaimCheck.Strength(sources);
        if (sources.Count == 0)
        {
            var empty = new ClaimCheckResult(text, [], null, ClaimCheck.Cap(new ClaimVerdict(ClaimCheck.Leanings.Unproven, 0, ""), []),
                string.Join(" ", notes.Append("Nothing found in World News, worldwide coverage, official records or the web search.")), now, strength, queries,
                EventId: eventId, Mode: mode);
            return Store.SaveClaimCheck(empty, username);
        }

        // 4. The report.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var answer = await ollama.GenerateAsync(_model, research ? ClaimCheck.ResearchSystemPrompt : ClaimCheck.SystemPrompt,
            ClaimCheck.Prompt(text, sources, now, mode), limit.Token);
        var (report, verdict) = research
            ? (answer.Trim(), new ClaimVerdict(ClaimCheck.Leanings.Unproven, 0, ""))
            : ClaimCheck.Split(answer);
        var result = new ClaimCheckResult(text, sources, string.IsNullOrWhiteSpace(report) ? null : report,
            research ? verdict : ClaimCheck.Cap(verdict, sources), notes.Count == 0 ? null : string.Join(" ", notes.Distinct()), now,
            strength, queries, EventId: eventId, Mode: mode);
        return Store.SaveClaimCheck(result, username);

        async Task<T?> Safe<T>(Func<CancellationToken, Task<T>> load, string what, bool quiet = false) where T : class
        {
            using var stepLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stepLimit.CancelAfter(ClaimStepLimit);
            try
            {
                // Stop waiting at the limit even if the step doesn't listen for cancellation.
                var step = load(stepLimit.Token);
                if (await Task.WhenAny(step, Task.Delay(ClaimStepLimit, ct)) != step)
                {
                    _ = step.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw new TimeoutException($"The {what} took longer than {ClaimStepLimit.TotalSeconds:0} s.");
                }
                return await step;
            }
            catch (Exception ex) when (ex is not AiBusyException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                _logger.LogInformation(ex, "Evidence engine: {What} failed or took too long", what);
                if (!quiet) lock (notes) notes.Add($"The {what} didn't answer in time, so its results are missing.");
                return null;
            }
        }
    }

    // A check or research report as a private Sentinel page of the person's (its id).
    public async Task<Guid> SaveCheckToSentinelAsync(ClaimCheckResult result, string username, CancellationToken ct = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var wiki = scope.ServiceProvider.GetRequiredService<GwsBusinessSuite.Application.Wiki.IWikiService>();
        var title = (result.Mode switch
        {
            ClaimCheck.Modes.Research => "Research: ",
            ClaimCheck.Modes.Text => "Text fact-check: ",
            _ => "Claim check: ",
        }) + result.Claim;
        var parts = result.Mode == ClaimCheck.Modes.Text && result.Id is { } id ? Store.ClaimCheckTextParts(id, username) : [];
        var page = await wiki.SavePageAsync(new GwsBusinessSuite.Application.Wiki.WikiPageEditorModel
        {
            Title = title.Length > 200 ? title[..199] + "…" : title,
            Icon = result.Mode == ClaimCheck.Modes.Research ? "🔎" : "⚖️",
            BlocksJson = GwsBusinessSuite.Application.Wiki.WikiBlockJson.Serialize(
                GwsBusinessSuite.Application.Wiki.WikiBlockJson.FromMarkdown(ClaimCheck.ToMarkdown(result, parts)))
        }, username, cancellationToken: ct);
        return page.Id;
    }

    // Top stories get an evidence check in the background while the AI is free (optional work, so it
    // never holds anyone up): the biggest stories of the last day without a check in that day.
    internal const int StoriesCheckedPerPass = 1;

    public async Task<bool> CheckTopStoriesAsync(CancellationToken ct)
    {
        var prefetched = false;
        if (_articleReader is not null)
        {
            var topToWarm = TopEvents(24).Where(e => e.OutletCount >= 3 && Store.ReadInFull(e.Id).Count < 2).Take(2).ToList();
            foreach (var story in topToWarm)
            {
                try
                {
                    var articles = Store.ArticlesForEvent(story.Id);
                    var read = await _articleReader.ReadAsync(Store, articles, ct);
                    if (read.Count > 0) prefetched = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Background article prefetch for {Event} skipped", story.Id);
                }
            }
        }
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        var checkedIds = Store.EventsCheckedSince(since);
        var due = TopEvents(24).Where(e => e.OutletCount >= 3 && !checkedIds.Contains(e.Id)).Take(StoriesCheckedPerPass).ToList();
        if (due.Count == 0) return prefetched;
        using var optional = _workloads?.UseOptionalPriority();
        foreach (var story in due)
        {
            try { await CheckStoryAsync(story.Id, ct); }
            catch (Exception ex) when (ex is AiBusyException or ServerAiUnavailableException) { return prefetched; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation(ex, "Background evidence check of story {Event} failed", story.Id);
                return prefetched;
            }
        }
        _englishListsDirty = true;
        return true;
    }
}
