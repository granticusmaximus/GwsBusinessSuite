// Notion-style block editor for the Wiki. Follows automation-editor.js's shape (ES module,
// DotNetObjectReference, Pointer Events for drag) rather than the CMS Builder's iframe +
// postMessage bridge - that one exists specifically because the CMS canvas previews the live
// public-render route in an iframe; the Wiki editor has no such constraint, so the simpler
// same-document pattern applies.
//
// The DOM here is the source of truth while a page is being edited (JS owns it); Blazor only
// receives a serialized snapshot via OnBlocksChanged (mirroring the existing
// OnMarkdownChanged callback shape) and persists it on explicit Save, same as before.

const states = new WeakMap();
const HISTORY_STORAGE_PREFIX = 'sentinel:block-history:v1:';
const DRAFT_STORAGE_PREFIX = 'sentinel:block-draft:v1:';
const MAX_PERSISTED_HISTORY_CHARS = 1_500_000;
const MAX_PERSISTED_DRAFT_CHARS = 1_500_000;
const MAX_DRAFT_AGE_MS = 14 * 24 * 60 * 60 * 1000;
const SENTINEL_PAGE_DRAG_TYPE = 'application/x-gws-sentinel-page';
let suggestionMenuSequence = 0;
let tabEditorSequence = 0;

// Grouped and labeled to match Notion's own "+"//" menu taxonomy (Basic Blocks / Media Blocks /
// Database Inline / Full Page / Advanced & Inline Blocks) rather than this editor's earlier,
// looser grouping - see the "+" button feature request this mirrors.
const BLOCK_TYPES = [
    { type: 'paragraph', label: 'Text', icon: '¶', group: 'Basic blocks', description: 'Start writing with plain text.', keywords: 'paragraph' },
    { type: '__create_page', label: 'Page', icon: '📄', group: 'Basic blocks', description: 'Create a new nested sub-page and open it.', keywords: 'page subpage new document' },
    { type: 'to_do', label: 'To-do list', icon: '☑', group: 'Basic blocks', description: 'Text with a clickable checkbox next to it.', keywords: 'task checkbox' },
    { type: 'heading_1', label: 'Heading 1', icon: 'H1', group: 'Basic blocks', description: 'Large section heading.', keywords: 'title' },
    { type: 'heading_2', label: 'Heading 2', icon: 'H2', group: 'Basic blocks', description: 'Medium section heading.', keywords: 'subtitle' },
    { type: 'heading_3', label: 'Heading 3', icon: 'H3', group: 'Basic blocks', description: 'Small section heading.', keywords: 'subtitle' },
    { type: 'table', label: 'Table', icon: '▦', group: 'Basic blocks', description: 'A simple, standalone text table layout.', keywords: 'grid rows columns' },
    { type: 'bulleted_list_item', label: 'Bulleted list', icon: '•', group: 'Basic blocks', description: 'Create a simple bulleted list.', keywords: 'unordered' },
    { type: 'numbered_list_item', label: 'Numbered list', icon: '1.', group: 'Basic blocks', description: 'Create an ordered list.', keywords: 'ordered' },
    { type: 'toggle', label: 'Toggle list', icon: '▸', group: 'Basic blocks', description: 'Arrows that expand or collapse nested content.', keywords: 'details collapse' },
    { type: 'quote', label: 'Quote', icon: '❝', group: 'Basic blocks', description: 'Large text offset with a vertical accent line.', keywords: 'blockquote' },
    { type: 'divider', label: 'Divider', icon: '—', group: 'Basic blocks', description: 'A thin horizontal line to separate visual space.', keywords: 'rule separator' },
    { type: '__link_to_page', label: 'Link to page', icon: '🔗', group: 'Basic blocks', description: 'Creates a shortcut link to another existing page.', keywords: 'link page shortcut wikilink' },
    { type: 'callout', label: 'Callout', icon: '💡', group: 'Basic blocks', description: 'Text boxed within a light background banner with a custom icon.', keywords: 'notice aside' },
    { type: 'image', label: 'Image', icon: '🖼', group: 'Media', description: 'Uploads or embeds pictures, GIFs, or stock imagery.', keywords: 'photo picture' },
    { type: 'embed', label: 'Web bookmark', icon: '🔖', group: 'Media', description: 'Creates a neat preview card for web links.', keywords: 'embed url bookmark' },
    { type: 'video', label: 'Video', icon: '🎬', group: 'Media', description: 'Uploads or embeds video streams like YouTube or Vimeo.', keywords: 'movie mp4 youtube vimeo' },
    { type: 'audio', label: 'Audio', icon: '🎧', group: 'Media', description: 'Uploads or links to audio recordings or Spotify playlists.', keywords: 'music sound mp3 podcast spotify' },
    { type: 'pdf', label: 'PDF', icon: '📕', group: 'Media', description: 'Embeds a viewable PDF document.', keywords: 'document viewer' },
    { type: 'file', label: 'File', icon: '📎', group: 'Media', description: 'Uploads and saves data downloads directly into your workspace.', keywords: 'attachment download upload' },
    { type: 'code', label: 'Code', icon: '</>', group: 'Media', description: 'A dedicated block for formatting code snippets across languages.', keywords: 'preformatted' },
    { type: 'inline_database', label: 'Table view', icon: '▦', group: 'Database inline / full page', description: 'Data displayed in a grid of rows and columns.', keywords: 'database data collection table grid' },
    { type: 'linked_database', label: 'Linked database', icon: '▤', group: 'Database inline / full page', description: 'Show an existing database view.', keywords: 'database data view' },
    { type: '__create_database', label: 'New database', icon: '🗄️', group: 'Database inline / full page', description: 'Create a new database nested here and open it.', keywords: 'database table collection new board gallery list calendar timeline' },
    { type: '__columns_2', label: '2-column section', icon: '▥', group: 'Layout sections', description: 'Two equal columns that can hold text or widgets.', keywords: 'columns layout section two' },
    { type: '__columns_3', label: '3-column section', icon: '▥', group: 'Layout sections', description: 'Three equal columns that can hold text or widgets.', keywords: 'columns layout section three' },
    { type: '__columns_sidebar_left', label: 'Left sidebar section', icon: '▥', group: 'Layout sections', description: 'A narrow left column and a wide content column.', keywords: 'columns layout section sidebar left' },
    { type: '__columns_sidebar_right', label: 'Right sidebar section', icon: '▥', group: 'Layout sections', description: 'A wide content column and a narrow right column.', keywords: 'columns layout section sidebar right' },
    { type: 'tab', label: 'Tabs', icon: '▤', group: 'Layout sections', description: 'Organize content into switchable tabs.', keywords: 'tabbed container panes' },
    { type: 'table_of_contents', label: 'Table of contents', icon: '☷', group: 'Advanced & inline blocks', description: 'Auto-generates a list of jump links using your page headings.', keywords: 'outline headings' },
    { type: 'search', label: 'Search results', icon: '🔎', group: 'Advanced & inline blocks', description: 'Lists the pages that match a search, kept up to date.', keywords: 'search query find results macro' },
    { type: 'html', label: 'Custom HTML', icon: '</>', group: 'Advanced & inline blocks', description: 'Your own HTML and script, shown in a sandboxed frame.', keywords: 'html embed widget code markup script iframe' },
    { type: 'equation', label: 'Block equation', icon: '∑', group: 'Advanced & inline blocks', description: 'Centers standard LaTeX scientific formulas.', keywords: 'math formula latex' },
    { type: 'diagram', label: 'Diagram', icon: '◇', group: 'Advanced & inline blocks', description: 'Flowcharts, sequence diagrams and more, written in Mermaid.', keywords: 'mermaid flowchart sequence chart graph gantt' },
    { type: 'canvas', label: 'Whiteboard', icon: '⬚', group: 'Advanced & inline blocks', description: 'An infinite board for sticky notes, shapes, arrows, drawing and page cards.', keywords: 'canvas whiteboard board draw sticky miro figjam' },
    { type: 'mindmap', label: 'Mind map', icon: '🧠', group: 'Advanced & inline blocks', description: 'Ideas branching out from one central topic.', keywords: 'mind map mindmap brainstorm tree ideas outline' },
    { type: 'synced_block', label: 'Synced block', icon: '↻', group: 'Advanced & inline blocks', description: 'Edits here update every duplicated copy of this block.', keywords: 'reusable' },
    { type: 'button', label: 'Button', icon: '▣', group: 'Advanced & inline blocks', description: 'Opens a link or runs an Automation workflow when clicked.', keywords: 'action link automation workflow' },
    { type: '__mention_person', label: 'Mention a person', icon: '@', group: 'Advanced & inline blocks', description: 'Inline flag for a coworker.', keywords: 'mention person user' },
    { type: 'breadcrumb', label: 'Breadcrumb', icon: '›', group: 'Advanced & inline blocks', description: 'Show this page’s location.', keywords: 'navigation path' },
    { type: '__live_contact', label: 'CRM contact', icon: '👤', group: 'Live business', description: 'A live card for a contact: status, open deals and tickets.', keywords: 'live crm contact customer client person' },
    { type: '__live_deal', label: 'Deal', icon: '💼', group: 'Live business', description: 'A live card for a deal: stage, value and close date.', keywords: 'live crm deal pipeline opportunity' },
    { type: '__live_ticket', label: 'Support ticket', icon: '🎫', group: 'Live business', description: 'A live card for a ticket: status, priority and replies.', keywords: 'live support ticket helpdesk' },
    { type: '__live_chart', label: 'BI chart', icon: '📊', group: 'Live business', description: 'A chart from your Business Intelligence dashboard.', keywords: 'live bi chart report metric dashboard analytics' },
    { type: '__live_calendar', label: 'Content calendar (week)', icon: '🗓', group: 'Live business', description: 'What is scheduled to publish this week.', keywords: 'live content calendar schedule week posts' },
    { type: '__live_time', label: 'Time tracking (week)', icon: '⏱', group: 'Live business', description: 'Hours logged this week, by contact.', keywords: 'live time tracking hours timesheet week' }
];
// Pseudo block types handled by their own commit branch in commitBlockPickerItem rather than
// convertBlockType - they don't change the current block's type, they navigate away to a newly
// created page/database (__create_*), open a second search menu in place (__link_to_page,
// __mention_person), turn the block into a live business block with its kind preset (__live_*),
// or splice in reusable content (dynamic __template_<id> entries added to
// the menu at open time from GetSuggestedBlockTemplates).
const CREATE_MENU_TYPES = new Set(['__create_page', '__create_database']);
const COLUMN_LAYOUT_TYPES = new Set(['__columns_2', '__columns_3', '__columns_sidebar_left', '__columns_sidebar_right']);
const MEDIA_TYPES = new Set(['image', 'embed', 'video', 'audio', 'pdf', 'file']);
const TEXTLESS_TYPES = new Set(['divider', 'page_link', 'linked_database', 'inline_database', 'breadcrumb', 'table_of_contents', ...MEDIA_TYPES]);
const RICH_TEXT_COLORS = ['gray', 'brown', 'orange', 'yellow', 'green', 'blue', 'purple', 'pink', 'red'];

// Page lock: drops this browser's stored draft and undo history for a page (its key as passed to
// initialize), so a locked page's text doesn't stay readable in local/session storage.
export function forgetStoredCopies(historyKey) {
    const key = normalizeHistoryKey(historyKey);
    if (!key) return;
    try { localStorage.removeItem(`${DRAFT_STORAGE_PREFIX}${key}`); } catch { /* storage may be unavailable */ }
    try { sessionStorage.removeItem(`${HISTORY_STORAGE_PREFIX}${key}`); } catch { /* storage may be unavailable */ }
}

export function initialize(container, dotNetRef, initialBlocksJson, historyKey = null) {
    dispose(container);
    const state = {
        container,
        dotNetRef,
        drag: null,
        notifyTimer: null,
        slashMenu: null,
        wikiLinkMenu: null,
        mentionMenu: null,
        activeSuggestionMenu: null,
        wikiLinkRequestId: 0,
        mentionRequestId: 0,
        inlineToolbar: null,
        blockSelectionToolbar: null,
        blockMenu: null,
        // Server-owned writing-action catalog, fetched lazily the first time the AI menu is
        // opened and cached for the life of the editor instance.
        writingActions: null,
        documentFormats: null,
        formatNotice: null,
        formatNoticeTimer: null,
        discussionCounts: new Map(),
        // In-memory only (not persisted) - one entry per debounced edit burst or structural
        // op, same granularity as OnBlocksChanged. Cleared whenever setBlocks replaces the
        // document wholesale (initial load, or a Blazor-driven external reload like revert),
        // since undoing past that boundary would fight the server's own source of truth.
        undoStack: [],
        redoStack: [],
        // Cross-block text selection - see "---- Cross-block selection ----" below. Native
        // Selection/Range can't span separate contentEditable elements (each block is its own),
        // so a drag/shift-click/shift-arrow that crosses a block boundary switches from the
        // browser's native in-block selection to this synthetic whole-block highlight instead.
        blockDragSelect: null,
        blockSelection: null,
        lastSnapshot: undefined,
        baseSnapshot: undefined,
        historyKey: normalizeHistoryKey(historyKey),
        lastCursorKey: null,
        isOffline: !navigator.onLine,
        offlineBanner: null,
        // Populated once per editor session (not re-fetched per keystroke) and merged into the
        // +//slash menu's "Suggested" group - see GetSuggestedBlockTemplates.
        suggestedBlockTemplates: []
    };
    states.set(container, state);
    setBlocks(container, initialBlocksJson, historyKey);
    dotNetRef.invokeMethodAsync('GetSuggestedBlockTemplates').then(templates => {
        state.suggestedBlockTemplates = (templates || []).map(template => ({
            type: `__template_${template.id}`,
            label: template.name,
            icon: '🧩',
            group: 'Suggested',
            description: `${template.blockCount} block${template.blockCount === 1 ? '' : 's'} · ${template.preview}`,
            keywords: `template suggested ${template.name}`
        }));
    }).catch(() => { /* circuit may be gone, or no templates yet - menu just skips the group */ });

    setUpGutterTooltips(container);
    container.addEventListener('pointerdown', event => onHandlePointerDown(state, event));
    container.addEventListener('pointermove', event => onHandlePointerMove(state, event));
    container.addEventListener('pointerup', event => onHandlePointerUp(state, event));
    container.addEventListener('pointercancel', event => onHandlePointerUp(state, event, true));
    // Right-click on a block opens its block menu at the pointer, as in Notion (Shift+right-click
    // keeps the browser's own menu).
    // macOS selects the word under a right-click before the menu event, so whether text was
    // already selected has to be read when the button goes down.
    container.addEventListener('mousedown', event => {
        if (event.button !== 2) return;
        const selection = window.getSelection();
        state.rightClickOnSelection = !!selection && !selection.isCollapsed
            && !!event.target.closest?.('.wiki-block')?.contains(selection.anchorNode);
    }, true);
    container.addEventListener('contextmenu', event => onBlockContextMenu(state, event));
    container.addEventListener('click', state.linkClickHandler = event => {
        // A parent page may contain only child-page cards. The large blank editor tail must still
        // behave like an editing surface: clicking it creates a paragraph instead of leaving the
        // page with no possible caret target.
        if (event.target === container && !state.locked && performance.now() > (state.ignoreTailClickUntil || 0)) {
            const created = createBlockElement(emptyBlock('paragraph'), state);
            container.appendChild(created);
            refreshBlockPresentation(container);
            focusBlock(created);
            notifyChanged(state);
            return;
        }
        const dateChip = event.target.closest?.('a[href^="datemention:"]');
        if (dateChip && container.contains(dateChip)) {
            event.preventDefault();
            event.stopPropagation();
            openDateReminderPanel(state, dateChip);
            return;
        }
        const anchor = wikiLinkAnchorFromEvent(event);
        if (!anchor) return;

        event.preventDefault();
        event.stopPropagation();
        if (performance.now() - (state.handleDragEndedAt || 0) < 400) return;
        const href = anchor.getAttribute('href');
        if (state.lastWikiLinkPointerNavigation?.href === href
            && performance.now() - state.lastWikiLinkPointerNavigation.at < 1000) {
            return;
        }
        navigateToWikiLink(state, anchor, event);
    });
    container.addEventListener('mouseup', state.selectionHandler = () => {
        if (!state.locked) showInlineToolbar(state);
        reportCursor(state);
    });
    container.addEventListener('keyup', state.selectionHandler);
    container.addEventListener('mousedown', event => onBlockMouseDown(state, event));
    document.addEventListener('mousemove', state.blockSelectMoveHandler = event => onBlockMouseMove(state, event));
    document.addEventListener('mouseup', state.blockSelectUpHandler = () => {
        const wasDragging = state.blockDragSelect?.active === true;
        state.blockDragSelect = null;
        if (wasDragging && !state.locked && state.blockSelection?.blockEls?.length > 1) {
            showBlockSelectionToolbar(state);
        }
    });
    container.addEventListener('copy', event => onBlockSelectionCopy(state, event));
    container.addEventListener('cut', event => onBlockSelectionCut(state, event));
    document.addEventListener('dragstart', state.externalPageDragStartHandler = event => beginExternalPageDrag(event));
    container.addEventListener('dragenter', state.externalPageDragEnterHandler = event => onExternalPageDragOver(state, event));
    container.addEventListener('dragover', state.externalPageDragOverHandler = event => onExternalPageDragOver(state, event));
    container.addEventListener('dragleave', state.externalPageDragLeaveHandler = event => onExternalPageDragLeave(state, event));
    container.addEventListener('drop', state.externalPageDropHandler = event => onExternalPageDrop(state, event));
    document.addEventListener('dragend', state.externalPageDragEndHandler = () => {
        container.classList.remove('wiki-page-drop-active');
        clearColumnDropTargets(container);
    });
    document.addEventListener('mousedown', state.outsideClickHandler = event => closeFloatingMenus(state, event));
    window.addEventListener('resize', state.resizeHandler = () => repositionSuggestionMenu(state));
    window.addEventListener('offline', state.offlineHandler = () => setOfflineState(state, true));
    window.addEventListener('online', state.onlineHandler = () => {
        setOfflineState(state, false);
        notifyChanged(state);
    });
    setOfflineState(state, state.isOffline);
    // Broadcast the active block plus character selection offsets. The offsets are visual
    // presence metadata only; block-level three-way merge remains the content safety boundary.
    container.addEventListener('focusin', state.focusInHandler = event => {
        reportCursor(state, event.target.closest('.wiki-block-content'));
    });
    attachReadingStats(state);
}

// ---- Reading stats (Sentinel item 19) ----
// Words, characters and reading time for the page, plus the current selection, written into the
// page's status bar ([data-wiki-reading-stats], which Blazor renders empty and never fills). Kept
// live by a debounced MutationObserver (typing, pasting, adding or removing blocks) and the
// document's selectionchange. Code, diagram and equation source isn't prose, so it's left out.
const READING_WORDS_PER_MINUTE = 230;
const NON_PROSE_BLOCKS = new Set(['code', 'diagram', 'equation']);
const wordSegmenter = typeof Intl !== 'undefined' && Intl.Segmenter ? new Intl.Segmenter(undefined, { granularity: 'word' }) : null;

export function readingStats(text) {
    const value = String(text || '');
    let words = 0;
    if (wordSegmenter) {
        for (const segment of wordSegmenter.segment(value)) if (segment.isWordLike) words++;
    } else {
        words = (value.match(/\S+/g) || []).length;
    }
    // Characters as people count them: emoji and accented letters are one each.
    const characters = Array.from(value.replace(/\s+/g, ' ').trim()).length;
    return { words, characters, minutes: words === 0 ? 0 : Math.max(1, Math.round(words / READING_WORDS_PER_MINUTE)) };
}

function pageProseText(container) {
    return [...container.querySelectorAll('.wiki-block')]
        .filter(block => !NON_PROSE_BLOCKS.has(block.dataset.blockType))
        .map(block => [...block.querySelectorAll(':scope > .wiki-block-body > .wiki-block-content')].map(el => el.textContent).join(' '))
        .filter(Boolean)
        .join('\n');
}

function formatCount(count, one, many) {
    return `${count.toLocaleString('en-US')} ${count === 1 ? one : many}`;
}

function attachReadingStats(state) {
    // Looked up on every update: Blazor may re-create the element when the page changes.
    const findTarget = () => state.container.closest('.sentinel-workspace')?.querySelector('[data-wiki-reading-stats]');
    if (!findTarget()) return;
    const update = () => {
        state.readingStatsTimer = null;
        const target = findTarget();
        if (!target) return;
        const page = readingStats(pageProseText(state.container));
        const parts = [
            formatCount(page.words, 'word', 'words'),
            formatCount(page.characters, 'character', 'characters'),
            page.minutes === 0 ? 'nothing to read yet' : page.words < READING_WORDS_PER_MINUTE / 2 ? 'under 1 min read' : `${page.minutes} min read`
        ];
        const selection = window.getSelection();
        if (selection && !selection.isCollapsed && selection.rangeCount > 0
            && state.container.contains(selection.getRangeAt(0).commonAncestorContainer)) {
            const selected = readingStats(selection.toString());
            if (selected.characters > 0) parts.push(`selected: ${formatCount(selected.words, 'word', 'words')}, ${formatCount(selected.characters, 'character', 'characters')}`);
        }
        target.textContent = parts.join(' · ');
    };
    const schedule = () => {
        if (state.readingStatsTimer) return;
        state.readingStatsTimer = setTimeout(update, 200);
    };
    state.readingStatsObserver = new MutationObserver(schedule);
    state.readingStatsObserver.observe(state.container, { childList: true, subtree: true, characterData: true });
    document.addEventListener('selectionchange', state.readingStatsSelectionHandler = schedule);
    update();
}

export function setBlocks(container, blocksJson, historyKey = null) {
    const state = states.get(container);
    if (!state) return;

    if (historyKey !== null && historyKey !== undefined) {
        state.historyKey = normalizeHistoryKey(historyKey);
    }
    renderBlocks(container, state, blocksJson);
    // An externally-driven document replacement (initial load, or a Blazor-triggered reload
    // such as revert-to-revision) is a new baseline, not an edit - nothing before it should
    // be undoable, and any pending redo would apply to a document that no longer exists.
    const incomingSnapshot = getBlocksJson(container);
    const persistedDraft = readPersistedDraft(state);
    let activeSnapshot = incomingSnapshot;
    if (persistedDraft?.baseSnapshot === incomingSnapshot
        && persistedDraft.snapshot !== incomingSnapshot) {
        renderBlocks(container, state, persistedDraft.snapshot);
        activeSnapshot = getBlocksJson(container);
        try { state.dotNetRef.invokeMethodAsync('OnDraftRecovered', activeSnapshot); }
        catch { /* the Blazor circuit may have disconnected */ }
    } else if (persistedDraft?.snapshot === incomingSnapshot) {
        clearPersistedDraft(state);
    }
    state.baseSnapshot = incomingSnapshot;
    const persisted = readPersistedHistory(state);
    state.lastSnapshot = activeSnapshot;
    if (persisted?.lastSnapshot === activeSnapshot) {
        state.undoStack = persisted.undoStack;
        state.redoStack = persisted.redoStack;
    } else {
        state.undoStack = [];
        state.redoStack = [];
    }
    persistHistory(state);
}

// Suggested edits (Sentinel item 24): while on, edits aren't kept as a local draft; turning it
// off drops any draft so the page reloads as stored.
// F-236 outline and F-030 block links (03-12-26): bring a block into view and flash it.
export function scrollToBlock(container, blockId) {
    const target = container?.querySelector(`.wiki-block[data-block-id="${CSS.escape(String(blockId || ''))}"]`);
    if (!target) return false;
    target.scrollIntoView({ block: 'center', behavior: 'smooth' });
    target.classList.remove('wiki-block-flash');
    void target.offsetWidth;
    target.classList.add('wiki-block-flash');
    setTimeout(() => target.classList.remove('wiki-block-flash'), 2000);
    return true;
}

export function setSuggesting(container, suggesting) {
    const state = states.get(container);
    if (!state) return;
    state.suggesting = Boolean(suggesting);
    clearPersistedDraft(state);
}

// Edit lock ("Lock editing" in Sentinel's toolbar): the page still reads normally - links,
// selecting and copying all work - but nothing can change it until it's unlocked. Every editable
// element (including ones rendered later, e.g. by a co-editor's update) is switched off, the
// editing keys, paste, cut and drop are swallowed, and no change is reported to the server.
const LOCK_EDITING_SHORTCUTS = new Set(['z', 'y', 'x', 'v', 'b', 'i', 'u', 'e', 'd']);

export function setLocked(container, locked) {
    const state = states.get(container);
    if (!state) return;
    locked = Boolean(locked);
    if (Boolean(state.locked) === locked) return;
    if (locked && state.notifyTimer) notifyChanged(state);
    state.locked = locked;
    container.classList.toggle('is-edit-locked', locked);
    if (locked) {
        closeFloatingMenus(state);
        lockEditables(container);
        state.lockObserver = new MutationObserver(() => lockEditables(container));
        state.lockObserver.observe(container, { childList: true, subtree: true, attributes: true, attributeFilter: ['contenteditable'] });
        state.lockGuard = event => {
            if (!state.locked || event.target.closest?.('input, textarea, select')) return;
            if (event.type === 'keydown') {
                if (!isLockedEditingKey(event)) return;
                // Kept from the editor's own key handling either way; Tab still moves focus and
                // Enter still opens a focused link or button.
                event.stopPropagation();
                if (event.key === 'Tab' || (event.key === 'Enter' && event.target.closest?.('a[href], button'))) return;
                event.preventDefault();
                return;
            }
            event.preventDefault();
            event.stopPropagation();
        };
        for (const type of ['beforeinput', 'keydown', 'paste', 'cut', 'drop']) container.addEventListener(type, state.lockGuard, true);
    } else {
        unlockEditables(state);
    }
}

function isLockedEditingKey(event) {
    if (event.key === 'Enter' || event.key === 'Backspace' || event.key === 'Delete' || event.key === 'Tab') return true;
    if (event.metaKey || event.ctrlKey) return LOCK_EDITING_SHORTCUTS.has(event.key.toLowerCase()) || (event.key.startsWith('Arrow') && event.shiftKey);
    return event.key.length === 1;
}

function lockEditables(container) {
    for (const element of container.querySelectorAll('[contenteditable="true"]')) {
        element.contentEditable = 'false';
        element.dataset.editLocked = 'true';
    }
}

function unlockEditables(state) {
    state.lockObserver?.disconnect();
    state.lockObserver = null;
    if (state.lockGuard) {
        for (const type of ['beforeinput', 'keydown', 'paste', 'cut', 'drop']) state.container.removeEventListener(type, state.lockGuard, true);
        state.lockGuard = null;
    }
    for (const element of state.container.querySelectorAll('[data-edit-locked]')) {
        element.contentEditable = 'true';
        delete element.dataset.editLocked;
    }
}

// Blocks with a pending suggested change get a margin mark (has-suggestion).
export function setSuggestionMarks(container, blockIds) {
    const state = states.get(container);
    if (!state) return;
    state.suggestionMarks = new Set((blockIds || []).map(id => String(id).toLowerCase()));
    for (const blockEl of container.querySelectorAll(':scope > .wiki-block')) {
        applySuggestionMark(blockEl, state);
    }
}

function applySuggestionMark(blockEl, state) {
    const marked = state.suggestionMarks?.has((blockEl.dataset.blockId || '').toLowerCase()) === true;
    blockEl.classList.toggle('has-suggestion', marked);
    if (marked) blockEl.title = 'This block has a suggested edit - see Suggested edits in the toolbar';
    else if (blockEl.title.startsWith('This block has a suggested edit')) blockEl.removeAttribute('title');
}

export function setHistoryKey(container, historyKey) {
    const state = states.get(container);
    if (!state) return;
    const previousStorageKey = historyStorageKey(state);
    state.historyKey = normalizeHistoryKey(historyKey);
    persistHistory(state);
    const nextStorageKey = historyStorageKey(state);
    if (previousStorageKey && previousStorageKey !== nextStorageKey) {
        try { sessionStorage.removeItem(previousStorageKey); } catch { /* storage may be unavailable */ }
    }
}

function renderBlocks(container, state, blocksJson) {
    let blocks;
    try { blocks = JSON.parse(blocksJson || '[]'); } catch { blocks = []; }
    if (!Array.isArray(blocks) || blocks.length === 0) {
        blocks = [emptyBlock('paragraph')];
    }

    // The old .wiki-block elements are about to be discarded - any reference to them in an
    // in-progress or finalized cross-block selection would be dangling after this.
    state.blockDragSelect = null;
    state.blockSelection = null;
    closeBlockSelectionToolbar(state);
    container.innerHTML = '';
    for (const block of blocks) {
        container.appendChild(createBlockElement(block, state));
    }
    refreshBlockPresentation(container);
}

// Live co-editing (Sentinel item 9): another person's save, already merged with this editor's
// own unsaved changes on the server side (Wiki.razor ApplyRemoteSaveAsync). Only the blocks in
// changedIds are re-created; every other block keeps its element, so typing, the caret and
// in-block state elsewhere are untouched. A replaced block that had the caret gets it back at the
// same text position. The result is not reported back as a local edit (no save echo), but it is
// a new undo baseline (see below). noLocalChanges: the editor now matches the server, so it's the new base
// for the crash-recovery draft too.
export function applyRemoteBlocks(container, blocksJson, changedIds, noLocalChanges) {
    const state = states.get(container);
    if (!state) return false;
    let blocks;
    try { blocks = JSON.parse(blocksJson || '[]'); } catch { return false; }
    if (!Array.isArray(blocks)) return false;
    const changed = new Set((changedIds || []).map(id => String(id).toLowerCase()));
    const existing = new Map([...container.querySelectorAll(':scope > .wiki-block')]
        .map(el => [String(el.dataset.blockId).toLowerCase(), el]));
    const activeBlock = document.activeElement?.closest?.('.wiki-block');
    const activeId = activeBlock && container.contains(activeBlock) ? String(activeBlock.dataset.blockId).toLowerCase() : null;
    let caret = null;
    if (activeId && changed.has(activeId)) {
        const content = activeBlock.querySelector('.wiki-block-content');
        const range = content ? getCaretRange(content) : null;
        if (range) {
            const before = document.createRange();
            before.selectNodeContents(content);
            before.setEnd(range.startContainer, range.startOffset);
            caret = before.toString().length;
        }
    }

    state.blockDragSelect = null;
    state.blockSelection = null;
    closeBlockSelectionToolbar(state);
    const ordered = [];
    for (const block of blocks) {
        const id = String(block.id).toLowerCase();
        const current = existing.get(id);
        if (current && !changed.has(id)) {
            ordered.push(current);
            existing.delete(id); // kept - everything left in existing is removed below
        } else {
            ordered.push(createBlockElement(block, state));
        }
    }
    // Put the elements in the merged order, moving only what's out of place (moving the focused
    // element would blur it).
    let cursor = container.firstElementChild;
    for (const el of ordered) {
        if (el === cursor) { cursor = cursor.nextElementSibling; continue; }
        container.insertBefore(el, cursor);
    }
    for (const leftover of existing.values()) leftover.remove();
    refreshBlockPresentation(container);

    if (caret !== null) {
        const content = container.querySelector(`:scope > .wiki-block[data-block-id="${CSS.escape(activeBlock.dataset.blockId)}"] .wiki-block-content`);
        if (content) {
            try { placeCaretAtTextOffset(content, Math.min(caret, content.textContent.length)); } catch { /* caret is best-effort */ }
        }
    }
    const snapshot = getBlocksJson(container);
    state.lastSnapshot = snapshot;
    if (noLocalChanges) state.baseSnapshot = snapshot;
    // Undo steps are whole-page snapshots: undoing past this point would quietly revert the
    // other person's changes and save that over them, so history starts again here.
    state.undoStack = [];
    state.redoStack = [];
    persistHistory(state);
    persistDraft(state, snapshot);
    return true;
}

export function getBlocksJson(container) {
    return JSON.stringify(
        [...container.querySelectorAll(':scope > .wiki-block')].map(serializeBlock));
}

export function setDiscussionCounts(container, counts) {
    const state = states.get(container);
    if (!state) return;

    state.discussionsEnabled = true;
    state.discussionCounts = new Map(
        Object.entries(counts || {}).map(([blockId, count]) => [blockId.toLowerCase(), Number(count) || 0]));
    for (const blockEl of container.querySelectorAll(':scope > .wiki-block')) {
        applyDiscussionCount(blockEl, state);
    }
}

// Renders each active (unresolved) discussion's anchor as a highlighted overlay over the
// exact commented text - same non-destructive "positioned overlay, nothing inserted into the
// contenteditable DOM" technique setRemoteCursors already uses below, so a highlight can never
// leak into serialized page content or corrupt the rich-text span structure it visually sits
// over. Re-applied wherever setDiscussionCounts already is (initial load, block re-render,
// discussion list changes), since redrawing is exactly as cheap and keeps both in lockstep.
export function setDiscussionHighlights(container, highlightsByBlockId) {
    const state = states.get(container);
    if (!state) return;

    container.querySelectorAll(':scope > .wiki-block > .wiki-discussion-highlight').forEach(el => el.remove());
    for (const [blockId, highlights] of Object.entries(highlightsByBlockId || {})) {
        const blockEl = container.querySelector(`:scope > .wiki-block[data-block-id="${cssEscape(blockId)}"]`);
        const content = blockEl?.querySelector('.wiki-block-content');
        if (!content) continue;

        for (const highlight of highlights || []) {
            const start = Number.isInteger(highlight.start) ? Math.max(0, highlight.start) : null;
            const end = Number.isInteger(highlight.end) ? Math.max(start ?? 0, highlight.end) : start;
            if (start === null || end === start) continue;

            const startPoint = textPointAtOffset(content, start);
            const endPoint = textPointAtOffset(content, end);
            if (!startPoint || !endPoint) continue;

            const range = document.createRange();
            range.setStart(startPoint.node, startPoint.offset);
            range.setEnd(endPoint.node, endPoint.offset);
            if (range.collapsed) continue;

            const blockRect = blockEl.getBoundingClientRect();
            for (const rect of range.getClientRects()) {
                if (rect.width <= 0 || rect.height <= 0) continue;
                const overlay = document.createElement('span');
                overlay.className = 'wiki-discussion-highlight';
                overlay.title = 'Open discussion';
                overlay.style.left = `${rect.left - blockRect.left}px`;
                overlay.style.top = `${rect.top - blockRect.top}px`;
                overlay.style.width = `${rect.width}px`;
                overlay.style.height = `${rect.height}px`;
                overlay.addEventListener('click', () => {
                    try { state.dotNetRef.invokeMethodAsync('OpenDiscussionById', highlight.discussionId); }
                    catch { /* the Blazor circuit may have disconnected */ }
                });
                blockEl.appendChild(overlay);
            }
        }
    }
}

// Clears prior overlays and renders character selections/carets without inserting anything
// into the contenteditable DOM (so cursor UI can never leak into serialized page content).
export function setRemoteCursors(container, cursors) {
    const state = states.get(container);
    if (!state) return;

    container.querySelectorAll(':scope > .wiki-block > .wiki-remote-cursor, :scope > .wiki-block > .wiki-remote-selection').forEach(el => el.remove());
    for (const cursor of cursors || []) {
        const blockEl = container.querySelector(`:scope > .wiki-block[data-block-id="${cssEscape(cursor.blockId)}"]`);
        if (!blockEl) continue;
        const content = blockEl.querySelector('.wiki-block-content');
        const start = Number.isInteger(cursor.start) ? Math.max(0, cursor.start) : null;
        const end = Number.isInteger(cursor.end) ? Math.max(start ?? 0, cursor.end) : start;
        let caretRect = null;
        if (content && start !== null) {
            const startPoint = textPointAtOffset(content, start);
            const endPoint = textPointAtOffset(content, end ?? start);
            if (startPoint && endPoint) {
                const range = document.createRange();
                range.setStart(startPoint.node, startPoint.offset);
                range.setEnd(endPoint.node, endPoint.offset);
                const blockRect = blockEl.getBoundingClientRect();
                if (!range.collapsed) {
                    for (const rect of range.getClientRects()) {
                        if (rect.width <= 0 || rect.height <= 0) continue;
                        const highlight = document.createElement('span');
                        highlight.className = 'wiki-remote-selection';
                        highlight.style.setProperty('--wiki-remote-cursor-color', cursor.color || '#f59e0b');
                        highlight.style.left = `${rect.left - blockRect.left}px`;
                        highlight.style.top = `${rect.top - blockRect.top}px`;
                        highlight.style.width = `${rect.width}px`;
                        highlight.style.height = `${rect.height}px`;
                        blockEl.appendChild(highlight);
                        caretRect = rect;
                    }
                } else {
                    caretRect = range.getBoundingClientRect();
                }
            }
        }
        const marker = document.createElement('span');
        marker.className = 'wiki-remote-cursor';
        marker.style.setProperty('--wiki-remote-cursor-color', cursor.color || '#f59e0b');
        marker.textContent = cursor.username;
        marker.title = `${cursor.username} is editing here`;
        if (caretRect && (caretRect.width || caretRect.height)) {
            const blockRect = blockEl.getBoundingClientRect();
            marker.classList.add('is-character-cursor');
            marker.style.left = `${caretRect.right - blockRect.left}px`;
            marker.style.top = `${caretRect.top - blockRect.top}px`;
        }
        blockEl.appendChild(marker);
    }
}

function textPointAtOffset(content, requestedOffset) {
    const walker = document.createTreeWalker(content, NodeFilter.SHOW_TEXT);
    let remaining = requestedOffset;
    let lastNode = null;
    while (walker.nextNode()) {
        const node = walker.currentNode;
        lastNode = node;
        if (remaining <= node.textContent.length) {
            return { node, offset: remaining };
        }
        remaining -= node.textContent.length;
    }
    return lastNode
        ? { node: lastNode, offset: lastNode.textContent.length }
        : { node: content, offset: 0 };
}

