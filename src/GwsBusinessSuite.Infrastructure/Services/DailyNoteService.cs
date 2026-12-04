using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class DailyNoteService(IAppDbContext db, IWikiService wikiService, TimeProvider timeProvider) : IDailyNoteService
{
    public Task<WikiPage> OpenOrCreateAsync(DateOnly date, string performedBy, CancellationToken cancellationToken = default) =>
        OpenOrCreatePeriodAsync(DailyNotePeriods.Day, date, performedBy, cancellationToken);

    public async Task<WikiPage> OpenOrCreatePeriodAsync(string period, DateOnly date, string performedBy, CancellationToken cancellationToken = default)
    {
        if (period is not (DailyNotePeriods.Day or DailyNotePeriods.Week or DailyNotePeriods.Month))
            throw new ArgumentException("Choose a day, week or month note.", nameof(period));
        var isDay = period == DailyNotePeriods.Day;
        var key = DailyNotes.SystemKeyFor(period, date);
        var existing = await SentinelPersonalPages.FindAsync(db, key, performedBy, cancellationToken);
        if (existing is not null)
        {
            if (existing.TrashedAt is not null)
            {
                await wikiService.RestorePageAsync(existing.Id, performedBy, cancellationToken);
                existing.TrashedAt = null;
            }
            return existing;
        }

        var folder = await EnsureFolderAsync(performedBy, cancellationToken);
        // The daily-note template is for days; week and month notes start empty.
        var template = !isDay ? null : await db.SentinelPageTemplates.AsNoTracking()
            .OrderBy(item => item.Id)
            .FirstOrDefaultAsync(item => item.UseForDailyNotes, cancellationToken);
        // Fresh block ids, as SentinelTemplateService.CreatePageAsync does, so no two days share one.
        var blocks = template is null
            ? []
            : WikiBlockJson.ParseBlocks(template.BlocksJson).Select(block => block with { Id = Guid.NewGuid() }).ToList();

        var created = await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            Title = DailyNotes.TitleFor(period, date),
            Icon = template?.Icon ?? (isDay ? "📅" : period == DailyNotePeriods.Week ? "🗓️" : "📆"),
            CoverImageUrl = template?.CoverImageUrl,
            ParentWikiPageId = folder.Id,
            BlocksJson = WikiBlockJson.Serialize(blocks)
        }, performedBy, cancellationToken: cancellationToken);

        var page = await db.WikiPages.FirstAsync(item => item.Id == created.Id, cancellationToken);
        page.SystemKey = SentinelPersonalPages.KeyFor(key, performedBy);
        await db.SaveChangesAsync(cancellationToken);
        return page;
    }

    public async Task<WikiPage> AppendAsync(
        DateOnly date,
        string title,
        string markdownBody,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var page = await OpenOrCreateAsync(date, performedBy, cancellationToken);
        if (page.LockedBy is not null)
            throw new SentinelPageLockedException("Today's daily note is locked, so nothing can be added to it - unlock it in Sentinel, or save to a new page.");
        var blocks = WikiBlockJson.ParseBlocks(page.BlocksJson).ToList();
        var heading = $"{timeProvider.GetLocalNow():HH:mm} {(string.IsNullOrWhiteSpace(title) ? "Note" : title.Trim())}";
        blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Heading3, 0, [new WikiRichTextSpan(heading)], new Dictionary<string, string>()));
        blocks.AddRange(WikiBlockJson.FromMarkdown(markdownBody));

        return await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            WikiPageId = page.Id,
            Title = page.Title,
            Slug = page.Slug,
            Icon = page.Icon,
            CoverImageUrl = page.CoverImageUrl,
            ParentWikiPageId = page.ParentWikiPageId,
            IsFullWidth = page.IsFullWidth,
            FontStyle = page.FontStyle,
            ExpectedContentVersion = page.ContentVersion,
            BaseBlocksJson = page.BlocksJson,
            BlocksJson = WikiBlockJson.Serialize(blocks)
        }, performedBy, cancellationToken: cancellationToken);
    }

    public async Task<WikiPage> AddTaskAsync(DateOnly date, string text, string performedBy, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Write the task first.", nameof(text));
        var page = await OpenOrCreateAsync(date, performedBy, cancellationToken);
        if (page.LockedBy is not null)
            throw new SentinelPageLockedException("This daily note is locked, so nothing can be added to it - unlock it in Sentinel first.");
        var blocks = WikiBlockJson.ParseBlocks(page.BlocksJson).ToList();
        blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.ToDo, 0,
            [new WikiRichTextSpan(text.Trim() + " "), DailyNotes.DateChip(date)],
            new Dictionary<string, string> { ["checked"] = "false" }));
        return await SaveBlocksAsync(page, blocks, performedBy, cancellationToken);
    }

    public async Task<WikiPage> CreateLinkedPageAsync(DateOnly date, string title, string performedBy, CancellationToken cancellationToken = default)
    {
        var day = await OpenOrCreateAsync(date, performedBy, cancellationToken);
        var created = await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim(),
            ParentWikiPageId = day.Id,
            BlocksJson = WikiBlockJson.Serialize(
            [
                new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [DailyNotes.DateChip(date)], new Dictionary<string, string>())
            ])
        }, performedBy, cancellationToken: cancellationToken);
        return await db.WikiPages.FirstAsync(page => page.Id == created.Id, cancellationToken);
    }

    private async Task<WikiPage> SaveBlocksAsync(WikiPage page, IReadOnlyList<WikiBlock> blocks, string performedBy, CancellationToken cancellationToken) =>
        await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            WikiPageId = page.Id,
            Title = page.Title,
            Slug = page.Slug,
            Icon = page.Icon,
            CoverImageUrl = page.CoverImageUrl,
            ParentWikiPageId = page.ParentWikiPageId,
            IsFullWidth = page.IsFullWidth,
            FontStyle = page.FontStyle,
            ExpectedContentVersion = page.ContentVersion,
            BaseBlocksJson = page.BlocksJson,
            BlocksJson = WikiBlockJson.Serialize(blocks)
        }, performedBy, cancellationToken: cancellationToken);

    // Found by SystemKey, like QuickNoteService's folder.
    private async Task<WikiPage> EnsureFolderAsync(string performedBy, CancellationToken cancellationToken)
    {
        var existing = await SentinelPersonalPages.FindAsync(db, DailyNotes.FolderSystemKey, performedBy, cancellationToken);
        if (existing is not null)
        {
            if (existing.TrashedAt is not null)
            {
                await wikiService.RestorePageAsync(existing.Id, performedBy, cancellationToken);
                existing.TrashedAt = null;
            }
            return existing;
        }

        var created = await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            Title = "Daily notes",
            Icon = "🗓️",
            BlocksJson = WikiBlockJson.Serialize(
            [
                new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0,
                    [new WikiRichTextSpan("One page per day. Open today's with the Today button or Cmd/Ctrl+Shift+D.")],
                    new Dictionary<string, string>())
            ])
        }, performedBy, cancellationToken: cancellationToken);

        var folder = await db.WikiPages.FirstAsync(page => page.Id == created.Id, cancellationToken);
        folder.SystemKey = SentinelPersonalPages.KeyFor(DailyNotes.FolderSystemKey, performedBy);
        await db.SaveChangesAsync(cancellationToken);
        return folder;
    }
}
