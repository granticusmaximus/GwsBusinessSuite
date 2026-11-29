using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// 28-11-26 (Grant): mind maps became Sentinel pages. Each old Mind Maps document is copied once into
// its owner's own "Mind maps" folder (one per person, SentinelPersonalPages) as a full-width page
// whose only block is the map, through the wiki's own save, so it is private to its owner like any
// Sentinel page. The old row keeps its data and points at the page (MigratedToWikiPageId).
public sealed class MindMapPageMigrator(IAppDbContext db, IWikiService wiki, ILogger<MindMapPageMigrator> logger)
{
    public const string FolderSystemKey = "mind-maps";

    // Copies every map not yet copied (one person's, or everyone's). Returns how many were copied.
    public async Task<int> MigrateAsync(string? username = null, CancellationToken cancellationToken = default)
    {
        var owner = username?.Trim().ToLowerInvariant();
        var maps = await db.MindMaps
            .Where(map => map.MigratedToWikiPageId == null && (owner == null || map.OwnerUsername == owner))
            .OrderBy(map => map.OwnerUsername).ThenBy(map => map.SortOrder).ThenBy(map => map.Id)
            .ToListAsync(cancellationToken);
        if (maps.Count == 0) return 0;

        var accounts = await db.AppUsers.AsNoTracking().Select(user => user.Username).ToListAsync(cancellationToken);
        var copied = 0;
        foreach (var group in maps.GroupBy(map => map.OwnerUsername))
        {
            // The account's own spelling: Sentinel compares a page's owner with it.
            var person = accounts.FirstOrDefault(name => string.Equals(name, group.Key, StringComparison.OrdinalIgnoreCase)) ?? group.Key;
            var folder = await EnsureFolderAsync(person, cancellationToken);
            foreach (var map in group)
            {
                string doc;
                try { doc = SentinelMindMap.NormalizeDoc(string.IsNullOrWhiteSpace(map.TreeJson) || map.TreeJson == "{}" ? null : map.TreeJson); }
                catch (InvalidOperationException ex)
                {
                    logger.LogWarning(ex, "Mind map {MindMapId} ({Title}) couldn't be copied to Sentinel.", map.Id, map.Title);
                    continue;
                }
                var block = SentinelMindMap.Normalize(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.MindMap, 0, [],
                    new Dictionary<string, string> { ["doc"] = doc }));
                var page = await wiki.SavePageAsync(new WikiPageEditorModel
                {
                    Title = string.IsNullOrWhiteSpace(map.Title) ? "Mind map" : map.Title,
                    Icon = "🧠",
                    ParentWikiPageId = folder.Id,
                    IsFullWidth = true,
                    BlocksJson = WikiBlockJson.Serialize([block])
                }, person, cancellationToken: cancellationToken);
                map.MigratedToWikiPageId = page.Id;
                await db.SaveChangesAsync(cancellationToken);
                copied++;
            }
        }
        if (copied > 0) logger.LogInformation("Copied {Count} mind map(s) into Sentinel.", copied);
        return copied;
    }

    // The person's "Mind maps" folder, made the first time.
    public async Task<WikiPage> EnsureFolderAsync(string username, CancellationToken cancellationToken = default)
    {
        var existing = await SentinelPersonalPages.FindAsync(db, FolderSystemKey, username, cancellationToken);
        if (existing is not null)
        {
            if (existing.TrashedAt is not null)
            {
                await wiki.RestorePageAsync(existing.Id, username, cancellationToken);
                existing.TrashedAt = null;
            }
            return existing;
        }
        var created = await wiki.SavePageAsync(new WikiPageEditorModel
        {
            Title = "Mind maps",
            Icon = "🧠",
            BlocksJson = WikiBlockJson.Serialize(
            [
                new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0,
                    [new WikiRichTextSpan("Your mind maps. Make a new one from the new-page menu (Mind map), or type /mindmap in any page.")],
                    new Dictionary<string, string>())
            ])
        }, username, cancellationToken: cancellationToken);
        var folder = await db.WikiPages.FirstAsync(page => page.Id == created.Id, cancellationToken);
        folder.SystemKey = SentinelPersonalPages.KeyFor(FolderSystemKey, username);
        await db.SaveChangesAsync(cancellationToken);
        return folder;
    }
}

// Copies any old mind maps into Sentinel shortly after start-up (once; MigrateAsync skips copied ones).
public sealed class MindMapPageMigrationBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<MindMapPageMigrationBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<MindMapPageMigrator>().MigrateAsync(null, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Copying mind maps into Sentinel failed; it runs again at the next start, or when Mind maps is opened.");
        }
    }
}