function reportCursor(state, preferredContent = null) {
    const selection = window.getSelection();
    const content = preferredContent
        || selection?.anchorNode?.parentElement?.closest?.('.wiki-block-content')
        || document.activeElement?.closest?.('.wiki-block-content');
    if (!content || !state.container.contains(content)) return;
    const blockEl = content.closest('.wiki-block');
    if (!blockEl) return;

    let start = 0;
    let end = 0;
    if (selection && selection.rangeCount > 0 && content.contains(selection.anchorNode) && content.contains(selection.focusNode)) {
        const range = selection.getRangeAt(0);
        const beforeStart = range.cloneRange();
        beforeStart.selectNodeContents(content);
        beforeStart.setEnd(range.startContainer, range.startOffset);
        start = beforeStart.toString().length;
        end = start + range.toString().length;
    }
    const key = `${blockEl.dataset.blockId}:${start}:${end}`;
    if (key === state.lastCursorKey) return;
    state.lastCursorKey = key;
    // invokeMethodAsync fails asynchronously, so a try/catch alone never saw it: a host without live
    // cursors (Sentinel's database row page, Boards' card drawer) raised an unhandled rejection on
    // every cursor move. The circuit may also have disconnected.
    try { state.dotNetRef.invokeMethodAsync('OnCursorMoved', blockEl.dataset.blockId, start, end).catch(() => { }); }
    catch { /* no circuit */ }
}

function cssEscape(value) {
    return typeof CSS !== 'undefined' && CSS.escape ? CSS.escape(value) : String(value).replace(/["\\]/g, '\\$&');
}

function setOfflineState(state, offline) {
    state.isOffline = offline;
    if (offline) {
        if (!state.offlineBanner) {
            const banner = document.createElement('div');
            banner.className = 'wiki-offline-banner';
            banner.setAttribute('role', 'status');
            banner.textContent = 'Offline — edits are saved safely in this browser and will sync when you reconnect.';
            state.container.before(banner);
            state.offlineBanner = banner;
        }
        return;
    }
    state.offlineBanner?.remove();
    state.offlineBanner = null;
}

export function dispose(container) {
    const state = states.get(container);
    if (!state) return;
    hideGutterTip();
    if (state.notifyTimer) clearTimeout(state.notifyTimer);
    if (state.locked) unlockEditables(state);
    closeFloatingMenus(state);
    clearFormatNotice(state);
    if (state.focusInHandler) container.removeEventListener('focusin', state.focusInHandler);
    if (state.linkClickHandler) container.removeEventListener('click', state.linkClickHandler);
    closeDateReminderPanel(state);
    if (state.selectionHandler) {
        container.removeEventListener('mouseup', state.selectionHandler);
        container.removeEventListener('keyup', state.selectionHandler);
    }
    if (state.outsideClickHandler) document.removeEventListener('mousedown', state.outsideClickHandler);
    if (state.blockSelectMoveHandler) document.removeEventListener('mousemove', state.blockSelectMoveHandler);
    if (state.blockSelectUpHandler) document.removeEventListener('mouseup', state.blockSelectUpHandler);
    if (state.externalPageDragStartHandler) document.removeEventListener('dragstart', state.externalPageDragStartHandler);
    if (state.externalPageDragEnterHandler) container.removeEventListener('dragenter', state.externalPageDragEnterHandler);
    if (state.externalPageDragOverHandler) container.removeEventListener('dragover', state.externalPageDragOverHandler);
    if (state.externalPageDragLeaveHandler) container.removeEventListener('dragleave', state.externalPageDragLeaveHandler);
    if (state.externalPageDropHandler) container.removeEventListener('drop', state.externalPageDropHandler);
    if (state.externalPageDragEndHandler) document.removeEventListener('dragend', state.externalPageDragEndHandler);
    if (state.resizeHandler) window.removeEventListener('resize', state.resizeHandler);
    if (state.offlineHandler) window.removeEventListener('offline', state.offlineHandler);
    if (state.onlineHandler) window.removeEventListener('online', state.onlineHandler);
    state.offlineBanner?.remove();
    state.readingStatsObserver?.disconnect();
    if (state.readingStatsSelectionHandler) document.removeEventListener('selectionchange', state.readingStatsSelectionHandler);
    if (state.readingStatsTimer) clearTimeout(state.readingStatsTimer);
    states.delete(container);
}

// ---- Block creation ----------------------------------------------------

function emptyBlock(type) {
    return { id: newClientBlockId(), type, indentLevel: 0, richText: [], props: {} };
}

function newClientBlockId() {
    if (typeof crypto?.randomUUID === 'function') return crypto.randomUUID();
    return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, character => {
        const random = Math.floor(Math.random() * 16);
        return (character === 'x' ? random : (random & 0x3) | 0x8).toString(16);
    });
}

function createBlockElement(block, state) {
    const el = document.createElement('div');
    el.className = 'wiki-block';
    el.dataset.blockId = block.id;
    el.dataset.blockType = block.type;
    el.dataset.indent = String(block.indentLevel || 0);
    el.dataset.propsJson = JSON.stringify(block.props || {});
    if (block.props && block.props.notionChildPage === 'true') {
        el.classList.add('wiki-notion-child-page-link');
    }
    if (block.props && block.props.instruction === 'true') el.dataset.instruction = 'true';
    if (block.type === 'to_do' && block.props && block.props.checked === 'true') el.dataset.checked = 'true';
    if (block.type === 'numbered_list_item') el.dataset.number = (block.props && block.props.number) || '';
    if (block.type === 'toggle') el.dataset.open = block.props && block.props.open === 'true' ? 'true' : 'false';
    if (block.type === 'canvas') el.dataset.canvasRichText = JSON.stringify(block.richText || []);
    if (block.type === 'mindmap') el.dataset.mindmapRichText = JSON.stringify(block.richText || []);
    if (block.type === 'page_link') {
        el.dataset.pageId = (block.props && block.props.pageId) || '';
        el.dataset.pageTitle = (block.props && block.props.pageTitle) || block.richText?.[0]?.text || 'Untitled';
        el.dataset.pageIcon = (block.props && block.props.pageIcon) || '📄';
    }
    if (MEDIA_TYPES.has(block.type)) {
        el.dataset.url = (block.props && block.props.url) || '';
        el.dataset.fileName = (block.props && block.props.fileName) || '';
        el.dataset.notionBlockId = (block.props && block.props.notionBlockId) || '';
        el.dataset.mediaKind = (block.props && block.props.mediaKind) || '';
    }
    if (block.type === 'linked_database' || block.type === 'inline_database') {
        el.dataset.databaseId = (block.props && block.props.databaseId) || '';
        el.dataset.databaseTitle = (block.props && block.props.databaseTitle) || '';
        el.dataset.databaseIcon = (block.props && block.props.databaseIcon) || '';
        el.dataset.databaseViewId = (block.props && block.props.databaseViewId) || '';
        el.dataset.databaseViewName = (block.props && block.props.databaseViewName) || '';
    }
    applyIndentStyle(el);

    const gutter = document.createElement('div');
    gutter.className = 'wiki-block-gutter';

    // Notion's hover controls: a thin "+" and a six-dot handle, with Notion's two-line tooltips
    // (see setUpGutterTooltips). "+" adds a block below - Option/Alt-click adds one above - and
    // opens the block picker; the handle drags the block, and a plain click opens its menu.
    const addBtn = document.createElement('button');
    addBtn.type = 'button';
    addBtn.className = 'wiki-block-add';
    addBtn.setAttribute('aria-label', 'Add block below');
    addBtn.dataset.tipTitle = 'Click to add below';
    addBtn.dataset.tipHint = `${isApplePlatform() ? 'Option' : 'Alt'}-click to add a block above`;
    addBtn.innerHTML = PLUS_ICON;
    addBtn.addEventListener('mousedown', event => {
        event.preventDefault();
        // Without this, the same mousedown that opens the menu below keeps bubbling up to the
        // document-level "click outside closes floating menus" listener (see
        // state.outsideClickHandler / closeFloatingMenus), which then immediately closes the
        // menu this handler just opened - the picker would render for a single frame and vanish.
        // The "/" trigger never had this problem because it fires from a text `input` event, not
        // a mousedown.
        event.stopPropagation();
        closeInlineToolbar(state);
        closeBlockMenu(state);
        const block = emptyBlock('paragraph');
        block.indentLevel = blockIndent(el);
        const created = createBlockElement(block, state);
        // Adding above pushes this button down, so the mouseup lands elsewhere and the browser
        // sends the click to the editor itself - which reads as "click the blank tail, add a
        // paragraph" (see linkClickHandler). That one click is ignored.
        state.ignoreTailClickUntil = performance.now() + 500;
        if (event.altKey) {
            el.before(created);
        } else {
            const branch = getBlockBranch(el);
            branch[branch.length - 1].after(created);
        }
        hideGutterTip();
        refreshBlockPresentation(state.container);
        focusBlock(created);
        notifyChanged(state);
        // Notion's "+" opens the same searchable type/create/suggestions menu as typing "/" -
        // previously this just silently inserted a blank paragraph with no way to pick a type
        // from the button itself (you had to already know to type "/").
        const newContent = created.querySelector('.wiki-block-content');
        if (newContent) {
            openSuggestionMenu(state, {
                kind: 'slash',
                anchor: newContent,
                ariaLabel: 'Insert a block',
                items: blockPickerItems(state),
                group: item => item.group,
                icon: item => item.icon,
                label: item => item.label,
                description: item => item.description,
                commit: item => commitBlockPickerItem(state, newContent.closest('.wiki-block'), item)
            });
        }
    });

    const handle = document.createElement('button');
    handle.type = 'button';
    handle.className = 'wiki-block-handle';
    handle.setAttribute('aria-label', 'Block actions');
    handle.setAttribute('aria-haspopup', 'menu');
    handle.dataset.tipTitle = 'Drag to move';
    handle.dataset.tipHint = 'Click to open menu';
    handle.innerHTML = DRAG_HANDLE_ICON;
    handle.addEventListener('mousedown', event => event.preventDefault());
    handle.addEventListener('click', event => {
        event.preventDefault();
        event.stopPropagation();
        // The click that ends a drag (see onHandlePointerUp) is not a request for the menu.
        if (state.handleDragEndedAt && performance.now() - state.handleDragEndedAt < 400) return;
        hideGutterTip();
        openBlockMenu(state, el, handle);
    });

    const discussionBtn = document.createElement('button');
    discussionBtn.type = 'button';
    discussionBtn.className = 'wiki-block-discussion';
    discussionBtn.addEventListener('mousedown', event => event.preventDefault());
    discussionBtn.addEventListener('click', event => {
        event.preventDefault();
        event.stopPropagation();
        try { state.dotNetRef.invokeMethodAsync('OpenBlockDiscussion', block.id); }
        catch { /* the Blazor circuit may have disconnected */ }
    });

    gutter.append(addBtn, handle);
    el.appendChild(gutter);
    el.appendChild(createBlockBody(block, state));
    // Like Notion, a block's comments show as a count in the right margin; new ones start from
    // the handle's menu (Comment).
    el.appendChild(discussionBtn);
    applyDiscussionCount(el, state);
    applySuggestionMark(el, state);
    return el;
}

// Notion-style gutter icons, drawn in currentColor so the theme sets them.
const PLUS_ICON = '<svg viewBox="0 0 16 16" aria-hidden="true" focusable="false"><path d="M8 2.75v10.5M2.75 8h10.5" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round"/></svg>';
const DRAG_HANDLE_ICON = '<svg viewBox="0 0 10 10" aria-hidden="true" focusable="false" fill="currentColor"><circle cx="3" cy="1" r="1"/><circle cx="7" cy="1" r="1"/><circle cx="3" cy="5" r="1"/><circle cx="7" cy="5" r="1"/><circle cx="3" cy="9" r="1"/><circle cx="7" cy="9" r="1"/></svg>';
const COMMENT_ICON = '<svg viewBox="0 0 16 16" aria-hidden="true" focusable="false"><path d="M3 3h10a1.5 1.5 0 0 1 1.5 1.5v5.5A1.5 1.5 0 0 1 13 11.5H7.5l-3 2.5v-2.5H3A1.5 1.5 0 0 1 1.5 10V4.5A1.5 1.5 0 0 1 3 3z" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round"/></svg>';

function isApplePlatform() {
    return /Mac|iPhone|iPad/.test(navigator.userAgentData?.platform || navigator.platform || navigator.userAgent || '');
}

// Notion's gutter tooltip: a small dark label above the control, the action on the first line
// and the alternative in grey below it, shown after a short hover. One shared element on <body>
// (re-attached if enhanced navigation removed it), driven by data-tip-title/data-tip-hint.
let gutterTip = null;
let gutterTipTimer = 0;

function setUpGutterTooltips(container) {
    container.addEventListener('pointerover', event => {
        const target = event.target.closest?.('[data-tip-title]');
        if (!target || !container.contains(target) || event.pointerType === 'touch') return;
        clearTimeout(gutterTipTimer);
        gutterTipTimer = setTimeout(() => showGutterTip(target), 450);
    });
    container.addEventListener('pointerout', event => {
        const target = event.target.closest?.('[data-tip-title]');
        if (target && !target.contains(event.relatedTarget)) hideGutterTip();
    });
    container.addEventListener('pointerdown', hideGutterTip);
    container.addEventListener('scroll', hideGutterTip, true);
}

function showGutterTip(target) {
    if (!target.isConnected) return;
    if (!gutterTip) {
        gutterTip = document.createElement('div');
        gutterTip.className = 'wiki-gutter-tip';
        gutterTip.setAttribute('role', 'tooltip');
    }
    if (!gutterTip.isConnected) document.body.appendChild(gutterTip);
    gutterTip.replaceChildren();
    const title = document.createElement('div');
    title.textContent = target.dataset.tipTitle;
    gutterTip.appendChild(title);
    if (target.dataset.tipHint) {
        const hint = document.createElement('div');
        hint.className = 'wiki-gutter-tip-hint';
        hint.textContent = target.dataset.tipHint;
        gutterTip.appendChild(hint);
    }
    const rect = target.getBoundingClientRect();
    gutterTip.style.left = `${rect.left + rect.width / 2}px`;
    gutterTip.style.top = `${rect.top - 6}px`;
    gutterTip.classList.toggle('is-below', rect.top < 60);
    if (rect.top < 60) gutterTip.style.top = `${rect.bottom + 6}px`;
    gutterTip.classList.add('is-visible');
    // Centred on the control, but kept inside the window: beside a narrow window's edge the
    // two-line tip ran off the left side (28-11-26 phone audit).
    const half = gutterTip.offsetWidth / 2, margin = 8;
    const centre = Math.min(Math.max(rect.left + rect.width / 2, half + margin), window.innerWidth - half - margin);
    gutterTip.style.left = `${centre}px`;
}

function hideGutterTip() {
    clearTimeout(gutterTipTimer);
    gutterTip?.classList.remove('is-visible');
}

function applyDiscussionCount(blockEl, state) {
    const button = blockEl.querySelector('.wiki-block-discussion');
    if (!button) return;

    const count = state.discussionCounts.get((blockEl.dataset.blockId || '').toLowerCase()) || 0;
    button.classList.toggle('has-discussions', count > 0);
    button.innerHTML = COMMENT_ICON + (count > 0 ? `<span>${count}</span>` : '');
    button.title = count > 0
        ? `Open ${count} block discussion${count === 1 ? '' : 's'}`
        : 'Start a discussion on this block';
    button.setAttribute('aria-label', button.title);
}

function applyIndentStyle(el) {
    const indent = Number(el.dataset.indent || '0');
    el.style.marginLeft = indent > 0 ? `${indent * 1.5}rem` : '';
}

function createBlockBody(block, state) {
    const body = document.createElement('div');
    body.className = 'wiki-block-body';

    if (block.type === 'divider') {
        body.appendChild(document.createElement('hr'));
        return body;
    }

    if (block.type === 'table') {
        body.appendChild(createTableBody(block, state));
        return body;
    }

    if (block.type === 'columns') {
        body.appendChild(createColumnsBody(block, state));
        return body;
    }

    if (block.type === 'tab') {
        body.appendChild(createTabsBody(block, state));
        return body;
    }

    if (block.type === 'breadcrumb' || block.type === 'table_of_contents') {
        const placeholder = document.createElement('div');
        placeholder.className = `wiki-${block.type.replaceAll('_', '-')}`;
        placeholder.textContent = block.type === 'breadcrumb' ? 'Workspace / Parent page / Current page' : 'Table of contents';
        body.appendChild(placeholder);
        return body;
    }

    if (MEDIA_TYPES.has(block.type)) {
        body.appendChild(createMediaBody(block, state));
        return body;
    }

    if (block.type === 'page_link') {
        body.appendChild(createPageLinkBody(block));
        return body;
    }

    if (block.type === 'linked_database' || block.type === 'inline_database') {
        body.appendChild(createLinkedDatabaseBody(block, state));
        return body;
    }

    if (block.type === 'business') {
        body.appendChild(createLiveBlockBody(block, state));
        return body;
    }

    if (block.type === 'canvas') {
        body.appendChild(createCanvasBody(block, state));
        return body;
    }

    if (block.type === 'mindmap') {
        body.appendChild(createMindMapBody(block, state));
        return body;
    }

    if (block.type === 'html') {
        body.appendChild(createHtmlBody(block, state));
        return body;
    }

    if (block.type === 'search') {
        body.appendChild(createSearchBody(block, state));
        return body;
    }

    if (block.type === 'to_do') {
        const checkbox = document.createElement('input');
        checkbox.type = 'checkbox';
        checkbox.className = 'wiki-todo-checkbox';
        checkbox.checked = block.props && block.props.checked === 'true';
        checkbox.addEventListener('change', () => {
            checkbox.closest('.wiki-block').dataset.checked = checkbox.checked ? 'true' : 'false';
            notifyChanged(state);
        });
        // Belt-and-suspenders: this checkbox lives inside the page's <EditForm>, so if focus
        // ever lands here (a stray Tab, or a future bug like the one primaryFocusTarget() above
        // fixes), Enter must not be allowed to trigger the browser's native implicit form
        // submission - Notion's own to-do checkbox has no such trap since Enter never reaches it.
        checkbox.addEventListener('keydown', event => {
            if (event.key === 'Enter') event.preventDefault();
        });
        body.appendChild(checkbox);
    }

    if (block.type === 'bulleted_list_item' || block.type === 'numbered_list_item') {
        const bullet = document.createElement('span');
        bullet.className = 'wiki-list-marker';
        bullet.textContent = block.type === 'bulleted_list_item' ? '•' : `${(block.props && block.props.number) || '1'}.`;
        body.appendChild(bullet);
    }

    if (block.type === 'toggle') {
        const toggle = document.createElement('button');
        toggle.type = 'button';
        toggle.className = 'wiki-toggle-button';
        toggle.title = 'Expand or collapse';
        toggle.setAttribute('aria-label', toggle.title);
        toggle.addEventListener('click', () => {
            const blockEl = toggle.closest('.wiki-block');
            blockEl.dataset.open = blockEl.dataset.open === 'true' ? 'false' : 'true';
            refreshBlockPresentation(state.container);
            notifyChanged(state);
        });
        body.appendChild(toggle);
    }

    if (block.type === 'callout') {
        const icon = document.createElement('span');
        icon.className = 'wiki-callout-icon';
        icon.textContent = (block.props && block.props.icon) || '💡';
        body.appendChild(icon);
    }

    if (block.type === 'code' && block.props && block.props.language) {
        const language = document.createElement('span');
        language.className = 'wiki-code-language';
        language.textContent = block.props.language;
        body.appendChild(language);
    }

    const content = createContentEditable(block, state);
    body.appendChild(content);
    if (block.type === 'equation' || block.type === 'code' || block.type === 'diagram') {
        attachRichPreview(body, content, block);
    }
    if (block.type === 'button') {
        body.appendChild(createButtonSettings(block, state));
    }
    return body;
}

// ---- Live business block ----
// Shows a CRM contact/deal, support ticket, BI chart, this week's content calendar or time
// totals. props: kind, recordId, recordLabel - the data itself is never saved into the page; the
// Wiki component (SearchLiveBlockTargets / GetLiveBlock) reads it fresh, Admins only. The card
// re-reads every 30 s while it is on screen and the tab is visible, so changes made elsewhere
// show up without a reload.
const LIVE_REFRESH_MS = 30000;
const LIVE_KINDS_WITH_RECORD = new Set(['contact', 'deal', 'ticket', 'chart']);
const LIVE_KIND_NAMES = { contact: 'CRM contact', deal: 'Deal', ticket: 'Support ticket', chart: 'BI chart', calendar: 'Content calendar', time: 'Time tracking' };

// ---- F-662 search block (03-12-26): a saved query whose live results (only pages the reader
// can open) list under it. ----
function createSearchBody(block, state) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-search-block';
    wrapper.contentEditable = 'false';
    let query = String((block.props && block.props.query) || '');
    const input = document.createElement('input');
    input.type = 'search';
    input.className = 'form-control form-control-sm';
    input.placeholder = 'Search Sentinel…';
    input.value = query;
    input.readOnly = !!state.locked;
    input.setAttribute('aria-label', 'Search query for this block');
    const list = document.createElement('ul');
    list.className = 'wiki-search-block-results';
    const load = () => {
        list.replaceChildren();
        if (!query.trim() || !state.dotNetRef) return;
        state.dotNetRef.invokeMethodAsync('SearchForBlock', query).then(results => {
            list.replaceChildren();
            if (!results || results.length === 0) {
                const empty = document.createElement('li');
                empty.className = 'wiki-search-block-empty';
                empty.textContent = 'Nothing matches yet.';
                list.appendChild(empty);
                return;
            }
            for (const result of results) {
                const item = document.createElement('li');
                const open = document.createElement('button');
                open.type = 'button';
                open.textContent = `${result.icon || (result.isDatabase ? '🗄️' : '📄')} ${result.title || 'Untitled'}`;
                open.addEventListener('click', () => state.dotNetRef.invokeMethodAsync(result.isDatabase ? 'OpenLinkedDatabase' : 'OpenWikiPageFromSearchBlock', result.id).catch(() => { }));
                item.appendChild(open);
                list.appendChild(item);
            }
        }).catch(() => { /* not available here */ });
    };
    let timer = null;
    input.addEventListener('input', () => {
        query = input.value.slice(0, 200);
        const el = wrapper.closest('.wiki-block');
        if (el) {
            let stored = {};
            try { stored = JSON.parse(el.dataset.propsJson || '{}'); } catch { stored = {}; }
            stored.query = query;
            el.dataset.propsJson = JSON.stringify(stored);
            scheduleNotify(state);
        }
        clearTimeout(timer);
        timer = setTimeout(load, 400);
    });
    input.addEventListener('keydown', event => event.stopPropagation());
    wrapper.append(input, list);
    queueMicrotask(load);
    return wrapper;
}

// ---- F-205 custom HTML (03-12-26): the source is edited here; it runs only in a sandboxed frame
// whose document the server serves from the saved page (SentinelHtmlBlocks), never in this page. ----
const HTML_BLOCK_MAX = 50000;

function createHtmlBody(block, state) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-html-block';
    wrapper.contentEditable = 'false';
    let html = String((block.props && block.props.html) || '');

    const bar = document.createElement('div');
    bar.className = 'wiki-html-block-bar';
    const label = document.createElement('span');
    label.className = 'wiki-html-block-label';
    label.textContent = 'Custom HTML';
    const edit = document.createElement('button');
    edit.type = 'button';
    edit.className = 'btn btn-sm btn-outline-secondary';
    const refresh = document.createElement('button');
    refresh.type = 'button';
    refresh.className = 'btn btn-sm btn-outline-secondary';
    refresh.textContent = 'Refresh preview';
    bar.append(label, edit, refresh);

    const source = document.createElement('textarea');
    source.className = 'form-control wiki-html-block-source';
    source.spellcheck = false;
    source.maxLength = HTML_BLOCK_MAX;
    source.rows = 8;
    source.value = html;
    source.setAttribute('aria-label', 'Custom HTML source');
    source.placeholder = '<div class="card">Hello</div>\n<script>/* runs sandboxed */</script>';
    source.readOnly = !!state.locked;

    const frame = document.createElement('iframe');
    frame.className = 'wiki-html-block-frame';
    frame.setAttribute('sandbox', 'allow-scripts allow-popups');
    frame.setAttribute('referrerpolicy', 'no-referrer');
    frame.title = 'Custom HTML';
    frame.loading = 'lazy';
    const note = document.createElement('div');
    note.className = 'wiki-html-block-note';

    let editing = html.length === 0 && !state.locked;
    const showEditing = () => {
        source.hidden = !editing;
        edit.textContent = editing ? 'Done' : 'Edit HTML';
        edit.hidden = !!state.locked;
    };
    const store = () => {
        const el = wrapper.closest('.wiki-block');
        if (!el) return;
        let stored = {};
        try { stored = JSON.parse(el.dataset.propsJson || '{}'); } catch { stored = {}; }
        stored.html = html;
        el.dataset.propsJson = JSON.stringify(stored);
        scheduleNotify(state);
    };
    const loadPreview = () => {
        const el = wrapper.closest('.wiki-block');
        if (!html.trim()) {
            frame.hidden = true;
            note.textContent = 'Write some HTML to see it here.';
            return;
        }
        if (!el || !state.dotNetRef) return;
        state.dotNetRef.invokeMethodAsync('HtmlBlockFrameUrl', el.dataset.blockId, html).then(url => {
            if (!url) throw new Error('no url');
            frame.hidden = false;
            note.textContent = 'Shows what was last saved. Scripts run in a sandbox, away from Sentinel.';
            frame.src = url;
        }).catch(() => {
            frame.hidden = true;
            note.textContent = 'The preview shows once the page is saved.';
        });
    };
    let refreshTimer = null;
    source.addEventListener('input', () => {
        html = source.value.slice(0, HTML_BLOCK_MAX);
        store();
    });
    // Autosave runs a moment after typing stops; the preview follows once it has.
    source.addEventListener('blur', () => {
        clearTimeout(refreshTimer);
        refreshTimer = setTimeout(loadPreview, 2500);
    });
    source.addEventListener('keydown', event => event.stopPropagation());
    edit.addEventListener('click', () => {
        editing = !editing;
        showEditing();
        if (editing) source.focus();
        else loadPreview();
    });
    refresh.addEventListener('click', loadPreview);

    showEditing();
    wrapper.append(bar, source, frame, note);
    queueMicrotask(loadPreview);
    return wrapper;
}

function createLiveBlockBody(block, state) {
    const props = block.props || {};
    const kind = props.kind || '';
    let recordId = props.recordId || '';
    let recordLabel = props.recordLabel || '';
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-live-block';
    wrapper.contentEditable = 'false';
    wrapper.dataset.liveKind = kind;
    let timer = null;
    let generation = 0;

    const store = () => {
        const el = wrapper.closest('.wiki-block');
        if (!el) return;
        let stored = {};
        try { stored = JSON.parse(el.dataset.propsJson || '{}'); } catch { stored = {}; }
        stored.kind = kind;
        stored.recordId = recordId;
        stored.recordLabel = recordLabel;
        el.dataset.propsJson = JSON.stringify(stored);
        notifyChanged(state);
    };

    const stopTimer = () => { if (timer) { clearInterval(timer); timer = null; } };

    const text = (tag, className, value) => {
        const node = document.createElement(tag);
        if (className) node.className = className;
        node.textContent = value;
        return node;
    };

    const renderPicker = () => {
        stopTimer();
        wrapper.replaceChildren();
        const header = text('div', 'wiki-live-header', `${LIVE_KIND_NAMES[kind] || 'Live block'}: choose what to show`);
        const search = document.createElement('input');
        search.type = 'search';
        search.className = 'form-control form-control-sm wiki-live-search';
        search.placeholder = 'Search…';
        search.setAttribute('aria-label', `Search for a ${(LIVE_KIND_NAMES[kind] || 'record').toLowerCase()}`);
        const results = document.createElement('div');
        results.className = 'wiki-live-results';
        results.setAttribute('role', 'listbox');
        let debounce = null;
        const load = () => {
            const mine = ++generation;
            state.dotNetRef.invokeMethodAsync('SearchLiveBlockTargets', kind, search.value).then(items => {
                if (mine !== generation) return;
                results.replaceChildren();
                if (!items.length) {
                    results.appendChild(text('div', 'wiki-live-empty', search.value ? 'Nothing matches.' : 'Nothing to show, or only Admins can use live blocks.'));
                    return;
                }
                for (const item of items) {
                    const option = document.createElement('button');
                    option.type = 'button';
                    option.className = 'wiki-live-option';
                    option.setAttribute('role', 'option');
                    option.append(text('span', 'wiki-live-option-label', item.label), text('span', 'wiki-live-option-detail', item.detail || ''));
                    option.addEventListener('click', () => {
                        recordId = item.id;
                        recordLabel = item.label;
                        store();
                        renderCard();
                    });
                    results.appendChild(option);
                }
            }).catch(() => {
                results.replaceChildren(text('div', 'wiki-live-empty', 'Live blocks are not available here.'));
            });
        };
        search.addEventListener('input', () => { clearTimeout(debounce); debounce = setTimeout(load, 250); });
        // Enter inside the page's form must not submit it.
        search.addEventListener('keydown', event => { if (event.key === 'Enter') event.preventDefault(); });
        wrapper.append(header, search, results);
        load();
    };

    const drawCard = card => {
        wrapper.replaceChildren();
        const header = document.createElement('div');
        header.className = 'wiki-live-header';
        const kindLabel = text('span', 'wiki-live-kind', `Live ${LIVE_KIND_NAMES[kind] || ''}`.trim());
        const asOf = text('span', 'wiki-live-asof', card.asOf ? `Updated ${card.asOf}` : '');
        const actions = document.createElement('span');
        actions.className = 'wiki-live-actions';
        const refresh = document.createElement('button');
        refresh.type = 'button';
        refresh.className = 'wiki-live-action';
        refresh.title = 'Refresh now';
        refresh.setAttribute('aria-label', 'Refresh now');
        refresh.textContent = '↻';
        refresh.addEventListener('click', () => fetchCard());
        actions.appendChild(refresh);
        if (LIVE_KINDS_WITH_RECORD.has(kind)) {
            const change = document.createElement('button');
            change.type = 'button';
            change.className = 'wiki-live-action';
            change.textContent = 'Change';
            change.addEventListener('click', renderPicker);
            actions.appendChild(change);
        }
        header.append(kindLabel, asOf, actions);
        wrapper.appendChild(header);

        if (card.error) {
            wrapper.appendChild(text('div', 'wiki-live-error', card.error));
            return;
        }
        const title = card.link ? document.createElement('a') : document.createElement('div');
        title.className = 'wiki-live-title';
        title.textContent = card.title;
        if (card.link) title.href = card.link;
        wrapper.appendChild(title);
        if (card.subtitle) wrapper.appendChild(text('div', 'wiki-live-subtitle', card.subtitle));
        if (card.fields.length) {
            const fields = document.createElement('dl');
            fields.className = 'wiki-live-fields';
            for (const field of card.fields) {
                const item = document.createElement('div');
                item.append(text('dt', '', field.label), text('dd', '', field.value));
                fields.appendChild(item);
            }
            wrapper.appendChild(fields);
        }
        if (card.bars.length) {
            const bars = document.createElement('div');
            bars.className = 'wiki-live-bars';
            for (const bar of card.bars) {
                const row = document.createElement('div');
                row.className = 'wiki-live-bar';
                const track = document.createElement('span');
                track.className = 'wiki-live-bar-track';
                const fill = document.createElement('span');
                fill.className = 'wiki-live-bar-fill';
                fill.style.width = `${Math.max(2, Math.round(bar.share * 100))}%`;
                track.appendChild(fill);
                row.append(text('span', 'wiki-live-bar-label', bar.label), track, text('span', 'wiki-live-bar-value', bar.value));
                bars.appendChild(row);
            }
            wrapper.appendChild(bars);
        }
        if (card.rows.length) {
            const list = document.createElement('ul');
            list.className = 'wiki-live-rows';
            for (const row of card.rows) {
                const item = document.createElement('li');
                const line = row.link ? document.createElement('a') : document.createElement('span');
                line.textContent = row.text;
                if (row.link) line.href = row.link;
                item.append(text('span', 'wiki-live-row-day', row.day), line);
                if (row.status) item.appendChild(text('span', 'wiki-live-row-status', row.status));
                list.appendChild(item);
            }
            wrapper.appendChild(list);
        }
    };

    const fetchCard = () => {
        const mine = ++generation;
        return state.dotNetRef.invokeMethodAsync('GetLiveBlock', kind, recordId).then(card => {
            if (mine !== generation) return;
            drawCard(card);
            // A record the editor picked keeps its label current for previews and exports.
            if (!card.error && LIVE_KINDS_WITH_RECORD.has(kind) && card.title && card.title !== recordLabel) {
                recordLabel = card.title;
                store();
            }
        }).catch(() => {
            if (mine !== generation) return;
            wrapper.replaceChildren(text('div', 'wiki-live-error', 'Live blocks are not available here.'));
            stopTimer();
        });
    };

    const renderCard = () => {
        wrapper.replaceChildren(text('div', 'wiki-live-loading', 'Loading live data…'));
        fetchCard();
        stopTimer();
        let attached = wrapper.isConnected;
        timer = setInterval(() => {
            // Stops once the block has left the page (deleted, page switched), not before it
            // is first attached.
            if (!wrapper.isConnected) { if (attached) stopTimer(); return; }
            attached = true;
            if (document.visibilityState === 'visible') fetchCard();
        }, LIVE_REFRESH_MS);
    };

    if (!LIVE_KIND_NAMES[kind]) {
        wrapper.appendChild(text('div', 'wiki-live-error', 'This kind of live block is not supported.'));
    } else if (LIVE_KINDS_WITH_RECORD.has(kind) && !recordId) {
        // Built before it is in the page; the first search runs once it is attached.
        queueMicrotask(renderPicker);
    } else {
        queueMicrotask(renderCard);
    }
    return wrapper;
}

// ---- Button block ----
// The label is the block's own text; this row picks what clicking it does. Settings live in the
// block's props (action, url, workflowId, workflowName), so they save, undo and copy with the
// block. Workflows are listed and run by the Wiki component (ListButtonWorkflows /
// RunButtonWorkflow), which only allows Admins - the Automation area is Admin-only.
function createButtonSettings(block, state) {
    const props = block.props || {};
    const row = document.createElement('div');
    row.className = 'wiki-button-settings';
    row.contentEditable = 'false';

    const action = document.createElement('select');
    action.className = 'form-select form-select-sm';
    action.setAttribute('aria-label', 'What the button does');
    for (const [value, label] of [['link', 'Open a link'], ['workflow', 'Run an automation'], ['template', 'Insert a template']]) {
        const option = document.createElement('option');
        option.value = value;
        option.textContent = label;
        action.appendChild(option);
    }
    action.value = props.action === 'workflow' || props.action === 'template' ? props.action : 'link';

    // F-310 template button (03-12-26): inserts a saved block template under the button.
    const template = document.createElement('select');
    template.className = 'form-select form-select-sm';
    template.setAttribute('aria-label', 'Template to insert');
    const currentTemplate = document.createElement('option');
    currentTemplate.value = props.templateId || '';
    currentTemplate.textContent = props.templateName || 'Choose a template…';
    template.appendChild(currentTemplate);
    let templatesLoaded = false;
    const loadTemplates = () => {
        if (templatesLoaded) return;
        templatesLoaded = true;
        state.dotNetRef.invokeMethodAsync('ListButtonTemplates').then(items => {
            template.replaceChildren();
            const placeholder = document.createElement('option');
            placeholder.value = '';
            placeholder.textContent = items && items.length ? 'Choose a template…' : 'No block templates yet';
            template.appendChild(placeholder);
            for (const item of items || []) {
                const option = document.createElement('option');
                option.value = item.id;
                option.textContent = item.name;
                template.appendChild(option);
            }
            template.value = props.templateId || '';
        }).catch(() => { templatesLoaded = false; });
    };
    template.addEventListener('focus', loadTemplates);
    template.addEventListener('mousedown', loadTemplates);

    const url = document.createElement('input');
    url.type = 'text';
    url.className = 'form-control form-control-sm';
    url.placeholder = 'https://… or /admin/…';
    url.setAttribute('aria-label', 'Button link');
    url.value = props.url || '';

    const workflow = document.createElement('select');
    workflow.className = 'form-select form-select-sm';
    workflow.setAttribute('aria-label', 'Workflow to run');
    const current = document.createElement('option');
    current.value = props.workflowId || '';
    current.textContent = props.workflowName || 'Choose a workflow…';
    workflow.appendChild(current);
    let workflowsLoaded = false;
    const loadWorkflows = () => {
        if (workflowsLoaded) return;
        workflowsLoaded = true;
        state.dotNetRef.invokeMethodAsync('ListButtonWorkflows').then(items => {
            workflow.replaceChildren();
            const placeholder = document.createElement('option');
            placeholder.value = '';
            placeholder.textContent = items.length ? 'Choose a workflow…' : 'Only Admins can use automations';
            workflow.appendChild(placeholder);
            for (const item of items) {
                const option = document.createElement('option');
                option.value = item.id;
                option.textContent = item.name;
                workflow.appendChild(option);
            }
            workflow.value = props.workflowId || '';
        }).catch(() => { workflowsLoaded = false; });
    };
    workflow.addEventListener('focus', loadWorkflows);
    workflow.addEventListener('mousedown', loadWorkflows);

    const run = document.createElement('button');
    run.type = 'button';
    run.className = 'btn btn-sm btn-primary';
    const status = document.createElement('span');
    status.className = 'wiki-button-status small';
    status.setAttribute('role', 'status');

    const save = () => {
        const el = row.closest('.wiki-block');
        if (!el) return;
        let stored = {};
        try { stored = JSON.parse(el.dataset.propsJson || '{}'); } catch { stored = {}; }
        stored.action = action.value;
        stored.url = url.value.trim();
        stored.workflowId = workflow.value || '';
        stored.workflowName = workflow.value ? (workflow.selectedOptions[0]?.textContent || '') : '';
        stored.templateId = template.value || '';
        stored.templateName = template.value ? (template.selectedOptions[0]?.textContent || '') : '';
        el.dataset.propsJson = JSON.stringify(stored);
        notifyChanged(state);
    };
    const refresh = () => {
        const isWorkflow = action.value === 'workflow';
        const isTemplate = action.value === 'template';
        url.hidden = isWorkflow || isTemplate;
        workflow.hidden = !isWorkflow;
        template.hidden = !isTemplate;
        run.textContent = isWorkflow ? 'Run' : isTemplate ? 'Insert' : 'Open';
        status.textContent = '';
    };
    action.addEventListener('change', () => { refresh(); save(); if (action.value === 'workflow') loadWorkflows(); if (action.value === 'template') loadTemplates(); });
    template.addEventListener('change', save);
    url.addEventListener('change', save);
    url.addEventListener('keydown', event => { if (event.key === 'Enter') { event.preventDefault(); save(); } });
    workflow.addEventListener('change', save);

    run.addEventListener('click', async () => {
        const label = row.closest('.wiki-block')?.querySelector('[contenteditable="true"]')?.textContent.trim() || 'this button';
        if (action.value === 'link') {
            const target = safeButtonUrl(url.value.trim());
            if (target) window.open(target, '_blank', 'noopener');
            else status.textContent = 'Enter a web address (https://…) or a path in this site first.';
            return;
        }
        if (action.value === 'template') {
            if (!template.value) { status.textContent = 'Choose a template first.'; return; }
            if (state.locked) return;
            // The template's blocks go in after the button (the block picker's own path).
            const blockEl = row.closest('.wiki-block');
            if (blockEl) focusBlock(blockEl);
            state.dotNetRef.invokeMethodAsync('InsertBlockTemplateById', template.value).catch(() => { status.textContent = 'The template could not be inserted.'; });
            return;
        }
        if (!workflow.value) { status.textContent = 'Choose a workflow first.'; return; }
        const name = workflow.selectedOptions[0]?.textContent || 'the workflow';
        // Not window.confirm: it crashes the Mac app's web view (AGENTS.md).
        const confirmed = window.gwsPrompt?.confirm ? await window.gwsPrompt.confirm(`Run "${name}" from "${label}"?`) : false;
        if (!confirmed) return;
        run.disabled = true;
        status.textContent = 'Running…';
        try {
            status.textContent = await state.dotNetRef.invokeMethodAsync('RunButtonWorkflow', row.closest('.wiki-block')?.dataset.blockId || '', workflow.value);
        } catch {
            status.textContent = 'The workflow could not be started.';
        } finally {
            run.disabled = false;
        }
    });

    refresh();
    row.append(action, url, workflow, template, run, status);
    return row;
}

