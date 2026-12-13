using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The account owner's own mailbox, as a last way to send the app's account and notice emails
// (password links, security and privacy notices, notification emails) when nothing else is set
// up: no app mail account, no SMTP in .env, no Google connection (13-12-26, Grant: mail must work
// with nothing for him to do). Only ever the owner's mailbox, never another person's, and only
// for those emails (IMailTransport.SendNoticeAsync); campaigns, alerts and the rest don't use it.
// A snapshot like AppMailAccount, reloaded with it (MailTransport.RefreshGmailStatusAsync).
public sealed class OwnerMailbox(IServiceScopeFactory? scopeFactory = null, AppOwnerSetting? ownerSetting = null, ILogger<OwnerMailbox>? logger = null)
{
    private volatile AppMailAccountOptions? _current;

    public AppMailAccountOptions? Current => _current;

    public void Set(AppMailAccountOptions? mailbox) => _current = mailbox;

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (scopeFactory is null) return;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var owner = await AppOwner.ResolveAsync(db, ownerSetting?.ConfiguredUsername, cancellationToken);
            if (owner is null)
            {
                Set(null);
                return;
            }
            var mailboxes = await db.MailAccounts.AsNoTracking()
                .Where(account => account.Username == owner && account.SmtpHost != "" && account.PasswordProtected != "")
                .ToListAsync(cancellationToken);
            // SQLite can't order DateTimeOffset: the one used last wins, sorted here.
            var mailbox = mailboxes
                .Where(account => account.Address.Contains('@'))
                .OrderByDescending(account => (account.LastUsedAt ?? account.CreatedAt).ToUnixTimeMilliseconds())
                .FirstOrDefault();
            if (mailbox is null)
            {
                Set(null);
                return;
            }
            var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
            Set(new AppMailAccountOptions
            {
                Host = mailbox.SmtpHost,
                Port = mailbox.SmtpPort,
                Security = mailbox.SmtpSecurity,
                Username = mailbox.LoginUsername.Length > 0 ? mailbox.LoginUsername : mailbox.Address,
                Password = protector.Unprotect(mailbox.PasswordProtected),
                FromAddress = mailbox.Address
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Couldn't load the account owner's mailbox for account emails.");
        }
    }
}
