using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Mail;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The commitments ledger's reader (12-12-26, SentinelGPT operator plan 1.2). Every 15 minutes, for each
// active person: their own recent mail (inbox and sent), the chats they're in and their own meeting notes
// are read once each, as them; text that sounds like a promise goes to the model at background priority
// (the AI droplet first), and what it finds is checked against the text and kept on their ledger. Then
// commitments due within a day, or overdue, become events (for "when this happens" rules) and reach the
// bell and phone, once each.
public sealed class SentinelCommitmentScanner(IServiceScopeFactory scopes, TimeProvider time, ISentinelEventBus events,
    SentinelRoutineRunner notices, ILogger<SentinelCommitmentScanner> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(15);
    // How far back a message or page may be to be read.
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(3);
    // Scan records are kept a while longer than LookBack, so nothing is read twice.
    public static readonly TimeSpan KeepScansFor = TimeSpan.FromDays(30);
    // Model calls per round, for everyone together: the droplet has other work.
    public const int ModelCallsPerRound = 12;
    // Messages opened per mailbox folder per round.
    public const int MessagesPerFolder = 25;

    private static readonly Regex Automated = new(@"(no-?reply|do-?not-?reply|notifications?@|mailer-daemon|newsletter|bounce)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static readonly Regex MeetingTitle = new(@"\b(meeting|notes|call|1[:\-]1|one[- ]on[- ]one|sync|standup|minutes|catch[- ]?up)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private readonly SemaphoreSlim _one = new(1, 1);

    // The model to ask, when the caller brings its own (the tests); otherwise the server's.
    public sealed record ExtractModel(IOllamaService Ollama, string Name);

    private sealed record Candidate(string Ref, string Kind, string Title, string? Link, string? Author, bool FromMe, string? OtherSide,
        DateTimeOffset WrittenAt, Func<CancellationToken, Task<string?>> Text);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ScanAsync(null, stoppingToken);
                await RemindAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Commitments: the round failed; it runs again in 15 minutes");
            }
        }
    }

    // The number of commitments newly found.
    public async Task<int> ScanAsync(ExtractModel? model, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            List<string> people;
            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
                people = (await db.AppUsers.AsNoTracking().Where(user => user.IsActive).OrderBy(user => user.Id).Select(user => user.Username).ToListAsync(ct))
                    .Select(SentinelCommandLibrary.Owner).Distinct().ToList();
                var old = time.GetUtcNow() - KeepScansFor;
                var stale = (await db.SentinelCommitmentScans.AsNoTracking().OrderBy(row => row.Id).Select(row => new { row.Id, row.CreatedAt }).ToListAsync(ct))
                    .Where(row => row.CreatedAt < old).Select(row => row.Id).ToList();
                if (stale.Count > 0) await db.SentinelCommitmentScans.Where(row => stale.Contains(row.Id)).ExecuteDeleteAsync(ct);
            }
            var budget = ModelCallsPerRound;
            var found = 0;
            foreach (var person in people)
            {
                if (budget <= 0) break;
                var (added, used, stop) = await ScanPersonAsync(person, model, budget, ct);
                found += added;
                budget -= used;
                if (stop) break;
            }
            return found;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<(int Added, int Used, bool Stop)> ScanPersonAsync(string owner, ExtractModel? model, int budget, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<IAppDbContext>();
        var seen = (await db.SentinelCommitmentScans.AsNoTracking().Where(row => row.OwnerUsername == owner).Select(row => row.SourceRef).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var since = time.GetUtcNow() - LookBack;
        var candidates = new List<Candidate>();
        candidates.AddRange(await ChatCandidatesAsync(db, owner, since, seen, ct));
        candidates.AddRange(await NoteCandidatesAsync(db, owner, since, seen, ct));
        candidates.AddRange(await MailCandidatesAsync(services, db, owner, since, seen, ct));
        if (candidates.Count == 0) return (0, 0, false);

        var added = 0;
        var used = 0;
        var zone = time.LocalTimeZone;
        foreach (var candidate in candidates.OrderBy(item => item.WrittenAt.UtcTicks))
        {
            string? text;
            try { text = await candidate.Text(ct); }
            catch (MailException) { continue; }
            var clean = text is null ? string.Empty : candidate.Kind == "mail" ? SentinelCommitments.WithoutQuotedReply(text) : Clip(text);
            var count = 0;
            if (SentinelCommitments.MightPromise(clean))
            {
                if (used >= budget) break;
                used++;
                string answer;
                try
                {
                    var ask = model ?? await ServerModelAsync(services, ct);
                    using var priority = services.GetService<OllamaWorkloadScheduler>()?.UseBackgroundPriority();
                    answer = await ask.Ollama.GenerateAsync(ask.Name, SentinelCommitments.ExtractionSystem,
                        SentinelCommitments.ExtractionPrompt(owner, candidate.Author, candidate.FromMe, candidate.OtherSide, candidate.Title, clean, candidate.WrittenAt), ct);
                }
                catch (ServerAiUnavailableException)
                {
                    return (added, used, true);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    logger.LogInformation("Commitments: the model didn't answer ({Error}); trying again next round", ex.Message);
                    return (added, used, true);
                }
                foreach (var item in SentinelCommitments.Parse(answer, clean, candidate.WrittenAt, zone))
                {
                    try
                    {
                        var (_, isNew) = await SentinelCommitments.AddAsync(db, owner, item.What, item.Who ?? candidate.OtherSide, item.Direction, item.DueUnixMs, item.Quote,
                            new CommitmentSource(candidate.Kind, candidate.Ref, candidate.Title, candidate.Link), time.GetUtcNow(), ct);
                        if (isNew) { added++; count++; }
                    }
                    catch (ArgumentException) { }
                }
            }
            db.SentinelCommitmentScans.Add(new SentinelCommitmentScan { OwnerUsername = owner, SourceRef = candidate.Ref, Found = count, CreatedAt = time.GetUtcNow(), CreatedBy = owner });
            await db.SaveChangesAsync(ct);
        }
        return (added, used, false);
    }

    private static string Clip(string text) => text.Length > SentinelCommitments.MaxSourceChars ? text[..SentinelCommitments.MaxSourceChars] : text;

    // Chats the person is in: their own messages and the others'.
    private static async Task<IEnumerable<Candidate>> ChatCandidatesAsync(IAppDbContext db, string owner, DateTimeOffset since, HashSet<string> seen, CancellationToken ct)
    {
        var threads = (await db.ChatThreadParticipants.AsNoTracking().OrderBy(row => row.Id).Select(row => new { row.ThreadId, row.Username }).ToListAsync(ct))
            .Where(row => SentinelCommandLibrary.Owner(row.Username) == owner).Select(row => row.ThreadId).Distinct().ToList();
        if (threads.Count == 0) return [];
        var titles = (await db.ChatThreads.AsNoTracking().Where(thread => threads.Contains(thread.Id)).OrderBy(thread => thread.Id).Select(thread => new { thread.Id, thread.Title }).ToListAsync(ct))
            .ToDictionary(thread => thread.Id, thread => thread.Title);
        var messages = (await db.ChatMessages.AsNoTracking().Where(message => threads.Contains(message.ThreadId)).OrderBy(message => message.Id)
                .Select(message => new { message.Id, message.ThreadId, message.Body, message.CreatedBy, message.CreatedAt }).ToListAsync(ct))
            .Where(message => message.CreatedAt >= since && !seen.Contains($"chat:{message.Id:N}") && !string.IsNullOrWhiteSpace(message.Body)).ToList();
        return messages.Select(message =>
        {
            var fromMe = SentinelCommandLibrary.Owner(message.CreatedBy) == owner;
            var title = titles.GetValueOrDefault(message.ThreadId) is { Length: > 0 } named ? named : "Chat";
            return new Candidate($"chat:{message.Id:N}", "chat", $"Chat: {title}", $"/admin/community/messages/{message.ThreadId}",
                fromMe ? null : message.CreatedBy, fromMe, fromMe ? null : message.CreatedBy, message.CreatedAt, _ => Task.FromResult<string?>(message.Body));
        });
    }

    // The person's own pages that look like meeting notes, read again when they change.
    private static async Task<IEnumerable<Candidate>> NoteCandidatesAsync(IAppDbContext db, string owner, DateTimeOffset since, HashSet<string> seen, CancellationToken ct)
    {
        var pages = (await db.WikiPages.AsNoTracking().Where(page => page.CreatedBy.ToLower() == owner).OrderBy(page => page.Id)
                .Select(page => new { page.Id, page.Title, page.BlocksJson, page.ContentVersion, page.CreatedAt, page.UpdatedAt }).ToListAsync(ct))
            .Where(page => (page.UpdatedAt ?? page.CreatedAt) >= since && MeetingTitle.IsMatch(page.Title) && !seen.Contains($"note:{page.Id:N}:{page.ContentVersion}"))
            .ToList();
        return pages.Select(page => new Candidate($"note:{page.Id:N}:{page.ContentVersion}", "note", page.Title, SentinelRoutineRunner.PageLink(page.Id),
            null, true, null, page.UpdatedAt ?? page.CreatedAt,
            _ => Task.FromResult<string?>(string.Join('\n', WikiBlockJson.ParseBlocks(page.BlocksJson).Select(block => block.PlainText).Where(line => line.Length > 0)))));
    }

    // The person's inbox and sent mail, through their own mailboxes. Automated senders are skipped.
    private static async Task<IEnumerable<Candidate>> MailCandidatesAsync(IServiceProvider services, IAppDbContext db, string owner, DateTimeOffset since,
        HashSet<string> seen, CancellationToken ct)
    {
        if (services.GetService<IMailService>() is not { } mail) return [];
        var accounts = (await db.MailAccounts.AsNoTracking().OrderBy(account => account.Id).Select(account => new { account.Id, account.Username }).ToListAsync(ct))
            .Where(account => SentinelCommandLibrary.Owner(account.Username) == owner).ToList();
        var found = new List<Candidate>();
        foreach (var account in accounts)
        {
            foreach (var folder in new[] { MailFolders.Inbox, MailFolders.Sent })
            {
                MailPage page;
                try { page = await mail.ListAsync(account.Username, account.Id, folder, null, null, ct); }
                catch (MailException) { continue; }
                var fromMe = folder == MailFolders.Sent;
                foreach (var message in page.Messages.Where(message => message.Date >= since).Take(MessagesPerFolder))
                {
                    var key = $"mail:{account.Id:N}:{message.Id}";
                    if (seen.Contains(key) || (!fromMe && Automated.IsMatch(message.From.Address))) continue;
                    var other = fromMe ? string.Join(", ", message.To.Select(to => string.IsNullOrWhiteSpace(to.Name) ? to.Address : to.Name)) : Display(message.From);
                    var username = account.Username;
                    var accountId = account.Id;
                    var id = message.Id;
                    found.Add(new Candidate(key, "mail", string.IsNullOrWhiteSpace(message.Subject) ? "(no subject)" : message.Subject, $"/admin/mail?account={accountId}",
                        fromMe ? null : Display(message.From), fromMe, other.Length == 0 ? null : other, message.Date,
                        async token => (await mail.GetAsync(username, accountId, id, false, token)).TextBody));
                }
            }
        }
        return found;
    }

    private static string Display(MailAddress address) => string.IsNullOrWhiteSpace(address.Name) ? address.Address : address.Name;

    private static async Task<ExtractModel> ServerModelAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<ISentinelModelChooser>() is { } chooser)
            return new ExtractModel(services.GetRequiredService<IOllamaService>(), (await chooser.ChooseAsync("find the promises in this message", needsTools: false, ct)).Model);
        var settings = await services.GetRequiredService<ISiteSettingsService>().GetSettingsAsync(ct);
        return new ExtractModel(services.GetRequiredService<IOllamaService>(),
            string.IsNullOrWhiteSpace(settings.OllamaModelOverride) ? SentinelGptDefaults.Model : settings.OllamaModelOverride);
    }

    // Due within a day, or overdue: an event for the person's rules, and the bell and phone. Each once.
    public async Task<int> RemindAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var now = time.GetUtcNow();
        var zone = time.LocalTimeZone;
        var open = await db.SentinelCommitments.Where(row => row.Status == SentinelCommitments.Open && row.DueUnixMs != null).OrderBy(row => row.Id).ToListAsync(ct);
        var told = 0;
        foreach (var row in open)
        {
            var overdue = SentinelCommitments.IsOverdue(row, now) && row.OverdueNoticeAt is null;
            var soon = !overdue && SentinelCommitments.IsDueSoon(row, now) && row.DueNoticeAt is null;
            if (!overdue && !soon) continue;
            if (overdue) { row.OverdueNoticeAt = now; row.DueNoticeAt ??= now; }
            else row.DueNoticeAt = now;
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(new SentinelEventInput(overdue ? SentinelTriggers.CommitmentOverdue : SentinelTriggers.CommitmentDue,
                $"commitment-{(overdue ? "overdue" : "due")}:{row.Id:N}:{row.DueUnixMs}", row.OwnerUsername,
                (overdue ? "Overdue: " : "Due soon: ") + row.What, SentinelCommitments.Describe(row, zone), SentinelCommitments.Link), ct);
            notices.Notify(row.OwnerUsername, SentinelRoutineRunner.CommitmentNotice(row, overdue, zone));
            told++;
        }
        return told;
    }
}