// http(s) links and paths on this site only - never javascript: or data: URLs.
function safeButtonUrl(value) {
    if (!value) return null;
    if (value.startsWith('/') && !value.startsWith('//')) return value;
    try {
        const parsed = new URL(value);
        return parsed.protocol === 'https:' || parsed.protocol === 'http:' ? parsed.href : null;
    } catch {
        return null;
    }
}

// Equation/code blocks show a rendered KaTeX/highlight.js preview whenever the block isn't
// focused, and fall back to the plain contentEditable text while it is - two separate DOM nodes
// (see the .wiki-has-rich-preview rules in app.css) so re-rendering the preview never touches
// the editable element itself and can't disturb its cursor position, even while live-updating on
// every keystroke.
function attachRichPreview(body, content, block) {
    const preview = document.createElement('div');
    preview.className = block.type === 'equation' ? 'wiki-equation-preview'
        : block.type === 'diagram' ? 'wiki-diagram-preview' : 'wiki-code-preview';
    if (block.type === 'equation' || block.type === 'diagram') preview.dataset.placeholder = placeholderFor(block.type);
    body.classList.add('wiki-has-rich-preview');
    body.appendChild(preview);

    // Diagrams redraw after a short pause in typing: Mermaid is slower than KaTeX/highlight.js.
    let diagramTimer = null;
    const render = () => {
        // The same text the block saves: a Shift+Enter line break is a <br>, which textContent
        // would drop - and Mermaid (and multi-line code) needs those newlines.
        const text = richTextFromNode(content).map(span => span.text).join('');
        if (block.type === 'equation') renderKatexInto(preview, text);
        else if (block.type === 'diagram') {
            clearTimeout(diagramTimer);
            diagramTimer = setTimeout(() => renderDiagramInto(preview, text), preview.childElementCount ? 400 : 0);
        }
        else renderHighlightInto(preview, text, block.props && block.props.language);
    };
    preview.addEventListener('mousedown', event => {
        event.preventDefault();
        content.focus();
    });
    content.addEventListener('focus', () => body.classList.add('is-editing-rich'));
    content.addEventListener('blur', () => body.classList.remove('is-editing-rich'));
    content.addEventListener('input', render);
    render();
}

// Mermaid lives in wikiRichContentHydrate.js (window.wikiMermaid), shared with read-only views;
// without it the source shows as text.
function renderDiagramInto(el, source) {
    if (!window.wikiMermaid) {
        el.textContent = source;
        return;
    }
    window.wikiMermaid.renderInto(el, source);
}

// ---- F-198 inline equations (03-12-26): typing $$x^2$$ inside text makes an inline equation;
// clicking one edits its LaTeX. The span is not editable text, so the caret steps over it. ----
function inlineEquationHtml(latex) {
    const safe = escapeHtml(latex);
    return `<span class="wiki-inline-equation" contenteditable="false" tabindex="0" role="button" data-latex="${safe}" aria-label="Equation: ${safe}" title="Edit equation">${safe}</span>`;
}

function renderInlineEquations(root) {
    if (!root || !window.katex) return;
    root.querySelectorAll('.wiki-inline-equation:not([data-rendered])').forEach(el => {
        try {
            window.katex.render(el.dataset.latex || '', el, { throwOnError: false, displayMode: false });
            el.dataset.rendered = 'true';
        } catch { /* leave the source showing */ }
    });
}

function editInlineEquation(state, el) {
    const ask = window.gwsPrompt?.ask;
    if (!ask) return;
    Promise.resolve(ask('Edit the equation (LaTeX). Leave it empty to remove it.', el.dataset.latex || '')).then(answer => {
        if (answer === null || answer === undefined) return;
        const latex = String(answer).trim();
        if (!latex) {
            el.remove();
        } else {
            el.dataset.latex = latex;
            el.setAttribute('aria-label', `Equation: ${latex}`);
            delete el.dataset.rendered;
            el.textContent = latex;
            renderInlineEquations(el.parentElement);
        }
        scheduleNotify(state);
    });
}

// Called on input: "$$...$$" just typed before the caret becomes an inline equation.
function checkInlineEquationTrigger(state, content) {
    const selection = window.getSelection();
    if (!selection || selection.rangeCount === 0) return false;
    const node = selection.anchorNode;
    if (!node || node.nodeType !== Node.TEXT_NODE || !content.contains(node)) return false;
    const before = node.textContent.slice(0, selection.anchorOffset);
    const match = before.match(/\$\$([^$\n]+)\$\$$/);
    if (!match) return false;
    const start = selection.anchorOffset - match[0].length;
    const range = document.createRange();
    range.setStart(node, start);
    range.setEnd(node, selection.anchorOffset);
    range.deleteContents();
    const holder = document.createElement('span');
    holder.innerHTML = inlineEquationHtml(match[1].trim());
    const equation = holder.firstChild;
    range.insertNode(equation);
    const after = document.createTextNode('\u00a0');
    equation.after(after);
    const caret = document.createRange();
    caret.setStart(after, 1);
    caret.collapse(true);
    selection.removeAllRanges();
    selection.addRange(caret);
    renderInlineEquations(content);
    scheduleNotify(state);
    return true;
}

function renderKatexInto(el, latex) {
    if (!latex.trim()) {
        el.textContent = '';
        el.classList.remove('has-error');
        return;
    }
    if (!window.katex) {
        el.textContent = latex;
        return;
    }
    try {
        window.katex.render(latex, el, { throwOnError: false, displayMode: true });
        el.classList.remove('has-error');
    } catch {
        el.textContent = latex;
        el.classList.add('has-error');
    }
}

function renderHighlightInto(el, code, language) {
    if (!code.trim()) {
        el.replaceChildren();
        return;
    }
    if (!window.hljs) {
        el.textContent = code;
        return;
    }
    try {
        const result = language && window.hljs.getLanguage(language)
            ? window.hljs.highlight(code, { language })
            : window.hljs.highlightAuto(code);
        const codeEl = document.createElement('code');
        codeEl.className = `language-${result.language || language || 'plaintext'} hljs`;
        codeEl.innerHTML = result.value;
        el.replaceChildren(codeEl);
    } catch {
        el.textContent = code;
    }
}

function createTableBody(block, state) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-native-table-editor';
    const rows = parseTableRows(block);
    const columnCount = Math.max(1, ...rows.map(row => row.length));
    if (rows.length === 0) rows.push(Array.from({ length: columnCount }, () => []));
    for (const row of rows) {
        while (row.length < columnCount) row.push([]);
    }

    const table = document.createElement('table');
    table.className = 'wiki-native-table';
    const hasColumnHeader = !block.props || block.props.hasColumnHeader !== 'false';
    rows.forEach((row, rowIndex) => {
        const tr = document.createElement('tr');
        row.forEach(spans => {
            const cell = document.createElement(hasColumnHeader && rowIndex === 0 ? 'th' : 'td');
            cell.contentEditable = 'plaintext-only' in document.body ? 'plaintext-only' : 'true';
            cell.innerHTML = htmlFromRichText(spans);
            cell.addEventListener('keydown', event => {
                if (event.key === 'Enter') event.preventDefault();
            });
            cell.addEventListener('input', () => scheduleNotify(state));
            tr.appendChild(cell);
        });
        table.appendChild(tr);
    });

    const actions = document.createElement('div');
    actions.className = 'wiki-native-table-actions';
    const addRow = document.createElement('button');
    addRow.type = 'button';
    addRow.textContent = '+ row';
    addRow.addEventListener('click', () => {
        const tr = document.createElement('tr');
        for (let index = 0; index < table.rows[0].cells.length; index++) {
            const cell = document.createElement('td');
            cell.contentEditable = 'plaintext-only' in document.body ? 'plaintext-only' : 'true';
            cell.addEventListener('keydown', event => {
                if (event.key === 'Enter') event.preventDefault();
            });
            cell.addEventListener('input', () => scheduleNotify(state));
            tr.appendChild(cell);
        }
        table.appendChild(tr);
        notifyChanged(state);
    });
    const addColumn = document.createElement('button');
    addColumn.type = 'button';
    addColumn.textContent = '+ column';
    addColumn.addEventListener('click', () => {
        [...table.rows].forEach((row, rowIndex) => {
            const cell = document.createElement(hasColumnHeader && rowIndex === 0 ? 'th' : 'td');
            cell.contentEditable = 'plaintext-only' in document.body ? 'plaintext-only' : 'true';
            cell.addEventListener('keydown', event => {
                if (event.key === 'Enter') event.preventDefault();
            });
            cell.addEventListener('input', () => scheduleNotify(state));
            row.appendChild(cell);
        });
        notifyChanged(state);
    });
    actions.append(addRow, addColumn);
    wrapper.append(table, actions);
    return wrapper;
}

function createColumnsBody(block, state) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-columns-editor';
    if (block.props && block.props.notionPageLinkColumns === 'true') {
        wrapper.classList.add('wiki-notion-page-link-columns');
    }
    const text = (block.richText || []).map(span => span.text || '').join('');
    const fallbackColumns = (text || 'Column one ||| Column two')
        .split('|||', 5)
        .map(column => column.trim());
    let richColumns = fallbackColumns.map(column => [{ text: column }]);
    try {
        const parsed = JSON.parse((block.props && block.props.columnRichTextJson) || '[]');
        if (Array.isArray(parsed) && parsed.length > 0) richColumns = parsed;
    } catch { /* use the plain-text fallback from older Sentinel versions */ }
    let columns = [];
    try {
        const parsed = JSON.parse((block.props && block.props.columnBlocksJson) || '[]');
        if (Array.isArray(parsed) && parsed.length > 0) columns = parsed;
    } catch { /* migrate the rich-text columns below */ }
    if (columns.length === 0) {
        columns = richColumns.map(value => [{ ...emptyBlock('paragraph'), richText: Array.isArray(value) ? value : [{ text: value || '' }] }]);
    }
    while (columns.length < 2) columns.push([emptyBlock('paragraph')]);
    wrapper.dataset.layout = (block.props && block.props.columnLayout) || 'equal';

    const renderColumn = values => {
        const column = document.createElement('section');
        column.className = 'wiki-column-editor';
        const controls = document.createElement('div');
        controls.className = 'wiki-column-controls';

        const moveLeft = document.createElement('button');
        moveLeft.type = 'button';
        moveLeft.title = 'Move column left';
        moveLeft.setAttribute('aria-label', 'Move column left');
        moveLeft.textContent = '←';
        moveLeft.addEventListener('click', () => {
            const previous = column.previousElementSibling;
            if (!previous?.classList.contains('wiki-column-editor')) return;
            wrapper.insertBefore(column, previous);
            refreshColumnControls(wrapper);
            notifyChanged(state);
        });

        const moveRight = document.createElement('button');
        moveRight.type = 'button';
        moveRight.title = 'Move column right';
        moveRight.setAttribute('aria-label', 'Move column right');
        moveRight.textContent = '→';
        moveRight.addEventListener('click', () => {
            const next = column.nextElementSibling;
            if (!next?.classList.contains('wiki-column-editor')) return;
            wrapper.insertBefore(next, column);
            refreshColumnControls(wrapper);
            notifyChanged(state);
        });

        const remove = document.createElement('button');
        remove.type = 'button';
        remove.title = 'Remove column';
        remove.setAttribute('aria-label', 'Remove column');
        remove.textContent = '×';
        remove.addEventListener('click', () => {
            if (wrapper.querySelectorAll(':scope > .wiki-column-editor').length <= 2) return;
            column.remove();
            refreshColumnControls(wrapper);
            notifyChanged(state);
        });

        const content = document.createElement('div');
        content.className = 'wiki-column-blocks';
        const nestedBlocks = Array.isArray(values) && values.length > 0 ? values : [emptyBlock('paragraph')];
        nestedBlocks.forEach(value => content.appendChild(createBlockElement(value, state)));
        syncColumnContentClass(content);
        const addWidget = document.createElement('button');
        addWidget.type = 'button';
        addWidget.className = 'wiki-column-add-widget';
        addWidget.textContent = '+ Add text or widget';
        addWidget.addEventListener('mousedown', event => {
            event.preventDefault();
            event.stopPropagation();
            const created = createBlockElement(emptyBlock('paragraph'), state);
            content.appendChild(created);
            const editor = created.querySelector('.wiki-block-content');
            if (!editor) return;
            focusBlock(created);
            openSuggestionMenu(state, {
                kind: 'slash', anchor: editor, ariaLabel: 'Insert a block or widget',
                items: blockPickerItems(state), group: item => item.group, icon: item => item.icon,
                label: item => item.label, description: item => item.description,
                commit: item => commitBlockPickerItem(state, created, item)
            });
        });
        controls.append(moveLeft, moveRight, remove);
        column.append(controls, content, addWidget);
        return column;
    };

    columns.forEach(column => wrapper.appendChild(renderColumn(column)));
    const add = document.createElement('button');
    add.type = 'button';
    add.className = 'wiki-column-add';
    add.textContent = '+ Add column';
    add.addEventListener('click', () => {
        if (wrapper.querySelectorAll(':scope > .wiki-column-editor').length >= 5) return;
        wrapper.insertBefore(renderColumn([emptyBlock('paragraph')]), add);
        refreshColumnControls(wrapper);
        notifyChanged(state);
    });
    wrapper.appendChild(add);
    refreshColumnControls(wrapper);
    return wrapper;
}

function refreshColumnControls(wrapper) {
    const columns = [...wrapper.querySelectorAll(':scope > .wiki-column-editor')];
    wrapper.style.setProperty('--wiki-col-count', String(Math.max(1, columns.length)));
    columns.forEach((column, index) => {
        column.querySelector('[aria-label="Move column left"]').disabled = index === 0;
        column.querySelector('[aria-label="Move column right"]').disabled = index === columns.length - 1;
        column.querySelector('[aria-label="Remove column"]').disabled = columns.length <= 2;
    });
    const add = wrapper.querySelector(':scope > .wiki-column-add');
    if (add) add.disabled = columns.length >= 5;
}

function clearColumnDropTargets(container) {
    container.querySelectorAll('.wiki-column-editor.is-drop-target')
        .forEach(column => column.classList.remove('is-drop-target'));
}

function setColumnDropTarget(container, columnEditor) {
    container.querySelectorAll('.wiki-column-editor.is-drop-target').forEach(column => {
        if (column !== columnEditor) column.classList.remove('is-drop-target');
    });
    columnEditor?.classList.add('is-drop-target');
}

function isEmptyPlaceholderParagraph(blockEl) {
    return Boolean(blockEl)
        && blockEl.dataset.blockType === 'paragraph'
        && (blockEl.querySelector('.wiki-block-content')?.textContent || '').trim().length === 0;
}

function syncColumnContentClass(columnBlocks) {
    if (!columnBlocks) return;
    columnBlocks.querySelectorAll('.wiki-column-content')
        .forEach(node => node.classList.remove('wiki-column-content'));
    const firstBlock = columnBlocks.querySelector(':scope > .wiki-block');
    if (firstBlock && !TEXTLESS_TYPES.has(firstBlock.dataset.blockType)) {
        firstBlock.querySelector(':scope > .wiki-block-body > .wiki-block-content')
            ?.classList.add('wiki-column-content');
    }
}

function ensureColumnHasBlock(columnBlocks, state) {
    if (!columnBlocks) return;
    if (columnBlocks.querySelectorAll(':scope > .wiki-block').length === 0) {
        columnBlocks.appendChild(createBlockElement(emptyBlock('paragraph'), state));
    }
    syncColumnContentClass(columnBlocks);
}

function findColumnAtPoint(container, x, y, excludedNodes = null) {
    if (!Number.isFinite(x) || !Number.isFinite(y)) return null;
    for (const column of container.querySelectorAll('.wiki-column-editor')) {
        if (excludedNodes && [...excludedNodes].some(node => node === column || node.contains(column))) continue;
        const rect = column.getBoundingClientRect();
        if (rect.width <= 0 || rect.height <= 0) continue;
        if (x >= rect.left && x <= rect.right && y >= rect.top && y <= rect.bottom) {
            return column;
        }
    }
    return null;
}

function createTabsBody(block, state) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-tabs-editor';

    const tabList = document.createElement('div');
    tabList.className = 'wiki-tab-list';
    tabList.setAttribute('role', 'tablist');
    tabList.setAttribute('aria-label', 'Tabs');

    const panels = document.createElement('div');
    panels.className = 'wiki-tab-editor-panels';

    const add = document.createElement('button');
    add.type = 'button';
    add.className = 'wiki-tab-add';
    add.setAttribute('aria-label', 'Add tab');
    add.textContent = '+ Add tab';

    const parseTabs = () => {
        try {
            const parsed = JSON.parse((block.props && block.props.tabsJson) || '[]');
            if (Array.isArray(parsed) && parsed.length > 0) {
                return parsed.map((tab, index) => ({
                    title: String(tab && tab.title || `Tab ${index + 1}`),
                    richText: Array.isArray(tab && tab.richText) ? tab.richText : []
                }));
            }
        } catch { /* use the plain-text fallback below */ }

        const text = (block.richText || []).map(span => span.text || '').join('');
        const fallback = text
            ? text.split('|||').map(value => value.trim())
            : ['', ''];
        return fallback.map((value, index) => ({
            title: `Tab ${index + 1}`,
            richText: value ? [{ text: value }] : []
        }));
    };

    const activateTab = tabId => {
        for (const trigger of tabList.querySelectorAll(':scope > .wiki-tab-trigger')) {
            const active = trigger.dataset.tabId === tabId;
            trigger.classList.toggle('is-active', active);
            trigger.setAttribute('aria-selected', active ? 'true' : 'false');
            trigger.tabIndex = active ? 0 : -1;
        }
        for (const panel of panels.querySelectorAll(':scope > .wiki-tab-editor-panel')) {
            const active = panel.dataset.tabId === tabId;
            panel.classList.toggle('is-active', active);
            panel.hidden = !active;
        }
        wrapper.dataset.activeTabId = tabId;
    };

    const renderTab = value => {
        // The editor can also run in a non-secure about:blank test/document context where
        // crypto.randomUUID is unavailable, so use a module-local DOM identity here. The id
        // is transient UI state; persisted tab identity is its ordered title/content pair.
        const tabId = `tab-${++tabEditorSequence}`;
        const triggerId = `wiki-tab-${block.id}-${tabId}`;
        const panelId = `${triggerId}-panel`;

        const trigger = document.createElement('button');
        trigger.type = 'button';
        trigger.className = 'wiki-tab-trigger';
        trigger.dataset.tabId = tabId;
        trigger.id = triggerId;
        trigger.setAttribute('role', 'tab');
        trigger.setAttribute('aria-controls', panelId);
        trigger.addEventListener('click', () => activateTab(tabId));
        trigger.addEventListener('keydown', event => {
            if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
            event.preventDefault();
            const triggers = [...tabList.querySelectorAll(':scope > .wiki-tab-trigger')];
            const currentIndex = triggers.indexOf(trigger);
            const nextIndex = event.key === 'ArrowLeft'
                ? (currentIndex - 1 + triggers.length) % triggers.length
                : (currentIndex + 1) % triggers.length;
            activateTab(triggers[nextIndex].dataset.tabId);
            triggers[nextIndex].focus();
        });

        const panel = document.createElement('section');
        panel.className = 'wiki-tab-editor-panel';
        panel.dataset.tabId = tabId;
        panel.id = panelId;
        panel.setAttribute('role', 'tabpanel');
        panel.setAttribute('aria-labelledby', triggerId);

        const toolbar = document.createElement('div');
        toolbar.className = 'wiki-tab-controls';
        const title = document.createElement('input');
        title.type = 'text';
        title.className = 'wiki-tab-title';
        title.setAttribute('aria-label', 'Tab name');
        title.maxLength = 80;
        title.value = value.title || '';
        title.addEventListener('input', () => {
            refreshTabControls(wrapper);
            scheduleNotify(state);
        });

        const moveLeft = document.createElement('button');
        moveLeft.type = 'button';
        moveLeft.setAttribute('aria-label', 'Move tab left');
        moveLeft.title = 'Move tab left';
        moveLeft.textContent = '←';
        moveLeft.addEventListener('click', () => {
            const previousTrigger = trigger.previousElementSibling;
            const previousPanel = panel.previousElementSibling;
            if (!previousTrigger?.classList.contains('wiki-tab-trigger')
                || !previousPanel?.classList.contains('wiki-tab-editor-panel')) return;
            tabList.insertBefore(trigger, previousTrigger);
            panels.insertBefore(panel, previousPanel);
            refreshTabControls(wrapper);
            notifyChanged(state);
        });

        const moveRight = document.createElement('button');
        moveRight.type = 'button';
        moveRight.setAttribute('aria-label', 'Move tab right');
        moveRight.title = 'Move tab right';
        moveRight.textContent = '→';
        moveRight.addEventListener('click', () => {
            const nextTrigger = trigger.nextElementSibling;
            const nextPanel = panel.nextElementSibling;
            if (!nextTrigger?.classList.contains('wiki-tab-trigger')
                || !nextPanel?.classList.contains('wiki-tab-editor-panel')) return;
            tabList.insertBefore(nextTrigger, trigger);
            panels.insertBefore(nextPanel, panel);
            refreshTabControls(wrapper);
            notifyChanged(state);
        });

        const remove = document.createElement('button');
        remove.type = 'button';
        remove.setAttribute('aria-label', 'Remove tab');
        remove.title = 'Remove tab';
        remove.textContent = '×';
        remove.addEventListener('click', () => {
            const triggers = [...tabList.querySelectorAll(':scope > .wiki-tab-trigger')];
            if (triggers.length <= 2) return;
            const wasActive = wrapper.dataset.activeTabId === tabId;
            const index = triggers.indexOf(trigger);
            trigger.remove();
            panel.remove();
            refreshTabControls(wrapper);
            if (wasActive) {
                const remaining = [...tabList.querySelectorAll(':scope > .wiki-tab-trigger')];
                activateTab(remaining[Math.min(index, remaining.length - 1)].dataset.tabId);
            }
            notifyChanged(state);
        });

        const content = document.createElement('div');
        content.className = 'wiki-block-content wiki-tab-content';
        content.contentEditable = 'true';
        content.dataset.placeholder = 'Type in this tab';
        content.innerHTML = htmlFromRichText(Array.isArray(value.richText) ? value.richText : []);
        content.addEventListener('input', () => scheduleNotify(state));

        toolbar.append(title, moveLeft, moveRight, remove);
        panel.append(toolbar, content);
        tabList.insertBefore(trigger, add);
        panels.appendChild(panel);
        return tabId;
    };

    add.addEventListener('click', () => {
        if (tabList.querySelectorAll(':scope > .wiki-tab-trigger').length >= 8) return;
        const count = tabList.querySelectorAll(':scope > .wiki-tab-trigger').length;
        const tabId = renderTab({ title: `Tab ${count + 1}`, richText: [] });
        refreshTabControls(wrapper);
        activateTab(tabId);
        panels.querySelector(`:scope > .wiki-tab-editor-panel[data-tab-id="${tabId}"] .wiki-tab-title`)?.focus();
        notifyChanged(state);
    });

    tabList.appendChild(add);
    wrapper.append(tabList, panels);
    const values = parseTabs();
    while (values.length < 2) values.push({ title: `Tab ${values.length + 1}`, richText: [] });
    const firstTabId = values.map(renderTab)[0];
    refreshTabControls(wrapper);
    activateTab(firstTabId);
    return wrapper;
}

function refreshTabControls(wrapper) {
    const tabList = wrapper.querySelector(':scope > .wiki-tab-list');
    const panels = wrapper.querySelector(':scope > .wiki-tab-editor-panels');
    if (!tabList || !panels) return;

    const triggers = [...tabList.querySelectorAll(':scope > .wiki-tab-trigger')];
    triggers.forEach((trigger, index) => {
        const panel = panels.querySelector(`:scope > .wiki-tab-editor-panel[data-tab-id="${trigger.dataset.tabId}"]`);
        const title = panel?.querySelector('.wiki-tab-title');
        trigger.textContent = title?.value.trim() || `Tab ${index + 1}`;
        panel?.querySelector('[aria-label="Move tab left"]')?.toggleAttribute('disabled', index === 0);
        panel?.querySelector('[aria-label="Move tab right"]')?.toggleAttribute('disabled', index === triggers.length - 1);
        panel?.querySelector('[aria-label="Remove tab"]')?.toggleAttribute('disabled', triggers.length <= 2);
    });
    tabList.querySelector(':scope > .wiki-tab-add')?.toggleAttribute('disabled', triggers.length >= 8);
}

function parseTableRows(block) {
    try {
        const richRows = JSON.parse((block.props && block.props.tableJson) || '[]');
        if (Array.isArray(richRows) && richRows.length > 0) return richRows;
    } catch { /* use the text fallback written by earlier Sentinel versions */ }

    const text = (block.richText || []).map(span => span.text || '').join('');
    return (text || '').split('\n')
        .map(line => line.split('|').map(cell => [{ text: cell.trim() }]))
        .filter(row => row.some(cell => cell.some(span => span.text.length > 0)));
}

function serializeTable(blockEl) {
    return [...blockEl.querySelectorAll('.wiki-native-table tr')]
        .map(row => [...row.cells].map(cell => cell.textContent.trim()).join(' | '))
        .join('\n');
}

function serializeTableRichText(blockEl) {
    return [...blockEl.querySelectorAll('.wiki-native-table tr')]
        .map(row => [...row.cells].map(cell => richTextFromNode(cell)));
}

function refreshBlockPresentation(container) {
    refreshNumberedListMarkers(container);
    refreshToggleVisibility(container);
    container.querySelectorAll(':scope > .wiki-block > .wiki-block-body > .wiki-column-content')
        .forEach(node => node.classList.remove('wiki-column-content'));
    container.querySelectorAll('.wiki-column-blocks').forEach(columnBlocks => {
        syncColumnContentClass(columnBlocks);
        refreshNumberedListMarkers(columnBlocks);
        refreshToggleVisibility(columnBlocks);
    });
    refreshDateChips(container);
}

function refreshNumberedListMarkers(container) {
    const counters = new Map();
    let previousType = '';
    let previousIndent = -1;
    for (const block of container.querySelectorAll(':scope > .wiki-block')) {
        const type = block.dataset.blockType;
        const indent = Number(block.dataset.indent || '0');
        if (type !== 'numbered_list_item') {
            counters.clear();
            previousType = type;
            previousIndent = indent;
            continue;
        }

        if (previousType !== 'numbered_list_item' || indent > previousIndent) {
            const requested = Number(block.dataset.number || '1');
            counters.set(indent, Number.isFinite(requested) && requested > 0 ? requested : 1);
        } else {
            counters.set(indent, (counters.get(indent) || 0) + 1);
        }
        for (const key of [...counters.keys()]) {
            if (key > indent) counters.delete(key);
        }
        const marker = block.querySelector('.wiki-list-marker');
        if (marker) marker.textContent = `${counters.get(indent)}.`;
        previousType = type;
        previousIndent = indent;
    }
}

function refreshToggleVisibility(container) {
    const blocks = [...container.querySelectorAll(':scope > .wiki-block')];
    blocks.forEach(block => block.classList.remove('is-toggle-hidden'));
    blocks.forEach((block, index) => {
        if (block.dataset.blockType !== 'toggle') return;
        const isOpen = block.dataset.open === 'true';
        const button = block.querySelector('.wiki-toggle-button');
        if (button) {
            // One arrow, turned by CSS (200 ms, as in Notion) rather than swapped for another glyph.
            if (button.textContent !== '▸') button.textContent = '▸';
            button.setAttribute('aria-expanded', String(isOpen));
        }
        if (isOpen) return;

        const indent = Number(block.dataset.indent || '0');
        for (let childIndex = index + 1; childIndex < blocks.length; childIndex++) {
            const childIndent = Number(blocks[childIndex].dataset.indent || '0');
            if (childIndent <= indent) break;
            blocks[childIndex].classList.add('is-toggle-hidden');
        }
    });
}

function mediaUrlLabel(type) {
    switch (type) {
        case 'image': return 'Image';
        case 'video': return 'Video';
        case 'audio': return 'Audio';
        case 'pdf': return 'PDF';
        case 'file': return 'File';
        default: return 'Embed';
    }
}

function mediaUrlPlaceholder(type) {
    switch (type) {
        case 'image': return 'Paste an image URL and press Enter';
        case 'video': return 'Paste a video URL and press Enter';
        case 'audio': return 'Paste an audio URL and press Enter';
        case 'pdf': return 'Paste a PDF URL and press Enter';
        case 'file': return 'Paste a file URL and press Enter';
        default: return 'Paste a link and press Enter';
    }
}

function createMediaBody(block, state) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-media-block';
    const url = (block.props && block.props.url) || '';
    wrapper.classList.toggle('has-source', Boolean(url));

    const input = document.createElement('input');
    input.type = 'text';
    input.className = 'form-control form-control-sm';
    input.placeholder = mediaUrlPlaceholder(block.type);
    input.value = url;
    input.setAttribute('aria-label', `${mediaUrlLabel(block.type)} URL`);

    const preview = document.createElement('div');
    preview.className = 'wiki-media-preview';
    renderMediaPreview(preview, block.type, url, (block.props && block.props.fileName) || '', (block.props && block.props.mediaKind) || '');

    // F-657 (03-12-26): replacing a file or link keeps the ones before it, newest first, to open
    // or bring back (props.versionsJson).
    const versions = document.createElement('details');
    versions.className = 'wiki-media-versions';
    const readVersions = () => {
        const el = wrapper.closest('.wiki-block');
        try { return JSON.parse(JSON.parse(el?.dataset.propsJson || '{}').versionsJson || '[]'); } catch { return []; }
    };
    const writeVersions = list => {
        const el = wrapper.closest('.wiki-block');
        if (!el) return;
        let stored = {};
        try { stored = JSON.parse(el.dataset.propsJson || '{}'); } catch { stored = {}; }
        stored.versionsJson = JSON.stringify(list.slice(0, 20));
        el.dataset.propsJson = JSON.stringify(stored);
    };
    const renderVersions = () => {
        const list = readVersions();
        const wasOpen = versions.open;
        versions.replaceChildren();
        versions.hidden = list.length === 0;
        if (list.length === 0) return;
        const summary = document.createElement('summary');
        summary.textContent = `Earlier versions (${list.length})`;
        versions.appendChild(summary);
        list.forEach((version, index) => {
            const row = document.createElement('div');
            row.className = 'wiki-media-version';
            const link = document.createElement('a');
            link.href = safeRichTextHref(version.url) || '#';
            link.target = '_blank';
            link.rel = 'noopener noreferrer';
            link.textContent = version.fileName || version.url;
            const when = document.createElement('small');
            when.textContent = version.at ? new Date(version.at).toLocaleString('en-GB', { day: '2-digit', month: '2-digit', year: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false }).replace(/\//g, '-').replace(',', '') : '';
            const restore = document.createElement('button');
            restore.type = 'button';
            restore.className = 'btn btn-sm btn-link';
            restore.textContent = 'Restore';
            restore.disabled = !!state.locked;
            restore.addEventListener('click', () => {
                const rest = list.filter((_, i) => i !== index);
                const current = input.value.trim();
                const el = wrapper.closest('.wiki-block');
                if (current) rest.unshift({ url: current, fileName: el?.dataset.fileName || '', at: new Date().toISOString() });
                writeVersions(rest);
                input.value = version.url;
                if (el) { el.dataset.url = version.url; if (version.fileName) el.dataset.fileName = version.fileName; }
                lastUrl = version.url;
                wrapper.classList.toggle('has-source', true);
                renderMediaPreview(preview, block.type, version.url, version.fileName || '', el?.dataset.mediaKind || '');
                renderVersions();
                notifyChanged(state);
            });
            row.append(link, when, restore);
            versions.appendChild(row);
        });
        versions.open = wasOpen;
    };
    let lastUrl = url;

    const commit = () => {
        const el = wrapper.closest('.wiki-block');
        const next = input.value.trim();
        if (next === lastUrl && el?.dataset.url === next) return;
        if (lastUrl && next !== lastUrl) {
            writeVersions([{ url: lastUrl, fileName: el?.dataset.fileName || '', at: new Date().toISOString() }, ...readVersions()]);
            if (el) delete el.dataset.fileName;
        }
        lastUrl = next;
        el.dataset.url = next;
        wrapper.classList.toggle('has-source', Boolean(next));
        renderMediaPreview(preview, block.type, next, el?.dataset.fileName || '', el?.dataset.mediaKind || '');
        renderVersions();
        notifyChanged(state);
    };
    input.addEventListener('keydown', event => {
        if (event.key === 'Enter') { event.preventDefault(); commit(); }
    });
    input.addEventListener('blur', commit);

    wrapper.append(input, preview, versions);
    queueMicrotask(renderVersions);
    return wrapper;
}

// Mirrors GwsBusinessSuite.Application.Wiki.WikiEmbedResolver so the live editor preview
// matches the server-rendered page - keep both in sync when adding a provider. Every pattern
// is anchored to a fixed hostname; an unrecognized URL always falls back to a plain link.
const EMBED_PROVIDERS = [
    { name: 'YouTube', pattern: /^https?:\/\/(?:www\.)?(?:youtube\.com\/watch\?v=|youtube\.com\/embed\/|youtu\.be\/)([\w-]{6,})/i,
        embedUrl: match => `https://www.youtube.com/embed/${match[1]}` },
    { name: 'Vimeo', pattern: /^https?:\/\/(?:www\.)?vimeo\.com\/(\d+)/i,
        embedUrl: match => `https://player.vimeo.com/video/${match[1]}` },
    { name: 'Spotify', pattern: /^https?:\/\/open\.spotify\.com\/(track|album|playlist|episode|show|artist)\/([\w]+)/i,
        embedUrl: match => `https://open.spotify.com/embed/${match[1]}/${match[2]}` },
    { name: 'Figma', pattern: /^https?:\/\/(?:www\.)?figma\.com\/(?:file|proto|design)\/[\w-]+\//i,
        embedUrl: (match, url) => `https://www.figma.com/embed?embed_host=sentinel&url=${encodeURIComponent(url)}` },
    { name: 'CodePen', pattern: /^https?:\/\/codepen\.io\/([\w-]+)\/pen\/([\w-]+)/i,
        embedUrl: match => `https://codepen.io/${match[1]}/embed/${match[2]}?default-tab=result` },
    { name: 'Trello', pattern: /^https?:\/\/trello\.com\/b\/([A-Za-z0-9]+)/i,
        embedUrl: match => `https://trello.com/b/${match[1]}.html` },
    { name: 'Loom', pattern: /^https?:\/\/(?:www\.)?loom\.com\/share\/([\w]+)/i,
        embedUrl: match => `https://www.loom.com/embed/${match[1]}` }
];

function resolveEmbedUrl(url) {
    if (!url) return null;
    const trimmed = url.trim();
    for (const provider of EMBED_PROVIDERS) {
        const match = trimmed.match(provider.pattern);
        if (match) return { embedUrl: provider.embedUrl(match, trimmed), name: provider.name };
    }
    return null;
}

function icon(bootstrapIconClass) {
    const el = document.createElement('i');
    el.className = `bi ${bootstrapIconClass}`;
    el.setAttribute('aria-hidden', 'true');
    return el;
}

