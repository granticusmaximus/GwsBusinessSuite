using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services;

// SEC EDGAR (15-12-26): the SEC asks automated requests to name a contact address, and until one was
// set in SecEdgar:ContactEmail the 8-K feed and People search's EDGAR source stayed off. With none
// set, the business's own published contact address is used: the site's form-notification address
// (Settings > Site), the address people already write to. SecEdgar:ContactEmail still wins.
public sealed class SecEdgarContactFromSite(
    IDbContextFactory<ApplicationDbContext> factory,
    ILogger<SecEdgarContactFromSite> logger) : IPostConfigureOptions<SecEdgarOptions>
{
    public void PostConfigure(string? name, SecEdgarOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ContactEmail)) return;
        try
        {
            using var db = factory.CreateDbContext();
            options.ContactEmail = Pick(db.CmsSites.AsNoTracking().OrderBy(site => site.Id).Select(site => site.FormNotificationEmail).ToList());
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or DbUpdateException)
        {
            logger.LogInformation(ex, "SEC EDGAR: the site's contact address couldn't be read; EDGAR stays off until SecEdgar__ContactEmail is set.");
        }
    }

    // The first address that looks like one.
    internal static string? Pick(IEnumerable<string?> addresses) =>
        addresses.Select(a => a?.Trim()).FirstOrDefault(a => a is { Length: > 3 } && a.IndexOf('@') > 0 && a.IndexOf('@') < a.Length - 1 && !a.Contains(' '));
}
