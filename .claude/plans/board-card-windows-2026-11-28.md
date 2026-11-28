# Board speed and card windows (28-11-26, Grant)

Grant, after the 782-card Sentinel Redesign import: the Kanban area loads slower; opening a card
takes a few clicks; a drag sometimes needed doing twice. Wants the side peek replaced with a wide
window he can move around, several open at once (a card's sub-items in their own windows).

## Findings
- Production logs (read-only SSH, gwssuite-20261128_00[5-8].clef):
  - 20:19-20:48 UTC the import held the database; a board action of Grant's failed "database is locked".
  - 21:36 UTC: opening a card in the Mac app, `import("./js/wiki-block-editor.js")` failed ("Load
    failed", a one-off network blip) and the unhandled JSException ended the whole circuit, so the
    board ignored clicks and drops until it reconnected.
- `WikiDatabaseService.GetDatabaseAsync`: Properties + Rows + Views in ONE query (the app default is
  SingleQuery) = every row once per property x view, page body included. 782-card board: 1.4 s;
  split: 0.1 s. Board load 1.45 s -> 0.28 s. It also slowed the import as the board grew.
- The board prerendered all 782 cards (1.2 MB HTML), then the circuit loaded it again; cards drawn
  but not yet interactive in between.
- Esc didn't close the side peek while focus stayed on the board, and its backdrop then blocked drags.

## Progress
- [x] AsSplitQuery on GetDatabaseAsync and the related-database loader; regression test
      GetDatabase_ShouldLoadRowsInTheirOwnQuery_NotJoinedToPropertiesOrViews (negative control run).
- [x] Board: no prerender (InteractiveServerRenderMode(prerender: false)).
- [x] SentinelDatabaseRowPage: editor script import retried once, then a notice, never a dead circuit.
- [x] Card windows (Board only; Sentinel's own database views keep their side/center peek):
  - SentinelDatabaseRowPage `Windowed` (host = the window, no backdrop, aria-modal false,
    data-gws-window / -handle / -close, layer classes, constant style so a dragged place survives).
  - app.js drag also moves [data-gws-window]; --gws-window-draggable: 0 stops it (phones).
    gwsFocus.within focuses a new window unless focus is already inside.
  - Board: _openIds / _windowOrder / _windowOffsets (cap 6), sub-items open on top, ?card= follows
    the newest, closing one leaves the rest; SetCardStatusAsync per window; FrontRow for presence,
    assistant and title focus. Board's script import guarded too.
  - Phones: full screen by @media (max-width: 767.98px) - the window sits on the screen, so the
    screen's width decides, not gws-main's content box (which put a 1024 tablet in phone mode).
  - KanbanCardFields ids suffixed with the row id. "Me" button no longer wraps.
  - kanban-board.js: board keeps its keys unless focus is in a window; Esc closes that window
    (unless the editor used it), else the front one.
  - BoardCardWindowBrowserTests (drag, no drag on phones, Esc order, editor's own Esc).
  - Checked in the real app (local, 782-card board): one click opens; sub-item opens a 2nd window
    +2rem; drag moves; clicking the back window brings it forward and keeps the dragged place;
    Esc, Esc closes both; 390: 390x844 full screen; 768/1024: draggable windows.
- [x] Design guards: window CSS uses shadow tokens, no component custom property; the phone rule
      lives in app.css (a screen-level rule, :root-qualified to outrank the scoped one).
- [x] Guide (SENTINEL_USER_GUIDE, Open a card > Card windows); verify-release PASS (suite 504 s).

## Follow-ups (28-11-26, Grant: "fix what you think is needed")
- [x] Unblocking from Sentinel: IWikiDatabaseRowsChangedHandler, called by WikiDatabaseService after
      SaveRowAsync and MoveRowAsync (every path: board, table cell, bulk, Sentinel board view, rules -
      automation-engine writes included). KanbanBoardService implements it (one query when the
      database has no "Waiting on"); the per-path calls in MoveCardAsync/SetCardsValueAsync went.
      Test WaitingOn_ShouldUnblock_WhenTheDependencyIsFinishedInSentinelOrByARule.
- [x] 200% text leftovers (9 pages): rows that couldn't wrap (CMS knowledge, News Intelligence, Threat
      Intel, Civic Watch search, Podcasts, Growth range + segment select, Sentinel header), Community's
      empty state padding, alert text may shrink; badges: the :where() rule lost to Bootstrap's
      .badge nowrap (text ran out of its box) - now :is(.gws-content, .gws-site-main) .badge.
      Re-audit of those pages at 360/390/768: 0 overflow, 0 overlaps.
- [x] Live public pages (grantwatson.dev, after 958adedc deployed): /, /about, /cv, /contact,
      /portfolio, /blog - Chromium 360/390/768/1440 (26 views) and WebKit 390/768/1440 (19): no overflow,
      overlap, cut-off, covered control or failed load.
- [x] The deploy's fallback build (pre-build failed on an MCR blip) logged its release as "unknown":
      docker-compose.yml now passes SOURCE_COMMIT=${GWS_IMAGE_TAG:-} as a build arg.
- Skipped: Overwatch satellite colour grade (taste call; needs Grant against the Mac).