function renderMediaPreview(preview, type, url, fileName = '', mediaKind = '') {
    preview.innerHTML = '';
    if (!url) return;
    const safeUrl = safeMediaHref(url);
    if (!safeUrl) return;
    if (type === 'image') {
        const img = document.createElement('img');
        img.src = safeUrl;
        img.loading = 'lazy';
        img.className = 'wiki-media-image';
        img.alt = '';
        preview.appendChild(img);
        return;
    }

    // type is 'video'/'audio' for real Video/Audio blocks (Phase 5.4); mediaKind is the older
    // fallback still set on Embed blocks imported from Notion before that split existed (see
    // NotionMapping.MapBlock and WikiBlockHtmlRenderer.RenderEmbed's own mediaKind fallback).
    const playerKind = type === 'video' || type === 'audio' ? type : (mediaKind === 'video' || mediaKind === 'audio' ? mediaKind : null);
    if (playerKind) {
        const player = document.createElement(playerKind);
        player.className = 'wiki-embed-media';
        player.src = safeUrl;
        player.controls = true;
        player.preload = 'metadata';
        preview.appendChild(player);
        return;
    }

    if (type === 'pdf') {
        const wrapper = document.createElement('div');
        wrapper.className = 'wiki-pdf-block';
        const frame = document.createElement('iframe');
        frame.className = 'wiki-pdf-viewer';
        frame.src = safeUrl;
        frame.title = 'PDF document';
        frame.loading = 'lazy';
        const link = document.createElement('a');
        link.href = safeUrl;
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.append(icon('bi-file-earmark-pdf'), document.createTextNode(' Open PDF'));
        wrapper.append(frame, link);
        preview.appendChild(wrapper);
        return;
    }

    if (type === 'file') {
        const link = document.createElement('a');
        link.className = 'wiki-file-block';
        link.href = safeUrl;
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.setAttribute('download', '');
        const label = document.createElement('span');
        label.textContent = fileName || safeUrl;
        link.append(icon('bi-file-earmark-arrow-down'), label);
        preview.appendChild(link);
        return;
    }

    const resolved = resolveEmbedUrl(safeUrl);
    if (resolved) {
        const frame = document.createElement('div');
        frame.className = 'wiki-embed-frame';
        frame.dataset.provider = resolved.name;
        const iframe = document.createElement('iframe');
        iframe.src = resolved.embedUrl;
        iframe.loading = 'lazy';
        iframe.allowFullscreen = true;
        iframe.setAttribute('sandbox', 'allow-scripts allow-same-origin allow-popups allow-presentation');
        iframe.setAttribute('referrerpolicy', 'strict-origin-when-cross-origin');
        frame.appendChild(iframe);
        preview.appendChild(frame);
        return;
    }

    const link = document.createElement('a');
    link.href = safeUrl;
    link.target = '_blank';
    link.rel = 'noopener noreferrer';
    link.className = 'wiki-embed-link';
    link.textContent = fileName || safeUrl;
    if (fileName) link.title = safeUrl;
    preview.appendChild(link);
}

function inlineViewIcon(type) {
    switch (type) {
        case 'board': return 'bi-kanban';
        case 'calendar': return 'bi-calendar3';
        case 'gallery': return 'bi-grid';
        case 'timeline': return 'bi-calendar-range';
        case 'chart': return 'bi-bar-chart';
        case 'form': return 'bi-ui-checks';
        case 'list': return 'bi-list-ul';
        default: return 'bi-table';
    }
}

function createPageLinkBody(block) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-block-content wiki-page-link-card';

    const pageId = String((block.props && block.props.pageId) || '').trim();
    const title = String((block.props && block.props.pageTitle)
        || block.richText?.[0]?.text
        || 'Untitled').trim() || 'Untitled';
    const pageIcon = String((block.props && block.props.pageIcon) || '📄').trim() || '📄';

    const icon = document.createElement('span');
    icon.className = 'wiki-page-link-icon';
    icon.setAttribute('aria-hidden', 'true');
    icon.textContent = pageIcon;

    const titleElement = document.createElement(isUuid(pageId) ? 'a' : 'span');
    if (titleElement instanceof HTMLAnchorElement) titleElement.href = `wikilink:${pageId}`;
    titleElement.className = 'wiki-page-link-title';
    titleElement.textContent = title;

    const arrow = document.createElement('span');
    arrow.className = 'wiki-page-link-arrow';
    arrow.setAttribute('aria-hidden', 'true');
    arrow.textContent = '›';

    wrapper.append(icon, titleElement, arrow);
    return wrapper;
}

function createLinkedDatabaseBody(block, state) {
    const wrapper = document.createElement('div');
    wrapper.className = 'wiki-linked-database-editor';
    const isInline = block.type === 'inline_database';
    wrapper.classList.toggle('is-inline', isInline);
    wrapper.classList.toggle('is-live-view', !isInline);
    let databaseId = (block.props && block.props.databaseId) || '';
    let databaseTitle = (block.props && block.props.databaseTitle) || '';
    let databaseIcon = (block.props && block.props.databaseIcon) || '';
    let databaseViewId = (block.props && block.props.databaseViewId) || '';
    let databaseViewName = (block.props && block.props.databaseViewName) || '';
    let searchGeneration = 0;

    const syncBlockDataset = () => {
        const blockEl = wrapper.closest('.wiki-block');
        if (!blockEl) return;
        blockEl.dataset.databaseId = databaseId;
        blockEl.dataset.databaseTitle = databaseTitle;
        blockEl.dataset.databaseIcon = databaseIcon;
        blockEl.dataset.databaseViewId = databaseViewId;
        blockEl.dataset.databaseViewName = databaseViewName;
    };

    const clearSource = () => {
        databaseId = '';
        databaseTitle = '';
        databaseIcon = '';
        databaseViewId = '';
        databaseViewName = '';
        syncBlockDataset();
        render();
        notifyChanged(state);
    };

    const clearView = () => {
        databaseViewId = '';
        databaseViewName = '';
        syncBlockDataset();
        render();
        notifyChanged(state);
    };

    const renderViewChooser = () => {
        wrapper.innerHTML = '<div class="wiki-inline-database-loading">Loading saved views…</div>';
        state.dotNetRef.invokeMethodAsync('GetInlineDatabase', databaseId).then(snapshot => {
            wrapper.innerHTML = '';
            if (!snapshot) {
                const unavailable = document.createElement('div');
                unavailable.className = 'wiki-inline-database-error';
                unavailable.textContent = 'This database is unavailable or you no longer have access.';
                const changeSource = document.createElement('button');
                changeSource.type = 'button';
                changeSource.className = 'wiki-linked-database-change';
                changeSource.textContent = 'Change source';
                changeSource.addEventListener('click', clearSource);
                wrapper.append(unavailable, changeSource);
                return;
            }

            const chooser = document.createElement('div');
            chooser.className = 'wiki-linked-view-chooser';
            const heading = document.createElement('div');
            heading.className = 'wiki-linked-view-chooser-heading';
            const label = document.createElement('strong');
            label.textContent = `Choose a view from ${snapshot.title}`;
            const changeSource = document.createElement('button');
            changeSource.type = 'button';
            changeSource.className = 'wiki-linked-database-change';
            changeSource.textContent = 'Change source';
            changeSource.addEventListener('click', clearSource);
            heading.append(label, changeSource);
            chooser.appendChild(heading);

            const views = document.createElement('div');
            views.className = 'wiki-linked-view-options';
            for (const view of snapshot.views || []) {
                const option = document.createElement('button');
                option.type = 'button';
                option.className = 'wiki-linked-view-option';
                option.innerHTML = `<i class="bi ${inlineViewIcon(view.type)}" aria-hidden="true"></i>`;
                const name = document.createElement('span');
                name.textContent = view.name || view.type;
                option.appendChild(name);
                option.addEventListener('click', () => {
                    databaseViewId = view.id;
                    databaseViewName = view.name || view.type;
                    syncBlockDataset();
                    render();
                    notifyChanged(state);
                });
                views.appendChild(option);
            }
            if (!snapshot.views || snapshot.views.length === 0) {
                const empty = document.createElement('span');
                empty.className = 'wiki-linked-database-empty';
                empty.textContent = 'This database has no saved views.';
                views.appendChild(empty);
            }
            chooser.appendChild(views);
            wrapper.appendChild(chooser);
        }).catch(() => {
            wrapper.innerHTML = '<div class="wiki-inline-database-error">Unable to load saved views.</div>';
        });
    };

    const renderLinkedView = () => {
        wrapper.innerHTML = '<div class="wiki-inline-database-loading">Loading linked view…</div>';
        state.dotNetRef.invokeMethodAsync('GetLinkedDatabase', databaseId, databaseViewId).then(snapshot => {
            if (!snapshot) {
                wrapper.innerHTML = '';
                const unavailable = document.createElement('div');
                unavailable.className = 'wiki-inline-database-error';
                unavailable.textContent = `${databaseViewName || 'This view'} is no longer available.`;
                const actions = document.createElement('div');
                actions.className = 'wiki-inline-database-actions';
                const changeView = document.createElement('button');
                changeView.type = 'button';
                changeView.textContent = 'Choose another view';
                changeView.addEventListener('click', clearView);
                const changeSource = document.createElement('button');
                changeSource.type = 'button';
                changeSource.textContent = 'Change source';
                changeSource.addEventListener('click', clearSource);
                actions.append(changeView, changeSource);
                wrapper.append(unavailable, actions);
                return;
            }

            const selectedView = (snapshot.views || [])[0];
            if (selectedView) {
                databaseViewName = selectedView.name || selectedView.type;
                syncBlockDataset();
            }
            renderInlineDatabaseSnapshot(wrapper, state, snapshot, clearSource, selectedView?.id || databaseViewId, {
                isLinked: true,
                allowCreate: false,
                changeView: clearView,
                saveCell: async (rowId, propertyId, nextValue) => {
                    const saved = await state.dotNetRef.invokeMethodAsync(
                        'SaveInlineDatabaseCell', databaseId, rowId, propertyId, nextValue);
                    return saved
                        ? state.dotNetRef.invokeMethodAsync('GetLinkedDatabase', databaseId, databaseViewId)
                        : null;
                },
                moveRow: async (rowId, groupByPropertyId, optionId, newSortOrder) => {
                    const moved = await state.dotNetRef.invokeMethodAsync(
                        'MoveInlineDatabaseRow', databaseId, rowId, groupByPropertyId, optionId || null, newSortOrder);
                    return moved
                        ? state.dotNetRef.invokeMethodAsync('GetLinkedDatabase', databaseId, databaseViewId)
                        : null;
                }
            });
        }).catch(() => {
            wrapper.innerHTML = '<div class="wiki-inline-database-error">Unable to load this linked view.</div>';
        });
    };

    const render = () => {
        wrapper.innerHTML = '';
        if (databaseId) {
            wrapper.classList.add('has-database');
            if (isInline) {
                renderInlineDatabase(wrapper, state, databaseId, clearSource);
                return;
            }
            if (!databaseViewId) {
                renderViewChooser();
                return;
            }
            renderLinkedView();
            return;
        }

        wrapper.classList.remove('has-database');
        const chooser = document.createElement('div');
        chooser.className = 'wiki-linked-database-chooser';
        const input = document.createElement('input');
        input.type = 'search';
        input.className = 'form-control form-control-sm';
        input.placeholder = isInline ? 'Search databases to show inline…' : 'Search databases for a linked view…';
        input.setAttribute('aria-label', 'Search Sentinel databases');
        const results = document.createElement('div');
        results.className = 'wiki-linked-database-results';

        const search = query => {
            const generation = ++searchGeneration;
            state.dotNetRef.invokeMethodAsync('SearchLinkedDatabaseSuggestions', query).then(suggestions => {
                if (generation !== searchGeneration) return;
                results.innerHTML = '';
                for (const suggestion of suggestions || []) {
                    const option = document.createElement('button');
                    option.type = 'button';
                    option.className = 'wiki-linked-database-option';
                    const optionIcon = document.createElement('span');
                    optionIcon.textContent = suggestion.icon || '▦';
                    const optionTitle = document.createElement('span');
                    optionTitle.textContent = suggestion.title;
                    option.append(optionIcon, optionTitle);
                    option.addEventListener('click', () => {
                        databaseId = suggestion.id;
                        databaseTitle = suggestion.title;
                        databaseIcon = suggestion.icon || '';
                        databaseViewId = '';
                        databaseViewName = '';
                        syncBlockDataset();
                        render();
                        notifyChanged(state);
                    });
                    results.appendChild(option);
                }
                if (!suggestions || suggestions.length === 0) {
                    const empty = document.createElement('span');
                    empty.className = 'wiki-linked-database-empty';
                    empty.textContent = 'No databases found';
                    results.appendChild(empty);
                }
            }).catch(() => { results.innerHTML = ''; });
        };

        input.addEventListener('input', () => search(input.value.trim()));
        chooser.append(input, results);
        wrapper.appendChild(chooser);
        queueMicrotask(() => {
            input.focus();
            search('');
        });
    };

    render();
    return wrapper;
}

function renderInlineDatabase(wrapper, state, databaseId, resetDatabase) {
    wrapper.innerHTML = '<div class="wiki-inline-database-loading">Loading database…</div>';
    state.dotNetRef.invokeMethodAsync('GetInlineDatabase', databaseId).then(snapshot => {
        if (!snapshot) {
            wrapper.innerHTML = '<div class="wiki-inline-database-error">This database is no longer available.</div>';
            return;
        }
        renderInlineDatabaseSnapshot(wrapper, state, snapshot, resetDatabase);
    }).catch(() => {
        wrapper.innerHTML = '<div class="wiki-inline-database-error">Unable to load this database.</div>';
    });
}

// ---- F-518..F-523 filter controls (03-12-26): a control on an embedded database narrows its rows.
// Shared (stored with the block, the same for everyone) or just for me (this browser only). The
// value can be plain text (contains), or start with =, !=, >, >=, < or <= (a filter formula). ----
// Block props are strings, so the control is kept as JSON text.
function readBlockControl(blockEl) {
    try {
        const raw = JSON.parse(blockEl?.dataset.propsJson || '{}').control;
        return raw ? JSON.parse(raw) : null;
    } catch { return null; }
}

function controlStorageKey(blockEl) { return `gws.sentinel.control.${blockEl?.dataset.blockId || ''}`; }

function controlValue(blockEl, control) {
    if (!control) return '';
    if (control.personal) {
        try { return localStorage.getItem(controlStorageKey(blockEl)) || ''; } catch { return ''; }
    }
    return String(control.value || '');
}

function writeBlockControl(state, blockEl, control) {
    let stored = {};
    try { stored = JSON.parse(blockEl.dataset.propsJson || '{}'); } catch { stored = {}; }
    if (control) stored.control = JSON.stringify(control); else delete stored.control;
    blockEl.dataset.propsJson = JSON.stringify(stored);
    notifyChanged(state);
}

function matchesControl(cellText, expression) {
    const text = String(cellText || '').trim();
    const raw = String(expression || '').trim();
    if (!raw) return true;
    const match = raw.match(/^(>=|<=|!=|=|>|<)\s*(.*)$/);
    if (!match) return text.toLowerCase().includes(raw.toLowerCase());
    const [, op, target] = match;
    const left = Number(text.replace(/[^0-9.\-]/g, ''));
    const right = Number(target);
    const numeric = text !== '' && target !== '' && !Number.isNaN(left) && !Number.isNaN(right);
    switch (op) {
        case '=': return numeric ? left === right : text.toLowerCase() === target.toLowerCase();
        case '!=': return numeric ? left !== right : text.toLowerCase() !== target.toLowerCase();
        case '>': return numeric && left > right;
        case '>=': return numeric && left >= right;
        case '<': return numeric && left < right;
        case '<=': return numeric && left <= right;
        default: return true;
    }
}

function applyBlockControl(snapshot, blockEl) {
    const control = readBlockControl(blockEl);
    const value = controlValue(blockEl, control);
    if (!control || !value) return snapshot;
    const rows = (snapshot.rows || []).filter(row => matchesControl((row.cells || []).find(cell => cell.propertyId === control.propertyId)?.value, value));
    return { ...snapshot, rows };
}

function renderControlBar(wrapper, state, snapshot, blockEl, rerender) {
    const control = readBlockControl(blockEl);
    const canEdit = snapshot.canEdit !== false && !state.locked;
    if (!control && !canEdit) return null;
    const bar = document.createElement('div');
    bar.className = 'wiki-db-control-bar';
    if (!control) {
        const add = document.createElement('button');
        add.type = 'button';
        add.className = 'wiki-db-control-add';
        add.textContent = '+ Filter control';
        add.title = 'Add a box that filters this database on the page';
        add.addEventListener('click', () => {
            const first = (snapshot.properties || []).find(property => property.type !== 'title') || (snapshot.properties || [])[0];
            if (!first) return;
            writeBlockControl(state, blockEl, { propertyId: first.id, value: '', personal: false });
            rerender();
        });
        bar.appendChild(add);
        return bar;
    }
    const property = document.createElement('select');
    property.className = 'form-select form-select-sm';
    property.setAttribute('aria-label', 'Property the control filters');
    property.disabled = !canEdit;
    for (const item of snapshot.properties || []) {
        const option = document.createElement('option');
        option.value = item.id;
        option.textContent = item.name;
        option.selected = item.id === control.propertyId;
        property.appendChild(option);
    }
    property.addEventListener('change', () => { writeBlockControl(state, blockEl, { ...control, propertyId: property.value }); rerender(); });
    const input = document.createElement('input');
    input.className = 'form-control form-control-sm';
    input.placeholder = 'Filter… (text, or =, !=, >, <)';
    input.setAttribute('aria-label', 'Filter value');
    input.value = controlValue(blockEl, control);
    let timer = null;
    input.addEventListener('input', () => {
        clearTimeout(timer);
        timer = setTimeout(() => {
            if (control.personal) {
                try { localStorage.setItem(controlStorageKey(blockEl), input.value); } catch { /* storage unavailable */ }
            } else {
                writeBlockControl(state, blockEl, { ...control, value: input.value });
            }
            rerender(true);
        }, 300);
    });
    input.addEventListener('keydown', event => event.stopPropagation());
    const reset = document.createElement('button');
    reset.type = 'button';
    reset.className = 'btn btn-sm btn-outline-secondary';
    reset.textContent = 'Reset';
    reset.addEventListener('click', () => {
        if (control.personal) { try { localStorage.removeItem(controlStorageKey(blockEl)); } catch { /* ignore */ } }
        else writeBlockControl(state, blockEl, { ...control, value: '' });
        rerender();
    });
    const personalLabel = document.createElement('label');
    personalLabel.className = 'wiki-db-control-personal';
    const personal = document.createElement('input');
    personal.type = 'checkbox';
    personal.checked = !!control.personal;
    personal.disabled = !canEdit;
    personal.addEventListener('change', () => { writeBlockControl(state, blockEl, { ...control, personal: personal.checked, value: personal.checked ? '' : control.value }); rerender(); });
    personalLabel.append(personal, document.createTextNode(' Just for me'));
    bar.append(property, input, reset, personalLabel);
    if (canEdit) {
        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'btn btn-sm btn-link';
        remove.textContent = 'Remove';
        remove.addEventListener('click', () => { writeBlockControl(state, blockEl, null); rerender(); });
        bar.appendChild(remove);
    }
    return bar;
}

function renderInlineDatabaseSnapshot(wrapper, state, snapshot, resetDatabase, selectedViewId = null, options = {}) {
    const controlBlockEl = wrapper.closest('.wiki-block');
    const fullSnapshot = snapshot;
    snapshot = applyBlockControl(snapshot, controlBlockEl);
    wrapper.innerHTML = '';
    const views = snapshot.views || [];
    const activeView = views.find(view => view.id === selectedViewId) || views[0] || null;
    const canEdit = snapshot.canEdit !== false;
    const selectProperties = (snapshot.properties || [])
        .filter(property => property.type === 'select');
    const boardGroupByPropertyId = activeView?.groupByPropertyId
        || (activeView?.type === 'board' && selectProperties.length === 1
            ? selectProperties[0].id
            : null);
    const header = document.createElement('div');
    header.className = 'wiki-inline-database-header';
    const identity = document.createElement('button');
    identity.type = 'button';
    identity.className = 'wiki-inline-database-identity';
    const identityIcon = document.createElement('span');
    identityIcon.textContent = snapshot.icon || '▤';
    const identityTitle = document.createElement('strong');
    // F-530 (03-12-26): a heading of its own for this block, without renaming the database.
    const blockEl = wrapper.closest('.wiki-block');
    const readDisplayTitle = () => {
        try { return String(JSON.parse(blockEl?.dataset.propsJson || '{}').displayTitle || ''); } catch { return ''; }
    };
    identityTitle.textContent = readDisplayTitle() || snapshot.title;
    if (readDisplayTitle()) identityTitle.title = `Database: ${snapshot.title}`;
    identity.append(identityIcon, identityTitle);
    if (options.isLinked && activeView) {
        const viewName = document.createElement('span');
        viewName.className = 'wiki-linked-view-badge';
        viewName.textContent = activeView.name || activeView.type;
        identity.appendChild(viewName);
    }
    identity.addEventListener('click', () => state.dotNetRef.invokeMethodAsync('OpenLinkedDatabase', snapshot.id));

    const headerActions = document.createElement('div');
    headerActions.className = 'wiki-inline-database-actions';
    const open = document.createElement('button');
    open.type = 'button';
    open.textContent = 'Open';
    open.addEventListener('click', () => state.dotNetRef.invokeMethodAsync('OpenLinkedDatabase', snapshot.id));
    const change = document.createElement('button');
    change.type = 'button';
    change.textContent = 'Change source';
    change.addEventListener('click', resetDatabase);
    headerActions.appendChild(open);
    if (canEdit && blockEl && !state.locked && window.gwsPrompt?.ask) {
        const rename = document.createElement('button');
        rename.type = 'button';
        rename.textContent = 'Heading…';
        rename.title = 'Show a different heading here (the database keeps its name)';
        rename.addEventListener('click', () => {
            Promise.resolve(window.gwsPrompt.ask(`Heading for this block. Leave it empty to show "${snapshot.title}".`, readDisplayTitle())).then(answer => {
                if (answer === null || answer === undefined) return;
                let stored = {};
                try { stored = JSON.parse(blockEl.dataset.propsJson || '{}'); } catch { stored = {}; }
                const value = String(answer).trim().slice(0, 120);
                if (value) stored.displayTitle = value; else delete stored.displayTitle;
                blockEl.dataset.propsJson = JSON.stringify(stored);
                identityTitle.textContent = value || snapshot.title;
                notifyChanged(state);
            });
        });
        headerActions.appendChild(rename);
    }
    if (options.changeView) {
        const changeView = document.createElement('button');
        changeView.type = 'button';
        changeView.textContent = 'Change view';
        changeView.addEventListener('click', options.changeView);
        headerActions.appendChild(changeView);
    }
    headerActions.appendChild(change);
    header.append(identity, headerActions);
    let controlBar = null;
    if (controlBlockEl) {
        controlBar = renderControlBar(wrapper, state, fullSnapshot, controlBlockEl, keepFocus => {
            const focused = keepFocus ? document.activeElement : null;
            const caret = focused?.selectionStart;
            renderInlineDatabaseSnapshot(wrapper, state, fullSnapshot, resetDatabase, selectedViewId, options);
            if (keepFocus) {
                const again = wrapper.querySelector('.wiki-db-control-bar input.form-control');
                if (again) { again.focus(); if (caret !== undefined && caret !== null) again.setSelectionRange(caret, caret); }
            }
        });
    }

    const viewTabs = document.createElement('div');
    viewTabs.className = 'wiki-inline-database-views';
    for (const view of views) {
        const tab = document.createElement('button');
        tab.type = 'button';
        tab.className = 'wiki-inline-database-view';
        tab.classList.toggle('is-active', view.id === activeView?.id);
        tab.textContent = view.name || view.type;
        tab.addEventListener('click', () =>
            renderInlineDatabaseSnapshot(wrapper, state, snapshot, resetDatabase, view.id, options));
        viewTabs.appendChild(tab);
    }

    const scroller = document.createElement('div');
    scroller.className = 'wiki-inline-database-scroller';
    const isBoard = activeView?.type === 'board' && boardGroupByPropertyId;
    if (isBoard) {
        const moveRow = options.moveRow || (async (rowId, propertyId, optionId, newSortOrder) =>
            state.dotNetRef.invokeMethodAsync(
                'MoveInlineDatabaseRow', snapshot.id, rowId, propertyId, optionId || null, newSortOrder));
        scroller.appendChild(createInlineBoard(
            snapshot,
            boardGroupByPropertyId,
            rowId => state.dotNetRef.invokeMethodAsync('OpenLinkedDatabaseRow', snapshot.id, rowId),
            async (rowId, optionId, newSortOrder) => {
                const updated = await moveRow(rowId, boardGroupByPropertyId, optionId, newSortOrder);
                if (updated) renderInlineDatabaseSnapshot(wrapper, state, updated, resetDatabase, activeView?.id, options);
            },
            options.allowCreate === false || !canEdit ? null : async (optionId, title) => {
                const updated = await state.dotNetRef.invokeMethodAsync(
                    'AddInlineBoardTask',
                    snapshot.id,
                    boardGroupByPropertyId,
                    optionId || null,
                    title);
                if (updated) renderInlineDatabaseSnapshot(wrapper, state, updated, resetDatabase, activeView?.id, options);
            },
            canEdit));
    } else {
        // Every non-board view (List, Calendar, Gallery, Timeline, etc.) renders through this
        // shared table fallback, so fixing the row-open affordance here covers all of them at
        // once. Cells stay click-to-edit (createInlineCellEditor); a dedicated leading column
        // opens the full row page, mirroring what the board's card click already does, rather
        // than making the whole <tr> clickable and fighting the per-cell editors for clicks.
        const openRow = rowId => state.dotNetRef.invokeMethodAsync('OpenLinkedDatabaseRow', snapshot.id, rowId);
        const table = document.createElement('table');
        table.className = 'wiki-inline-database-table';
        const thead = document.createElement('thead');
        const headingRow = document.createElement('tr');
        const openHeading = document.createElement('th');
        openHeading.className = 'wiki-inline-database-open-column';
        headingRow.appendChild(openHeading);
        for (const property of snapshot.properties) {
            const heading = document.createElement('th');
            heading.textContent = property.name;
            heading.title = property.type;
            headingRow.appendChild(heading);
        }
        thead.appendChild(headingRow);
        table.appendChild(thead);

        const tbody = document.createElement('tbody');
        for (const row of snapshot.rows) {
            const tableRow = document.createElement('tr');
            const openCell = document.createElement('td');
            openCell.className = 'wiki-inline-database-open-column';
            const openButton = document.createElement('button');
            openButton.type = 'button';
            openButton.className = 'wiki-inline-database-open-row';
            openButton.title = 'Open row';
            openButton.setAttribute('aria-label', 'Open row');
            openButton.innerHTML = '<i class="bi bi-arrows-angle-expand"></i>';
            openButton.addEventListener('click', () => openRow(row.id));
            openCell.appendChild(openButton);
            tableRow.appendChild(openCell);
            for (const property of snapshot.properties) {
                const cell = document.createElement('td');
                const value = row.cells.find(item => item.propertyId === property.id)?.value || '';
                cell.appendChild(createInlineCellEditor(
                    state,
                    snapshot.id,
                    row.id,
                    property,
                    value,
                    updated => {
                        if (updated) renderInlineDatabaseSnapshot(wrapper, state, updated, resetDatabase, activeView?.id, options);
                    },
                    options.saveCell,
                    canEdit));
                tableRow.appendChild(cell);
            }
            tbody.appendChild(tableRow);
        }
        table.appendChild(tbody);
        scroller.appendChild(table);
    }

    wrapper.append(header);
    if (controlBar) wrapper.append(controlBar);
    if (views.length > 0 && !options.isLinked) wrapper.append(viewTabs);
    wrapper.append(scroller);
    if (!isBoard && options.allowCreate !== false && canEdit) {
        const footer = document.createElement('div');
        footer.className = 'wiki-inline-database-footer';
        const addRow = document.createElement('button');
        addRow.type = 'button';
        addRow.innerHTML = '<span>+</span> New row';
        addRow.addEventListener('click', async () => {
            addRow.disabled = true;
            try {
                const updated = await state.dotNetRef.invokeMethodAsync('AddInlineDatabaseRow', snapshot.id);
                if (updated) renderInlineDatabaseSnapshot(wrapper, state, updated, resetDatabase, activeView?.id, options);
            } finally {
                addRow.disabled = false;
            }
        });
        footer.appendChild(addRow);
        wrapper.append(footer);
    }
}

function createInlineBoard(snapshot, groupByPropertyId, openRow, moveRow, addTask, canEdit = true) {
    const board = document.createElement('div');
    board.className = 'wiki-inline-database-board';
    const groupProperty = snapshot.properties.find(property => property.id === groupByPropertyId);
    const titleProperty = snapshot.properties.find(property => property.type === 'title')
        || snapshot.properties[0];
    const options = [...(groupProperty?.options || [])];
    options.push({ id: '', label: 'No status' });

    for (const option of options) {
        const rows = snapshot.rows.filter(row =>
            (row.cells.find(cell => cell.propertyId === groupByPropertyId)?.value || '') === option.id);
        if (option.id === '' && rows.length === 0) continue;
        const column = document.createElement('section');
        column.className = 'wiki-inline-board-column';
        const heading = document.createElement('div');
        heading.className = 'wiki-inline-board-heading';
        const label = document.createElement('span');
        label.className = 'wiki-inline-board-status';
        label.dataset.color = option.color || 'default';
        if (/^#[0-9a-f]{6}$/i.test(option.color || '')) {
            label.style.backgroundColor = `${option.color}45`;
            label.style.color = option.color;
        }
        label.textContent = option.label || 'No status';
        const count = document.createElement('span');
        count.textContent = String(rows.length);
        heading.append(label, count);
        column.appendChild(heading);

        const cards = document.createElement('div');
        cards.className = 'wiki-inline-board-cards';
        if (canEdit) {
            cards.addEventListener('dragover', event => {
                event.preventDefault();
                if (event.dataTransfer) event.dataTransfer.dropEffect = 'move';
                column.classList.add('is-drop-target');
            });
            cards.addEventListener('dragleave', event => {
                if (!cards.contains(event.relatedTarget)) column.classList.remove('is-drop-target');
            });
            cards.addEventListener('drop', async event => {
                event.preventDefault();
                column.classList.remove('is-drop-target');
                const rowId = event.dataTransfer?.getData('text/plain');
                if (!rowId) return;

                const targetCards = [...cards.querySelectorAll('.wiki-inline-board-card:not(.is-dragging)')];
                const targetIndex = targetCards.findIndex(card => {
                    const rect = card.getBoundingClientRect();
                    return event.clientY < rect.top + (rect.height / 2);
                });
                column.classList.add('is-saving');
                try {
                    await moveRow(rowId, option.id, targetIndex < 0 ? targetCards.length : targetIndex);
                } finally {
                    column.classList.remove('is-saving');
                }
            });
        }

        for (const row of rows) {
            const card = document.createElement('button');
            card.type = 'button';
            card.className = 'wiki-inline-board-card';
            card.draggable = canEdit;
            card.dataset.rowId = row.id;
            const title = document.createElement('strong');
            title.textContent = row.cells.find(cell => cell.propertyId === titleProperty?.id)?.value || 'Untitled';
            card.appendChild(title);
            const visibleProperties = snapshot.properties
                .filter(property => property.id !== titleProperty?.id && property.id !== groupByPropertyId)
                .map(property => ({
                    name: property.name,
                    value: row.cells.find(cell => cell.propertyId === property.id)?.value || ''
                }))
                .filter(item => item.value)
                .slice(0, 3);
            for (const property of visibleProperties) {
                const detail = document.createElement('span');
                detail.className = 'wiki-inline-board-card-detail';
                detail.textContent = `${property.name}: ${property.value}`;
                card.appendChild(detail);
            }
            card.addEventListener('dragstart', event => {
                card.classList.add('is-dragging');
                event.dataTransfer?.setData('text/plain', row.id);
                if (event.dataTransfer) event.dataTransfer.effectAllowed = 'move';
            });
            card.addEventListener('dragend', () => {
                card.classList.remove('is-dragging');
                board.querySelectorAll('.wiki-inline-board-column').forEach(item =>
                    item.classList.remove('is-drop-target', 'is-saving'));
            });
            card.addEventListener('click', () => openRow(row.id));
            cards.appendChild(card);
        }
        column.appendChild(cards);

        if (addTask) {
            const newTask = document.createElement('button');
            newTask.type = 'button';
            newTask.className = 'wiki-inline-board-new-task';
            newTask.innerHTML = '<span aria-hidden="true">+</span> New task';
            newTask.addEventListener('click', () => {
            newTask.hidden = true;
            const composer = document.createElement('div');
            composer.className = 'wiki-inline-board-composer';
            const input = document.createElement('input');
            input.type = 'text';
            input.placeholder = 'Task name';
            input.setAttribute('aria-label', `New task in ${option.label || 'No status'}`);
            const actions = document.createElement('div');
            const save = document.createElement('button');
            save.type = 'button';
            save.textContent = 'Add task';
            const cancel = document.createElement('button');
            cancel.type = 'button';
            cancel.textContent = 'Cancel';
            const closeComposer = () => {
                composer.remove();
                newTask.hidden = false;
            };
            const submit = async () => {
                const title = input.value.trim();
                if (!title) {
                    input.focus();
                    return;
                }
                input.disabled = save.disabled = cancel.disabled = true;
                try {
                    await addTask(option.id, title);
                } catch {
                    input.disabled = save.disabled = cancel.disabled = false;
                    input.focus();
                }
            };
            input.addEventListener('keydown', event => {
                if (event.key === 'Enter') {
                    event.preventDefault();
                    submit();
                } else if (event.key === 'Escape') {
                    event.preventDefault();
                    closeComposer();
                }
            });
            save.addEventListener('click', submit);
            cancel.addEventListener('click', closeComposer);
            actions.append(save, cancel);
            composer.append(input, actions);
            column.insertBefore(composer, newTask);
            input.focus();
            });
            column.appendChild(newTask);
        }
        board.appendChild(column);
    }
    return board;
}

function createInlineCellEditor(state, databaseId, rowId, property, value, onSaved, saveCell = null, canEdit = true) {
    const commit = async nextValue => {
        try {
            const updated = saveCell
                ? await saveCell(rowId, property.id, nextValue)
                : await state.dotNetRef.invokeMethodAsync(
                    'SaveInlineDatabaseCell', databaseId, rowId, property.id, nextValue);
            onSaved(updated);
        } catch { /* the Blazor circuit or mutation may have failed */ }
    };

    // Relation/Person/Files are JSON-array-shaped (see WikiPropertyValues.SetRelation/
    // SetPerson/SetFiles) - this editor only ever produces a single scalar string, which
    // silently corrupted them (SaveInlineDatabaseCell's default branch wrote that string over
    // the array; every reader - dependent rollups, reciprocal relation sync, the row panel -
    // then read the property back as empty, no error shown). Building the real array-shaped
    // editors (a relation search-and-link picker, a person picker, a file upload flow) inline
    // is real, separate work - until then this treats them as read-only, matching
    // property.isReadOnly below, rather than offering a control that quietly loses data.
    if (!canEdit || property.isReadOnly || property.type === 'relation' || property.type === 'person' || property.type === 'files') {
        const readOnly = document.createElement('span');
        readOnly.className = 'wiki-inline-cell-readonly';
        readOnly.textContent = value;
        if (!canEdit) {
            readOnly.title = 'You have view-only access to this database.';
        } else if (!property.isReadOnly) {
            readOnly.title = 'Open the row to edit this property.';
        }
        return readOnly;
    }

    if (property.type === 'checkbox') {
        const checkbox = document.createElement('input');
        checkbox.type = 'checkbox';
        checkbox.checked = value === 'true';
        checkbox.addEventListener('change', () => commit(String(checkbox.checked)));
        return checkbox;
    }

    if (property.type === 'select' || property.type === 'multiSelect') {
        const select = document.createElement('select');
        select.className = 'wiki-inline-cell-control';
        select.multiple = property.type === 'multiSelect';
        if (!select.multiple) {
            const empty = document.createElement('option');
            empty.value = '';
            empty.textContent = '—';
            select.appendChild(empty);
        }
        const selected = new Set(value.split(',').filter(Boolean));
        for (const option of property.options || []) {
            const element = document.createElement('option');
            element.value = option.id;
            element.textContent = option.label;
            element.selected = selected.has(option.id);
            select.appendChild(element);
        }
        select.addEventListener('change', () => {
            const next = select.multiple
                ? [...select.selectedOptions].map(option => option.value).join(',')
                : select.value;
            commit(next);
        });
        return select;
    }

    const input = document.createElement('input');
    input.className = 'wiki-inline-cell-control';
    input.type = property.type === 'number' ? 'number' : property.type === 'date' ? 'date' : 'text';
    input.value = value;
    input.placeholder = property.type === 'title' ? 'Untitled' : '';
    input.addEventListener('change', () => commit(input.value));
    return input;
}

function clearInstruction(blockEl) {
    if (!blockEl || blockEl.dataset.instruction !== 'true') return;
    delete blockEl.dataset.instruction;
    let stored = {};
    try { stored = JSON.parse(blockEl.dataset.propsJson || '{}'); } catch { stored = {}; }
    delete stored.instruction;
    blockEl.dataset.propsJson = JSON.stringify(stored);
}

function createContentEditable(block, state) {
    const content = document.createElement('div');
    content.className = 'wiki-block-content';
    content.contentEditable = 'plaintext-only' in document.body ? 'plaintext-only' : 'true';
    content.dataset.placeholder = placeholderFor(block.type);
    content.innerHTML = htmlFromRichText(block.richText || []);
    renderInlineEquations(content);
    content.addEventListener('click', event => {
        const equation = event.target.closest?.('.wiki-inline-equation');
        if (equation && content.contains(equation)) {
            event.preventDefault();
            editInlineEquation(state, equation);
        }
    });

    content.addEventListener('keydown', event => {
        const equation = event.target.closest?.('.wiki-inline-equation');
        if (equation && (event.key === 'Enter' || event.key === ' ')) {
            event.preventDefault();
            editInlineEquation(state, equation);
            return;
        }
        onContentKeyDown(state, content, event);
    });
    // F-655 template instructions: focusing one selects its guidance so typing replaces it.
    content.addEventListener('focus', () => {
        if (content.closest('.wiki-block')?.dataset.instruction !== 'true') return;
        requestAnimationFrame(() => {
            const range = document.createRange();
            range.selectNodeContents(content);
            const selection = window.getSelection();
            selection.removeAllRanges();
            selection.addRange(range);
        });
    });
    content.addEventListener('input', () => {
        clearInstruction(content.closest('.wiki-block'));
        if (checkInlineEquationTrigger(state, content)) return;
        checkSlashTrigger(state, content);
        checkWikiLinkTrigger(state, content);
        checkMentionTrigger(state, content);
        checkEmojiTrigger(state, content);
        checkMarkdownShortcut(state, content);
        scheduleNotify(state);
        reportCursor(state, content);
    });
    content.addEventListener('keyup', () => reportCursor(state, content));
    content.addEventListener('paste', event => {
        event.preventDefault();
        const text = (event.clipboardData || window.clipboardData).getData('text/plain');
        // Code, diagram and equation blocks take pasted text as it is: Mermaid or code that
        // happens to look like Markdown mustn't be split into other blocks.
        const pastedIntoType = content.closest('.wiki-block')?.dataset.blockType;
        if (looksLikeMarkdown(text) && !['code', 'diagram', 'equation'].includes(pastedIntoType)) {
            pasteMarkdownAsBlocks(state, content, text);
            return;
        }
        document.execCommand('insertText', false, text);
    });

    return content;
}

