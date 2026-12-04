using System.Runtime.CompilerServices;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GwsBusinessSuite.Infrastructure.Data;

// Boards K6, live updates: notes which Sentinel databases a save touches (rows, properties, board
// settings) and tells WikiDatabaseChangeNotifier once the save has gone through. One save hook
// covers every writer - the board, Sentinel's views, workflows, recurring rows - without
// instrumenting each one. A failed save publishes nothing.
// Live page trees (03-12-26): the same hook tells SentinelTreeChangeNotifier when a page or
// database is added, renamed, moved, trashed or deleted, or a share on one changes, so every open
// Sentinel window and the standalone apps follow along. A database's own title, place or trash
// state is also a change to that database, so open boards and the boards list follow it.
public sealed class WikiDatabaseChangeInterceptor(WikiDatabaseChangeNotifier notifier, SentinelTreeChangeNotifier? treeNotifier = null) : SaveChangesInterceptor
{
    private sealed record Pending(Guid DatabaseId, Guid? RowId, Guid? ParentRowId, string? Actor);
    private sealed record TreePending(Guid? PageId, Guid? DatabaseId, string? Actor);

    // A page or database body save (content, cover, properties) isn't a change to the tree.
    private static readonly HashSet<string> TreeProperties =
    [
        nameof(WikiPage.Title), nameof(WikiPage.Icon), nameof(WikiPage.ParentWikiPageId), nameof(WikiPage.SortOrder),
        nameof(WikiPage.TrashedAt), nameof(WikiDatabase.IsLocked), nameof(WikiPage.CreatedBy), nameof(WikiPage.ArchivedAt), nameof(WikiPage.WorkspaceId)
    ];

    private readonly ConditionalWeakTable<DbContext, List<Pending>> _pending = new();
    private readonly ConditionalWeakTable<DbContext, List<TreePending>> _treePending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is { } context) Collect(context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context) Collect(context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is { } context) Flush(context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context) Flush(context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is { } context) { _pending.Remove(context); _treePending.Remove(context); }
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context) { _pending.Remove(context); _treePending.Remove(context); }
        return Task.CompletedTask;
    }

    private void Collect(DbContext context)
    {
        var changed = new List<Pending>();
        var tree = new List<TreePending>();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            switch (entry.Entity)
            {
                case WikiDatabaseRow row:
                    // A row only re-sorted (its column took a card) isn't a change to it.
                    var reordered = entry.State == EntityState.Modified && entry.Properties
                        .Where(property => property.IsModified)
                        .All(property => property.Metadata.Name is nameof(WikiDatabaseRow.SortOrder) or nameof(WikiDatabaseRow.UpdatedAt) or nameof(WikiDatabaseRow.UpdatedBy));
                    changed.Add(new Pending(row.WikiDatabaseId, reordered ? null : row.Id, reordered ? null : row.ParentRowId, row.UpdatedBy));
                    break;
                case WikiDatabaseProperty property:
                    changed.Add(new Pending(property.WikiDatabaseId, null, null, property.UpdatedBy));
                    break;
                case KanbanBoardSettings settings:
                    changed.Add(new Pending(settings.WikiDatabaseId, null, null, settings.UpdatedBy));
                    break;
                case WikiPage page when TreeChange(entry):
                    tree.Add(new TreePending(page.Id, null, page.UpdatedBy ?? page.CreatedBy));
                    break;
                case WikiDatabase database when TreeChange(entry):
                    tree.Add(new TreePending(null, database.Id, database.UpdatedBy ?? database.CreatedBy));
                    changed.Add(new Pending(database.Id, null, null, database.UpdatedBy ?? database.CreatedBy));
                    break;
                case SentinelResourcePermission permission:
                    tree.Add(permission.IsDatabase
                        ? new TreePending(null, permission.TargetId, permission.UpdatedBy ?? permission.CreatedBy)
                        : new TreePending(permission.TargetId, null, permission.UpdatedBy ?? permission.CreatedBy));
                    if (permission.IsDatabase) changed.Add(new Pending(permission.TargetId, null, null, permission.UpdatedBy ?? permission.CreatedBy));
                    break;
            }
        }
        if (changed.Count > 0)
            _pending.AddOrUpdate(context, _pending.TryGetValue(context, out var earlier) ? [.. earlier, .. changed] : changed);
        if (tree.Count > 0 && treeNotifier is not null)
            _treePending.AddOrUpdate(context, _treePending.TryGetValue(context, out var earlierTree) ? [.. earlierTree, .. tree] : tree);
    }

    private static bool TreeChange(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry) =>
        entry.State is EntityState.Added or EntityState.Deleted
        || entry.Properties.Any(property => property.IsModified && TreeProperties.Contains(property.Metadata.Name));

    private void Flush(DbContext context)
    {
        if (treeNotifier is not null && _treePending.TryGetValue(context, out var tree))
        {
            _treePending.Remove(context);
            treeNotifier.Publish(
                tree.Select(item => item.PageId).OfType<Guid>().Distinct().ToList(),
                tree.Select(item => item.DatabaseId).OfType<Guid>().Distinct().ToList(),
                tree.Select(item => item.Actor).LastOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "someone",
                context);
        }
        if (!_pending.TryGetValue(context, out var changed)) return;
        _pending.Remove(context);
        foreach (var database in changed.GroupBy(item => item.DatabaseId))
        {
            var actor = database.Select(item => item.Actor).LastOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "someone";
            notifier.Publish(
                database.Key,
                database.Select(item => item.RowId).OfType<Guid>().Distinct().ToList(),
                database.Select(item => item.ParentRowId).OfType<Guid>().Distinct().ToList(),
                actor,
                context);
        }
    }
}
