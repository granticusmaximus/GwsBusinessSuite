using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// F-626 relevant file discovery (03-12-26): files linked from the pages a person can see in the
// open workspace. The caller passes pages already filtered by access and workspace, so a file
// shows only through a page its viewer can open (the file route checks the same way).
public sealed class SentinelHomeService(IAppDbContext db) : ISentinelHomeService
{
    private const int MaxPagesScanned = 2000;

    public async Task<IReadOnlyList<SentinelHomeFile>> RecentFilesAsync(IReadOnlyCollection<Guid> pageIds, int take = 8, CancellationToken cancellationToken = default)
    {
        if (pageIds.Count == 0 || take <= 0) return [];
        var ids = pageIds.Take(MaxPagesScanned).ToList();
        var files = await db.SentinelImportedFiles.AsNoTracking()
            .Select(file => new { file.Id, file.FileName, file.ContentType, file.SizeBytes, file.CreatedAt, file.CreatedBy })
            .ToListAsync(cancellationToken);
        if (files.Count == 0) return [];
        var pages = await db.WikiPages.AsNoTracking()
            .Where(page => ids.Contains(page.Id) && page.TrashedAt == null)
            .Select(page => new { page.Id, page.Title, page.BlocksJson })
            .ToListAsync(cancellationToken);
        var found = new List<SentinelHomeFile>();
        foreach (var file in files)
        {
            var text = file.Id.ToString();
            var page = pages.FirstOrDefault(item => item.BlocksJson.Contains(text, StringComparison.OrdinalIgnoreCase));
            if (page is null) continue;
            found.Add(new SentinelHomeFile(file.Id, file.FileName, file.ContentType, file.SizeBytes, file.CreatedAt, file.CreatedBy, page.Id,
                string.IsNullOrWhiteSpace(page.Title) ? "Untitled" : page.Title));
        }
        // SQLite can't order by a DateTimeOffset, so the newest are picked here.
        return found.OrderByDescending(file => file.AddedAt.UtcTicks).Take(take).ToList();
    }
}