// A conservative heuristic on purpose - false positives (reformatting text the user just
// wanted pasted verbatim, e.g. "Fix bug #123" or a filesystem path) are far more annoying than
// false negatives (an obvious markdown paste landing as one plain-text block, still editable
// afterward). Requires an actual block-level marker at the START of some line, or a clearly
// intentional inline marker (bold/italic/inline-code/link) - a stray "#" or "-" mid-sentence
// doesn't count.
const MARKDOWN_PASTE_LINE_PATTERN = /^(#{1,6}\s|[-*+]\s|\d+[.)]\s|>\s|```|\|.+\|)/;
const MARKDOWN_PASTE_INLINE_PATTERN = /\*\*[^*\n]+\*\*|__[^_\n]+__|`[^`\n]+`|\[[^\]\n]+\]\([^)\n]+\)/;

function looksLikeMarkdown(text) {
    if (!text || !text.trim()) return false;
    if (text.split(/\r?\n/).some(line => MARKDOWN_PASTE_LINE_PATTERN.test(line.trim()))) return true;
    return MARKDOWN_PASTE_INLINE_PATTERN.test(text);
}

async function pasteMarkdownAsBlocks(state, content, markdownText) {
    let parsedBlocks;
    try {
        const blocksJson = await state.dotNetRef.invokeMethodAsync('ParseMarkdownToBlocksJson', markdownText);
        parsedBlocks = JSON.parse(blocksJson || '[]');
    } catch {
        parsedBlocks = null;
    }

    if (!parsedBlocks || parsedBlocks.length === 0) {
        // The circuit may be gone, or the parse produced nothing usable - the paste shouldn't
        // just silently vanish, so fall back to the plain-text behavior this replaced.
        document.execCommand('insertText', false, markdownText);
        return;
    }

    const blockEl = content.closest('.wiki-block');
    const wasEmpty = content.textContent.trim().length === 0;
    const created = parsedBlocks.map(block => createBlockElement(block, state));

    if (wasEmpty) {
        blockEl.replaceWith(...created);
    } else {
        blockEl.after(...created);
    }
    refreshBlockPresentation(state.container);
    focusBlock(created[created.length - 1]);
    notifyChanged(state);
}

function placeholderFor(type) {
    switch (type) {
        case 'heading_1': return 'Heading 1';
        case 'heading_2': return 'Heading 2';
        case 'heading_3': return 'Heading 3';
        case 'to_do': return 'To-do';
        case 'toggle': return 'Toggle';
        case 'quote': return 'Quote';
        case 'callout': return 'Callout';
        case 'code': return 'Code';
        case 'table': return 'Header 1 | Header 2\nCell 1 | Cell 2';
        case 'equation': return 'Type an equation';
        case 'diagram': return 'Mermaid, e.g. graph TD; A-->B  (Shift+Enter for a new line)';
        case 'button': return 'Button label';
        case 'synced_block': return 'Synced content';
        case 'columns': return 'Column one ||| Column two';
        default: return "Type '/' for commands";
    }
}

// ---- Keyboard model ------------------------------------------------------

function onContentKeyDown(state, content, event) {
    const blockEl = content.closest('.wiki-block');

    if (state.blockSelection) {
        if (event.key === 'Escape') {
            event.preventDefault();
            clearBlockSelection(state);
            return;
        }
        if (event.key === 'Backspace' || event.key === 'Delete') {
            event.preventDefault();
            deleteBlockSelection(state);
            return;
        }
        if (event.shiftKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
            event.preventDefault();
            extendBlockSelectionByArrow(state, event.key === 'ArrowUp' ? -1 : 1);
            return;
        }
        // Notion: a plain arrow moves the highlight to the block above or below, Enter goes back
        // to editing the highlighted block, and Cmd/Ctrl+D duplicates it.
        if (!event.shiftKey && !event.altKey && !event.ctrlKey && !event.metaKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
            event.preventDefault();
            moveBlockSelectionByArrow(state, event.key === 'ArrowUp' ? -1 : 1);
            return;
        }
        if (event.key === 'Enter' && !event.shiftKey && !event.altKey && !event.ctrlKey && !event.metaKey) {
            event.preventDefault();
            const editing = state.blockSelection.focusEl;
            clearBlockSelection(state);
            focusBlockAtEnd(editing);
            return;
        }
        if ((event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && event.key.toLowerCase() === 'a') {
            event.preventDefault();
            const allBlocks = [...state.container.querySelectorAll(':scope > .wiki-block')];
            if (allBlocks.length > 0) {
                setBlockSelection(state, allBlocks, allBlocks[0], allBlocks[allBlocks.length - 1], { showToolbar: true });
            }
            return;
        }
        if ((event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && event.key.toLowerCase() === 'd') {
            event.preventDefault();
            const last = state.blockSelection.blockEls[state.blockSelection.blockEls.length - 1];
            clearBlockSelection(state);
            duplicateBlock(state, last);
            return;
        }
        const isCopyOrCut = (event.ctrlKey || event.metaKey) && (event.key.toLowerCase() === 'c' || event.key.toLowerCase() === 'x');
        if (!isCopyOrCut && !event.ctrlKey && !event.metaKey && !event.altKey) {
            // Any other unmodified key (typing, a plain arrow, Enter, Tab...) isn't a selection
            // action - drop back to a normal caret in whichever block still has DOM focus (the
            // one the drag/shift-click started from) rather than silently editing only that one
            // block while the rest of the highlighted range stays selected and stale-looking.
            clearBlockSelection(state);
        }
    }

    if (handleSuggestionMenuKey(state, event)) {
        return;
    }

    if (event.key === 'Escape') {
        const menuOpen = state.slashMenu || state.wikiLinkMenu || state.mentionMenu || state.inlineToolbar || state.blockMenu;
        closeFloatingMenus(state);
        // Notion: Esc while typing leaves the text and highlights the whole block.
        if (!menuOpen && blockEl && blockEl.parentElement === state.container) {
            event.preventDefault();
            window.getSelection()?.removeAllRanges();
            setBlockSelection(state, [blockEl], blockEl, blockEl);
        }
        return;
    }

    if ((event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && event.key.toLowerCase() === 'a') {
        event.preventDefault();
        const allBlocks = [...state.container.querySelectorAll(':scope > .wiki-block')];
        if (allBlocks.length > 0 && isEntireBlockContentSelected(content)) {
            window.getSelection()?.removeAllRanges();
            closeInlineToolbar(state);
            setBlockSelection(state, allBlocks, allBlocks[0], allBlocks[allBlocks.length - 1], { showToolbar: true });
            return;
        }
        const selection = window.getSelection();
        if (selection) {
            const range = document.createRange();
            range.selectNodeContents(content);
            selection.removeAllRanges();
            selection.addRange(range);
        }
        if (!state.locked) showInlineToolbar(state);
        return;
    }

    if ((event.ctrlKey || event.metaKey) && !event.shiftKey && event.key.toLowerCase() === 'z') {
        event.preventDefault();
        undo(state);
        return;
    }
    if ((event.ctrlKey || event.metaKey) && (event.key.toLowerCase() === 'y'
        || (event.shiftKey && event.key.toLowerCase() === 'z'))) {
        event.preventDefault();
        redo(state);
        return;
    }

    if (event.altKey && event.shiftKey && event.key.toLowerCase() === 'd') {
        event.preventDefault();
        duplicateBlock(state, blockEl);
        return;
    }
    if (event.altKey && event.shiftKey && event.key === 'Backspace') {
        event.preventDefault();
        deleteBlockAction(state, blockEl);
        return;
    }
    if (event.altKey && !event.shiftKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
        event.preventDefault();
        moveBlock(state, blockEl, event.key === 'ArrowUp' ? -1 : 1);
        focusBlock(blockEl);
        return;
    }

    if (handleNotionShortcut(state, blockEl, content, event)) return;

    if (event.key === 'Enter' && !event.shiftKey) {
        event.preventDefault();
        // Notion: Enter on an empty list item, to-do, toggle or quote ends it - an indented one
        // moves out a level first, then it becomes plain text.
        if (EXIT_ON_EMPTY_ENTER.has(blockEl.dataset.blockType) && content.textContent.length === 0) {
            if (blockIndent(blockEl) > 0) outdentBlock(state, blockEl);
            else turnBlockInto(state, blockEl, 'paragraph');
            return;
        }
        splitBlock(state, blockEl, content);
        return;
    }

    if (event.key === 'Backspace' && isCaretAtStart(content) && !hasSelection()) {
        // Notion: Backspace at the start of a heading, list item, to-do, toggle, quote or callout
        // turns it into plain text, keeping its words; at the start of indented text it moves
        // the block out a level. Only plain text at the left edge joins the block above.
        if (TEXT_ON_BACKSPACE.has(blockEl.dataset.blockType)) {
            event.preventDefault();
            turnBlockInto(state, blockEl, 'paragraph', 0);
            return;
        }
        if (blockEl.dataset.blockType === 'paragraph' && blockIndent(blockEl) > 0) {
            event.preventDefault();
            outdentBlock(state, blockEl);
            return;
        }
        const previous = blockEl.previousElementSibling;
        if (previous) {
            event.preventDefault();
            mergeIntoPrevious(state, blockEl, previous);
        }
        return;
    }

    if (event.key === 'ArrowUp' && !event.shiftKey && isCaretAtStart(content)) {
        const previous = blockEl.previousElementSibling;
        if (previous) {
            event.preventDefault();
            focusBlockAtEnd(previous);
        }
        return;
    }
    if (event.key === 'ArrowDown' && !event.shiftKey && isCaretAtEnd(content)) {
        const next = blockEl.nextElementSibling;
        if (next) {
            event.preventDefault();
            focusBlockAtStart(next);
        }
        return;
    }
    // Native Shift+ArrowUp/Down already extends the selection across wrapped lines within this
    // one contentEditable just fine - it's only once the caret is at this block's own start/end
    // edge that the browser has nowhere further to extend into (each block is a separate
    // contentEditable), which is exactly where cross-block selection needs to take over.
    if (event.key === 'ArrowUp' && event.shiftKey && isCaretAtStart(content)) {
        const previous = blockEl.previousElementSibling;
        if (previous) {
            event.preventDefault();
            window.getSelection()?.removeAllRanges();
            applyBlockRangeSelection(state, blockEl, previous);
        }
        return;
    }
    if (event.key === 'ArrowDown' && event.shiftKey && isCaretAtEnd(content)) {
        const next = blockEl.nextElementSibling;
        if (next) {
            event.preventDefault();
            window.getSelection()?.removeAllRanges();
            applyBlockRangeSelection(state, blockEl, next);
        }
        return;
    }

    if (event.key === 'Tab') {
        event.preventDefault();
        if (event.shiftKey) outdentBlock(state, blockEl);
        else indentBlock(state, blockEl);
        return;
    }

    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'b') {
        event.preventDefault();
        toggleInlineTag('b');
        scheduleNotify(state);
        return;
    }
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'i') {
        event.preventDefault();
        toggleInlineTag('i');
        scheduleNotify(state);
        return;
    }
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'u') {
        event.preventDefault();
        toggleInlineTag('u');
        scheduleNotify(state);
        return;
    }
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        // gwsPrompt, not window.prompt: Cancel on a prompt() crashed the Mac app (gws-prompt.js).
        window.gwsPrompt.askKeepingSelection('Link URL').then(url => {
            const safeUrl = safeRichTextHref(url);
            if (safeUrl) { toggleInlineTag('a', { href: safeUrl }); scheduleNotify(state); }
        });
        return;
    }
}

function splitBlock(state, blockEl, content) {
    const range = getCaretRange(content);
    const afterFragment = range ? range.cloneRange() : null;
    let afterHtml = '';
    if (afterFragment) {
        afterFragment.setEnd(content, content.childNodes.length);
        const fragment = afterFragment.cloneContents();
        const div = document.createElement('div');
        div.appendChild(fragment);
        afterHtml = div.innerHTML;
        range.deleteContents();
        const trimRange = document.createRange();
        trimRange.setStart(range.endContainer, range.endOffset);
        trimRange.setEnd(content, content.childNodes.length);
        trimRange.deleteContents();
    }

    const newType = ['heading_1', 'heading_2', 'heading_3'].includes(blockEl.dataset.blockType)
        ? 'paragraph'
        : blockEl.dataset.blockType;
    const newBlock = emptyBlock(newType);
    newBlock.indentLevel = blockIndent(blockEl);
    const newEl = createBlockElement(newBlock, state);
    const branch = getBlockBranch(blockEl);
    branch[branch.length - 1].after(newEl);
    const newContent = newEl.querySelector('.wiki-block-content');
    if (newContent) newContent.innerHTML = afterHtml;

    focusBlock(newEl);
    refreshBlockPresentation(state.container);
    notifyChanged(state);
}

function mergeIntoPrevious(state, blockEl, previous) {
    const previousContent = previous.querySelector('.wiki-block-content');
    const currentContent = blockEl.querySelector('.wiki-block-content');
    if (previousContent && currentContent) {
        const caretOffset = previousContent.textContent.length;
        previousContent.innerHTML += currentContent.innerHTML;
        blockEl.remove();
        placeCaretAtTextOffset(previousContent, caretOffset);
    } else {
        blockEl.remove();
        focusBlock(previous);
    }
    refreshBlockPresentation(state.container);
    notifyChanged(state);
}

function indentBlock(state, blockEl) {
    const previous = blockEl.previousElementSibling;
    if (!previous) return;
    const current = blockIndent(blockEl);
    if (blockIndent(previous) < current) return;
    changeBranchIndent(blockEl, 1);
    notifyChanged(state);
}

function outdentBlock(state, blockEl) {
    const current = blockIndent(blockEl);
    if (current === 0) return;
    changeBranchIndent(blockEl, -1);
    notifyChanged(state);
}

function blockIndent(blockEl) {
    const indent = Number(blockEl?.dataset.indent || '0');
    return Number.isFinite(indent) ? Math.max(0, indent) : 0;
}

// Sentinel persists hierarchy as a flat, ordered block list with IndentLevel. A branch is a
// block plus every contiguous block that is more deeply indented. Structural editor actions
// must move the entire branch or they silently re-parent descendants on the next round trip.
function getBlockBranch(blockEl) {
    const branch = [blockEl];
    const rootIndent = blockIndent(blockEl);
    let candidate = blockEl.nextElementSibling;
    while (candidate && candidate.classList.contains('wiki-block') && blockIndent(candidate) > rootIndent) {
        branch.push(candidate);
        candidate = candidate.nextElementSibling;
    }
    return branch;
}

function changeBranchIndent(blockEl, delta) {
    for (const branchBlock of getBlockBranch(blockEl)) {
        branchBlock.dataset.indent = String(Math.max(0, blockIndent(branchBlock) + delta));
        applyIndentStyle(branchBlock);
    }
}

function previousPeerRoot(blockEl) {
    const indent = blockIndent(blockEl);
    let candidate = blockEl.previousElementSibling;
    while (candidate) {
        const candidateIndent = blockIndent(candidate);
        if (candidateIndent === indent) return candidate;
        if (candidateIndent < indent) return null;
        candidate = candidate.previousElementSibling;
    }
    return null;
}

function nextPeerRoot(blockEl) {
    const branch = getBlockBranch(blockEl);
    const candidate = branch[branch.length - 1].nextElementSibling;
    return candidate && blockIndent(candidate) === blockIndent(blockEl) ? candidate : null;
}

function canIndentBlock(blockEl) {
    const previous = blockEl.previousElementSibling;
    return Boolean(previous) && blockIndent(previous) >= blockIndent(blockEl);
}

// ---- Slash command menu (same trigger -> async search -> floating dropdown
// -> mousedown-commit template proven by markdownEditor.js's wiki-link autocomplete) -------

function blockPickerItems(state) {
    // F-228 (03-12-26): the blocks this person used last come first, under "Recent". Then
    // suggested templates (Notion surfaces suggestions above the generic block list too), then
    // every real block type, then the Create-a-page/Create-a-database pseudo-entries.
    return [...recentBlockPickerItems(), ...state.suggestedBlockTemplates, ...BLOCK_TYPES];
}

const SLASH_RECENT_KEY = 'gws.sentinel.slashRecent';
const SLASH_RECENT_MAX = 5;

function readSlashRecents() {
    try {
        const saved = JSON.parse(localStorage.getItem(SLASH_RECENT_KEY) || '[]');
        return Array.isArray(saved) ? saved.filter(type => typeof type === 'string').slice(0, SLASH_RECENT_MAX) : [];
    } catch {
        return [];
    }
}

function recentBlockPickerItems() {
    return readSlashRecents()
        .map(type => BLOCK_TYPES.find(item => item.type === type))
        .filter(Boolean)
        .map(item => ({ ...item, group: 'Recent' }));
}

function rememberSlashItem(item) {
    // Only real block types: templates and one-off pickers change from page to page.
    if (!item || !BLOCK_TYPES.some(entry => entry.type === item.type)) return;
    const next = [item.type, ...readSlashRecents().filter(type => type !== item.type)].slice(0, SLASH_RECENT_MAX);
    try { localStorage.setItem(SLASH_RECENT_KEY, JSON.stringify(next)); } catch { /* private mode or full */ }
}

// Shared commit handler for both the "/" trigger and the "+" button - most items just convert
// the current block's type, but Page/Database/Link-to-page/Mention/Suggested-template entries
// don't touch the current block's type at all (they navigate to a new page/database, open a
// second search menu in place, or splice in reusable content), so they need their own branches
// instead of falling into convertBlockType.
function commitBlockPickerItem(state, blockEl, item) {
    rememberSlashItem(item);
    if (CREATE_MENU_TYPES.has(item.type)) {
        createChildFromPicker(state, blockEl, item.type === '__create_database');
        return;
    }
    if (item.type === 'synced_block') {
        convertToNewSyncedBlock(state, blockEl);
        return;
    }
    if (COLUMN_LAYOUT_TYPES.has(item.type)) {
        convertToColumnLayout(state, blockEl, item.type);
        return;
    }
    const content = blockEl.querySelector('.wiki-block-content');
    if (item.type === '__link_to_page') {
        if (content) openLinkToPagePicker(state, content);
        return;
    }
    if (item.type === '__mention_person') {
        if (content) openMentionPersonPicker(state, content);
        return;
    }
    if (item.type === 'canvas') {
        convertToCanvas(state, blockEl);
        return;
    }
    if (item.type === 'mindmap') {
        convertToMindMap(state, blockEl);
        return;
    }
    if (item.type.startsWith('__live_')) {
        convertToLiveBlock(state, blockEl, item.type.slice('__live_'.length));
        return;
    }
    if (item.type.startsWith('__template_')) {
        const templateId = item.type.slice('__template_'.length);
        state.dotNetRef.invokeMethodAsync('InsertBlockTemplateById', templateId).catch(() => { /* circuit may be gone */ });
        return;
    }
    convertBlockType(state, blockEl, item.type);
}

function convertToCanvas(state, blockEl) {
    const block = serializeBlock(blockEl);
    block.type = 'canvas';
    block.richText = [];
    block.props = { doc: JSON.stringify({ v: 1, items: [], view: { x: 0, y: 0, zoom: 1 } }) };
    const created = createBlockElement(block, state);
    blockEl.replaceWith(created);
    refreshBlockPresentation(state.container);
    notifyChanged(state);
}

// Whiteboard blocks (Sentinel item 10). The board itself lives in sentinel-canvas.js, loaded the
// first time a page has one; the editor keeps the doc in the block's props and the board's words
// as its rich text (search, tags, backlinks). A page whose only block is a whiteboard fills the
// page (Wiki.razor's is-canvas-page).
function createCanvasBody(block, state) {
    const host = document.createElement('div');
    host.className = 'wiki-canvas-host';
    host.contentEditable = 'false';
    const props = block.props || {};
    const height = parseInt(props.height, 10);
    if (height >= 200 && height <= 4000) host.style.height = `${height}px`;
    const loading = document.createElement('div');
    loading.className = 'wiki-canvas-loading';
    loading.textContent = 'Loading whiteboard…';
    host.appendChild(loading);
    const call = (method, ...args) => {
        try { return state.dotNetRef.invokeMethodAsync(method, ...args); }
        catch (error) { return Promise.reject(error); }
    };
    import('./sentinel-canvas.js?v=1').then(module => {
        const pageMode = !!host.closest('.is-canvas-page');
        host.__canvas = module.mountCanvas(host, {
            doc: props.doc,
            pageMode,
            onChange: (docJson, richText) => {
                const blockEl = host.closest('.wiki-block');
                if (!blockEl) return;
                let stored = {};
                try { stored = JSON.parse(blockEl.dataset.propsJson || '{}'); } catch { stored = {}; }
                stored.doc = docJson;
                blockEl.dataset.propsJson = JSON.stringify(stored);
                blockEl.dataset.canvasRichText = JSON.stringify(richText);
                notifyChanged(state);
            },
            // Each of these may be missing where the editor is hosted (e.g. the side pane): the
            // board then shows stored card titles and an empty search.
            pagePreview: id => call('GetWikiPagePreview', id),
            searchPages: query => call('SearchWikiLinkSuggestions', query),
            openPage: id => call('OpenWikiPageToTheSide', id).catch(() => call('NavigateToWikiPageId', id))
        });
    }).catch(() => {
        loading.textContent = "The whiteboard couldn't load - reload the page to try again.";
    });
    return host;
}

function convertToMindMap(state, blockEl) {
    const block = serializeBlock(blockEl);
    block.type = 'mindmap';
    block.richText = [{ text: 'Central idea' }];
    block.props = { doc: JSON.stringify({ id: 'root', topic: 'Central idea', children: [] }) };
    const created = createBlockElement(block, state);
    blockEl.replaceWith(created);
    refreshBlockPresentation(state.container);
    notifyChanged(state);
}

// Mind map blocks (28-11-26). The map lives in sentinel-mindmap.js (jsMind), loaded the first time a
// page has one; the editor keeps the tree in the block's props and its topics as the rich text. A
// page whose only block is a mind map fills the page (Wiki.razor's is-canvas-page).
function createMindMapBody(block, state) {
    const host = document.createElement('div');
    host.className = 'wiki-mindmap-host';
    host.contentEditable = 'false';
    const props = block.props || {};
    const loading = document.createElement('div');
    loading.className = 'wiki-mindmap-loading';
    loading.textContent = 'Loading mind map…';
    host.appendChild(loading);
    import('./sentinel-mindmap.js?v=1').then(module => {
        host.__mindmap = module.mountMindMap(host, {
            doc: props.doc,
            onChange: (docJson, richText) => {
                const blockEl = host.closest('.wiki-block');
                if (!blockEl) return;
                let stored = {};
                try { stored = JSON.parse(blockEl.dataset.propsJson || '{}'); } catch { stored = {}; }
                stored.doc = docJson;
                blockEl.dataset.propsJson = JSON.stringify(stored);
                blockEl.dataset.mindmapRichText = JSON.stringify(richText);
                notifyChanged(state);
            }
        });
    }).catch(() => {
        loading.textContent = "The mind map couldn't load - reload the page to try again.";
    });
    return host;
}

function convertToLiveBlock(state, blockEl, kind) {
    const block = serializeBlock(blockEl);
    block.type = 'business';
    block.richText = [];
    block.props = { kind, recordId: '', recordLabel: '' };
    const created = createBlockElement(block, state);
    blockEl.replaceWith(created);
    refreshBlockPresentation(state.container);
    created.querySelector('.wiki-live-search')?.focus();
    notifyChanged(state);
}

function convertToColumnLayout(state, blockEl, layoutType) {
    const count = layoutType === '__columns_3' ? 3 : 2;
    const layout = layoutType === '__columns_sidebar_left' ? 'sidebar-left'
        : layoutType === '__columns_sidebar_right' ? 'sidebar-right' : 'equal';
    const block = serializeBlock(blockEl);
    block.type = 'columns';
    block.richText = [{ text: Array.from({ length: count }, () => '').join(' ||| ') }];
    block.props = {
        columnLayout: layout,
        columnBlocksJson: JSON.stringify(Array.from({ length: count }, () => [emptyBlock('paragraph')]))
    };
    const created = createBlockElement(block, state);
    blockEl.replaceWith(created);
    refreshBlockPresentation(state.container);
    focusBlock(created.querySelector('.wiki-block'));
    notifyChanged(state);
}

// Notion-style "Page"/"New database": the server creates the child under this page, the block
// that triggered the picker (often still holding the typed "/pag") becomes a link to it, and the
// child then opens. The parent's blocks travel with the open call so the link is saved first.
function createChildFromPicker(state, blockEl, isDatabase) {
    const method = isDatabase ? 'CreateChildDatabaseFromEditor' : 'CreateChildPageFromEditor';
    state.dotNetRef.invokeMethodAsync(method, '').then(child => {
        if (!child || !isUuid(child.id)) return;
        if (blockEl && blockEl.isConnected) {
            const block = isDatabase
                ? {
                    id: crypto.randomUUID(),
                    type: 'linked_database',
                    indentLevel: blockIndent(blockEl),
                    richText: [],
                    props: {
                        databaseId: child.id,
                        databaseTitle: child.title || 'Untitled Database',
                        databaseIcon: child.icon || '',
                        databaseViewId: '',
                        databaseViewName: ''
                    }
                }
                : { ...pageLinkBlock(child), indentLevel: blockIndent(blockEl) };
            blockEl.replaceWith(createBlockElement(block, state));
            refreshBlockPresentation(state.container);
            notifyChanged(state);
        }
        return state.dotNetRef.invokeMethodAsync('OpenCreatedChildFromEditor', child.id, isDatabase,
            getBlocksJson(state.container));
    }).catch(() => { /* circuit may be gone */ });
}

// Inserts at the current caret position with no backwards deletion - unlike insertWikiLink/
// insertMention (triggered by typing "[[query"/"@query", which must delete that typed text
// first), these pickers are opened directly from the block menu with nothing typed yet to erase.
function insertAtCaret(state, content, node) {
    const range = getCaretRange(content);
    if (!range) return;
    range.deleteContents();
    range.insertNode(node);
    node.after(document.createTextNode(' '));
    placeCaretAtTextOffset(content, content.textContent.length);
    scheduleNotify(state);
}

function openLinkToPagePicker(state, content) {
    state.dotNetRef.invokeMethodAsync('ListAllWikiLinkSuggestions').then(suggestions => {
        if (!suggestions || suggestions.length === 0) return;
        openSuggestionMenu(state, {
            kind: 'slash',
            anchor: content,
            ariaLabel: 'Link to a Sentinel page',
            items: suggestions,
            icon: suggestion => suggestion.icon || '📄',
            label: suggestion => suggestion.title,
            description: () => 'Sentinel page',
            commit: suggestion => replaceWithPageLinkBlock(state, content.closest('.wiki-block'), suggestion)
        });
    }).catch(() => { /* circuit may be gone */ });
}

function pageLinkBlock(page) {
    const pageId = String(page?.id || '').trim();
    const pageTitle = String(page?.title || '').trim() || 'Untitled';
    const pageIcon = String(page?.icon || '📄').trim() || '📄';
    return {
        id: crypto.randomUUID(),
        type: 'page_link',
        indentLevel: 0,
        richText: [{ text: pageTitle, link: `wikilink:${pageId}` }],
        props: { pageId, pageTitle, pageIcon }
    };
}

function replaceWithPageLinkBlock(state, blockEl, page) {
    if (!blockEl || !isUuid(page?.id)) return;
    const block = pageLinkBlock(page);
    block.indentLevel = blockIndent(blockEl);
    const created = createBlockElement(block, state);
    blockEl.replaceWith(created);

    let next = created.nextElementSibling;
    if (!next) {
        const trailingBlock = emptyBlock('paragraph');
        trailingBlock.indentLevel = block.indentLevel;
        next = createBlockElement(trailingBlock, state);
        created.after(next);
    }

    refreshBlockPresentation(state.container);
    focusBlock(next);
    notifyChanged(state);
}

function openMentionPersonPicker(state, content) {
    state.dotNetRef.invokeMethodAsync('SearchMentionSuggestions', '').then(suggestions => {
        const people = (suggestions || []).filter(item => item.kind === 'user');
        if (people.length === 0) return;
        openSuggestionMenu(state, {
            kind: 'mention',
            anchor: content,
            ariaLabel: 'Mention a person',
            items: people,
            icon: () => '@',
            label: suggestion => suggestion.label,
            description: suggestion => suggestion.description,
            commit: suggestion => {
                const anchor = document.createElement('a');
                anchor.href = `${suggestion.kind}mention:${suggestion.value}`;
                anchor.className = 'wiki-mention';
                anchor.textContent = suggestion.label;
                insertAtCaret(state, content, anchor);
            }
        });
    }).catch(() => { /* circuit may be gone */ });
}

function checkSlashTrigger(state, content) {
    const text = content.textContent;
    const match = text.match(/^\/(\w*)$/);
    closeSlashMenu(state);
    if (!match) return;

    const query = match[1].toLowerCase();
    // While typing a filter the Recent copies would only repeat matches below them.
    const candidates = query ? [...state.suggestedBlockTemplates, ...BLOCK_TYPES] : blockPickerItems(state);
    const matches = candidates.filter(item => `${item.label} ${item.type} ${item.keywords || ''}`
        .toLowerCase()
        .includes(query));
    if (matches.length === 0) return;

    openSuggestionMenu(state, {
        kind: 'slash',
        anchor: content,
        ariaLabel: 'Insert a block',
        items: matches,
        group: item => item.group,
        icon: item => item.icon,
        label: item => item.label,
        description: item => item.description,
        commit: item => commitBlockPickerItem(state, content.closest('.wiki-block'), item)
    });
}

// A synced block's content lives server-side (WikiSyncedBlockSource), not in this block's own
// props - every instance sharing the same sourceId re-hydrates from it on the next load, and
// every edit to any instance is written back to it on save (WikiService.GetPageAsync/
// SavePageAsync). Converting a block into one therefore needs a real source id from the server
// first, unlike every other entry in convertBlockType which is purely local and synchronous.
// A second (or third...) instance is created the ordinary way, via "Duplicate" on the block's
// ⋮ menu - duplicateBlock() already clones props verbatim, which carries the sourceId along.
function convertToNewSyncedBlock(state, blockEl) {
    state.dotNetRef.invokeMethodAsync('CreateSyncedBlockSource').then(sourceId => {
        const block = serializeBlock(blockEl);
        block.type = 'synced_block';
        block.richText = [];
        block.props = { sourceId };
        const newEl = createBlockElement(block, state);
        blockEl.replaceWith(newEl);
        refreshBlockPresentation(state.container);
        const focusable = primaryFocusTarget(newEl);
        if (focusable) focusable.focus();
        notifyChanged(state);
    }).catch(() => { /* circuit may be gone */ });
}

function convertBlockType(state, blockEl, newType) {
    const block = serializeBlock(blockEl);
    block.type = newType;
    block.richText = [];
    block.props = {};
    const newEl = createBlockElement(block, state);
    blockEl.replaceWith(newEl);
    refreshBlockPresentation(state.container);
    const focusable = primaryFocusTarget(newEl);
    if (focusable) focusable.focus();
    notifyChanged(state);
    return newEl;
}

// Markdown-style typing shortcuts (e.g. Notion's own "# " -> Heading 1). Longest-prefix
// patterns are listed first (### before ## before #) since a shorter pattern would otherwise
// match before the user finishes typing the longer one. Checked on every input event alongside
// the "/" slash menu, but on the block's *entire* current text - unlike the slash menu, there's
// no separate trigger character, so this only fires once the whole block is exactly the
// shortcut sequence (nothing typed after it yet), the same moment real Notion converts it.
const MARKDOWN_SHORTCUTS = [
    { pattern: /^```$/, type: 'code' },
    { pattern: /^---$/, type: 'divider' },
    { pattern: /^###\s$/, type: 'heading_3' },
    { pattern: /^##\s$/, type: 'heading_2' },
    { pattern: /^#\s$/, type: 'heading_1' },
    { pattern: /^[-*]\s$/, type: 'bulleted_list_item' },
    { pattern: /^\d+[.)]\s$/, type: 'numbered_list_item' },
    { pattern: /^>\s$/, type: 'quote' },
    { pattern: /^\[[xX]\]\s$/, type: 'to_do', checked: true },
    { pattern: /^\[\s?\]\s$/, type: 'to_do', checked: false }
];

function checkMarkdownShortcut(state, content) {
    const blockEl = content.closest('.wiki-block');
    // Typing "```" inside an already-a-code-block should just be three literal backticks, not
    // another conversion.
    if (!blockEl || ['code', 'diagram', 'equation'].includes(blockEl.dataset.blockType)) return;

    const text = content.textContent;
    const shortcut = MARKDOWN_SHORTCUTS.find(item => item.pattern.test(text));
    if (!shortcut) return;

    const newEl = convertBlockType(state, blockEl, shortcut.type);
    if (shortcut.type === 'to_do' && shortcut.checked) {
        newEl.dataset.checked = 'true';
        const checkbox = newEl.querySelector('.wiki-todo-checkbox');
        if (checkbox) checkbox.checked = true;
        notifyChanged(state);
    }
}

function closeSlashMenu(state) {
    closeSuggestionMenu(state, 'slash');
}

// ---- Wiki-link ([[Page]]) autocomplete, same trigger pattern -------------

function checkWikiLinkTrigger(state, content) {
    const range = getCaretRange(content);
    const requestId = ++state.wikiLinkRequestId;
    closeWikiLinkMenu(state);
    if (!range) return;

    const textBeforeCaret = textBefore(content, range);
    // A [[name]] typed out in full becomes a link when it names exactly one page (by title, or
    // by alias - Sentinel item 15); otherwise it stays as typed.
    const closed = textBeforeCaret.match(/\[\[([^[\]]+)\]\]$/);
    if (closed) {
        const typed = closed[1].trim();
        if (!typed) return;
        state.dotNetRef.invokeMethodAsync('ResolveWikiLinkText', typed).then(page => {
            if (requestId !== state.wikiLinkRequestId || !page) return;
            replaceTypedWikiLink(state, content, closed[0], page.id, typed);
        }).catch(() => { /* circuit may be gone */ });
        return;
    }
    const match = textBeforeCaret.match(/\[\[([^[\]]*)$/);
    if (!match) return;

    const query = match[1];
    // SearchWikiLinkSuggestions returns { id, title } pairs (not just titles) so the chosen
    // page's id is already in hand here - no second round-trip needed to resolve an href.
    state.dotNetRef.invokeMethodAsync('SearchWikiLinkSuggestions', query).then(suggestions => {
        if (requestId !== state.wikiLinkRequestId) return;
        closeWikiLinkMenu(state);
        if (!suggestions || suggestions.length === 0) return;

        openSuggestionMenu(state, {
            kind: 'wikiLink',
            anchor: content,
            ariaLabel: 'Link to a Sentinel page',
            items: suggestions,
            icon: () => '📄',
            label: suggestion => suggestion.title,
            // Found through an alias: say so, and link with the alias as written.
            description: suggestion => suggestion.alias ? `Also known as ${suggestion.alias}` : 'Sentinel page',
            commit: suggestion => insertWikiLink(state, content, query, suggestion.id, suggestion.alias || suggestion.title)
        });
    }).catch(() => { /* circuit may be gone */ });
}

function insertWikiLink(state, content, query, pageId, title) {
    const range = getCaretRange(content);
    if (!range) return;
    const textBeforeCaret = textBefore(content, range);
    const start = textBeforeCaret.length - (query.length + 2);
    const deleteRange = document.createRange();
    const position = resolveTextOffset(content, Math.max(0, start));
    deleteRange.setStart(position.node, position.offset);
    deleteRange.setEnd(range.endContainer, range.endOffset);
    deleteRange.deleteContents();

    const anchor = document.createElement('a');
    anchor.href = `wikilink:${pageId}`;
    anchor.textContent = title;
    deleteRange.insertNode(anchor);
    anchor.after(document.createTextNode(' '));
    placeCaretAtTextOffset(content, content.textContent.length);
    scheduleNotify(state);
}

// Swaps the just-typed "[[name]]" before the caret for a link to pageId reading "name".
function replaceTypedWikiLink(state, content, typedText, pageId, label) {
    const range = getCaretRange(content);
    if (!range) return;
    const textBeforeCaret = textBefore(content, range);
    if (!textBeforeCaret.endsWith(typedText)) return; // the text changed while we waited
    const start = textBeforeCaret.length - typedText.length;
    const deleteRange = document.createRange();
    const position = resolveTextOffset(content, start);
    deleteRange.setStart(position.node, position.offset);
    deleteRange.setEnd(range.endContainer, range.endOffset);
    deleteRange.deleteContents();

    const anchor = document.createElement('a');
    anchor.href = `wikilink:${pageId}`;
    anchor.textContent = label;
    deleteRange.insertNode(anchor);
    const after = document.createTextNode('\u00a0');
    anchor.after(after);
    const caret = document.createRange();
    caret.setStart(after, 1);
    caret.collapse(true);
    const selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(caret);
    scheduleNotify(state);
}

function closeWikiLinkMenu(state) {
    closeSuggestionMenu(state, 'wikiLink');
}

// ---- Structured @person and @date mentions --------------------------------

function checkMentionTrigger(state, content) {
    const range = getCaretRange(content);
    const requestId = ++state.mentionRequestId;
    closeMentionMenu(state);
    if (!range) return;

    const textBeforeCaret = textBefore(content, range);
    // Up to four words, so date phrases like "@next friday 3pm" can be typed; the server only
    // treats multi-word queries as dates (people and rows match single words).
    const match = textBeforeCaret.match(/(?:^|\s)@((?:[\w.:-]+(?: [\w.:-]+){0,3})|[\w.:-]*)$/);
    if (!match) return;

    const query = match[1];
    state.dotNetRef.invokeMethodAsync('SearchMentionSuggestions', query).then(suggestions => {
        if (requestId !== state.mentionRequestId) return;
        closeMentionMenu(state);
        if (!suggestions || suggestions.length === 0) return;

        openSuggestionMenu(state, {
            kind: 'mention',
            anchor: content,
            ariaLabel: 'Mention a person, date, or database row',
            items: suggestions,
            group: suggestion => mentionGroup(suggestion.kind),
            icon: suggestion => mentionIcon(suggestion.kind),
            label: suggestion => suggestion.label,
            description: suggestion => suggestion.description,
            commit: suggestion => insertMention(state, content, query, suggestion)
        });
    }).catch(() => { /* circuit may be gone */ });
}

// ---- F-224 emoji (03-12-26): ":name" offers matching emoji (SentinelEmojis, fetched once). ----
let emojiListPromise = null;

function loadEmojiList() {
    if (!emojiListPromise) {
        emojiListPromise = fetch('/admin/api/sentinel/emoji', { credentials: 'same-origin', headers: { Accept: 'application/json' } })
            .then(response => (response.ok ? response.json() : []))
            .catch(() => []);
    }
    return emojiListPromise;
}

function searchEmojiList(list, query) {
    const text = query.toLowerCase();
    const rank = item => item.name.startsWith(text) ? 0 : item.name.includes(text) ? 1
        : (item.keywords || '').split(' ').some(word => word.startsWith(text)) ? 2 : 9;
    return list.map(item => ({ item, score: rank(item) }))
        .filter(entry => entry.score < 9)
        .sort((a, b) => a.score - b.score || a.item.name.length - b.item.name.length)
        .slice(0, 8)
        .map(entry => entry.item);
}

function checkEmojiTrigger(state, content) {
    const range = getCaretRange(content);
    if (!range) return;
    const match = textBefore(content, range).match(/(?:^|\s):([a-z0-9_]{2,20})$/i);
    if (!match) return;
    const query = match[1];
    const requestId = ++state.mentionRequestId;
    loadEmojiList().then(list => {
        if (requestId !== state.mentionRequestId) return;
        const found = searchEmojiList(Array.isArray(list) ? list : [], query);
        if (found.length === 0) return;
        openSuggestionMenu(state, {
            kind: 'mention',
            anchor: content,
            ariaLabel: 'Insert an emoji',
            items: found,
            icon: item => item.emoji,
            label: item => item.name,
            description: item => item.category,
            commit: item => insertTypedReplacement(state, content, query.length + 1, item.emoji)
        });
    });
}

// Replaces the last `length` characters typed before the caret with text.
function insertTypedReplacement(state, content, length, text) {
    const range = getCaretRange(content);
    if (!range) return;
    const before = textBefore(content, range);
    const position = resolveTextOffset(content, Math.max(0, before.length - length));
    const replace = document.createRange();
    replace.setStart(position.node, position.offset);
    replace.setEnd(range.endContainer, range.endOffset);
    replace.deleteContents();
    const node = document.createTextNode(text);
    replace.insertNode(node);
    const caret = document.createRange();
    caret.setStartAfter(node);
    caret.collapse(true);
    const selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(caret);
    closeMentionMenu(state);
    scheduleNotify(state);
}

function insertMention(state, content, query, suggestion) {
    const range = getCaretRange(content);
    if (!range) return;
    const textBeforeCaret = textBefore(content, range);
    const start = textBeforeCaret.length - (query.length + 1);
    const deleteRange = document.createRange();
    const position = resolveTextOffset(content, Math.max(0, start));
    deleteRange.setStart(position.node, position.offset);
    deleteRange.setEnd(range.endContainer, range.endOffset);
    deleteRange.deleteContents();

    const anchor = document.createElement('a');
    anchor.href = `${suggestion.kind}mention:${suggestion.value}`;
    anchor.className = 'wiki-mention';
    anchor.textContent = suggestion.label;
    deleteRange.insertNode(anchor);
    anchor.after(document.createTextNode(' '));
    if (suggestion.kind === 'date') refreshDateChip(anchor);
    placeCaretAtTextOffset(content, content.textContent.length);
    scheduleNotify(state);
}

// ---- Date chips and reminders ----
// A date mention's saved text is its absolute date ("16-10-26 15:00"). How far away it is
// ("tomorrow", "in 3 days") is shown with CSS from data-relative, so it's never saved as text.
// Values: "yyyy-MM-dd" for a whole day, or a UTC instant "yyyy-MM-ddTHH:mm:ssZ".
function parseDateMentionValue(value) {
    const day = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value || '');
    if (day) return { date: new Date(Number(day[1]), Number(day[2]) - 1, Number(day[3])), hasTime: false };
    if (/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(value || '')) {
        const instant = new Date(value);
        if (!Number.isNaN(instant.getTime())) return { date: instant, hasTime: true };
    }
    return null;
}

function relativeDays(parsed, now) {
    const startOf = date => new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
    return Math.round((startOf(parsed.date) - startOf(now)) / 86400000);
}

function relativeDateText(days) {
    if (days === 0) return 'today';
    if (days === 1) return 'tomorrow';
    if (days === -1) return 'yesterday';
    return days > 1 ? `in ${days} days` : `${-days} days ago`;
}

function refreshDateChip(anchor, now = new Date()) {
    const parsed = parseDateMentionValue((anchor.getAttribute('href') || '').substring('datemention:'.length));
    if (!parsed) {
        delete anchor.dataset.relative;
        return;
    }
    const days = relativeDays(parsed, now);
    anchor.classList.add('wiki-date-chip');
    anchor.dataset.relative = relativeDateText(days);
    anchor.classList.toggle('is-past', parsed.hasTime ? parsed.date.getTime() < now.getTime() : days < 0);
}

function refreshDateChips(container) {
    const now = new Date();
    container.querySelectorAll('a[href^="datemention:"]').forEach(anchor => refreshDateChip(anchor, now));
}

function closeDateReminderPanel(state) {
    state.dateReminderPanel?.remove();
    state.dateReminderPanel = null;
    if (state.dateReminderOutsideHandler) {
        document.removeEventListener('mousedown', state.dateReminderOutsideHandler, true);
        document.removeEventListener('keydown', state.dateReminderOutsideHandler, true);
        state.dateReminderOutsideHandler = null;
    }
}

// Set or cancel a reminder for this chip. The server decides the owner (the signed-in user)
// and checks access; this only shows the state and sends the choice.
function openDateReminderPanel(state, chip) {
    closeDateReminderPanel(state);
    const value = (chip.getAttribute('href') || '').substring('datemention:'.length);
    const blockId = chip.closest('.wiki-block')?.dataset.blockId || '';
    const panel = document.createElement('div');
    panel.className = 'wiki-date-reminder-panel';
    panel.setAttribute('role', 'dialog');
    panel.setAttribute('aria-label', 'Date reminder');
    const title = document.createElement('div');
    title.className = 'wiki-date-reminder-title';
    title.textContent = chip.textContent.trim() + (chip.dataset.relative ? ` (${chip.dataset.relative})` : '');
    const status = document.createElement('div');
    status.className = 'wiki-date-reminder-status';
    status.setAttribute('role', 'status');
    status.textContent = 'Checking…';
    const actions = document.createElement('div');
    actions.className = 'wiki-date-reminder-actions';
    panel.append(title, status, actions);
    document.body.appendChild(panel);
    const rect = chip.getBoundingClientRect();
    panel.style.top = `${window.scrollY + rect.bottom + 6}px`;
    panel.style.left = `${Math.max(8, Math.min(window.scrollX + rect.left, window.scrollX + document.documentElement.clientWidth - panel.offsetWidth - 8))}px`;
    state.dateReminderPanel = panel;
    state.dateReminderOutsideHandler = event => {
        if (event.type === 'keydown' ? event.key === 'Escape' : !panel.contains(event.target)) closeDateReminderPanel(state);
    };
    document.addEventListener('mousedown', state.dateReminderOutsideHandler, true);
    document.addEventListener('keydown', state.dateReminderOutsideHandler, true);

    const button = (label, onClick, variant) => {
        const element = document.createElement('button');
        element.type = 'button';
        element.className = `btn btn-sm ${variant}`;
        element.textContent = label;
        element.addEventListener('click', onClick);
        return element;
    };
    const show = info => {
        actions.replaceChildren();
        if (!info) {
            status.textContent = 'Reminders are unavailable right now.';
            return;
        }
        status.textContent = info.message;
        if (info.state === 'scheduled' && info.reminderId) {
            actions.append(button('Cancel reminder', async () => {
                show(await state.dotNetRef.invokeMethodAsync('CancelDateReminder', info.reminderId, blockId, value).catch(() => null));
            }, 'btn-outline-danger'));
        } else if (info.canRemind) {
            actions.append(button('Remind me', async () => {
                status.textContent = 'Saving…';
                show(await state.dotNetRef.invokeMethodAsync('SetDateReminder', blockId, value, chip.textContent.trim()).catch(() => null));
            }, 'btn-primary'));
        }
    };
    state.dotNetRef.invokeMethodAsync('GetDateReminder', blockId, value).then(show).catch(() => show(null));
}

// Scrolls a block into view and highlights it briefly (opening a reminder from the bell).
export function revealBlock(container, blockId) {
    const block = container?.querySelector(`.wiki-block[data-block-id="${cssEscape(blockId)}"]`);
    if (!block) return false;
    block.scrollIntoView({ block: 'center', behavior: 'smooth' });
    block.classList.add('wiki-block-revealed');
    setTimeout(() => block.classList.remove('wiki-block-revealed'), 2400);
    return true;
}


function closeMentionMenu(state) {
    closeSuggestionMenu(state, 'mention');
}

function mentionGroup(kind) {
    if (kind === 'user') return 'People';
    if (kind === 'date') return 'Dates';
    if (kind === 'row') return 'Database rows';
    return 'Suggestions';
}

function mentionIcon(kind) {
    if (kind === 'user') return '@';
    if (kind === 'date') return '◷';
    if (kind === 'row') return '▦';
    return '•';
}

function suggestionMenuProperty(kind) {
    if (kind === 'wikiLink') return 'wikiLinkMenu';
    if (kind === 'mention') return 'mentionMenu';
    return 'slashMenu';
}

function openSuggestionMenu(state, configuration) {
    closeSuggestionMenu(state, 'slash');
    closeSuggestionMenu(state, 'wikiLink');
    closeSuggestionMenu(state, 'mention');

    const menu = document.createElement('div');
    menu.id = `wiki-editor-menu-${++suggestionMenuSequence}`;
    menu.className = 'wiki-slash-menu wiki-editor-suggestion-menu shadow-sm';
    menu.setAttribute('role', 'listbox');
    menu.setAttribute('aria-label', configuration.ariaLabel);
    positionMenu(menu, configuration.anchor);

    const hint = document.createElement('div');
    hint.className = 'wiki-editor-menu-hint';
    hint.textContent = `${configuration.ariaLabel} · ↑↓ navigate · Enter select`;
    menu.appendChild(hint);

    const options = [];
    let previousGroup = null;
    configuration.items.forEach((item, index) => {
        const group = configuration.group ? configuration.group(item) : null;
        if (group && group !== previousGroup) {
            const heading = document.createElement('div');
            heading.className = 'wiki-editor-menu-group';
            heading.textContent = group;
            heading.setAttribute('role', 'presentation');
            menu.appendChild(heading);
            previousGroup = group;
        }

        const option = document.createElement('button');
        option.type = 'button';
        option.id = `${menu.id}-option-${index}`;
        option.className = 'wiki-editor-menu-item';
        option.setAttribute('role', 'option');
        option.setAttribute('aria-selected', 'false');

        const icon = document.createElement('span');
        icon.className = 'wiki-editor-menu-icon';
        icon.textContent = configuration.icon ? configuration.icon(item) : '•';
        icon.setAttribute('aria-hidden', 'true');

        const copy = document.createElement('span');
        copy.className = 'wiki-editor-menu-copy';
        const label = document.createElement('span');
        label.className = 'wiki-editor-menu-label';
        label.textContent = configuration.label(item);
        const description = document.createElement('span');
        description.className = 'wiki-editor-menu-description';
        description.textContent = configuration.description ? configuration.description(item) : '';
        copy.append(label, description);
        option.append(icon, copy);

        option.addEventListener('mouseenter', () => setActiveSuggestion(state, index));
        option.addEventListener('mousedown', event => {
            event.preventDefault();
            event.stopPropagation();
            commitSuggestion(state, index);
        });
        menu.appendChild(option);
        options.push(option);
    });

    document.body.appendChild(menu);
    state[suggestionMenuProperty(configuration.kind)] = menu;
    state.activeSuggestionMenu = {
        kind: configuration.kind,
        menu,
        anchor: configuration.anchor,
        items: configuration.items,
        options,
        activeIndex: 0,
        commit: configuration.commit
    };
    configuration.anchor.setAttribute('aria-autocomplete', 'list');
    configuration.anchor.setAttribute('aria-controls', menu.id);
    configuration.anchor.setAttribute('aria-expanded', 'true');
    setActiveSuggestion(state, 0);
}

function setActiveSuggestion(state, index) {
    const active = state.activeSuggestionMenu;
    if (!active || active.options.length === 0) return;
    const nextIndex = (index + active.options.length) % active.options.length;
    active.activeIndex = nextIndex;
    active.options.forEach((option, optionIndex) => {
        const selected = optionIndex === nextIndex;
        option.classList.toggle('is-active', selected);
        option.setAttribute('aria-selected', selected ? 'true' : 'false');
    });
    const selected = active.options[nextIndex];
    active.anchor.setAttribute('aria-activedescendant', selected.id);
    selected.scrollIntoView({ block: 'nearest' });
}

function commitSuggestion(state, index) {
    const active = state.activeSuggestionMenu;
    if (!active || index < 0 || index >= active.items.length) return;
    const item = active.items[index];
    const commit = active.commit;
    closeSuggestionMenu(state, active.kind);
    commit(item);
}

function handleSuggestionMenuKey(state, event) {
    const active = state.activeSuggestionMenu;
    if (!active) return false;
    if (event.key === 'ArrowDown') {
        event.preventDefault();
        setActiveSuggestion(state, active.activeIndex + 1);
        return true;
    }
    if (event.key === 'ArrowUp') {
        event.preventDefault();
        setActiveSuggestion(state, active.activeIndex - 1);
        return true;
    }
    if (event.key === 'Home') {
        event.preventDefault();
        setActiveSuggestion(state, 0);
        return true;
    }
    if (event.key === 'End') {
        event.preventDefault();
        setActiveSuggestion(state, active.options.length - 1);
        return true;
    }
    if (event.key === 'Enter' || event.key === 'Tab') {
        event.preventDefault();
        commitSuggestion(state, active.activeIndex);
        return true;
    }
    if (event.key === 'Escape') {
        event.preventDefault();
        closeSuggestionMenu(state, active.kind);
        return true;
    }
    return false;
}

function closeSuggestionMenu(state, kind) {
    const property = suggestionMenuProperty(kind);
    const menu = state[property];
    if (menu) menu.remove();
    state[property] = null;

    const active = state.activeSuggestionMenu;
    if (!active || active.kind !== kind) return;
    active.anchor.removeAttribute('aria-autocomplete');
    active.anchor.removeAttribute('aria-controls');
    active.anchor.removeAttribute('aria-expanded');
    active.anchor.removeAttribute('aria-activedescendant');
    state.activeSuggestionMenu = null;
}

function repositionSuggestionMenu(state) {
    const active = state.activeSuggestionMenu;
    if (active) positionMenu(active.menu, active.anchor);
}

function closeFloatingMenus(state, event) {
    if (event && (state.slashMenu?.contains(event.target) || state.wikiLinkMenu?.contains(event.target)
        || state.mentionMenu?.contains(event.target) || state.inlineToolbar?.contains(event.target)
        || state.blockSelectionToolbar?.contains(event.target) || state.formatNotice?.contains(event.target)
        || state.blockMenu?.contains(event.target) || state.turnIntoMenu?.contains(event.target))) return;
    closeSlashMenu(state);
    closeWikiLinkMenu(state);
    closeMentionMenu(state);
    closeInlineToolbar(state);
    closeBlockSelectionToolbar(state);
    closeBlockMenu(state);
}

function positionMenuAtPoint(menu, x, y) {
    const menuWidth = Math.min(352, Math.max(200, window.innerWidth - 16));
    const left = Math.max(8, Math.min(x, window.innerWidth - menuWidth - 8));
    menu.style.position = 'absolute';
    menu.style.left = `${window.scrollX + left}px`;
    menu.style.top = `${window.scrollY + y}px`;
    menu.style.zIndex = '2000';
}

// A menu opened near the bottom of the window moves up so all of it shows.
function keepMenuInView(menu) {
    const rect = menu.getBoundingClientRect();
    const overflow = rect.bottom - (window.innerHeight - 8);
    if (overflow > 0) menu.style.top = `${Math.max(window.scrollY + 8, parseFloat(menu.style.top) - overflow)}px`;
}

function positionMenu(menu, anchorEl) {
    const rect = anchorEl.getBoundingClientRect();
    const menuWidth = Math.min(352, Math.max(200, window.innerWidth - 16));
    const left = Math.max(8, Math.min(rect.left, window.innerWidth - menuWidth - 8));
    menu.style.position = 'absolute';
    menu.style.left = `${window.scrollX + left}px`;
    menu.style.top = `${window.scrollY + rect.bottom}px`;
    menu.style.zIndex = '2000';
}

// ---- Drag a workspace page into the document ----------------------------

function isUuid(value) {
    return /^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i
        .test(String(value || '').trim());
}

function beginExternalPageDrag(event) {
    const row = event.target instanceof Element
        ? event.target.closest('.wiki-tree-row[data-sentinel-page-id]')
        : null;
    if (!row || !event.dataTransfer) return;

    const page = {
        id: row.dataset.sentinelPageId,
        title: row.dataset.sentinelPageTitle || 'Untitled',
        icon: row.dataset.sentinelPageIcon || '📄'
    };
    if (!isUuid(page.id)) return;

    event.dataTransfer.setData(SENTINEL_PAGE_DRAG_TYPE, JSON.stringify(page));
    event.dataTransfer.setData('text/plain', page.title);
    event.dataTransfer.effectAllowed = 'copyMove';
}

function hasExternalPageDrag(event) {
    return Boolean(event.dataTransfer)
        && [...event.dataTransfer.types].some(type => type.toLowerCase() === SENTINEL_PAGE_DRAG_TYPE);
}

function onExternalPageDragOver(state, event) {
    if (!hasExternalPageDrag(event)) return;
    event.preventDefault();
    event.stopPropagation();
    event.dataTransfer.dropEffect = 'copy';
    const columnEditor = findColumnAtPoint(state.container, event.clientX, event.clientY);
    setColumnDropTarget(state.container, columnEditor);
    state.container.classList.toggle('wiki-page-drop-active', !columnEditor);
}

function onExternalPageDragLeave(state, event) {
    if (event.relatedTarget instanceof Node && state.container.contains(event.relatedTarget)) return;
    state.container.classList.remove('wiki-page-drop-active');
    clearColumnDropTargets(state.container);
}

function onExternalPageDrop(state, event) {
    if (!hasExternalPageDrag(event)) return;
    event.preventDefault();
    event.stopPropagation();
    state.container.classList.remove('wiki-page-drop-active');
    clearColumnDropTargets(state.container);

    let page;
    try { page = JSON.parse(event.dataTransfer.getData(SENTINEL_PAGE_DRAG_TYPE)); }
    catch { return; }
    if (!isUuid(page?.id)) return;

    page = {
        id: String(page.id).trim(),
        title: String(page.title || '').trim().slice(0, 500) || 'Untitled',
        icon: String(page.icon || '📄').trim().slice(0, 16) || '📄'
    };
    insertDroppedPageLink(state, event.clientX, event.clientY, page);
}

function insertDroppedPageLink(state, clientX, clientY, page) {
    const block = pageLinkBlock(page);
    const created = createBlockElement(block, state);
    const columnEditor = findColumnAtPoint(state.container, clientX, clientY);
    const columnBlocks = columnEditor?.querySelector(':scope > .wiki-column-blocks');

    if (columnBlocks) {
        created.dataset.indent = '0';
        applyIndentStyle(created);
        const colChildren = [...columnBlocks.querySelectorAll(':scope > .wiki-block')];
        if (colChildren.length === 0) {
            columnBlocks.appendChild(created);
        } else if (colChildren.length === 1 && isEmptyPlaceholderParagraph(colChildren[0])) {
            colChildren[0].replaceWith(created);
        } else {
            const colTarget = topLevelBlockAtY(columnBlocks, clientY);
            if (!colTarget) {
                columnBlocks.appendChild(created);
            } else {
                const rect = colTarget.getBoundingClientRect();
                if (clientY > rect.top + (rect.height / 2)) colTarget.after(created);
                else colTarget.before(created);
            }
        }
        syncColumnContentClass(columnBlocks);
        refreshBlockPresentation(state.container);
        created.scrollIntoView({ block: 'nearest' });
        notifyChanged(state);
        return;
    }

    const target = topLevelBlockAtY(state.container, clientY);

    if (!target) {
        state.container.appendChild(created);
    } else if (isEmptyPlaceholderParagraph(target)) {
        block.indentLevel = blockIndent(target);
        created.dataset.indent = String(block.indentLevel);
        applyIndentStyle(created);
        target.replaceWith(created);
    } else {
        block.indentLevel = blockIndent(target);
        created.dataset.indent = String(block.indentLevel);
        applyIndentStyle(created);
        const rect = target.getBoundingClientRect();
        if (clientY > rect.top + (rect.height / 2)) {
            const branch = getBlockBranch(target);
            branch[branch.length - 1].after(created);
        } else {
            target.before(created);
        }
    }

    refreshBlockPresentation(state.container);
    created.scrollIntoView({ block: 'nearest' });
    notifyChanged(state);
}

// ---- Drag-to-reorder (Pointer Events, matching automation-editor.js) -----

function onHandlePointerDown(state, event) {
    if (event.button !== 0) return;
    const wikiLink = wikiLinkAnchorFromEvent(event);
    const pageLinkCard = !state.locked ? event.target.closest?.('.wiki-page-link-card') : null;
    if (pageLinkCard) {
        const blockEl = pageLinkCard.closest('.wiki-block');
        if (blockEl) {
            const branch = getBlockBranch(blockEl);
            const cardLink = wikiLink || pageLinkCard.querySelector('a[href^="wikilink:"]');
            state.drag = {
                blockEl,
                branch,
                pointerId: event.pointerId,
                startX: event.clientX,
                startY: event.clientY,
                moved: false,
                pendingWikiLink: cardLink
            };
            try { pageLinkCard.setPointerCapture(event.pointerId); } catch { /* synthetic pointer events */ }
            event.preventDefault();
            return;
        }
    }

    if (wikiLink) {
        event.preventDefault();
        event.stopPropagation();
        state.lastWikiLinkPointerNavigation = {
            href: wikiLink.getAttribute('href'),
            at: performance.now()
        };
        navigateToWikiLink(state, wikiLink, event);
        return;
    }

    if (state.locked) return;
    const handle = event.target.closest('.wiki-block-handle');
    if (!handle) return;
    const blockEl = handle.closest('.wiki-block');
    if (!blockEl) return;

    const branch = getBlockBranch(blockEl);
    state.drag = { blockEl, branch, pointerId: event.pointerId, startX: event.clientX, startY: event.clientY, moved: false };
    try { handle.setPointerCapture(event.pointerId); } catch { /* synthetic pointer events */ }
    event.preventDefault();
}

// ---- Cross-block selection --------------------------------------------------
// Each block is its own separate contentEditable (see createContentEditable), so the browser's
// native Selection/Range can never span a drag across a block boundary. This layer detects that
// crossing and takes over with a synthetic whole-block highlight instead - the same approach
// Notion itself uses. Selecting mid-drag stays native (and cheap) right up until the pointer
// leaves the block it started in.

function topLevelBlockFor(container, node) {
    const el = node?.nodeType === Node.ELEMENT_NODE ? node : node?.parentElement;
    const block = el?.closest?.('.wiki-block');
    return block && block.parentElement === container ? block : null;
}

function topLevelBlockAtY(container, clientY) {
    const blocks = [...container.querySelectorAll(':scope > .wiki-block')];
    if (blocks.length === 0) return null;
    for (const el of blocks) {
        const rect = el.getBoundingClientRect();
        if (clientY >= rect.top && clientY <= rect.bottom) return el;
    }
    const firstRect = blocks[0].getBoundingClientRect();
    return clientY < firstRect.top ? blocks[0] : blocks[blocks.length - 1];
}

function currentFocusedTopBlock(state) {
    const active = document.activeElement?.closest?.('.wiki-block-content');
    return active ? topLevelBlockFor(state.container, active) : null;
}

function onBlockMouseDown(state, event) {
    if (event.button !== 0) return;
    if (event.target.closest('.wiki-block-handle')) return; // owned by the drag-reorder pointer handlers

    const topBlock = topLevelBlockFor(state.container, event.target);
    if (!topBlock) {
        clearBlockSelection(state);
        return;
    }

    if (event.shiftKey) {
        const anchor = state.blockSelection?.anchorEl || currentFocusedTopBlock(state) || topBlock;
        event.preventDefault(); // native cross-contentEditable selection tends to render as a messy partial highlight
        applyBlockRangeSelection(state, anchor, topBlock);
        return;
    }

    clearBlockSelection(state);
    state.blockDragSelect = { anchorBlockEl: topBlock, active: false };
}

function onBlockMouseMove(state, event) {
    if (!state.blockDragSelect) return;
    const currentBlock = topLevelBlockAtY(state.container, event.clientY);
    if (!currentBlock) return;
    if (currentBlock === state.blockDragSelect.anchorBlockEl && !state.blockDragSelect.active) return;

    state.blockDragSelect.active = true;
    window.getSelection()?.removeAllRanges();
    applyBlockRangeSelection(state, state.blockDragSelect.anchorBlockEl, currentBlock);
}

function applyBlockRangeSelection(state, anchorEl, focusEl) {
    const blocks = [...state.container.querySelectorAll(':scope > .wiki-block')];
    const anchorIndex = blocks.indexOf(anchorEl);
    const focusIndex = blocks.indexOf(focusEl);
    if (anchorIndex === -1 || focusIndex === -1) return;
    const [lo, hi] = anchorIndex <= focusIndex ? [anchorIndex, focusIndex] : [focusIndex, anchorIndex];
    const slice = blocks.slice(lo, hi + 1);
    setBlockSelection(state, slice, anchorEl, focusEl, { showToolbar: !state.blockDragSelect?.active && slice.length > 1 });
}

function extendBlockSelectionByArrow(state, direction) {
    const blocks = [...state.container.querySelectorAll(':scope > .wiki-block')];
    const anchorEl = state.blockSelection?.anchorEl;
    const focusEl = state.blockSelection?.focusEl;
    if (!anchorEl || !focusEl) return;
    const focusIndex = blocks.indexOf(focusEl);
    if (focusIndex === -1) return;
    const nextIndex = Math.min(blocks.length - 1, Math.max(0, focusIndex + direction));
    applyBlockRangeSelection(state, anchorEl, blocks[nextIndex]);
    blocks[nextIndex].scrollIntoView({ block: 'nearest' });
}

function setBlockSelection(state, blockEls, anchorEl, focusEl, options = {}) {
    clearBlockSelectionClasses(state);
    if (!blockEls || blockEls.length === 0) {
        state.blockSelection = null;
        closeBlockSelectionToolbar(state);
        return;
    }
    for (const el of blockEls) el.classList.add('wiki-block-selected');
    state.blockSelection = {
        blockEls,
        anchorEl: anchorEl || blockEls[0],
        focusEl: focusEl || blockEls[blockEls.length - 1]
    };
    if (options.showToolbar && !state.locked) {
        showBlockSelectionToolbar(state);
    } else {
        closeBlockSelectionToolbar(state);
    }
}

function clearBlockSelectionClasses(state) {
    state.container.querySelectorAll(':scope > .wiki-block.wiki-block-selected')
        .forEach(el => el.classList.remove('wiki-block-selected'));
}

function clearBlockSelection(state) {
    clearBlockSelectionClasses(state);
    state.blockSelection = null;
    closeBlockSelectionToolbar(state);
}

function isEntireBlockContentSelected(content) {
    if (!content) return false;
    const fullText = content.textContent || '';
    if (fullText.trim().length === 0) return true;
    const selection = window.getSelection();
    if (!selection || selection.rangeCount === 0 || selection.isCollapsed) return false;
    const range = selection.getRangeAt(0);
    if (!content.contains(range.commonAncestorContainer)) return false;
    const selectedText = range.toString();
    return selectedText.length >= fullText.length && selectedText.trim() === fullText.trim();
}

function blockPlainText(blockEl) {
    return blockEl.querySelector('.wiki-block-content')?.textContent || '';
}

function onBlockSelectionCopy(state, event) {
    if (!state.blockSelection || !event.clipboardData) return;
    event.preventDefault();
    event.clipboardData.setData('text/plain', state.blockSelection.blockEls.map(blockPlainText).join('\n'));
}

function onBlockSelectionCut(state, event) {
    if (!state.blockSelection || !event.clipboardData) return;
    event.preventDefault();
    event.clipboardData.setData('text/plain', state.blockSelection.blockEls.map(blockPlainText).join('\n'));
    deleteBlockSelection(state);
}

// Mirrors deleteBlockAction's own invariant: the editor always shows at least one block.
function deleteBlockSelection(state) {
    const blockEls = state.blockSelection?.blockEls;
    if (!blockEls || blockEls.length === 0) return;

    const allBlocks = [...state.container.querySelectorAll(':scope > .wiki-block')];
    const isFullDocument = blockEls.length === allBlocks.length;
    const focusFallback = isFullDocument ? null : (blockEls[blockEls.length - 1].nextElementSibling || blockEls[0].previousElementSibling);

    let focusTarget = focusFallback;
    if (isFullDocument) {
        focusTarget = createBlockElement(emptyBlock('paragraph'), state);
        blockEls[0].before(focusTarget);
    }

    blockEls.forEach(el => el.remove());
    state.blockSelection = null;
    closeBlockSelectionToolbar(state);

    refreshBlockPresentation(state.container);
    if (focusTarget) focusBlock(focusTarget);
    notifyChanged(state);
}

function wikiLinkAnchorFromEvent(event) {
    const pathAnchor = event.composedPath?.()
        .find(element => element.matches?.('a[href^="wikilink:"]'));
    if (pathAnchor) return pathAnchor;

    const targetAnchor = event.target.closest?.('a[href^="wikilink:"]');
    if (targetAnchor) return targetAnchor;

    return Number.isFinite(event.clientX) && Number.isFinite(event.clientY)
        ? document.elementFromPoint(event.clientX, event.clientY)?.closest?.('a[href^="wikilink:"]')
        : null;
}

// Shift-click opens the page in the side pane (Sentinel item 16) where the host offers one;
// a host without OpenWikiPageToTheSide just opens it as usual.
function navigateToWikiLink(state, anchor, event) {
    const href = anchor.getAttribute('href') || '';
    const pageId = href.substring('wikilink:'.length);
    if (!pageId) return;
    if (event?.shiftKey) {
        state.dotNetRef.invokeMethodAsync('OpenWikiPageToTheSide', pageId)
            .catch(() => state.dotNetRef.invokeMethodAsync('NavigateToWikiPageId', pageId));
        return;
    }
    state.dotNetRef.invokeMethodAsync('NavigateToWikiPageId', pageId);
}

function onHandlePointerMove(state, event) {
    if (!state.drag || state.drag.pointerId !== event.pointerId) return;
    if (!state.drag.moved) {
        // Under 4px is still a click on the handle (which opens the block menu), not a drag.
        if (Math.hypot(event.clientX - state.drag.startX, event.clientY - state.drag.startY) < 4) return;
        state.drag.moved = true;
        hideGutterTip();
        closeFloatingMenus(state);
        beginBlockDragVisuals(state);
    }
    state.drag.lastX = event.clientX;
    state.drag.lastY = event.clientY;
    positionDragGhost(state.drag);
    updateBlockDropTarget(state);
    updateDragAutoScroll(state);
}

// Notion's block drag: the block stays where it is (dimmed) while a faint copy follows the
// pointer, and a blue line shows where it will land. Nothing moves until it is dropped.
function beginBlockDragVisuals(state) {
    const drag = state.drag;
    drag.branch.forEach(element => element.classList.add('is-dragging'));
    document.body.classList.add('wiki-block-drag-active');
    const firstRect = drag.blockEl.getBoundingClientRect();
    drag.grabX = drag.startX - firstRect.left;
    drag.grabY = drag.startY - firstRect.top;

    const ghost = document.createElement('div');
    ghost.className = 'wiki-drag-ghost';
    ghost.setAttribute('aria-hidden', 'true');
    ghost.style.width = `${Math.round(firstRect.width)}px`;
    for (const element of drag.branch.slice(0, 3)) {
        const clone = element.cloneNode(true);
        clone.classList.remove('is-dragging', 'wiki-block-selected', 'wiki-block-menu-target');
        clone.querySelectorAll('iframe, video, audio, canvas, script, object, embed').forEach(node => node.remove());
        clone.querySelectorAll('[id]').forEach(node => node.removeAttribute('id'));
        clone.querySelectorAll('[contenteditable]').forEach(node => node.removeAttribute('contenteditable'));
        // The page's type styles hang off .sentinel-workspace, which the copy isn't inside.
        const source = element.querySelector('.wiki-block-content');
        const target = clone.querySelector('.wiki-block-content');
        if (source && target) {
            const style = getComputedStyle(source);
            target.style.font = style.font;
            target.style.letterSpacing = style.letterSpacing;
            target.style.color = style.color;
        }
        ghost.appendChild(clone);
    }
    document.body.appendChild(ghost);
    drag.ghost = ghost;

    const indicator = document.createElement('div');
    indicator.className = 'wiki-drop-indicator';
    indicator.setAttribute('aria-hidden', 'true');
    indicator.hidden = true;
    document.body.appendChild(indicator);
    drag.indicator = indicator;

    drag.keyHandler = keyEvent => {
        if (keyEvent.key !== 'Escape') return;
        keyEvent.preventDefault();
        keyEvent.stopPropagation();
        endBlockDrag(state, true);
    };
    document.addEventListener('keydown', drag.keyHandler, true);
}

function positionDragGhost(drag) {
    if (!drag.ghost) return;
    drag.ghost.style.transform = `translate3d(${Math.round(drag.lastX - drag.grabX)}px, ${Math.round(drag.lastY - drag.grabY)}px, 0)`;
}

function updateBlockDropTarget(state) {
    const drag = state.drag;
    if (!drag || !drag.moved) return;
    const x = drag.lastX;
    const y = drag.lastY;
    const dragged = new Set(drag.branch);
    drag.target = null;

    const canEnterColumn = !drag.branch.some(el => el.dataset.blockType === 'columns');
    const columnEditor = canEnterColumn ? findColumnAtPoint(state.container, x, y, dragged) : null;
    setColumnDropTarget(state.container, columnEditor);

    if (columnEditor) {
        const columnBlocks = columnEditor.querySelector(':scope > .wiki-column-blocks');
        if (columnBlocks) {
            const colRect = columnBlocks.getBoundingClientRect();
            const colSiblings = [...columnBlocks.querySelectorAll(':scope > .wiki-block')]
                .filter(el => !dragged.has(el) && !el.classList.contains('is-toggle-hidden'));

            if (colSiblings.length === 0
                || (colSiblings.length === 1 && isEmptyPlaceholderParagraph(colSiblings[0]))) {
                const replaceEl = colSiblings.length === 1 ? colSiblings[0] : null;
                drag.target = { kind: 'column-replace-empty', columnBlocks, columnEditor, replaceEl };
                drag.indicator.hidden = false;
                drag.indicator.style.left = `${Math.round(colRect.left + 6)}px`;
                drag.indicator.style.width = `${Math.max(24, Math.round(colRect.width - 12))}px`;
                drag.indicator.style.top = `${Math.round(colRect.top + Math.min(18, colRect.height / 2))}px`;
                return;
            }

            let colTarget = colSiblings.find(el => {
                const rect = el.getBoundingClientRect();
                return y >= rect.top && y <= rect.bottom;
            });
            if (!colTarget) {
                const firstTop = colSiblings[0].getBoundingClientRect().top;
                const lastBottom = colSiblings[colSiblings.length - 1].getBoundingClientRect().bottom;
                if (y < firstTop) colTarget = colSiblings[0];
                else if (y > lastBottom) colTarget = colSiblings[colSiblings.length - 1];
                else colTarget = colSiblings.reduce((best, el) => {
                    const rect = el.getBoundingClientRect();
                    const distance = Math.min(Math.abs(y - rect.top), Math.abs(y - rect.bottom));
                    return !best || distance < best.distance ? { el, distance } : best;
                }, null)?.el;
            }

            if (colTarget) {
                const peerBranch = getBlockBranch(colTarget).filter(element => !dragged.has(element));
                if (peerBranch.length > 0) {
                    const firstRect = peerBranch[0].getBoundingClientRect();
                    const lastRect = peerBranch[peerBranch.length - 1].getBoundingClientRect();
                    const insertAfter = y > firstRect.top + ((lastRect.bottom - firstRect.top) / 2);
                    drag.target = {
                        kind: 'column-sibling',
                        columnBlocks,
                        columnEditor,
                        peer: colTarget,
                        last: peerBranch[peerBranch.length - 1],
                        insertAfter
                    };
                    drag.indicator.hidden = false;
                    drag.indicator.style.left = `${Math.round(colRect.left + 6)}px`;
                    drag.indicator.style.width = `${Math.max(24, Math.round(colRect.width - 12))}px`;
                    drag.indicator.style.top = `${Math.round(insertAfter ? lastRect.bottom : firstRect.top)}px`;
                    return;
                }
            }
        }
    }

    const siblings = [...state.container.querySelectorAll(':scope > .wiki-block')]
        .filter(el => !dragged.has(el) && !el.classList.contains('is-toggle-hidden'));
    if (siblings.length === 0) { drag.indicator.hidden = true; return; }
    // Above the first block or below the last one still drops at that end, as in Notion.
    let target = siblings.find(el => {
        const rect = el.getBoundingClientRect();
        return y >= rect.top && y <= rect.bottom;
    });
    if (!target) {
        const firstTop = siblings[0].getBoundingClientRect().top;
        const lastBottom = siblings[siblings.length - 1].getBoundingClientRect().bottom;
        if (y < firstTop) target = siblings[0];
        else if (y > lastBottom) target = siblings[siblings.length - 1];
        else target = siblings.reduce((best, el) => {
            const rect = el.getBoundingClientRect();
            const distance = Math.min(Math.abs(y - rect.top), Math.abs(y - rect.bottom));
            return !best || distance < best.distance ? { el, distance } : best;
        }, null)?.el;
    }
    if (!target) { drag.indicator.hidden = true; return; }

    const desiredIndent = drag.blockEl.parentElement?.classList.contains('wiki-column-blocks')
        ? 0
        : blockIndent(drag.blockEl);
    const peer = peerRootAtIndent(target, desiredIndent);
    if (!peer || dragged.has(peer)) { drag.indicator.hidden = true; return; }
    const peerBranch = getBlockBranch(peer).filter(element => !dragged.has(element));
    if (peerBranch.length === 0) { drag.indicator.hidden = true; return; }
    const firstRect = peerBranch[0].getBoundingClientRect();
    const lastRect = peerBranch[peerBranch.length - 1].getBoundingClientRect();
    const insertAfter = y > firstRect.top + ((lastRect.bottom - firstRect.top) / 2);
    drag.target = { kind: 'top-level', peer, last: peerBranch[peerBranch.length - 1], insertAfter };

    const body = peer.querySelector(':scope > .wiki-block-body') || peer;
    const left = body.getBoundingClientRect().left;
    const right = state.container.getBoundingClientRect().right;
    drag.indicator.hidden = false;
    drag.indicator.style.left = `${Math.round(left)}px`;
    drag.indicator.style.width = `${Math.max(24, Math.round(right - left))}px`;
    drag.indicator.style.top = `${Math.round(insertAfter ? lastRect.bottom : firstRect.top)}px`;
}

function dragScrollParent(element) {
    for (let node = element.parentElement; node && node !== document.body; node = node.parentElement) {
        const overflow = getComputedStyle(node).overflowY;
        if ((overflow === 'auto' || overflow === 'scroll') && node.scrollHeight > node.clientHeight) return node;
    }
    return document.scrollingElement || document.documentElement;
}

// Near the top or bottom edge the page scrolls by itself, faster the closer the pointer is.
function updateDragAutoScroll(state) {
    const drag = state.drag;
    if (!drag || drag.scrollFrame) return;
    const step = () => {
        drag.scrollFrame = 0;
        if (state.drag !== drag || !drag.moved) return;
        const scroller = drag.scroller || (drag.scroller = dragScrollParent(state.container));
        const isPage = scroller === document.scrollingElement || scroller === document.documentElement;
        const rect = isPage ? { top: 0, bottom: window.innerHeight } : scroller.getBoundingClientRect();
        const top = Math.max(0, rect.top);
        const bottom = Math.min(window.innerHeight, rect.bottom);
        const zone = 56;
        let speed = 0;
        if (drag.lastY < top + zone) speed = -Math.ceil(14 * (1 - Math.max(0, drag.lastY - top) / zone));
        else if (drag.lastY > bottom - zone) speed = Math.ceil(14 * (1 - Math.max(0, bottom - drag.lastY) / zone));
        if (speed === 0) return;
        const before = scroller.scrollTop;
        scroller.scrollTop += speed;
        if (scroller.scrollTop === before) return;
        updateBlockDropTarget(state);
        drag.scrollFrame = requestAnimationFrame(step);
    };
    drag.scrollFrame = requestAnimationFrame(step);
}

function endBlockDrag(state, cancel) {
    const drag = state.drag;
    if (!drag) return false;
    state.drag = null;
    if (drag.scrollFrame) cancelAnimationFrame(drag.scrollFrame);
    if (drag.keyHandler) document.removeEventListener('keydown', drag.keyHandler, true);
    drag.ghost?.remove();
    drag.indicator?.remove();
    clearColumnDropTargets(state.container);
    document.body.classList.remove('wiki-block-drag-active');
    drag.branch.forEach(element => element.classList.remove('is-dragging'));
    if (!drag.moved) return false;
    state.handleDragEndedAt = performance.now();
    if (cancel || !drag.target) return false;

    const sourceParent = drag.blockEl.parentElement;
    const sourceNext = drag.branch[drag.branch.length - 1].nextElementSibling;
    const sourceColumnBlocks = sourceParent?.classList.contains('wiki-column-blocks') ? sourceParent : null;

    if (drag.target.kind === 'column-replace-empty') {
        const { columnBlocks, replaceEl } = drag.target;
        if (!columnBlocks?.isConnected) return false;
        const rootIndent = blockIndent(drag.blockEl);
        if (rootIndent > 0) changeBranchIndent(drag.blockEl, -rootIndent);
        if (replaceEl && replaceEl.isConnected && !drag.branch.includes(replaceEl)) {
            replaceEl.before(...drag.branch);
            replaceEl.remove();
        } else {
            columnBlocks.append(...drag.branch);
        }
        syncColumnContentClass(columnBlocks);
    } else if (drag.target.kind === 'column-sibling') {
        const { columnBlocks, peer, last, insertAfter } = drag.target;
        if (!columnBlocks?.isConnected || !peer?.isConnected) return false;
        const rootIndent = blockIndent(drag.blockEl);
        if (rootIndent > 0) changeBranchIndent(drag.blockEl, -rootIndent);
        if (insertAfter) last.after(...drag.branch);
        else peer.before(...drag.branch);
        syncColumnContentClass(columnBlocks);
    } else {
        if (!drag.target.peer?.isConnected) return false;
        if (drag.target.insertAfter) drag.target.last.after(...drag.branch);
        else drag.target.peer.before(...drag.branch);
    }

    if (sourceColumnBlocks && sourceColumnBlocks.isConnected) {
        ensureColumnHasBlock(sourceColumnBlocks, state);
    }

    const newParent = drag.blockEl.parentElement;
    const newNext = drag.branch[drag.branch.length - 1].nextElementSibling;
    return newParent !== sourceParent || newNext !== sourceNext;
}

function onHandlePointerUp(state, event, cancel = false) {
    if (!state.drag || state.drag.pointerId !== event.pointerId) return;
    const pendingWikiLink = !state.drag.moved && !cancel ? state.drag.pendingWikiLink : null;
    const moved = endBlockDrag(state, cancel);
    if (!moved) {
        if (pendingWikiLink && pendingWikiLink.isConnected) {
            state.lastWikiLinkPointerNavigation = {
                href: pendingWikiLink.getAttribute('href'),
                at: performance.now()
            };
            navigateToWikiLink(state, pendingWikiLink, event);
        }
        return;
    }
    refreshBlockPresentation(state.container);
    notifyChanged(state);
}

function peerRootAtIndent(blockEl, indent) {
    let candidate = blockEl;
    while (candidate) {
        const candidateIndent = blockIndent(candidate);
        if (candidateIndent === indent) return candidate;
        if (candidateIndent < indent) return null;
        candidate = candidate.previousElementSibling;
    }
    return null;
}

// ---- Contextual block actions (⋮ menu, mirrored by keyboard shortcuts) ---

function openBlockMenu(state, blockEl, anchorEl, point = null) {
    closeFloatingMenus(state);
    const returnFocus = document.activeElement;

    const menu = document.createElement('div');
    menu.className = 'wiki-slash-menu wiki-block-menu list-group shadow-sm';
    menu.setAttribute('role', 'menu');
    menu.setAttribute('aria-label', 'Block actions');
    if (point) positionMenuAtPoint(menu, point.x, point.y);
    else positionMenu(menu, anchorEl);

    const items = [
        { label: 'Delete', icon: '🗑', hint: 'Del', action: () => deleteBlockAction(state, blockEl) },
        { label: 'Duplicate', icon: '⧉', hint: `${isApplePlatform() ? '⌘' : 'Ctrl+'}D`, action: () => duplicateBlock(state, blockEl) },
        { label: 'Turn into', icon: '↻', submenu: true, hidden: !TURNABLE_TYPES.has(blockEl.dataset.blockType) },
        { label: 'Indent', icon: '→', action: () => indentBlock(state, blockEl), disabled: !canIndentBlock(blockEl) },
        { label: 'Outdent', icon: '←', action: () => outdentBlock(state, blockEl), disabled: blockIndent(blockEl) === 0 },
        { label: 'Move up', icon: '↑', action: () => moveBlock(state, blockEl, -1), disabled: !previousPeerRoot(blockEl) },
        { label: 'Move down', icon: '↓', action: () => moveBlock(state, blockEl, 1), disabled: !nextPeerRoot(blockEl) },
        { label: 'Copy link to block', icon: '🔗', action: () => copyBlockLink(state, blockEl) },
        { label: 'Copy block ID', icon: '#', action: () => navigator.clipboard?.writeText(blockEl.dataset.blockId || '').catch(() => { }) },
        { label: 'Turn into database', icon: '🗄', action: () => convertBlocksToDatabase(state, blockEl), disabled: blocksForDatabase(state, blockEl).length === 0 }
    ].filter(item => !item.hidden);
    if (state.discussionsEnabled) {
        items.unshift({ label: 'Comment', icon: '💬', action: () => {
            try { state.dotNetRef.invokeMethodAsync('OpenBlockDiscussion', blockEl.dataset.blockId); }
            catch { /* the Blazor circuit may have disconnected */ }
        } });
    }
    // Typing in the search finds "Turn into" choices directly, as Notion's action search does.
    const turnIntoItems = TURN_INTO_TYPES
        .filter(choice => TURNABLE_TYPES.has(blockEl.dataset.blockType) && choice.type !== blockEl.dataset.blockType)
        .map(choice => ({ label: `Turn into ${choice.label}`, icon: choice.icon, searchOnly: true, action: () => turnBlockInto(state, blockEl, choice.type) }));

    const search = document.createElement('input');
    search.type = 'text';
    search.className = 'wiki-block-menu-search';
    search.placeholder = 'Search actions…';
    search.setAttribute('aria-label', 'Search actions');
    search.autocomplete = 'off';
    menu.appendChild(search);
    const list = document.createElement('div');
    list.className = 'wiki-block-menu-items';
    menu.appendChild(list);

    let activeIndex = -1;
    let buttons = [];
    const run = item => {
        if (item.submenu) { openTurnIntoSubmenu(state, blockEl, menu, buttons.find(button => button.menuItem === item)); return; }
        closeBlockMenu(state);
        item.action();
        // Indent, move and the like leave the caret where it was; a removed block can't take it back.
        if (returnFocus?.isConnected && (document.activeElement === document.body || !document.activeElement)) returnFocus.focus({ preventScroll: true });
    };
    const setActive = index => {
        const enabled = buttons.filter(button => !button.disabled);
        if (enabled.length === 0) { activeIndex = -1; return; }
        const position = ((index % enabled.length) + enabled.length) % enabled.length;
        buttons.forEach(button => button.classList.remove('is-active'));
        enabled[position].classList.add('is-active');
        enabled[position].scrollIntoView({ block: 'nearest' });
        activeIndex = position;
    };
    const render = () => {
        const query = search.value.trim().toLowerCase();
        const visible = query
            ? [...items.filter(item => !item.submenu), ...turnIntoItems].filter(item => item.label.toLowerCase().includes(query))
            : items;
        list.replaceChildren();
        buttons = visible.map(item => {
            const option = document.createElement('button');
            option.type = 'button';
            option.className = 'list-group-item list-group-item-action py-1 px-2 small d-flex align-items-center gap-2';
            option.setAttribute('role', 'menuitem');
            option.disabled = !!item.disabled;
            option.setAttribute('aria-label', item.label);
            option.menuItem = item;
            const icon = document.createElement('span');
            icon.className = 'wiki-slash-icon';
            icon.textContent = item.icon;
            const label = document.createElement('span');
            label.className = 'wiki-block-menu-label';
            label.textContent = item.label;
            option.append(icon, label);
            if (item.hint || item.submenu) {
                const hint = document.createElement('span');
                hint.className = 'wiki-block-menu-hint';
                hint.textContent = item.submenu ? '›' : item.hint;
                option.appendChild(hint);
            }
            if (item.submenu) {
                option.setAttribute('aria-haspopup', 'menu');
                option.addEventListener('mouseenter', () => openTurnIntoSubmenu(state, blockEl, menu, option));
            } else {
                option.addEventListener('mouseenter', () => closeTurnIntoSubmenu(state));
            }
            option.addEventListener('mousedown', event => {
                event.preventDefault();
                run(item);
            });
            list.appendChild(option);
            return option;
        });
        if (buttons.length === 0) {
            const empty = document.createElement('div');
            empty.className = 'wiki-block-menu-empty';
            empty.textContent = 'No results';
            list.appendChild(empty);
        }
        activeIndex = -1;
        if (query) setActive(0);
    };
    search.addEventListener('input', () => { closeTurnIntoSubmenu(state); render(); });
    menu.addEventListener('keydown', event => {
        if (state.turnIntoMenu && state.turnIntoMenu.contains(event.target)) return;
        const enabled = buttons.filter(button => !button.disabled);
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault();
            setActive(activeIndex < 0 ? (event.key === 'ArrowDown' ? 0 : -1) : activeIndex + (event.key === 'ArrowDown' ? 1 : -1));
        } else if (event.key === 'Enter') {
            event.preventDefault();
            const chosen = enabled[activeIndex] || (search.value.trim() ? enabled[0] : null);
            if (chosen) run(chosen.menuItem);
        } else if (event.key === 'ArrowRight' && enabled[activeIndex]?.menuItem.submenu) {
            event.preventDefault();
            openTurnIntoSubmenu(state, blockEl, menu, enabled[activeIndex], true);
        } else if (event.key === 'Escape') {
            event.preventDefault();
            event.stopPropagation();
            closeBlockMenu(state);
            // Notion leaves the block highlighted after Esc out of its menu.
            if (blockEl.isConnected && blockEl.parentElement === state.container) {
                primaryFocusTarget(blockEl)?.focus({ preventScroll: true });
                window.getSelection()?.removeAllRanges();
                setBlockSelection(state, [blockEl], blockEl, blockEl);
            }
        }
    });
    render();

    document.body.appendChild(menu);
    keepMenuInView(menu);
    state.blockMenu = menu;
    blockEl.classList.add('wiki-block-menu-target');
    state.blockMenuTarget = blockEl;
    // On a phone the keyboard would cover the menu, so the search waits for a tap there.
    if (window.matchMedia?.('(pointer: fine)').matches) search.focus({ preventScroll: true });
}

// The "Turn into" flyout beside the block menu: the text block types, with a tick on the current one.
function openTurnIntoSubmenu(state, blockEl, menu, anchor, focusFirst = false) {
    if (!anchor) return;
    if (state.turnIntoMenu && state.turnIntoMenu.anchor === anchor) {
        if (focusFirst) state.turnIntoMenu.querySelector('button')?.focus();
        return;
    }
    closeTurnIntoSubmenu(state);
    const submenu = document.createElement('div');
    submenu.className = 'wiki-slash-menu wiki-block-submenu list-group shadow-sm';
    submenu.setAttribute('role', 'menu');
    submenu.setAttribute('aria-label', 'Turn into');
    submenu.anchor = anchor;
    const heading = document.createElement('div');
    heading.className = 'wiki-block-menu-heading';
    heading.textContent = 'Turn into';
    submenu.appendChild(heading);
    const current = blockEl.dataset.blockType;
    for (const choice of TURN_INTO_TYPES) {
        const option = document.createElement('button');
        option.type = 'button';
        option.className = 'list-group-item list-group-item-action py-1 px-2 small d-flex align-items-center gap-2';
        option.setAttribute('role', 'menuitemradio');
        option.setAttribute('aria-checked', String(choice.type === current));
        option.setAttribute('aria-label', choice.label);
        const icon = document.createElement('span');
        icon.className = 'wiki-slash-icon';
        icon.textContent = choice.icon;
        const label = document.createElement('span');
        label.className = 'wiki-block-menu-label';
        label.textContent = choice.label;
        option.append(icon, label);
        if (choice.type === current) {
            const tick = document.createElement('span');
            tick.className = 'wiki-block-menu-hint';
            tick.textContent = '✓';
            option.appendChild(tick);
        }
        option.addEventListener('mousedown', event => {
            event.preventDefault();
            closeBlockMenu(state);
            turnBlockInto(state, blockEl, choice.type);
        });
        submenu.appendChild(option);
    }
    submenu.addEventListener('keydown', event => {
        const options = [...submenu.querySelectorAll('button')];
        const index = options.indexOf(document.activeElement);
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault();
            options[(index + (event.key === 'ArrowDown' ? 1 : -1) + options.length) % options.length].focus();
        } else if (event.key === 'Enter' && index >= 0) {
            event.preventDefault();
            options[index].dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
        } else if (event.key === 'ArrowLeft' || event.key === 'Escape') {
            event.preventDefault();
            event.stopPropagation();
            closeTurnIntoSubmenu(state);
            menu.querySelector('.wiki-block-menu-search')?.focus();
        }
    });
    const anchorRect = anchor.getBoundingClientRect();
    const menuRect = menu.getBoundingClientRect();
    submenu.style.position = 'fixed';
    submenu.style.zIndex = '2001';
    submenu.style.top = `${Math.round(anchorRect.top - 6)}px`;
    document.body.appendChild(submenu);
    const width = submenu.offsetWidth;
    const roomRight = window.innerWidth - menuRect.right - 8;
    submenu.style.left = `${Math.round(roomRight >= width ? menuRect.right + 4 : Math.max(8, menuRect.left - width - 4))}px`;
    const bottomOverflow = submenu.getBoundingClientRect().bottom - (window.innerHeight - 8);
    if (bottomOverflow > 0) submenu.style.top = `${Math.max(8, Math.round(anchorRect.top - 6 - bottomOverflow))}px`;
    state.turnIntoMenu = submenu;
    if (focusFirst) submenu.querySelector('button')?.focus();
}

