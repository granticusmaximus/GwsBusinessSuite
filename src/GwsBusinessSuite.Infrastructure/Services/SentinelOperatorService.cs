using GwsBusinessSuite.Application.NewsIntelligence;
using System.Globalization;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.Mail;
using GwsBusinessSuite.Application.Operations;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The release the server is running, for the incident lead (set from the build stamp at start-up).
public sealed record RunningRelease(string Name);

// SentinelGPT as an operator (12-12-26, operator plan phases 2-6), in one place:
//   the night shift and the morning decision deck (2), earned trust and second opinions (3),
//   missions (4), playbook rewrites (5), the incident lead and rehearsals (6).
// Everything runs as the person it's for, through the runner's own tools, and Sentinel content stays
// with its owner. Overnight work runs in the quiet window: on the Mac while it's on charge and idle, on a
// larger planner model, else on the droplet at background priority.
public sealed partial class SentinelOperatorService(
    IServiceScopeFactory scopes,
    SentinelAgentRunner runner,
    IAppDbContextFactory contexts,
    OperatorInboxNotifier notifier,
    ILogger<SentinelOperatorService> logger,
    TimeProvider? time = null,
    SentinelReplayService? replay = null,
    RunningRelease? release = null) : BackgroundService
{
    public const string ConversationPrefix = "operator";
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _night = new(1, 1);
    private string? _nightFor;
    private readonly HashSet<string> _incidentsSeen = new(StringComparer.Ordinal);

    // A stable conversation per person for the operator's own changes (so Undo and "What SentinelGPT did" list them).
    public static Guid ConversationFor(string username) =>
        new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(ConversationPrefix + ":" + username.ToLowerInvariant())));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), _time);
        do
        {
            try
            {
                await CheckIncidentsAsync(stoppingToken);
                var local = _time.GetLocalNow();
                var night = SentinelNightShift.Deck(local);
                // From 02:00, after model upkeep (01:00) has had its turn.
                if (local.Hour is >= 2 and < 6 && _nightFor != night)
                {
                    _nightFor = night;
                    await RunNightAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "SentinelGPT's operator round failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // The whole night: each person's night shift, their missions due a review, their playbook rewrite.
    public async Task<string> RunNightAsync(CancellationToken ct, string? onlyFor = null)
    {
        if (!await _night.WaitAsync(0, ct)) return "The night shift is already running.";
        try
        {
            var people = await PeopleAsync(ct);
            var lines = new List<string>();
            foreach (var user in people.Where(user => onlyFor is null || string.Equals(user.Username, onlyFor, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    await ExpireAsync(user.Username, ct);
                    var cards = await NightShiftAsync(user, ct);
                    var missions = await ReviewMissionsAsync(user, force: false, ct);
                    var playbook = await RewritePlaybookAsync(user, ct);
                    lines.Add($"{user.Username}: {cards} card(s), {missions} mission review(s){(playbook is null ? string.Empty : ", playbook " + playbook)}");
                    if (cards > 0)
                        notifier.Publish(user.Username, new InboxItem("decisions", DeckItemId(user.Username, SentinelNightShift.Deck(_time.GetLocalNow())),
                            $"Your morning decisions: {cards} ready", "Approve, edit or reject what the night shift prepared.", false, _time.GetUtcNow(),
                            "/admin/sentinelgpt/operator"));
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or ServerAiUnavailableException && !ct.IsCancellationRequested)
                {
                    lines.Add($"{user.Username}: stopped ({ex.Message})");
                    logger.LogInformation(ex, "Night shift for {User} stopped", user.Username);
                }
            }
            return lines.Count == 0 ? "Nobody has the night shift on." : string.Join("; ", lines);
        }
        finally
        {
            _night.Release();
        }
    }

    public static Guid DeckItemId(string username, string deck) =>
        new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("deck:" + username.ToLowerInvariant() + ":" + deck)));

    // Who the night shift works for: the owner admin unless they turned it off, and anyone who turned it on.
    private async Task<IReadOnlyList<SentinelAgentUser>> PeopleAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var switches = await db.SentinelTrusts.AsNoTracking().Where(row => row.ActionKind == SentinelTrustLevels.NightShiftSwitch)
            .Select(row => new { row.OwnerUsername, row.Level }).ToListAsync(ct);
        var users = await db.AppUsers.AsNoTracking().Where(user => user.IsActive).OrderBy(user => user.Id).Select(user => new { user.Username, user.Role }).ToListAsync(ct);
        return users.Where(user => switches.FirstOrDefault(row => string.Equals(row.OwnerUsername, user.Username, StringComparison.OrdinalIgnoreCase)) is { } row
                ? row.Level > 0
                : string.Equals(user.Username, SentinelAgentUser.OwnerAdminUsername, StringComparison.OrdinalIgnoreCase))
            .Select(user => new SentinelAgentUser(user.Username, [user.Role])).ToList();
    }

    public async Task<bool> NightShiftOnAsync(SentinelAgentUser user, CancellationToken ct) =>
        (await PeopleAsync(ct)).Any(person => string.Equals(person.Username, user.Username, StringComparison.OrdinalIgnoreCase));

    public async Task SetNightShiftAsync(SentinelAgentUser user, bool on, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var row = await SentinelTrustLevels.GetAsync(db, user.Username, SentinelTrustLevels.NightShiftSwitch, _time.GetUtcNow(), ct);
        row.Level = on ? 1 : 0;
        row.ChangedAtUnixMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        row.LastReason = on ? "turned on" : "turned off";
        await db.SaveChangesAsync(ct);
    }

    // ---- The model that does the overnight thinking ----

    private sealed record Planner(IOllamaService Ollama, string Model, string Machine);

    private async Task<Planner> PlannerAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<IOllamaMachines>() is { Mac: { } mac } && services.GetService<IHttpClientFactory>() is { } clients)
        {
            var client = clients.CreateClient(OllamaFailoverMonitor.PrimaryClient);
            var status = await AiModelUpkeepService.GateStatusAsync(client, ct);
            if (status is { OnCharge: true, Serving: true } && await IdleAsync(client, ct))
            {
                await using var db = await contexts.CreateDbContextAsync(ct);
                var best = (await SentinelReplaySet.LatestAsync(db, ct)).FirstOrDefault(score => score.Machine == AiMachines.Mac && score.Total > 0);
                return new Planner(mac, best?.Model ?? SentinelGptDefaults.Model, AiMachines.Mac);
            }
        }
        return new Planner(services.GetRequiredService<IOllamaService>(), SentinelGptDefaults.Model, AiMachines.Droplet);
    }

    // Idle: nothing loaded (or Ollama not running at all).
    private static async Task<bool> IdleAsync(HttpClient mac, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var json = await mac.GetStringAsync("api/ps", timeout.Token);
            return !json.Contains("\"name\"", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<string> AskAsync(IServiceProvider services, Planner planner, string system, string user, CancellationToken ct)
    {
        using var priority = planner.Machine == AiMachines.Mac ? null : services.GetService<OllamaWorkloadScheduler>()?.UseBackgroundPriority();
        return await planner.Ollama.GenerateAsync(planner.Model, system, user, ct);
    }

    // ---- Phase 2: the night shift ----

    public async Task<int> NightShiftAsync(SentinelAgentUser user, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var planner = await PlannerAsync(services, ct);
        await using var db = await contexts.CreateDbContextAsync(ct);
        var playbook = await SentinelPlaybooks.CurrentTextAsync(db, user.Username, ct);
        var deck = SentinelNightShift.Deck(_time.GetLocalNow());
        var made = 0;
        var cards = new List<SentinelDecision>();
        cards.AddRange(await MailCardsAsync(services, planner, user, playbook, deck, ct));
        if (user.IsAdmin) cards.AddRange(await InvoiceCardsAsync(services, planner, db, user, deck, ct));
        cards.AddRange(await PrepCardsAsync(services, planner, user, deck, ct));
        cards.AddRange(await PromiseCardsAsync(services, planner, db, user, deck, ct));
        if (user.IsAdmin)
        {
            cards.AddRange(await WatchCardsAsync(services, planner, user, deck, ct));
            cards.AddRange(await PostDraftCardsAsync(services, planner, user, playbook, deck, ct));
        }
        foreach (var card in cards.Take(SentinelNightShift.MaxCardsPerNight))
        {
            if (await db.SentinelDecisions.AnyAsync(row => row.OwnerUsername == user.Username && row.DedupeKey == card.DedupeKey, ct)) continue;
            if (card.HighStakes) await SecondOpinionAsync(services, card, ct);
            db.SentinelDecisions.Add(card);
            await db.SaveChangesAsync(ct);
            made++;
            await ActUnderTrustAsync(db, user, card, ct);
        }
        return made;
    }

    private SentinelDecision Card(SentinelAgentUser user, string deck, string kind, string title, string evidence, string? draft, string? tool,
        string? arguments, string? link, string key) => new()
    {
        OwnerUsername = user.Username, Deck = deck, Kind = kind, Title = SentinelNightShift.Clip(title, 300), Evidence = SentinelNightShift.Clip(evidence, 4000),
        Draft = draft is null ? null : SentinelNightShift.Clip(draft, 8000), Tool = tool, ArgumentsJson = arguments, Link = link, DedupeKey = key,
        HighStakes = SentinelTrustLevels.IsHighStakes(tool), AtUnixMs = _time.GetUtcNow().ToUnixTimeMilliseconds(),
        CreatedAt = _time.GetUtcNow(), CreatedBy = "night-shift"
    };

    // Unread mail from the last two days that needs a reply: a drafted answer, sent only when approved.
    private async Task<IReadOnlyList<SentinelDecision>> MailCardsAsync(IServiceProvider services, Planner planner, SentinelAgentUser user,
        string? playbook, string deck, CancellationToken ct)
    {
        var mail = services.GetService<IMailService>();
        if (mail is null) return [];
        var cards = new List<SentinelDecision>();
        IReadOnlyList<MailAccountView> accounts;
        try { accounts = await mail.ListAccountsAsync(user.Username, ct); }
        catch (MailException) { return []; }
        var since = _time.GetUtcNow().AddDays(-2);
        foreach (var account in accounts)
        {
            MailPage page;
            try { page = await mail.ListAsync(user.Username, account.Id, MailFolders.Inbox, null, null, ct); }
            catch (MailException) { continue; }
            foreach (var message in page.Messages.Where(message => message.Unread && message.Date >= since).Take(SentinelNightShift.CardsPerKind * 2))
            {
                if (cards.Count >= SentinelNightShift.CardsPerKind) return cards;
                if (string.Equals(message.From.Address, account.Address, StringComparison.OrdinalIgnoreCase)) continue;
                MailMessageDetail detail;
                try { detail = await mail.GetAsync(user.Username, account.Id, message.Id, showRemoteImages: false, ct); }
                catch (MailException) { continue; }
                var json = SentinelNightShift.Json(await AskAsync(services, planner, SentinelNightShift.ReplySystem,
                    SentinelNightShift.ReplyUser(message.From.Display, message.Subject, detail.TextBody, playbook), ct));
                if (SentinelNightShift.Flag(json, "needsReply") != true || SentinelNightShift.Text(json, "body") is not { } body) continue;
                var subject = SentinelNightShift.Reply(message.Subject);
                cards.Add(Card(user, deck, SentinelDecisionKinds.MailReply, $"Reply to {message.From.Display}: {message.Subject}",
                    $"{message.From.Display} wrote on {message.Date.ToLocalGwsDateTime()}: {message.Snippet}\nWhy a reply: {SentinelNightShift.Text(json, "why") ?? "it asks for one"}",
                    body, "send_mail", AddMailbox(SentinelNightShift.MailArguments(message.From.Address, subject, body, message.Id), account.Address),
                    "/admin/mail", $"mail:{account.Id:N}:{message.Id}"));
            }
        }
        return cards;
    }

    private static string AddMailbox(string argumentsJson, string mailbox)
    {
        var arguments = System.Text.Json.Nodes.JsonNode.Parse(argumentsJson)!.AsObject();
        arguments["mailbox"] = mailbox;
        return arguments.ToJsonString();
    }

    // Invoices overdue a few days, not reminded in the last week: a reminder to the client (admins only).
    private async Task<IReadOnlyList<SentinelDecision>> InvoiceCardsAsync(IServiceProvider services, Planner planner, IAppDbContext db,
        SentinelAgentUser user, string deck, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var invoices = (await db.Invoices.AsNoTracking().Include(invoice => invoice.LineItems).OrderBy(invoice => invoice.Id).ToListAsync(ct))
            .Where(invoice => BusinessPicture.IsOverdue(invoice, now) && invoice.DueDate is { } due && (now - due).TotalDays >= SentinelNightShift.OverdueDaysBeforeChase
                && (invoice.LastReminderAt is null || now - invoice.LastReminderAt.Value > TimeSpan.FromDays(7)))
            .OrderBy(invoice => invoice.DueDate!.Value.UtcTicks).Take(SentinelNightShift.CardsPerKind).ToList();
        if (invoices.Count == 0) return [];
        var contactIds = invoices.Select(invoice => invoice.ContactId).ToList();
        var contacts = await db.Contacts.AsNoTracking().Where(contact => contactIds.Contains(contact.Id)).ToDictionaryAsync(contact => contact.Id, ct);
        var cards = new List<SentinelDecision>();
        foreach (var invoice in invoices)
        {
            if (!contacts.TryGetValue(invoice.ContactId, out var contact) || string.IsNullOrWhiteSpace(contact.Email)) continue;
            var days = (int)(now - invoice.DueDate!.Value).TotalDays;
            var amount = GwsMoney.Usd(BusinessPicture.Total(invoice));
            var json = SentinelNightShift.Json(await AskAsync(services, planner, SentinelNightShift.ChaseSystem,
                SentinelNightShift.ChaseUser(contact.FullName, invoice.Title, amount, days, invoice.RemindersSent, invoice.StripeHostedInvoiceUrl), ct));
            if (SentinelNightShift.Text(json, "body") is not { } body) continue;
            var subject = SentinelNightShift.Text(json, "subject") ?? $"Reminder: {invoice.Title}";
            cards.Add(Card(user, deck, SentinelDecisionKinds.InvoiceChase, $"Remind {contact.FullName}: {invoice.Title} ({amount}, {days} days overdue)",
                $"Due {invoice.DueDate.Value.ToLocalGwsDate()}, {invoice.RemindersSent} reminder(s) sent before.", body, "send_mail",
                SentinelNightShift.MailArguments(contact.Email!, subject, body, null), $"/admin/invoices/{invoice.Id}",
                $"invoice:{invoice.Id:N}:{SentinelNightShift.Deck(_time.GetLocalNow())}"));
        }
        return cards;
    }

    // Tomorrow's meetings: a prep page from what the app knows about who it's with.
    private async Task<IReadOnlyList<SentinelDecision>> PrepCardsAsync(IServiceProvider services, Planner planner, SentinelAgentUser user,
        string deck, CancellationToken ct)
    {
        if (services.GetService<BusinessPictureService>() is not { } pictures) return [];
        var picture = await pictures.GetAsync(user.Username, ct);
        var search = services.GetService<GwsBusinessSuite.Application.SuiteSearch.ISuiteSearchService>();
        var cards = new List<SentinelDecision>();
        foreach (var meeting in picture.Tomorrow.Take(SentinelNightShift.CardsPerKind))
        {
            var context = new List<string>();
            if (search is not null && SentinelEntities.Names(meeting.Title) is { Count: > 0 } names)
            {
                var resolved = await SentinelEntities.ResolveAsync(search, names, user.Username, ct);
                context.AddRange(resolved.SelectMany(card => card.Matches.Select(match => $"{match.Category}: {match.Title}")));
            }
            context.AddRange(picture.Flags.Where(flag => meeting.Title.Contains(flag.Client, StringComparison.OrdinalIgnoreCase)).Select(flag => $"{flag.Kind}: {flag.Detail}"));
            var json = SentinelNightShift.Json(await AskAsync(services, planner, SentinelNightShift.PrepSystem,
                SentinelNightShift.PrepUser(meeting.Title, meeting.StartsAt.ToLocalGwsDateTime(), context), ct));
            if (SentinelNightShift.Text(json, "content") is not { } content) continue;
            var title = SentinelNightShift.Text(json, "title") ?? "Prep: " + meeting.Title;
            cards.Add(Card(user, deck, SentinelDecisionKinds.MeetingPrep, $"Prep for {meeting.Title} ({meeting.StartsAt.ToLocalGwsDateTime()})",
                context.Count == 0 ? "Nothing else on record about this meeting." : string.Join("\n", context.Take(10)), content,
                "create_sentinel_page", SentinelNightShift.PageArguments(title, content), meeting.Link,
                $"prep:{meeting.Title}:{meeting.StartsAt.UtcTicks}"));
        }
        return cards;
    }

    // My promises due tomorrow, to someone with an email address in the contacts: a delivery or status note.
    private async Task<IReadOnlyList<SentinelDecision>> PromiseCardsAsync(IServiceProvider services, Planner planner, IAppDbContext db,
        SentinelAgentUser user, string deck, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var tomorrowEnd = now.AddDays(2).ToUnixTimeMilliseconds();
        var promises = (await db.SentinelCommitments.AsNoTracking()
                .Where(row => row.OwnerUsername == user.Username && row.Status == "open" && row.Direction == "mine" && row.DueUnixMs != null)
                .OrderBy(row => row.Id).ToListAsync(ct))
            .Where(row => row.DueUnixMs!.Value <= tomorrowEnd && row.DueUnixMs.Value >= now.AddDays(-1).ToUnixTimeMilliseconds())
            .Take(SentinelNightShift.CardsPerKind).ToList();
        if (promises.Count == 0) return [];
        var contacts = await db.Contacts.AsNoTracking().Where(contact => contact.Email != null).OrderBy(contact => contact.Id)
            .Select(contact => new { contact.FullName, contact.Email }).ToListAsync(ct);
        var cards = new List<SentinelDecision>();
        foreach (var promise in promises)
        {
            var who = promise.Who is { Length: > 0 } name ? contacts.FirstOrDefault(contact => contact.FullName.Contains(name, StringComparison.OrdinalIgnoreCase)) : null;
            if (who?.Email is null) continue;
            var json = SentinelNightShift.Json(await AskAsync(services, planner, SentinelNightShift.PromiseSystem,
                $"Promise: {promise.What}\nTo: {who.FullName}\nDue: {DateTimeOffset.FromUnixTimeMilliseconds(promise.DueUnixMs!.Value).ToLocalGwsDate()}\nSaid in: {promise.SourceTitle} \"{promise.Quote}\"", ct));
            if (SentinelNightShift.Text(json, "body") is not { } body) continue;
            cards.Add(Card(user, deck, SentinelDecisionKinds.PromiseDue, $"Promise to {who.FullName}: {promise.What}",
                $"Due {DateTimeOffset.FromUnixTimeMilliseconds(promise.DueUnixMs.Value).ToLocalGwsDate()}. From {promise.SourceTitle}: \"{promise.Quote}\"",
                body, "send_mail", SentinelNightShift.MailArguments(who.Email, SentinelNightShift.Text(json, "subject") ?? promise.What, body, null),
                promise.SourceLink ?? "/admin/sentinelgpt/commitments", $"promise:{promise.Id:N}"));
        }
        return cards;
    }

    // Watch refresh: each watched topic with new stories since yesterday becomes a brief page to keep
    // (admins: Media Watch topics are admin-only).
    private async Task<IReadOnlyList<SentinelDecision>> WatchCardsAsync(IServiceProvider services, Planner planner, SentinelAgentUser user,
        string deck, CancellationToken ct)
    {
        if (services.GetService<INewsIntelligenceService>() is not { } intel) return [];
        var since = _time.GetUtcNow().AddDays(-1);
        var cards = new List<SentinelDecision>();
        foreach (var topic in (await intel.ListTopicsAsync(ct)).Where(topic => topic.IsActive))
        {
            if (cards.Count >= SentinelNightShift.CardsPerKind) break;
            var feed = await intel.GetFeedAsync(topic.Id, ct);
            var headlines = SentinelNightShift.NewHeadlines(feed.Items.Select(item => (item.Title, item.Source, item.PublishedAt ?? item.FetchedAt)),
                since, SentinelNightShift.WatchHeadlines);
            if (headlines.Count < SentinelNightShift.WatchMinimumStories) continue;
            var json = SentinelNightShift.Json(await AskAsync(services, planner, SentinelNightShift.WatchSystem,
                SentinelNightShift.WatchUser(topic.Name, headlines), ct));
            if (SentinelNightShift.Text(json, "content") is not { } content) continue;
            var title = SentinelNightShift.Text(json, "title") ?? $"Overnight on {topic.Name}";
            cards.Add(Card(user, deck, SentinelDecisionKinds.WatchBrief, $"{headlines.Count} new on {topic.Name}",
                string.Join("\n", headlines.Take(6)), content, "create_sentinel_page", SentinelNightShift.PageArguments(title, content),
                WorldNewsBrowse.Url(new WorldNewsBrowseState(WorldNewsTab.Watched)), $"watch:{topic.Id:N}:{deck}"));
        }
        return cards;
    }

    // Post drafts: one blog post Draft a night from the watched story most outlets carried. Approving
    // it makes the Draft; nothing is published.
    private async Task<IReadOnlyList<SentinelDecision>> PostDraftCardsAsync(IServiceProvider services, Planner planner, SentinelAgentUser user,
        string? playbook, string deck, CancellationToken ct)
    {
        if (services.GetService<INewsIntelligenceService>() is not { } intel) return [];
        var now = _time.GetUtcNow();
        var topics = (await intel.ListTopicsAsync(ct)).Where(topic => topic.IsActive).ToList();
        if (topics.Count == 0) return [];
        var story = (await WatchedNews.StoriesAsync(intel, topics, now, ct))
            .Where(candidate => (candidate.Lead.PublishedAt ?? candidate.Lead.FetchedAt) >= now.AddDays(-1))
            .OrderByDescending(candidate => candidate.OtherReports.Count)
            .FirstOrDefault();
        if (story is null) return [];
        var lead = story.Lead;
        var others = story.OtherReports.Select(report => $"{report.Title} ({report.Source})").Take(8).ToList();
        var json = SentinelNightShift.Json(await AskAsync(services, planner, SentinelNightShift.PostSystem,
            SentinelNightShift.PostUser(lead.Title, lead.Source, string.IsNullOrWhiteSpace(lead.OllamaSummary) ? lead.Description : lead.OllamaSummary, others, playbook), ct));
        if (SentinelNightShift.Text(json, "body") is not { } body) return [];
        var title = SentinelNightShift.Text(json, "title") ?? lead.Title;
        return [Card(user, deck, SentinelDecisionKinds.PostDraft, $"Blog draft: {title}",
            $"{lead.Title} ({lead.Source}), carried by {story.OtherReports.Count + 1} report(s).", body, "create_blog_post_draft",
            SentinelNightShift.PostArguments(title, body, SentinelNightShift.Text(json, "description")), lead.Url, $"post:{deck}")];
    }

    // ---- Phase 3: second opinions and acting under earned trust ----

    private async Task SecondOpinionAsync(IServiceProvider services, SentinelDecision card, CancellationToken ct)
    {
        var opinions = new List<SentinelSecondOpinion.Opinion>();
        var asks = new List<(string Machine, IOllamaService Ollama)>();
        if (services.GetService<IOllamaMachines>() is { } machines)
        {
            asks.Add((AiMachines.Droplet, machines.Droplet));
            if (machines.Mac is { } mac) asks.Add((AiMachines.Mac, mac));
        }
        else
        {
            asks.Add((AiMachines.Server, services.GetRequiredService<IOllamaService>()));
        }
        foreach (var (machine, ollama) in asks)
        {
            try
            {
                using var priority = machine == AiMachines.Mac ? null : services.GetService<OllamaWorkloadScheduler>()?.UseBackgroundPriority();
                if (SentinelSecondOpinion.Parse(machine, await ollama.GenerateAsync(SentinelGptDefaults.Model, SentinelSecondOpinion.System,
                        SentinelSecondOpinion.User(card), ct)) is { } opinion)
                    opinions.Add(opinion);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or ServerAiUnavailableException && !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Second opinion from the {Machine} failed", machine);
            }
        }
        (card.SecondOpinion, card.OpinionsAgree) = SentinelSecondOpinion.Describe(opinions);
    }

    // A kind the person trusts (level 1+, never one that leaves the app) is done overnight, with Undo.
    private async Task ActUnderTrustAsync(IAppDbContext db, SentinelAgentUser user, SentinelDecision card, CancellationToken ct)
    {
        if (card.Tool is null || card.ArgumentsJson is null || card.HighStakes) return;
        if (SentinelTrustLevels.Cap(runner.RiskOf(user, card.Tool), card.Tool) == SentinelTrustLevels.Propose) return;
        if (await SentinelTrustLevels.LevelAsync(db, user.Username, card.Tool, ct) < SentinelTrustLevels.ActWithUndo) return;
        try
        {
            var run = await runner.RunApprovedAsync(user, ConversationFor(user.Username), card.Tool, card.ArgumentsJson, ct);
            card.Status = SentinelDecisionStatuses.DoneOvernight;
            card.ActionId = run.Action.Id;
            card.Outcome = run.Action.Summary;
            card.Link = run.Action.Link ?? card.Link;
        }
        catch (InvalidOperationException ex)
        {
            card.Outcome = "Couldn't do it overnight: " + ex.Message;
        }
        card.DecidedAtUnixMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        db.SentinelDecisions.Update(card);
        await db.SaveChangesAsync(ct);
    }

    // ---- The morning deck ----

    public sealed record DeckCard(SentinelDecision Card, int TrustLevel);

    public async Task<IReadOnlyList<DeckCard>> DeckAsync(SentinelAgentUser user, bool includeDecided, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var since = _time.GetUtcNow().AddDays(-7).ToUnixTimeMilliseconds();
        var cards = (await db.SentinelDecisions.AsNoTracking().Where(row => row.OwnerUsername == user.Username && row.AtUnixMs >= since)
                .OrderBy(row => row.Id).ToListAsync(ct))
            .Where(row => includeDecided || row.Status is SentinelDecisionStatuses.Pending or SentinelDecisionStatuses.DoneOvernight)
            .OrderBy(row => row.Status == SentinelDecisionStatuses.Pending ? 0 : 1).ThenByDescending(row => row.HighStakes).ThenByDescending(row => row.AtUnixMs)
            .ToList();
        var trust = await db.SentinelTrusts.AsNoTracking().Where(row => row.OwnerUsername == user.Username).ToDictionaryAsync(row => row.ActionKind, row => row.Level, ct);
        return cards.Select(card => new DeckCard(card, card.Tool is { } tool && trust.TryGetValue(tool, out var level) ? level : 0)).ToList();
    }

    public async Task<string> ApproveAsync(SentinelAgentUser user, Guid cardId, string? editedDraft, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var card = await OwnCardAsync(db, user, cardId, ct);
        if (card.Status != SentinelDecisionStatuses.Pending) throw new InvalidOperationException($"That card is already {card.Status}.");
        var edited = editedDraft is not null && !string.Equals(editedDraft.Trim(), card.Draft?.Trim(), StringComparison.Ordinal);
        var arguments = card.ArgumentsJson;
        if (edited && arguments is not null) arguments = SentinelNightShift.WithDraft(arguments, card.Tool, editedDraft!.Trim());
        var at = _time.GetUtcNow();
        if (card.Tool is { } tool && arguments is not null)
        {
            var run = await runner.RunApprovedAsync(user, ConversationFor(user.Username), tool, arguments, ct);
            card.ActionId = run.Action.Id;
            card.Outcome = run.Action.Summary;
            card.Link = run.Action.Link ?? card.Link;
            if (card.MissionId is null && card.Kind == SentinelDecisionKinds.InvoiceChase && Guid.TryParse(card.Link?.Split('/').LastOrDefault(), out var invoiceId)
                && await db.Invoices.FirstOrDefaultAsync(invoice => invoice.Id == invoiceId, ct) is { } invoice)
            {
                invoice.RemindersSent++;
                invoice.LastReminderAt = at;
            }
        }
        else
        {
            card.Outcome = "Noted.";
        }
        if (edited)
        {
            await SentinelPlaybooks.RecordLessonAsync(db, user.Username, SentinelPlaybooks.Sources.Edited,
                SentinelPlaybooks.FromEdit(card.Kind, card.Draft ?? string.Empty, editedDraft!), card.Title, at, ct);
            card.Draft = SentinelNightShift.Clip(editedDraft!.Trim(), 8000);
        }
        else if (card.Tool is { } approvedTool)
        {
            var trust = await SentinelTrustLevels.GetAsync(db, user.Username, approvedTool, at, ct);
            if (SentinelTrustLevels.Approve(trust, SentinelTrustLevels.Cap(runner.RiskOf(user, approvedTool), approvedTool), at) is { } promoted)
                card.Outcome += $" ({approvedTool} {promoted})";
        }
        card.Status = SentinelDecisionStatuses.Approved;
        card.DecidedAtUnixMs = at.ToUnixTimeMilliseconds();
        card.UpdatedAt = at;
        card.UpdatedBy = user.Username;
        await db.SaveChangesAsync(ct);
        return card.Outcome ?? "Done.";
    }

    public async Task RejectAsync(SentinelAgentUser user, Guid cardId, string? why, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var card = await OwnCardAsync(db, user, cardId, ct);
        if (card.Status != SentinelDecisionStatuses.Pending) throw new InvalidOperationException($"That card is already {card.Status}.");
        var at = _time.GetUtcNow();
        card.Status = SentinelDecisionStatuses.Rejected;
        card.Outcome = string.IsNullOrWhiteSpace(why) ? "Rejected." : SentinelNightShift.Clip(why.Trim(), 500);
        card.DecidedAtUnixMs = at.ToUnixTimeMilliseconds();
        await SentinelPlaybooks.RecordLessonAsync(db, user.Username, SentinelPlaybooks.Sources.Rejected,
            SentinelPlaybooks.FromRejected(card.Kind, card.Title, why), card.Draft, at, ct);
        if (card.Tool is { } tool)
            SentinelTrustLevels.Revert(await SentinelTrustLevels.GetAsync(db, user.Username, tool, at, ct), $"you rejected \"{SentinelNightShift.Clip(card.Title, 100)}\"", at);
        await db.SaveChangesAsync(ct);
    }

    // Undo a card done overnight (or approved): through the runner, so trust drops and it's a lesson.
    public async Task<string> UndoAsync(SentinelAgentUser user, Guid cardId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var card = await OwnCardAsync(db, user, cardId, ct);
        if (card.ActionId is not { } actionId) throw new InvalidOperationException("Nothing was done for that card.");
        var view = await runner.UndoActionAsync(actionId, user, ct);
        card.Status = SentinelDecisionStatuses.Undone;
        card.Outcome = "Undone: " + view.Summary;
        await db.SaveChangesAsync(ct);
        return card.Outcome;
    }

    private static async Task<SentinelDecision> OwnCardAsync(IAppDbContext db, SentinelAgentUser user, Guid id, CancellationToken ct) =>
        await db.SentinelDecisions.FirstOrDefaultAsync(row => row.Id == id && row.OwnerUsername == user.Username, ct)
        ?? throw new InvalidOperationException("That card isn't there any more.");

    private async Task ExpireAsync(string username, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var before = _time.GetUtcNow().Subtract(SentinelNightShift.ExpireAfter).ToUnixTimeMilliseconds();
        foreach (var card in await db.SentinelDecisions.Where(row => row.OwnerUsername == username && row.Status == SentinelDecisionStatuses.Pending && row.AtUnixMs < before).ToListAsync(ct))
        {
            card.Status = SentinelDecisionStatuses.Expired;
            card.Outcome = "Left for three days, so it expired.";
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<SentinelTrust>> TrustAsync(SentinelAgentUser user, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return (await db.SentinelTrusts.AsNoTracking().Where(row => row.OwnerUsername == user.Username && !row.ActionKind.StartsWith("setting:"))
            .OrderBy(row => row.Id).ToListAsync(ct)).OrderBy(row => row.ActionKind, StringComparer.Ordinal).ToList();
    }

    // The person can always take trust back down to propose.
    public async Task ResetTrustAsync(SentinelAgentUser user, string kind, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var row = await SentinelTrustLevels.GetAsync(db, user.Username, kind, _time.GetUtcNow(), ct);
        row.Level = SentinelTrustLevels.Propose;
        row.Approvals = 0;
        row.LastReason = "you reset it";
        row.ChangedAtUnixMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct);
    }

    public override void Dispose()
    {
        _night.Dispose();
        base.Dispose();
    }
}
