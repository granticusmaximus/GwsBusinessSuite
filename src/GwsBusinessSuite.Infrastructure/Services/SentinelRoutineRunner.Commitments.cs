using System.Security.Cryptography;
using System.Text;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.Infrastructure.Services;

// Commitments that come due or go overdue (12-12-26, SentinelGPT operator plan 1.2) reach the bell and
// the phone the same way routines do: Ran, and RecentRunsAsync for a bell opened later.
public sealed partial class SentinelRoutineRunner
{
    public void Notify(string username, InboxItem item) => Ran?.Invoke(SentinelCommandLibrary.Owner(username), item);

    private async Task<IEnumerable<(DateTimeOffset At, InboxItem Item)>> CommitmentNoticesAsync(IAppDbContext db, string owner, DateTimeOffset since, CancellationToken ct)
    {
        var rows = await db.SentinelCommitments.AsNoTracking()
            .Where(row => row.OwnerUsername == owner && row.Status == SentinelCommitments.Open && (row.DueNoticeAt != null || row.OverdueNoticeAt != null))
            .OrderBy(row => row.Id).ToListAsync(ct);
        var zone = time.LocalTimeZone;
        return rows.SelectMany(row => new[]
            {
                row.OverdueNoticeAt is { } overdue && overdue >= since ? (At: overdue, Item: CommitmentNotice(row, overdue: true, zone)) : default,
                row.OverdueNoticeAt is null && row.DueNoticeAt is { } due && due >= since ? (At: due, Item: CommitmentNotice(row, overdue: false, zone)) : default
            })
            .Where(entry => entry.Item is not null);
    }

    // The overdue notice is a separate bell entry from the due-soon one, so dismissing one doesn't hide the other.
    public static InboxItem CommitmentNotice(SentinelCommitment row, bool overdue, TimeZoneInfo zone) => new(
        "sentinelgpt", overdue ? Derived(row.Id, "overdue") : Derived(row.Id, "due"),
        (overdue ? "Overdue: " : "Due soon: ") + row.What,
        SentinelCommitments.Describe(row, zone), false, (overdue ? row.OverdueNoticeAt : row.DueNoticeAt) ?? row.CreatedAt,
        SentinelCommitments.Link);

    private static Guid Derived(Guid id, string salt) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"{id:N}:{salt}")));

    private async Task<IEnumerable<(DateTimeOffset At, InboxItem Item)>> CommitmentNoticesAsync(string owner, DateTimeOffset since, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await CommitmentNoticesAsync(scope.ServiceProvider.GetRequiredService<IAppDbContext>(), owner, since, ct)).ToList();
    }
}