function closeTurnIntoSubmenu(state) {
    if (state.turnIntoMenu) { state.turnIntoMenu.remove(); state.turnIntoMenu = null; }
}

function onBlockContextMenu(state, event) {
    if (event.shiftKey || state.container.classList.contains('is-edit-locked')) return;
    const target = event.target instanceof Element ? event.target : null;
    const blockEl = target?.closest('.wiki-block');
    if (!blockEl || blockEl.parentElement !== state.container) return;
    // Links, form fields, media and embedded views keep their own menus.
    if (target.closest('a[href], input, textarea, select, img, video, audio, iframe, canvas, .wiki-inline-database, .wiki-linked-database')) return;
    // Text selected before the right-click keeps the browser's menu, for Copy and Look Up.
    const hadSelection = state.rightClickOnSelection;
    state.rightClickOnSelection = false;
    if (hadSelection) return;
    event.preventDefault();
    // Drop the word macOS selected on the way in.
    window.getSelection()?.removeAllRanges();
    hideGutterTip();
    openBlockMenu(state, blockEl, null, { x: event.clientX, y: event.clientY });
}

// F-030 (03-12-26): the page's address with this block in it; opening it scrolls to the block.
function copyBlockLink(state, blockEl) {
    state.dotNetRef.invokeMethodAsync('BlockLink', blockEl.dataset.blockId).then(url => {
        if (!url) return;
        return navigator.clipboard?.writeText(url).then(() => {
            blockEl.classList.add('wiki-block-flash');
            setTimeout(() => blockEl.classList.remove('wiki-block-flash'), 1200);
        });
    }).catch(() => { /* no clipboard permission, or the circuit is gone */ });
}

