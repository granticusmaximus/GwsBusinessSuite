using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// The two switches on the Memory sheet (29-11-26, the Mac tab's redesign): whether SentinelGPT saves
// lasting facts without being asked, and whether a new message recalls earlier chats. Each person's
// own; with no row saved, both are on.
public static class SentinelMemorySettings
{
    public sealed record Values(bool RememberFacts, bool RecallChats)
    {
        public static Values Default { get; } = new(true, true);
    }

    public static async Task<Values> GetAsync(IAppDbContext db, string username, CancellationToken cancellationToken = default)
    {
        var owner = Owner(username);
        var row = await db.SentinelAgentPreferences.AsNoTracking()
            .Where(preference => preference.OwnerUsername == owner)
            .OrderBy(preference => preference.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? Values.Default : new Values(row.RememberFacts, row.RecallChats);
    }

    public static async Task<Values> SaveAsync(IAppDbContext db, string username, bool rememberFacts, bool recallChats, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var owner = Owner(username);
        var row = await db.SentinelAgentPreferences
            .Where(preference => preference.OwnerUsername == owner)
            .OrderBy(preference => preference.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            row = new SentinelAgentPreference { OwnerUsername = owner, CreatedAt = now, CreatedBy = owner };
            db.SentinelAgentPreferences.Add(row);
        }
        else
        {
            row.UpdatedAt = now;
            row.UpdatedBy = owner;
        }
        row.RememberFacts = rememberFacts;
        row.RecallChats = recallChats;
        await db.SaveChangesAsync(cancellationToken);
        return new Values(rememberFacts, recallChats);
    }

    private static string Owner(string username) => username.Trim().ToLowerInvariant();
}
