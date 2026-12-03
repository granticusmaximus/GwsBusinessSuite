using System.ComponentModel.DataAnnotations;

namespace GwsBusinessSuite.Application.Wiki;

public sealed class WikiPageEditorModel
{
    public Guid? WikiPageId { get; set; }

    // Required for updates and ignored for creates. A stale value produces
    // WikiPageConcurrencyException instead of silently overwriting another editor.
    public long ExpectedContentVersion { get; set; }

    [Required]
    public string Title { get; set; } = string.Empty;

    public string Slug { get; set; } = string.Empty;

    public string BlocksJson { get; set; } = "[]";

    // Snapshot loaded when editing began. On a stale save the service uses it for a
    // block-id three-way merge, allowing independent block edits to merge automatically.
    public string? BaseBlocksJson { get; set; }

    public string? Icon { get; set; }

    public string? CoverImageUrl { get; set; }

    public Guid? ParentWikiPageId { get; set; }

    public bool IsFullWidth { get; set; }

    public string? FontStyle { get; set; }
    // F-232 / F-235 / F-236 style settings. Null keeps what the page has, so the many callers that
    // rebuild this model from a page never reset them; only the page's style menu sends them.
    public bool? IsSmallText { get; set; }
    public bool? HideDiscussions { get; set; }
    public bool? ShowOutline { get; set; }
    // The editor's sign-in session ("sid" claim, set server-side). Saving a locked page needs a
    // live unlock for the person saving in this session (see SentinelPageLock).
    public string? LockSessionId { get; set; }
}

public sealed record WikiPageConflictSnapshot(
    Guid WikiPageId,
    long ExpectedContentVersion,
    long CurrentContentVersion,
    string CurrentTitle,
    string CurrentBlocksJson,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy);

public sealed class WikiPageConcurrencyException(WikiPageConflictSnapshot conflict)
    : InvalidOperationException("This Sentinel page changed after you opened it. Your local draft has not been discarded.")
{
    public WikiPageConflictSnapshot Conflict { get; } = conflict;
}

// One row per save, bounded to WikiService.MaxRevisionsPerPage (oldest trimmed on write) -
// a DB-snapshot equivalent of CmsPageRevision, replacing the old unbounded git-log history.
public sealed class WikiRevisionView
{
    public Guid Id { get; init; }
    public int RevisionNumber { get; init; }
    public string Label { get; init; } = string.Empty;
    public string AuthorName { get; init; } = string.Empty;
    public DateTimeOffset When { get; init; }
}

// Returned to wiki-block-editor.js's [[ ]] autocomplete - carries the page id alongside the
// title so the JS side can insert a wikilink:{id} href directly, with no second round-trip
// to resolve an id from the chosen title.
public sealed record WikiLinkSuggestion(Guid Id, string Title, string? Icon = null, string? Alias = null);