// ---- F-556 (03-12-26): blocks into a database. The selected blocks, or else the run of list
// items or to-dos this block belongs to, or just this block. ----
const DATABASE_SOURCE_TYPES = new Set(['paragraph', 'bulleted_list_item', 'numbered_list_item', 'to_do', 'heading_1', 'heading_2', 'heading_3', 'toggle', 'quote', 'callout']);

function blocksForDatabase(state, blockEl) {
    const selection = state.blockSelection?.blockEls;
    let blocks;
    if (selection && selection.includes(blockEl)) {
        blocks = selection;
    } else if (['bulleted_list_item', 'numbered_list_item', 'to_do'].includes(blockEl.dataset.blockType)) {
        const type = blockEl.dataset.blockType;
        const indent = blockIndent(blockEl);
        const same = el => el && el.classList.contains('wiki-block') && el.dataset.blockType === type && blockIndent(el) === indent;
        let start = blockEl;
        while (same(start.previousElementSibling)) start = start.previousElementSibling;
        blocks = [];
        for (let el = start; same(el); el = el.nextElementSibling) blocks.push(el);
    } else {
        blocks = [blockEl];
    }
    return blocks.filter(el => DATABASE_SOURCE_TYPES.has(el.dataset.blockType) && blockPlainText(el).trim().length > 0);
}

function convertBlocksToDatabase(state, blockEl) {
    const blocks = blocksForDatabase(state, blockEl);
    if (blocks.length === 0) return;
    const previous = blocks[0].previousElementSibling;
    const heading = previous && /^heading_/.test(previous.dataset.blockType || '') ? blockPlainText(previous).trim() : '';
    const rows = blocks.map(el => ({
        title: blockPlainText(el).trim(),
        done: el.dataset.blockType === 'to_do' ? el.dataset.checked === 'true' : null
    }));
    state.dotNetRef.invokeMethodAsync('ConvertBlocksToDatabase', heading || null, rows).then(database => {
        if (!database || !isUuid(database.id) || !blocks[0].isConnected) return;
        const created = createBlockElement({
            id: crypto.randomUUID(),
            type: 'inline_database',
            indentLevel: blockIndent(blocks[0]),
            richText: [],
            props: { databaseId: database.id, databaseTitle: database.title || 'Untitled database', databaseIcon: database.icon || '', databaseViewId: '', databaseViewName: '' }
        }, state);
        blocks[0].before(created);
        blocks.forEach(el => el.remove());
        clearBlockSelection(state);
        refreshBlockPresentation(state.container);
        notifyChanged(state);
    }).catch(() => { /* circuit may be gone */ });
}

function closeBlockMenu(state) {
    closeTurnIntoSubmenu(state);
    if (state.blockMenu) { state.blockMenu.remove(); state.blockMenu = null; }
    if (state.blockMenuTarget) { state.blockMenuTarget.classList.remove('wiki-block-menu-target'); state.blockMenuTarget = null; }
}

function duplicateBlock(state, blockEl) {
    const branch = getBlockBranch(blockEl);
    const duplicate = branch.map(element => {
        const block = serializeBlock(element);
        block.id = crypto.randomUUID();
        return createBlockElement(block, state);
    });
    branch[branch.length - 1].after(...duplicate);
    refreshBlockPresentation(state.container);
    focusBlock(duplicate[0]);
    notifyChanged(state);
}

function moveBlock(state, blockEl, direction) {
    const branch = getBlockBranch(blockEl);
    if (direction < 0) {
        const previous = previousPeerRoot(blockEl);
        if (!previous) return;
        previous.before(...branch);
    } else {
        const next = nextPeerRoot(blockEl);
        if (!next) return;
        const nextBranch = getBlockBranch(next);
        nextBranch[nextBranch.length - 1].after(...branch);
    }
    refreshBlockPresentation(state.container);
    notifyChanged(state);
}

function moveBlockSelectionByArrow(state, direction) {
    const blocks = [...state.container.querySelectorAll(':scope > .wiki-block')].filter(el => !el.classList.contains('is-toggle-hidden'));
    const from = direction < 0 ? state.blockSelection.blockEls[0] : state.blockSelection.blockEls[state.blockSelection.blockEls.length - 1];
    const index = blocks.indexOf(from);
    const next = blocks[Math.min(blocks.length - 1, Math.max(0, index + direction))];
    if (!next) return;
    primaryFocusTarget(next)?.focus({ preventScroll: true });
    window.getSelection()?.removeAllRanges();
    setBlockSelection(state, [next], next, next);
    next.scrollIntoView({ block: 'nearest' });
}

// Notion's "Turn into": the text block types, with the Cmd/Ctrl+Option/Alt+digit shortcut each has.
const TURN_INTO_TYPES = [
    { type: 'paragraph', label: 'Text', icon: 'T', digit: '0' },
    { type: 'heading_1', label: 'Heading 1', icon: 'H1', digit: '1' },
    { type: 'heading_2', label: 'Heading 2', icon: 'H2', digit: '2' },
    { type: 'heading_3', label: 'Heading 3', icon: 'H3', digit: '3' },
    { type: 'to_do', label: 'To-do list', icon: '☐', digit: '4' },
    { type: 'bulleted_list_item', label: 'Bulleted list', icon: '•', digit: '5' },
    { type: 'numbered_list_item', label: 'Numbered list', icon: '1.', digit: '6' },
    { type: 'toggle', label: 'Toggle list', icon: '▸', digit: '7' },
    { type: 'code', label: 'Code', icon: '</>', digit: '8' },
    { type: 'quote', label: 'Quote', icon: '❝' },
    { type: 'callout', label: 'Callout', icon: '💡' }
];
const TURNABLE_TYPES = new Set(TURN_INTO_TYPES.map(choice => choice.type));
const EXIT_ON_EMPTY_ENTER = new Set(['bulleted_list_item', 'numbered_list_item', 'to_do', 'toggle', 'quote']);
const TEXT_ON_BACKSPACE = new Set(['heading_1', 'heading_2', 'heading_3', 'bulleted_list_item', 'numbered_list_item', 'to_do', 'toggle', 'quote', 'callout']);

function caretTextOffset(content) {
    const range = getCaretRange(content);
    if (!range) return null;
    const preRange = range.cloneRange();
    preRange.selectNodeContents(content);
    preRange.setEnd(range.startContainer, range.startOffset);
    return preRange.toString().length;
}

// Changes a text block's type and keeps its words, formatting, indent and the caret's place.
function turnBlockInto(state, blockEl, type, caretOffset = null) {
    if (!blockEl?.isConnected || !TURNABLE_TYPES.has(blockEl.dataset.blockType) || !TURNABLE_TYPES.has(type)) return blockEl;
    if (blockEl.dataset.blockType === type) return blockEl;
    const content = blockEl.querySelector('.wiki-block-content');
    const offset = caretOffset ?? (content ? caretTextOffset(content) : null);
    const block = serializeBlock(blockEl);
    const props = {};
    if (type === 'to_do') props.checked = 'false';
    if (type === 'toggle') props.open = 'false';
    if (type === 'callout' && block.props?.icon) props.icon = block.props.icon;
    block.type = type;
    block.props = props;
    const newEl = createBlockElement(block, state);
    if (state.blockSelection?.blockEls.includes(blockEl)) clearBlockSelection(state);
    blockEl.replaceWith(newEl);
    refreshBlockPresentation(state.container);
    const newContent = newEl.querySelector('.wiki-block-content');
    if (newContent) placeCaretAtTextOffset(newContent, offset ?? newContent.textContent.length);
    else primaryFocusTarget(newEl)?.focus();
    notifyChanged(state);
    return newEl;
}

// Notion's keyboard shortcuts on a block being edited. Returns true when one was handled.
function handleNotionShortcut(state, blockEl, content, event) {
    const mod = event.ctrlKey || event.metaKey;
    if (!mod || !blockEl) return false;
    const key = event.key.toLowerCase();
    if (event.shiftKey && !event.altKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
        event.preventDefault();
        const offset = caretTextOffset(content);
        moveBlock(state, blockEl, event.key === 'ArrowUp' ? -1 : 1);
        placeCaretAtTextOffset(content, offset ?? 0);
        return true;
    }
    if (!event.shiftKey && !event.altKey && key === 'd') {
        event.preventDefault();
        duplicateBlock(state, blockEl);
        return true;
    }
    if (!event.shiftKey && !event.altKey && key === 'e') {
        event.preventDefault();
        toggleInlineTag('code');
        scheduleNotify(state);
        return true;
    }
    if (event.shiftKey && !event.altKey && key === 's') {
        event.preventDefault();
        toggleInlineTag('s');
        scheduleNotify(state);
        return true;
    }
    if (!event.shiftKey && !event.altKey && event.key === 'Enter') {
        // Ticks a to-do, or opens and closes a toggle.
        if (blockEl.dataset.blockType === 'to_do') {
            event.preventDefault();
            blockEl.querySelector('.wiki-todo-checkbox')?.click();
            return true;
        }
        if (blockEl.dataset.blockType === 'toggle') {
            event.preventDefault();
            blockEl.querySelector('.wiki-toggle-button')?.click();
            content.focus({ preventScroll: true });
            return true;
        }
        return false;
    }
    if (event.altKey && !event.shiftKey && /^Digit[0-8]$/.test(event.code || '')) {
        const choice = TURN_INTO_TYPES.find(item => item.digit === event.code.slice(5));
        if (!choice || !TURNABLE_TYPES.has(blockEl.dataset.blockType)) return false;
        event.preventDefault();
        turnBlockInto(state, blockEl, choice.type);
        return true;
    }
    return false;
}

function deleteBlockAction(state, blockEl) {
    const host = blockEl.parentElement || state.container;
    const branch = getBlockBranch(blockEl);
    const next = branch[branch.length - 1].nextElementSibling || blockEl.previousElementSibling;
    if (host.querySelectorAll(':scope > .wiki-block').length <= branch.length) {
        // Mirrors setBlocks' own invariant: the editor (and every column) always shows at least one block.
        const empty = createBlockElement(emptyBlock('paragraph'), state);
        blockEl.before(empty);
        branch.forEach(element => element.remove());
        focusBlock(empty);
    } else {
        branch.forEach(element => element.remove());
        if (next) focusBlock(next);
    }
    refreshBlockPresentation(state.container);
    notifyChanged(state);
}

// ---- Serialization ---------------------------------------------------------

function scheduleNotify(state) {
    if (state.locked) return;
    if (state.notifyTimer) clearTimeout(state.notifyTimer);
    state.notifyTimer = setTimeout(() => notifyChanged(state), 250);
}

// One undo entry per debounced edit burst (typing) or per structural op (add/delete/move/
// indent/duplicate - all of which call this directly, bypassing the 250ms debounce). Bounded
// so a long editing session can't grow the stack unboundedly.
const MAX_UNDO_ENTRIES = 100;

function normalizeHistoryKey(value) {
    const normalized = String(value || '').trim().toLowerCase();
    return normalized && /^[a-z0-9-]{1,80}$/.test(normalized) ? normalized : null;
}

function historyStorageKey(state) {
    return state.historyKey ? `${HISTORY_STORAGE_PREFIX}${state.historyKey}` : null;
}

function draftStorageKey(state) {
    return state.historyKey ? `${DRAFT_STORAGE_PREFIX}${state.historyKey}` : null;
}

function readPersistedDraft(state) {
    const key = draftStorageKey(state);
    if (!key) return null;
    try {
        const value = JSON.parse(localStorage.getItem(key) || 'null');
        if (!value || value.version !== 1 || typeof value.baseSnapshot !== 'string'
            || typeof value.snapshot !== 'string' || typeof value.savedAt !== 'number') {
            return null;
        }
        if (Date.now() - value.savedAt > MAX_DRAFT_AGE_MS) {
            localStorage.removeItem(key);
            return null;
        }
        return value;
    } catch {
        return null;
    }
}

function persistDraft(state, snapshot) {
    const key = draftStorageKey(state);
    // Suggest mode edits are a suggestion, not the page: kept as a draft they would be
    // "recovered" into the page on the next load and autosaved straight onto it.
    if (!key || state.baseSnapshot === undefined || state.suggesting) return;
    if (snapshot === state.baseSnapshot) {
        clearPersistedDraft(state);
        return;
    }
    const payload = JSON.stringify({
        version: 1,
        baseSnapshot: state.baseSnapshot,
        snapshot,
        savedAt: Date.now()
    });
    if (payload.length > MAX_PERSISTED_DRAFT_CHARS) return;
    try { localStorage.setItem(key, payload); }
    catch { /* private browsing or a full storage quota must not interrupt editing */ }
}

function clearPersistedDraft(state) {
    const key = draftStorageKey(state);
    if (!key) return;
    try { localStorage.removeItem(key); }
    catch { /* storage may be unavailable */ }
}

function readPersistedHistory(state) {
    const key = historyStorageKey(state);
    if (!key) return null;
    try {
        const value = JSON.parse(sessionStorage.getItem(key) || 'null');
        if (!value || value.version !== 1 || typeof value.lastSnapshot !== 'string'
            || !Array.isArray(value.undoStack) || !Array.isArray(value.redoStack)) {
            return null;
        }
        return {
            lastSnapshot: value.lastSnapshot,
            undoStack: value.undoStack.filter(item => typeof item === 'string').slice(-MAX_UNDO_ENTRIES),
            redoStack: value.redoStack.filter(item => typeof item === 'string').slice(-MAX_UNDO_ENTRIES)
        };
    } catch {
        return null;
    }
}

function persistHistory(state) {
    const key = historyStorageKey(state);
    if (!key || state.lastSnapshot === undefined) return;

    const undoStack = state.undoStack.slice(-MAX_UNDO_ENTRIES);
    const redoStack = state.redoStack.slice(-MAX_UNDO_ENTRIES);
    let payload = JSON.stringify({ version: 1, lastSnapshot: state.lastSnapshot, undoStack, redoStack });
    while (payload.length > MAX_PERSISTED_HISTORY_CHARS && (undoStack.length > 1 || redoStack.length > 0)) {
        if (undoStack.length > 1) undoStack.shift();
        else redoStack.shift();
        payload = JSON.stringify({ version: 1, lastSnapshot: state.lastSnapshot, undoStack, redoStack });
    }

    try { sessionStorage.setItem(key, payload); }
    catch { /* private browsing or a full storage quota must not interrupt editing */ }
}

function notifyChanged(state) {
    if (state.notifyTimer) { clearTimeout(state.notifyTimer); state.notifyTimer = null; }
    if (state.locked) return;
    const current = getBlocksJson(state.container);
    if (state.lastSnapshot !== undefined && state.lastSnapshot !== current) {
        state.undoStack.push(state.lastSnapshot);
        if (state.undoStack.length > MAX_UNDO_ENTRIES) state.undoStack.shift();
        state.redoStack = [];
    }
    state.lastSnapshot = current;
    persistHistory(state);
    persistDraft(state, current);
    try {
        const pending = state.dotNetRef.invokeMethodAsync('OnBlocksChanged', current);
        pending?.catch?.(() => { /* localStorage remains the durable offline outbox */ });
    }
    catch { /* the Blazor circuit may have disconnected */ }
}

function notifyChangedSilently(state) {
    if (state.notifyTimer) { clearTimeout(state.notifyTimer); state.notifyTimer = null; }
    if (state.locked) return;
    try {
        const pending = state.dotNetRef.invokeMethodAsync('OnBlocksChanged', getBlocksJson(state.container));
        pending?.catch?.(() => { /* localStorage remains the durable offline outbox */ });
    }
    catch { /* the Blazor circuit may have disconnected */ }
}

function undo(state) {
    if (state.undoStack.length === 0) return;
    const focusedBlockId = document.activeElement?.closest?.('.wiki-block')?.dataset.blockId;
    const current = getBlocksJson(state.container);
    const previous = state.undoStack.pop();
    state.redoStack.push(current);
    renderBlocks(state.container, state, previous);
    state.lastSnapshot = previous;
    persistHistory(state);
    persistDraft(state, previous);
    notifyChangedSilently(state);
    restoreFocusAfterHistory(state, focusedBlockId);
}

function redo(state) {
    if (state.redoStack.length === 0) return;
    const focusedBlockId = document.activeElement?.closest?.('.wiki-block')?.dataset.blockId;
    const current = getBlocksJson(state.container);
    const next = state.redoStack.pop();
    state.undoStack.push(current);
    renderBlocks(state.container, state, next);
    state.lastSnapshot = next;
    persistHistory(state);
    persistDraft(state, next);
    notifyChangedSilently(state);
    restoreFocusAfterHistory(state, focusedBlockId);
}

function restoreFocusAfterHistory(state, blockId) {
    const target = blockId
        ? state.container.querySelector(`:scope > .wiki-block[data-block-id="${cssEscape(blockId)}"]`)
        : null;
    focusBlock(target || state.container.querySelector(':scope > .wiki-block'));
}

function serializeBlock(blockEl) {
    const type = blockEl.dataset.blockType;
    let props = {};
    try { props = JSON.parse(blockEl.dataset.propsJson || '{}'); } catch { props = {}; }
    if (type === 'to_do') props.checked = blockEl.dataset.checked === 'true' ? 'true' : 'false';
    if (type === 'numbered_list_item') {
        const marker = blockEl.querySelector('.wiki-list-marker')?.textContent || '1.';
        props.number = marker.replace(/\D/g, '') || '1';
    }
    if (type === 'toggle') props.open = blockEl.dataset.open === 'true' ? 'true' : 'false';
    if (type === 'canvas') {
        let canvasText = [];
        try { canvasText = JSON.parse(blockEl.dataset.canvasRichText || '[]'); } catch { canvasText = []; }
        return { id: blockEl.dataset.blockId, type, indentLevel: Number(blockEl.dataset.indent || 0), richText: canvasText, props };
    }
    if (type === 'mindmap') {
        let topics = [];
        try { topics = JSON.parse(blockEl.dataset.mindmapRichText || '[]'); } catch { topics = []; }
        return { id: blockEl.dataset.blockId, type, indentLevel: Number(blockEl.dataset.indent || 0), richText: topics, props };
    }
    if (type === 'table') props.tableJson = JSON.stringify(serializeTableRichText(blockEl));
    if (type === 'columns') {
        const columns = [...blockEl.querySelectorAll(':scope > .wiki-block-body .wiki-column-blocks')];
        const columnBlocks = columns.map(column =>
            [...column.querySelectorAll(':scope > .wiki-block')].map(serializeBlock));
        props.columnBlocksJson = JSON.stringify(columnBlocks);
        props.columnRichTextJson = JSON.stringify(
            columnBlocks.map(blocks => blocks.flatMap((child, index) =>
                index === 0 ? child.richText : [{ text: '\n' }, ...child.richText])));
    }
    if (type === 'tab') {
        props.tabsJson = JSON.stringify(
            [...blockEl.querySelectorAll(':scope > .wiki-block-body .wiki-tab-editor-panel')]
                .map((panel, index) => ({
                    title: panel.querySelector('.wiki-tab-title')?.value.trim() || `Tab ${index + 1}`,
                    richText: richTextFromNode(panel.querySelector('.wiki-tab-content'))
                })));
    }
    if (MEDIA_TYPES.has(type)) {
        props.url = blockEl.dataset.url || '';
        if (blockEl.dataset.fileName) props.fileName = blockEl.dataset.fileName;
        if (blockEl.dataset.notionBlockId) props.notionBlockId = blockEl.dataset.notionBlockId;
        if (blockEl.dataset.mediaKind) props.mediaKind = blockEl.dataset.mediaKind;
    }
    if (type === 'page_link') {
        props.pageId = blockEl.dataset.pageId || '';
        props.pageTitle = blockEl.dataset.pageTitle || 'Untitled';
        props.pageIcon = blockEl.dataset.pageIcon || '📄';
    }
    if (type === 'linked_database' || type === 'inline_database') {
        props.databaseId = blockEl.dataset.databaseId || '';
        props.databaseTitle = blockEl.dataset.databaseTitle || '';
        props.databaseIcon = blockEl.dataset.databaseIcon || '';
        props.databaseViewId = blockEl.dataset.databaseViewId || '';
        props.databaseViewName = blockEl.dataset.databaseViewName || '';
    }

    const contentEl = blockEl.querySelector('.wiki-block-content');
    const richText = type === 'page_link'
        ? [{ text: props.pageTitle, link: `wikilink:${props.pageId}` }]
        : type === 'table'
        ? [{ text: serializeTable(blockEl) }]
        : type === 'columns'
            ? [{
                text: [...blockEl.querySelectorAll(':scope > .wiki-block-body .wiki-column-blocks')]
                    .map(column => [...column.querySelectorAll(':scope > .wiki-block')]
                        .map(child => serializeBlock(child).richText.map(span => span.text || '').join('').trim())
                        .filter(Boolean)
                        .join('\n'))
                    .join(' ||| ')
            }]
        : type === 'tab'
            ? [{
                text: [...blockEl.querySelectorAll(':scope > .wiki-block-body .wiki-tab-editor-panel')]
                    .map((panel, index) => {
                        const title = panel.querySelector('.wiki-tab-title')?.value.trim() || `Tab ${index + 1}`;
                        return `${title}: ${panel.querySelector('.wiki-tab-content')?.textContent.trim() || ''}`;
                    })
                    .join(' ||| ')
            }]
        : contentEl ? richTextFromNode(contentEl) : [];
    // Browsers keep leading/repeated spaces in an editable area as non-breaking spaces; in code,
    // diagram and equation source those are meant as plain spaces (indentation, Mermaid syntax).
    if (type === 'code' || type === 'diagram' || type === 'equation') {
        richText.forEach(span => { if (span.text) span.text = span.text.replace(/\u00a0/g, ' '); });
    }
    return {
        id: blockEl.dataset.blockId,
        type,
        indentLevel: Number(blockEl.dataset.indent || '0'),
        richText,
        props
    };
}

function richTextFromNode(root) {
    const spans = [];
    walkRichText(root, {}, spans);
    return mergeAdjacentSpans(spans);
}

function walkRichText(node, marks, spans) {
    for (const child of node.childNodes) {
        if (child.nodeType === Node.TEXT_NODE) {
            if (child.textContent.length > 0) spans.push({ text: child.textContent, ...marks });
            continue;
        }
        if (child.nodeType !== Node.ELEMENT_NODE) continue;
        if (child.tagName === 'BR') { spans.push({ text: '\n', ...marks }); continue; }

        // F-198: an inline equation is one span holding its LaTeX; its KaTeX drawing isn't text.
        if (child.classList.contains('wiki-inline-equation')) {
            const latex = child.dataset.latex || '';
            if (latex) spans.push({ text: latex, ...marks, equation: true });
            continue;
        }
        const nextMarks = { ...marks };
        const tag = child.tagName.toLowerCase();
        if (tag === 'b' || tag === 'strong') nextMarks.bold = true;
        else if (tag === 'i' || tag === 'em') nextMarks.italic = true;
        else if (tag === 's' || tag === 'strike' || tag === 'del') nextMarks.strikethrough = true;
        else if (tag === 'u') nextMarks.underline = true;
        else if (tag === 'code') nextMarks.code = true;
        else if (tag === 'a') nextMarks.link = child.getAttribute('href') || '';
        if (tag === 'span') {
            const textColor = normalizeRichTextColor(child.dataset.wikiTextColor);
            const backgroundColor = normalizeRichTextColor(child.dataset.wikiBackgroundColor);
            if (textColor) nextMarks.textColor = textColor;
            if (backgroundColor) nextMarks.backgroundColor = backgroundColor;
        }
        walkRichText(child, nextMarks, spans);
    }
}

function marksEqual(a, b) {
    // Two equations side by side stay two equations.
    if (a.equation || b.equation) return false;
    return !!a.bold === !!b.bold && !!a.italic === !!b.italic
        && !!a.strikethrough === !!b.strikethrough && !!a.underline === !!b.underline
        && !!a.code === !!b.code
        && (a.link || '') === (b.link || '')
        && (a.textColor || '') === (b.textColor || '')
        && (a.backgroundColor || '') === (b.backgroundColor || '');
}

function mergeAdjacentSpans(spans) {
    const merged = [];
    for (const span of spans) {
        const last = merged[merged.length - 1];
        if (last && marksEqual(last, span)) last.text += span.text;
        else merged.push({ ...span });
    }
    return merged;
}

function htmlFromRichText(spans) {
    return spans.map(span => {
        if (span.equation) return inlineEquationHtml(span.text);
        let html = escapeHtml(span.text).replace(/\n/g, '<br>');
        if (span.code) html = `<code>${html}</code>`;
        if (span.bold) html = `<b>${html}</b>`;
        if (span.italic) html = `<i>${html}</i>`;
        if (span.strikethrough) html = `<s>${html}</s>`;
        if (span.underline) html = `<u>${html}</u>`;
        const textColor = normalizeRichTextColor(span.textColor);
        const backgroundColor = normalizeRichTextColor(span.backgroundColor);
        if (textColor) html = `<span class="wiki-rich-text-color-${textColor}" data-wiki-text-color="${textColor}">${html}</span>`;
        if (backgroundColor) html = `<span class="wiki-rich-text-bg-${backgroundColor}" data-wiki-background-color="${backgroundColor}">${html}</span>`;
        if (span.link) {
            const safeLink = safeRichTextHref(span.link);
            if (safeLink) {
                const mentionClass = /^(user|date|row)mention:/i.test(safeLink) ? ' class="wiki-mention"' : '';
                html = `<a${mentionClass} href="${escapeHtml(safeLink)}">${html}</a>`;
            }
        }
        return html;
    }).join('');
}

function safeRichTextHref(value) {
    const link = String(value || '').trim();
    if (!link) return null;
    if (/^(wikilink|usermention|datemention|rowmention):/i.test(link)) return link;

    try {
        const parsed = new URL(link, window.location.origin);
        return ['http:', 'https:', 'mailto:', 'tel:'].includes(parsed.protocol)
            ? link
            : null;
    } catch {
        return null;
    }
}

function safeMediaHref(value) {
    const link = safeRichTextHref(value);
    if (!link) return null;
    try {
        const parsed = new URL(link, window.location.origin);
        return ['http:', 'https:'].includes(parsed.protocol) ? link : null;
    } catch {
        return null;
    }
}

function normalizeRichTextColor(value) {
    const normalized = String(value || '').trim().toLowerCase();
    return RICH_TEXT_COLORS.includes(normalized) ? normalized : null;
}

function escapeHtml(text) {
    const div = document.createElement('div');
    div.textContent = text ?? '';
    return div.innerHTML;
}

// ---- Inline formatting -----------------------------------------------------

function showInlineToolbar(state) {
    closeInlineToolbar(state);
    const selection = window.getSelection();
    if (!selection || selection.rangeCount === 0 || selection.isCollapsed) return;

    const range = selection.getRangeAt(0);
    const anchor = range.commonAncestorContainer.nodeType === Node.ELEMENT_NODE
        ? range.commonAncestorContainer
        : range.commonAncestorContainer.parentElement;
    const content = anchor?.closest?.('.wiki-block-content');
    if (!content || !state.container.contains(content)) return;

    const toolbar = document.createElement('div');
    toolbar.className = 'wiki-inline-toolbar';
    toolbar.setAttribute('role', 'toolbar');
    toolbar.setAttribute('aria-label', 'Text formatting');

    appendWritingAssistantButton(toolbar, state, range);
    appendFormatDocumentControl(toolbar, state, { mode: 'inline', range, content });

    const divider = document.createElement('span');
    divider.className = 'wiki-toolbar-divider';
    divider.setAttribute('aria-hidden', 'true');
    toolbar.appendChild(divider);

    const actions = [
        { label: 'B', title: 'Bold', tag: 'b', className: 'is-bold' },
        { label: 'I', title: 'Italic', tag: 'i', className: 'is-italic' },
        { label: 'S', title: 'Strikethrough', tag: 's', className: 'is-strike' },
        { label: 'U', title: 'Underline', tag: 'u', className: 'is-underline' },
        { label: '<>', title: 'Inline code', tag: 'code', className: 'is-code' }
    ];

    for (const action of actions) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = action.className;
        button.textContent = action.label;
        button.title = action.title;
        button.setAttribute('aria-label', action.title);
        button.addEventListener('mousedown', event => event.preventDefault());
        button.addEventListener('click', () => {
            toggleInlineTag(action.tag);
            scheduleNotify(state);
        });
        toolbar.appendChild(button);
    }

    const linkButton = document.createElement('button');
    linkButton.type = 'button';
    linkButton.innerHTML = '&#128279;';
    linkButton.title = 'Link';
    linkButton.setAttribute('aria-label', 'Link');
    linkButton.addEventListener('mousedown', event => event.preventDefault());
    linkButton.addEventListener('click', () => {
        window.gwsPrompt.askKeepingSelection('Link URL').then(url => {
            const safeUrl = safeRichTextHref(url);
            if (safeUrl) {
                toggleInlineTag('a', { href: safeUrl });
                scheduleNotify(state);
            }
        });
    });
    toolbar.appendChild(linkButton);

    const commentButton = document.createElement('button');
    commentButton.type = 'button';
    commentButton.textContent = '💬';
    commentButton.title = 'Comment on selection';
    commentButton.setAttribute('aria-label', 'Comment on selection');
    commentButton.addEventListener('mousedown', event => event.preventDefault());
    commentButton.addEventListener('click', () => {
        const selectedText = range.toString().trim();
        const blockEl = content.closest('.wiki-block');
        if (!selectedText || !blockEl) return;
        const prefix = range.cloneRange();
        prefix.selectNodeContents(content);
        prefix.setEnd(range.startContainer, range.startOffset);
        const startOffset = prefix.toString().length;
        try {
            state.dotNetRef.invokeMethodAsync(
                'OpenSelectionDiscussion',
                blockEl.dataset.blockId,
                selectedText.slice(0, 500),
                startOffset,
                startOffset + range.toString().length);
        } catch { /* the Blazor circuit may have disconnected */ }
        closeInlineToolbar(state);
    });
    toolbar.appendChild(commentButton);
    appendColorMenuButton(toolbar, state, range);

    document.body.appendChild(toolbar);
    const rect = range.getBoundingClientRect();
    const toolbarRect = toolbar.getBoundingClientRect();
    toolbar.style.left = `${window.scrollX + Math.max(8, Math.min(rect.left + (rect.width - toolbarRect.width) / 2, window.innerWidth - toolbarRect.width - 8))}px`;
    toolbar.style.top = `${window.scrollY + Math.max(8, rect.top - toolbarRect.height - 8)}px`;
    state.inlineToolbar = toolbar;
}

// Inline writing assistance. The action catalog is owned by the server
// (SentinelWritingActions) and fetched once per editor instance, so the menu can never drift
// from the actions the server will actually accept.
async function loadWritingActions(state) {
    if (state.writingActions) return state.writingActions;
    try {
        const actions = await state.dotNetRef.invokeMethodAsync('GetWritingActions');
        state.writingActions = Array.isArray(actions) ? actions : [];
    } catch {
        // A disconnected circuit is not a permanent failure - leave the cache unset so the
        // next open retries rather than showing an empty menu for the rest of the session.
        return [];
    }
    return state.writingActions;
}

function setWritingMenuStatus(menu, message, isError = false) {
    let status = menu.querySelector('.wiki-ai-menu-status');
    if (!status) {
        status = document.createElement('div');
        status.className = 'wiki-ai-menu-status';
        menu.appendChild(status);
    }
    status.textContent = message;
    status.classList.toggle('is-error', isError);
    // Announced rather than merely shown, since the menu keeps focus while the model works.
    status.setAttribute('role', 'status');
    positionWritingMenu(menu);
}

function positionWritingMenu(menu) {
    const toolbar = menu.parentElement;
    if (!toolbar?.isConnected) return;
    const rect = toolbar.getBoundingClientRect();
    const below = Math.max(0, window.innerHeight - rect.bottom - 14);
    const above = Math.max(0, rect.top - 14);
    const openAbove = menu.scrollHeight > below && above > below;
    menu.style.maxHeight = `${openAbove ? above : below}px`;
    menu.style.top = openAbove ? 'auto' : 'calc(100% + .35rem)';
    menu.style.bottom = openAbove ? 'calc(100% + .35rem)' : 'auto';
    menu.style.left = `${Math.min(0, window.innerWidth - rect.left - menu.offsetWidth - 8)}px`;
}

// The model returns plain text and is inserted as a text node, never as markup. That is the
// whole XSS story for this feature: nothing it produces is ever parsed as HTML.
function applyWritingResult(state, action, range, text) {
    const target = range.cloneRange();
    if (action.key === 'continue') {
        // Continue appends rather than replaces - deleting what the user asked to continue
        // from would be the opposite of the request.
        target.collapse(false);
        target.insertNode(document.createTextNode(' ' + text));
    } else {
        target.deleteContents();
        target.insertNode(document.createTextNode(text));
    }

    const anchor = target.commonAncestorContainer.nodeType === Node.ELEMENT_NODE
        ? target.commonAncestorContainer
        : target.commonAncestorContainer.parentElement;
    // Merge the inserted node with its neighbours, otherwise the block serializes with the
    // rewrite split across adjacent text nodes and later offset maths (discussion anchors)
    // lands in the wrong place.
    anchor?.closest?.('.wiki-block-content')?.normalize();
    scheduleNotify(state);
}

function appendWritingAssistantButton(toolbar, state, range) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'wiki-ai-menu-toggle';
    button.textContent = 'AI';
    button.title = 'Writing assistant';
    button.setAttribute('aria-label', button.title);
    button.setAttribute('aria-haspopup', 'menu');
    button.addEventListener('mousedown', event => event.preventDefault());
    button.addEventListener('click', async event => {
        event.stopPropagation();
        if (toolbar.querySelector('.wiki-ai-menu')) {
            toolbar.querySelectorAll('.wiki-ai-menu').forEach(menu => menu.remove());
            return;
        }
        toolbar.querySelectorAll('.wiki-color-menu').forEach(menu => menu.remove());

        const menu = document.createElement('div');
        menu.className = 'wiki-ai-menu';
        menu.setAttribute('role', 'menu');
        menu.setAttribute('aria-label', button.title);
        toolbar.appendChild(menu);
        setWritingMenuStatus(menu, 'Loading actions…');

        const actions = await loadWritingActions(state);
        if (!toolbar.isConnected) return;
        menu.textContent = '';
        if (actions.length === 0) {
            setWritingMenuStatus(menu, 'The writing assistant is unavailable.', true);
            return;
        }

        for (const action of actions) {
            const option = document.createElement('button');
            option.type = 'button';
            option.setAttribute('role', 'menuitem');
            option.setAttribute('aria-label', action.label);
            const icon = document.createElement('span');
            icon.className = 'wiki-ai-menu-icon';
            icon.textContent = action.icon || '·';
            const label = document.createElement('span');
            label.textContent = action.label;
            option.append(icon, label);
            option.addEventListener('mousedown', mouseEvent => mouseEvent.preventDefault());
            option.addEventListener('click', async optionEvent => {
                optionEvent.stopPropagation();
                await runWritingAction(state, toolbar, menu, action, range);
            });
            menu.appendChild(option);
        }
        positionWritingMenu(menu);
    });
    toolbar.appendChild(button);
}

async function runWritingAction(state, toolbar, menu, action, range) {
    const selectedText = range.toString();
    if (!selectedText.trim()) {
        setWritingMenuStatus(menu, 'Select some text first.', true);
        return;
    }

    // Disable every option while one is running, so a second click cannot start a competing
    // rewrite against a range the first one is about to replace.
    menu.querySelectorAll('button').forEach(item => { item.disabled = true; });
    setWritingMenuStatus(menu, `${action.label}…`);

    let result;
    try {
        result = await state.dotNetRef.invokeMethodAsync('RunWritingAction', action.key, selectedText);
    } catch {
        if (toolbar.isConnected) {
            menu.querySelectorAll('button').forEach(item => { item.disabled = false; });
            setWritingMenuStatus(menu, 'The editor lost its connection.', true);
        }
        return;
    }

    if (!toolbar.isConnected) return;
    if (!result || !result.succeeded) {
        menu.querySelectorAll('button').forEach(item => { item.disabled = false; });
        setWritingMenuStatus(menu, (result && result.error) || 'That did not work.', true);
        return;
    }

    applyWritingResult(state, action, range, result.text);
    closeInlineToolbar(state);
}

// One "A" dropdown with two labeled sections (Color / Background) - matching Notion's own
// single-button color menu - rather than two separate buttons each opening their own menu.
function appendColorMenuButton(toolbar, state, selectionRange) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'wiki-color-menu-toggle';
    button.textContent = 'A';
    button.title = 'Color';
    button.setAttribute('aria-label', button.title);
    button.setAttribute('aria-haspopup', 'menu');
    button.addEventListener('mousedown', event => event.preventDefault());
    button.addEventListener('click', event => {
        event.stopPropagation();
        toolbar.querySelectorAll('.wiki-color-menu').forEach(menu => menu.remove());
        const menu = document.createElement('div');
        menu.className = 'wiki-color-menu';
        menu.setAttribute('role', 'menu');
        menu.setAttribute('aria-label', button.title);

        const choices = [{ value: null, label: 'Default' }, ...RICH_TEXT_COLORS.map(value => ({
            value,
            label: `${value[0].toUpperCase()}${value.slice(1)}`
        }))];
        for (const kind of ['text', 'background']) {
            const heading = document.createElement('div');
            heading.className = 'wiki-color-menu-heading';
            heading.textContent = kind === 'text' ? 'Color' : 'Background';
            menu.appendChild(heading);
            for (const choice of choices) {
                const option = document.createElement('button');
                option.type = 'button';
                option.setAttribute('role', 'menuitem');
                option.setAttribute('aria-label', `${heading.textContent} ${choice.label.toLowerCase()}`);
                const swatch = document.createElement('span');
                swatch.className = `wiki-color-swatch${choice.value ? ` wiki-rich-text-${kind === 'text' ? 'color' : 'bg'}-${choice.value}` : ''}`;
                swatch.textContent = choice.value ? 'A' : '×';
                const label = document.createElement('span');
                label.textContent = choice.label;
                option.append(swatch, label);
                option.addEventListener('mousedown', mouseEvent => mouseEvent.preventDefault());
                option.addEventListener('click', optionEvent => {
                    optionEvent.stopPropagation();
                    applyInlineColor(selectionRange, kind, choice.value);
                    scheduleNotify(state);
                    closeInlineToolbar(state);
                });
                menu.appendChild(option);
            }
        }
        button.appendChild(menu);
    });
    toolbar.appendChild(button);
}

function closeInlineToolbar(state) {
    if (state.inlineToolbar) { state.inlineToolbar.remove(); state.inlineToolbar = null; }
}

function closeBlockSelectionToolbar(state) {
    if (state.blockSelectionToolbar) { state.blockSelectionToolbar.remove(); state.blockSelectionToolbar = null; }
}

function clearFormatNotice(state) {
    if (state.formatNoticeTimer) { clearTimeout(state.formatNoticeTimer); state.formatNoticeTimer = null; }
    if (state.formatNotice) { state.formatNotice.remove(); state.formatNotice = null; }
}

function showFormatNotice(state, summary) {
    clearFormatNotice(state);
    if (!summary) return;
    const notice = document.createElement('div');
    notice.className = 'wiki-format-notice';
    notice.setAttribute('role', 'status');
    notice.setAttribute('aria-live', 'polite');

    const text = document.createElement('span');
    text.textContent = summary;

    const undoButton = document.createElement('button');
    undoButton.type = 'button';
    undoButton.textContent = 'Undo';
    undoButton.addEventListener('mousedown', event => event.preventDefault());
    undoButton.addEventListener('click', event => {
        event.stopPropagation();
        clearFormatNotice(state);
        undo(state);
    });

    notice.append(text, undoButton);
    document.body.appendChild(notice);
    state.formatNotice = notice;
    state.formatNoticeTimer = setTimeout(() => clearFormatNotice(state), 6000);
}

const DEFAULT_DOCUMENT_FORMATS = [
    { key: 'auto', label: 'Auto (nearest format)', description: 'Detect the closest Sentinel document format automatically' },
    { key: 'meeting-notes', label: 'Meeting notes', description: 'Metadata strip, Agenda, Notes, Decisions, and Action items' },
    { key: 'todo-list', label: 'To-do list', description: 'Grouped sections with interactive checkboxes' },
    { key: 'project-tracker', label: 'Project tracker', description: 'Goal, Milestones as checkboxes, Risks, and tables' },
    { key: 'roadmap', label: 'Roadmap', description: 'Now, Next, Later, or phased timeline sections' },
    { key: 'technical-guide', label: 'Technical guide', description: 'Prerequisites, numbered steps, code blocks, and callouts' },
    { key: 'article', label: 'Article / Brief', description: 'Headline, lead summary, clean sections, quotes, and takeaways' },
    { key: 'structured-notes', label: 'Structured notes', description: 'Headings, nested lists, callouts, quotes, code, and tables' }
];

async function loadDocumentFormats(state) {
    if (state.documentFormats) return state.documentFormats;
    try {
        const formats = await state.dotNetRef.invokeMethodAsync('GetDocumentFormats');
        if (Array.isArray(formats) && formats.length > 0) {
            state.documentFormats = formats;
            return formats;
        }
    } catch { /* fall back to built-in catalog when the host does not expose GetDocumentFormats */ }
    return DEFAULT_DOCUMENT_FORMATS;
}

function appendFormatDocumentControl(toolbar, state, target) {
    const formatButton = document.createElement('button');
    formatButton.type = 'button';
    formatButton.className = 'wiki-format-btn';
    formatButton.textContent = 'Format';
    formatButton.title = 'Format selection to Sentinel standards (auto-detect nearest document format)';
    formatButton.setAttribute('aria-label', 'Format to Sentinel standards');
    formatButton.addEventListener('mousedown', event => event.preventDefault());
    formatButton.addEventListener('click', async event => {
        event.stopPropagation();
        await runDocumentFormat(state, target, 'auto', toolbar);
    });

    const caretButton = document.createElement('button');
    caretButton.type = 'button';
    caretButton.className = 'wiki-format-caret';
    caretButton.textContent = '▾';
    caretButton.title = 'Choose Sentinel document format';
    caretButton.setAttribute('aria-label', 'Choose Sentinel document format');
    caretButton.setAttribute('aria-haspopup', 'menu');
    caretButton.addEventListener('mousedown', event => event.preventDefault());
    caretButton.addEventListener('click', async event => {
        event.stopPropagation();
        if (toolbar.querySelector('.wiki-format-menu')) {
            toolbar.querySelectorAll('.wiki-format-menu').forEach(menu => menu.remove());
            return;
        }
        toolbar.querySelectorAll('.wiki-ai-menu, .wiki-color-menu').forEach(menu => menu.remove());

        const menu = document.createElement('div');
        menu.className = 'wiki-ai-menu wiki-format-menu';
        menu.setAttribute('role', 'menu');
        menu.setAttribute('aria-label', 'Sentinel document formats');
        setWritingMenuStatus(menu, 'Loading formats…');
        toolbar.appendChild(menu);

        const formats = await loadDocumentFormats(state);
        if (!toolbar.isConnected) return;
        menu.innerHTML = '';

        for (const format of formats) {
            const option = document.createElement('button');
            option.type = 'button';
            option.setAttribute('role', 'menuitem');
            const label = document.createElement('span');
            label.textContent = format.label;
            if (format.description) {
                const desc = document.createElement('span');
                desc.className = 'wiki-format-menu-desc';
                desc.textContent = format.description;
                label.appendChild(desc);
            }
            option.appendChild(label);
            option.addEventListener('mousedown', mouseEvent => mouseEvent.preventDefault());
            option.addEventListener('click', async optionEvent => {
                optionEvent.stopPropagation();
                await runDocumentFormat(state, target, format.key, toolbar);
            });
            menu.appendChild(option);
        }
        keepMenuInView(menu);
    });

    toolbar.append(formatButton, caretButton);
}

function showBlockSelectionToolbar(state) {
    closeBlockSelectionToolbar(state);
    if (state.locked || !state.blockSelection || state.blockSelection.blockEls.length === 0) return;

    const blockEls = state.blockSelection.blockEls;
    const allBlocks = [...state.container.querySelectorAll(':scope > .wiki-block')];
    const isAll = allBlocks.length > 0 && blockEls.length === allBlocks.length;

    const toolbar = document.createElement('div');
    toolbar.className = 'wiki-inline-toolbar wiki-block-selection-toolbar';
    toolbar.setAttribute('role', 'toolbar');
    toolbar.setAttribute('aria-label', 'Selected blocks actions');

    const count = document.createElement('span');
    count.className = 'wiki-block-selection-count';
    count.textContent = isAll
        ? `All ${blockEls.length} block${blockEls.length === 1 ? '' : 's'}`
        : `${blockEls.length} blocks`;
    toolbar.appendChild(count);

    const divider = document.createElement('span');
    divider.className = 'wiki-toolbar-divider';
    divider.setAttribute('aria-hidden', 'true');
    toolbar.appendChild(divider);

    appendFormatDocumentControl(toolbar, state, { mode: 'blocks' });

    const actionsDivider = document.createElement('span');
    actionsDivider.className = 'wiki-toolbar-divider';
    actionsDivider.setAttribute('aria-hidden', 'true');
    toolbar.appendChild(actionsDivider);

    const deleteButton = document.createElement('button');
    deleteButton.type = 'button';
    deleteButton.textContent = 'Delete';
    deleteButton.title = 'Delete selected blocks';
    deleteButton.setAttribute('aria-label', 'Delete selected blocks');
    deleteButton.addEventListener('mousedown', event => event.preventDefault());
    deleteButton.addEventListener('click', event => {
        event.stopPropagation();
        deleteBlockSelection(state);
    });
    toolbar.appendChild(deleteButton);

    document.body.appendChild(toolbar);
    const rect = blockEls[0].getBoundingClientRect();
    const toolbarRect = toolbar.getBoundingClientRect();
    toolbar.style.left = `${window.scrollX + Math.max(8, Math.min(rect.left + (rect.width - toolbarRect.width) / 2, window.innerWidth - toolbarRect.width - 8))}px`;
    toolbar.style.top = `${window.scrollY + Math.max(8, rect.top - toolbarRect.height - 8)}px`;
    state.blockSelectionToolbar = toolbar;
}

function extractNodeMarkdownWithNewlines(root) {
    if (!root) return '';
    let out = '';
    const walk = node => {
        if (node.nodeType === Node.TEXT_NODE) {
            out += node.nodeValue || '';
            return;
        }
        if (node.nodeType !== Node.ELEMENT_NODE) return;
        const tag = node.tagName.toLowerCase();
        if (tag === 'br') {
            out += '\n';
            return;
        }
        const isBlockBreak = tag === 'div' || tag === 'p' || tag === 'li';
        if (isBlockBreak && out.length > 0 && !out.endsWith('\n')) {
            out += '\n';
        }
        if (tag === 'a') {
            const href = node.getAttribute('href') || '';
            const label = (node.textContent || '').trim();
            if (label && /^https?:\/\//i.test(href)) {
                out += `[${label}](${href})`;
            } else {
                out += label;
            }
            return;
        }
        if (tag === 'code') {
            out += `\`${node.textContent || ''}\``;
            return;
        }
        if (tag === 'b' || tag === 'strong') {
            const raw = extractNodeMarkdownWithNewlines(node);
            const inner = raw.trim();
            if (inner) out += `${raw.match(/^\s*/)[0]}**${inner}**${raw.match(/\s*$/)[0]}`;
            else out += raw;
            return;
        }
        if (tag === 'i' || tag === 'em') {
            const raw = extractNodeMarkdownWithNewlines(node);
            const inner = raw.trim();
            if (inner) out += `${raw.match(/^\s*/)[0]}*${inner}*${raw.match(/\s*$/)[0]}`;
            else out += raw;
            return;
        }
        for (const child of node.childNodes) walk(child);
        if (isBlockBreak && !out.endsWith('\n')) {
            out += '\n';
        }
    };
    for (const child of root.childNodes) walk(child);
    return out.replace(/\n{3,}/g, '\n\n').trim();
}

function serializeBlockForFormatting(blockEl) {
    const type = blockEl.dataset.blockType || 'paragraph';
    const indent = '  '.repeat(blockIndent(blockEl));
    if (type === 'divider') return '---';
    const content = blockEl.querySelector('.wiki-block-content');
    const text = extractNodeMarkdownWithNewlines(content);
    if (!text) return '';
    switch (type) {
        case 'heading_1': return `# ${text}`;
        case 'heading_2': return `## ${text}`;
        case 'heading_3': return `### ${text}`;
        case 'bulleted_list_item': return `${indent}- ${text}`;
        case 'numbered_list_item': return `${indent}1. ${text}`;
        case 'to_do': {
            const checked = blockEl.querySelector('.wiki-todo-checkbox')?.checked === true;
            return `${indent}- [${checked ? 'x' : ' '}] ${text}`;
        }
        case 'quote': return text.split('\n').map(line => `> ${line}`).join('\n');
        case 'code': {
            const lang = blockEl.querySelector('.wiki-code-language')?.value || '';
            return `\`\`\`${lang}\n${content?.textContent || ''}\n\`\`\``;
        }
        default:
            return text;
    }
}

function extractTextForDocumentFormat(state, target) {
    if (target.mode === 'blocks') {
        const blockEls = state.blockSelection?.blockEls || [];
        return blockEls
            .map(serializeBlockForFormatting)
            .filter(part => part.length > 0)
            .join('\n\n');
    }

    const { content, range } = target;
    if (!content) return '';
    if (isEntireBlockContentSelected(content)) {
        return extractNodeMarkdownWithNewlines(content);
    }
    if (!range) return '';
    const temp = document.createElement('div');
    temp.appendChild(range.cloneContents());
    return extractNodeMarkdownWithNewlines(temp);
}

async function runDocumentFormat(state, target, formatKey, toolbar) {
    if (state.locked) return;
    const rawText = extractTextForDocumentFormat(state, target);
    if (!rawText || !rawText.trim()) return;

    const buttons = toolbar ? [...toolbar.querySelectorAll('button')] : [];
    buttons.forEach(btn => { btn.disabled = true; });

    let response = null;
    try {
        response = await state.dotNetRef.invokeMethodAsync('FormatTextToSentinelBlocks', rawText, formatKey);
    } catch {
        response = null;
    }

    let parsedBlocks = null;
    try {
        parsedBlocks = response?.blocksJson ? JSON.parse(response.blocksJson) : null;
    } catch {
        parsedBlocks = null;
    }

    if (!Array.isArray(parsedBlocks) || parsedBlocks.length === 0) {
        buttons.forEach(btn => { btn.disabled = false; });
        return;
    }

    const created = parsedBlocks.map(block => createBlockElement(block, state));

    if (target.mode === 'blocks') {
        const blockEls = state.blockSelection?.blockEls || [];
        if (blockEls.length === 0 || !blockEls[0].isConnected) return;
        blockEls[0].before(...created);
        blockEls.forEach(el => el.remove());
        state.blockSelection = null;
        closeBlockSelectionToolbar(state);
    } else {
        const blockEl = target.content?.closest?.('.wiki-block');
        if (!blockEl || !blockEl.isConnected) return;
        const replaceWholeBlock = isEntireBlockContentSelected(target.content);
        if (replaceWholeBlock) {
            blockEl.replaceWith(...created);
        } else if (target.range && created.length === 1 && created[0].dataset.blockType === 'paragraph') {
            const replacementHtml = created[0].querySelector('.wiki-block-content')?.innerHTML || '';
            const selection = window.getSelection();
            selection?.removeAllRanges();
            selection?.addRange(target.range);
            target.range.deleteContents();
            const temp = document.createElement('div');
            temp.innerHTML = replacementHtml;
            const fragment = document.createDocumentFragment();
            while (temp.firstChild) fragment.appendChild(temp.firstChild);
            target.range.insertNode(fragment);
        } else if (target.range) {
            target.range.deleteContents();
            if (target.content.textContent.trim().length === 0) {
                blockEl.replaceWith(...created);
            } else {
                blockEl.after(...created);
            }
        }
        closeInlineToolbar(state);
    }

    refreshBlockPresentation(state.container);
    focusBlock(created[0]);
    notifyChanged(state);
    showFormatNotice(state, response.summary || `Formatted as ${response.formatLabel || 'Sentinel standard'}`);
}

function toggleInlineTag(tagName, attributes) {
    const selection = window.getSelection();
    if (!selection || selection.rangeCount === 0 || selection.isCollapsed) return;
    const range = selection.getRangeAt(0);

    const existing = findAncestorTag(range.commonAncestorContainer, tagName);
    if (existing) {
        const parent = existing.parentNode;
        while (existing.firstChild) parent.insertBefore(existing.firstChild, existing);
        parent.removeChild(existing);
        return;
    }

    const wrapper = document.createElement(tagName);
    if (attributes) for (const [key, value] of Object.entries(attributes)) wrapper.setAttribute(key, value);
    try {
        range.surroundContents(wrapper);
    } catch {
        const fragment = range.extractContents();
        wrapper.appendChild(fragment);
        range.insertNode(wrapper);
    }
    selection.removeAllRanges();
    const newRange = document.createRange();
    newRange.selectNodeContents(wrapper);
    selection.addRange(newRange);
}

function applyInlineColor(savedRange, kind, color) {
    if (!savedRange || savedRange.collapsed) return;
    const range = savedRange.cloneRange();
    const selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);

    const attribute = kind === 'text' ? 'data-wiki-text-color' : 'data-wiki-background-color';
    const classPrefix = kind === 'text' ? 'wiki-rich-text-color-' : 'wiki-rich-text-bg-';
    const fragment = range.extractContents();
    for (const element of fragment.querySelectorAll(`[${attribute}]`)) {
        const previous = element.getAttribute(attribute);
        element.removeAttribute(attribute);
        if (previous) element.classList.remove(`${classPrefix}${previous}`);
    }

    let insertedNode = fragment;
    if (color) {
        const wrapper = document.createElement('span');
        wrapper.setAttribute(attribute, color);
        wrapper.className = `${classPrefix}${color}`;
        wrapper.appendChild(fragment);
        insertedNode = wrapper;
    }
    range.insertNode(insertedNode);

    const nextRange = document.createRange();
    if (insertedNode.nodeType === Node.DOCUMENT_FRAGMENT_NODE) {
        nextRange.setStart(range.startContainer, range.startOffset);
        nextRange.collapse(true);
    } else {
        nextRange.selectNodeContents(insertedNode);
    }
    selection.removeAllRanges();
    selection.addRange(nextRange);
}

function findAncestorTag(node, tagName) {
    let current = node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement;
    while (current && !current.classList?.contains('wiki-block-content')) {
        if (current.tagName && current.tagName.toLowerCase() === tagName) return current;
        current = current.parentElement;
    }
    return null;
}

// ---- Caret helpers ----------------------------------------------------------

function getCaretRange(content) {
    const selection = window.getSelection();
    if (!selection || selection.rangeCount === 0) return null;
    const range = selection.getRangeAt(0);
    return content.contains(range.startContainer) ? range : null;
}

function hasSelection() {
    const selection = window.getSelection();
    return selection && !selection.isCollapsed;
}

function isCaretAtStart(content) {
    const range = getCaretRange(content);
    if (!range) return false;
    const preRange = range.cloneRange();
    preRange.selectNodeContents(content);
    preRange.setEnd(range.startContainer, range.startOffset);
    return preRange.toString().length === 0;
}

function isCaretAtEnd(content) {
    const range = getCaretRange(content);
    if (!range) return false;
    const postRange = range.cloneRange();
    postRange.selectNodeContents(content);
    postRange.setStart(range.endContainer, range.endOffset);
    return postRange.toString().length === 0;
}

function textBefore(content, range) {
    const preRange = range.cloneRange();
    preRange.selectNodeContents(content);
    preRange.setEnd(range.endContainer, range.endOffset);
    return preRange.toString();
}

function resolveTextOffset(root, offset) {
    let remaining = offset;
    let node = null;
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) {
        node = walker.currentNode;
        if (remaining <= node.textContent.length) return { node, offset: remaining };
        remaining -= node.textContent.length;
    }
    return node ? { node, offset: node.textContent.length } : { node: root, offset: 0 };
}

function placeCaretAtTextOffset(content, offset) {
    const position = resolveTextOffset(content, offset);
    const range = document.createRange();
    range.setStart(position.node, position.offset);
    range.collapse(true);
    const selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
    content.focus();
}

// A to-do block has both a checkbox <input> and a .wiki-block-content div; querySelector on a
// combined selector list returns whichever matches first in DOM order, which is the checkbox
// (it's appended before the content div in createBlockBody). That silently sent typed text
// nowhere - and, worse, left focus on a checkbox inside the page's <EditForm>, where pressing
// Enter triggers the browser's native implicit form submission instead of splitting the block.
// A table block has neither: its cells are plain <td>/<th> elements, not .wiki-block-content -
// so inserting a table via the slash menu previously left focus on nothing at all
// (document.activeElement fell back to <body>), and a user's very next "/" keystroke had no
// contenteditable to land in and silently did nothing - this was mistaken for "chaining another
// slash-menu insert after a table is unreliable" but is really "focus never moved into the table
// in the first place". Falling back to the first cell fixes both the divider/columns/etc. case
// (already handled by the input fallback) and this one.
function primaryFocusTarget(blockEl) {
    return blockEl.querySelector('.wiki-block-content')
        || blockEl.querySelector('input')
        || blockEl.querySelector('td, th');
}

function focusBlock(blockEl) {
    const target = primaryFocusTarget(blockEl);
    if (target) target.focus();
}

function focusBlockAtEnd(blockEl) {
    const target = blockEl.querySelector('.wiki-block-content');
    if (target) placeCaretAtTextOffset(target, target.textContent.length);
    else focusBlock(blockEl);
}

function focusBlockAtStart(blockEl) {
    const target = blockEl.querySelector('.wiki-block-content');
    if (target) placeCaretAtTextOffset(target, 0);
    else focusBlock(blockEl);
}
