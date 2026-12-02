# Overwatch: web/PWA matches the Mac look, every layer visually verified on both (26-11-26)

Grant's decisions (26-11-26):
- The Mac app's Overwatch look (Apple map, holo overlays, SF Symbol discs) is the REFERENCE.
- The web/PWA copies from the Mac: markers (coloured discs with an icon, Mac sizes 24/30 px, Mac tone
  colours from NativeShapes.ToneHex, green count discs for crowds), Satellite imagery (closest free
  imagery + labels, like Apple's hybrid flyover), night dimming (plain black 18% dusk / 38% night,
  OverwatchMapLook.DuskDim/NightDim), callouts (Menlo Bold box beside the disc; extra web-only pin
  labels dropped).
- Web keeps its extras (selection brackets, heading rotation, drop lines, thermal tint).
- Don't change the underlying mechanisms: styling only.
- Verify EVERY layer toggle on both apps visually. Mac: a debug-only self-test in a separate Debug
  build, signed in to PRODUCTION (Grant chose production). The installed app is left alone.

## Design
- Web markers: `macMarker(operation, item)` in tactical-globe.js is a port of NativeShapes.Marker
  (same operation names, same rules). SF Symbol names map to Bootstrap Icons 1.11.3 (already loaded
  from the CDN in App.razor) in one table, SF_TO_BI. Disc drawn like MapDelegate.Disc: tone fill,
  1.5 px #05080a rim, icon dark (white on red). Tests: every symbol NativeShapes can return has a
  SF_TO_BI entry; the JS tone table equals ToneHex.
- Mac check: a DEBUG-only Overwatch self-test (env var GWS_OVERWATCH_SELFTEST=1) that opens
  /admin/osint, clicks each [data-tg-toggle] in turn, waits for drawing, renders the window
  (Apple map + page) to PNG, activates the first marker to open its panel and saves that too.
  Output: ~/Downloads/gws-overwatch-selftest/<run>/ (the app is sandboxed; Downloads is allowed).
- Web check: Playwright (Chromium + WebKit) against a local app on a DB copy, same toggle list,
  1440 / 820 / 390.

## Tools
- Tour script (shared): tests/GwsBusinessSuite.Tests/TestData/overwatch-visual-tour.js (window.__owTour(host)).
- Mac: Debug build, launch with GWS_OVERWATCH_SELFTEST=1 -> ~/Downloads/gws-overwatch-selftest/<time>/
  (OverwatchSelfTest.cs + bridge selfTest* ops, all #if DEBUG; tour embedded in Debug only).
- Web: tactical-globe.js visiblePins (read-only) + a scratch Playwright runner against a local app on a
  DB copy (not committed).

## Progress
- [x] 1 Web markers = Mac discs (all layers), count discs for clusters (macMarker/macDisc/macPin in
      tactical-globe.js; old kit glyphs removed except thermal glows and tool dots/wedges)
- [x] 2 Web night dimming = Mac black shade (.tg-viewport::after, hidden under html.gws-native-overwatch)
- [x] 3 Web callouts = Mac style (macCallout); extra pin labels dropped (aircraft, ships, AQI, outages,
      satellites, coverage, convergence, photo, street view, time machine). Kept: map note titles (user
      data) and route stop letters.
- [x] 4 Web Satellite look: imagery + Esri places/roads labels (= Apple hybrid), matched in 5f15a8fd. The
      colour grade was never tuned separately against the Mac screenshots (low priority, still open).
- [x] 5-8 Tests, verify-release, guide, both visual tours, findings fixed and reported: 5f15a8fd and
      f2288e97 (Grant committed; see "Findings from the tours" below).

## Handoff (27-11-26, before VS Code restart for Screen Recording)
- Done and tested: units 1-3 (web Mac-look markers, night shade, callouts), tests updated; targeted
  Overwatch tests pass (NightOps parity test compares every layer sample against NativeShapes.Marker).
  User guide updated. verify-release NOT yet run.
- Mac Debug build has the self-test (bin/Debug/.../GWS Business Suite.app). In-app capture can't see
  MapKit (Metal): map area comes out grey. Grant is granting Screen Recording to VS Code so the
  capture can be done with `screencapture -l <windowid>` from outside (window id via a small Swift
  CGWindowList tool, scratchpad/wid). Next: make selfTestShot write a request file and wait for the
  external capture, or drive shots from a watcher loop.
- Web tour (Chromium 1440, local app :5299 on a DB copy, scratch runner): every switch turned on
  except live-flow/contours/slope (nested, not found) and coverage/favorites/areas/route (not plain
  toggles); host.select mostly failed to open windows -> fix the runner's pin click (sidebar/panel
  covering pins, or visiblePins coordinates vs device pixels) before judging.
- Still to do: fix the above, full Mac tour with real captures, review all pictures both apps,
  WebKit + 820/390 widths, satellite colour grade, verify-release, report.

## Phase 2 (27-11-26, Grant): the whole app responsive, every page, every version
"Verify that the entire application is completely responsive in every single way on every single item
and every single version of the app." Continues .claude/plans/responsive-full-audit-2026-11-21.md
(stalled after its plan; ResponsiveAuditTests.cs now lists every route plus a guard test).
- [x] Audits run (Chromium + WebKit, 12 devices, 200% text), triaged, fixed at the root, re-run until
      clean, Mac native chrome checked, release gate, reported: see "Phase 2 progress" below
      (shipped in 6e629542).

## Findings from the tours (27-11-26) and what was done
- Real Mac captures work (screencapture -l from scratchpad/wid/watch.sh; app writes shot-request.txt).
- Mac look in orbit = Apple's real-imagery globe (atmosphere, stars, green coasts/borders, white names,
  real day/night). Web Standard/Night Ops now: Esri imagery at every height (fades out as the green
  street map fades in), no land fill/grid, atmosphere + stars, place names and faint roads over imagery.
  Not matched: the Mac's night side with city lights (needs Cesium lighting; banned for WebKit) - ask Grant.
- Mac fly-to was 4x too high and 180 deg off at world scale (span = height/55,000 via SetRegion): now
  MKMapCamera at the requested height. Explains Mac aircraft "none" (out of the 5x5 deg window).
- Mac crash (SIGSEGV in MKQuadTrie insert from addAnnotations) after turning 3D on mid-tour: pin updates
  now wait 2 s after a map configuration change; RegroupIfZoomed skips meanwhile. Not reproducible on
  demand (3D-only run didn't crash), so this is hardening of the known MapKit fragility.
- Hazards: GDACS hanging to the 25 s timeout and failures not remembered -> every refresh waited 25 s and
  drew nothing. Failed sources now cached empty for 5 min (HazardSourceFailureTests).
- Late answers drew switched-off layers (quake pins after Hazards off): all 16 layer pushes re-check their
  switch after the await (OverwatchLateLayerAnswerTests).
- Web groups conflict reports like the Mac; a group stacked on one spot opens its first item.
- Tour fixes: tabs (coverage/route/favorites/areas are inspector tabs), nested switches; visiblePins
  uses drill pick (aircraft under thermal glow) and a source filter.
- Not clickable by design on both: power outages, air quality, ships. Live flow needs TomTom (prod has it).
- Mac crash, deeper (27-11-26): both full tours crashed with EXC_BAD_ACCESS at 0x20 in MKQuadTrie insert
  (same as 19-11-26). Reproduced with the tour's 'stress' step (GWS_OVERWATCH_SELFTEST_ONLY=stress:
  24 long flies while switching incidents/conflict/news/hazards/fires/aircraft off and on): 1 crash in 2
  runs before the fix. Theory: many pins on one exact spot (news at country centres, conflict at one
  town) break MapKit's quad trie. Fix: the bridge spreads exact duplicates on a ~11 m x sqrt(n)
  spiral (NativeShapes.Spread, NativeShapesSpreadTests). 3D now aims at the fly-to target mid-flight.
- Crash outcome (27-11-26): NOT fixed. Tried and REMOVED (didn't stop it, added delays): spreading
  stacked pins, holding pin changes while the map moves, taking pins off across 3D switches. 4 of 4 full
  tours crashed (EXC_BAD_ACCESS 0x20, MKQuadTrie insert from addAnnotations), 3 at the same point: the
  steps after 3D/contours/slope toggled the 3D configuration 3x (coverage/healthy). Callers: WebKit
  script message (layer update) and once MapKit's region callback. Next idea: never switch
  PreferredConfiguration (keep MapType HybridFlyover and only change camera pitch for 3D), then rerun
  the full tour; or rebuild MKMapView after a configuration change.
- Kept on the Mac: fly-to at the requested height/centre, 3D aims at the flight's destination, 3D hides
  Apple POIs. Web: tablet toolbar title hidden <=900 (no overlap); phone sheets --ow-glass-sheet.
- Progress: units 1-4 done; 5 (tests/gate/guide) in progress; 6 done (Chromium 1440, WebKit 1440/820/390);
  7 done with the crash open; 8: report + commit message next, then Phase 2 (responsive).
- Phase 2 addition (27-11-26, Grant): NO overlap in any format, especially on his phone. Extend
  ResponsiveAuditTests with an overlap check (visible elements whose boxes intersect when they shouldn't:
  text/text, control/control, fixed bars or panels over content), every page, every device, Chromium +
  WebKit. Keep a phone screenshot of every page as visual proof, and before/after pairs for each fix.
- Crash ROOT CAUSE found (27-11-26 late): kept pins were moved in place (NativeAnnotation.Coordinate set
  from .NET); MapKit's quad trie never saw the move, the pin couldn't be removed later (probe log just
  before each crash: "kept 10 onMap 11"), and the next AddAnnotations crashed. Group discs re-centre on
  every regroup, hence the crash after country-scale -> city zooms. Fix: a pin is kept only at the same
  spot; a moved pin is replaced. Fast repro (ONLY=layer-health,coverage,healthy) went from crashing every
  time to 4/4 clean, counts always equal. Removed again: tilt-only 3D stays (no configuration switching),
  motion hold and keep-alive (didn't help).
- Also done this round: web lens narrows at orbit (globe size like the Mac), globe lighting night side in
  Chrome/Edge/Firefox (no city lights: the Black Marble nightAlpha layer didn't render; removed), the look
  is applied at start-up (first visit had no imagery in the default look).

## Phase 2 progress (28-11-26)
- Overwatch round 2 committed by Grant (f2288e97).
- [x] Overlap check added to ResponsiveAuditTests (OverlapScript: text line boxes on text, text on a
      control's content box, control on control; skips nesting, own labels, overflow-clipped parts,
      aria-hidden decoration, bottom bars over scrollable pages). Unit test
      Overlap_ShouldFindTextAndControlsDrawnOverEachOther_AndNothingElse. Counts in score, report, enforce.
- [x] Chromium phones (360/390/430) run 1: 0 sideways overflow, 0 covered; overlaps on Growth only;
      contact sheets reviewed by eye (scratchpad sheets-390). Found and fixed:
  - Growth trend axis: one dd-MM label per 10 px bar overlapped (90 days: every bar "Nov") ->
    GrowthTrendAxis (every day <=14, every 5th <=35, first of month beyond), GrowthTrendAxisTests.
  - Public site phone menu drawn over the hero (fixed-height .site-nav, wrapped links hung below
    it with no background) -> height auto on phones. Detector now compares an open panel with the
    page under it unless the panel is solid there.
  - /Error: ASP.NET scaffold in the login layout's flex row ran off both sides; also showed the
    "swap to Development" text to visitors -> one card, plain message, reference id.
  - Stacked phone tables: long titles were narrow right-aligned strips (Logs, Camera sources) ->
    first cell and long cells (.gws-cell-long, responsive-tables.js) full width, label above.
  - Sentinel "+" tooltip ran off the left edge -> clamped inside the window. New audit measure:
    text cut off at the window edge (page-wide overflow-x:hidden no longer excuses it).
  - Small targets: World News "Find similar", report titles; login eyebrow/divider text 11px -> 12px.
  - /about, /cv, /contact 404 locally: CMS pages missing from the DB copy (data) -> audited live.
- [x] Runs 2-4 (Chromium and WebKit, all 12 sizes; 200% text at 360/390/768), audits now run 6 pages
      in parallel (GWS_AUDIT_PARALLEL) with every step bounded. Fixed:
  - 41 CSS files: repeat(auto-fill/fit, minmax(X, 1fr)) -> minmax(min(100%, X), 1fr); guard test
    DesignSystemGuardTests.AutoFillGrids_ShouldCapTheirMinimumColumnAtTheContainer.
  - Status strip: 44 px on touch (2.875rem), hidden on a short touch screen; Sentinel columns subtract it.
  - Phones: long words break (overflow-wrap anywhere in the content), button groups and badges wrap,
    buttons wrap their text; Pages list rows, World News About form, Site switcher wrap.
  - Notification bell froze WebKit at every desktop size: push.js asked pushManager.getSubscription()
    with permission still "default" -> only asked once permission is granted.
  - WebKit ignores min-height on a plain select -> appearance menulist-button + height on touch.
  - Overwatch: tabs fit four across, map controls fit short landscape screens, empty-view hint clear
    of the readout and stage chip (wide: bottom of the free map; narrow: under the chip).
  - Small targets: World News find titles, claim sources, Logs titles.
  - Audit itself: sticky-vs-sticky bars (Sentinel sidebar vs status strip), waits for a state's panel
    (10 s) instead of 0.9 s, reports a box or the window scrolled sideways under the rail.
- [x] Run 4 result: 0 sideways overflow and 0 cut-off text on all 1,216 Chromium and 1,216 WebKit page
      views; 200% text at 360 px: overflowing pages 31 -> 14 (fixed the rest after run 4).
- [x] Run 5 (final): Chromium and WebKit, 12 sizes, 1,204/1,211 page views: 0 sideways overflow,
      0 cut-off text, 0 overlaps in Chromium (3 in WebKit, all against Overwatch's boot screen while it
      loads). After run 5: the sidebar no longer animates shut on every load (it covered a tablet's
      page for ~300 ms: theme-init.js/app.js gws-sidebar-settling), Threat Intel rows wrap.
      Load-only flakes under 3 parallel runs: osint boot timeout, Sentinel page tree, WebKit "/".
- [x] Mac native chrome at 480x420 (minimum), 800x600 and 1512x945: toolbar overflows into », no
      overlap (Debug-only GWS_WINDOW_FRAME="w,h" sizes the window: DebugWindowFrame.cs).
- [x] Found on the Mac screenshots: Home showed "¤0 pipeline"/"¤0.00 commission" in production.
      All 19 C0/C2/P0 formats in Web -> GwsMoney (new UsdCents); guard test
      GwsMoneyTests.WebPages_ShouldFormatMoneyAndPercentWithGwsMoney.
- [x] verify-release.sh: PARTIAL (normal locally), every check PASS (suite 444 s).
- [x] Live public pages (grantwatson.dev) re-audited after 958adedc: clean (board-card-windows plan).

## Queued next (28-11-26, Grant): import the Notion V2 backlog into the "Sentinel Redesign" board
- Source: 3 PDFs (Notion_V2_Kanban_Import_Part_1-3): E-001..E-015, F-001..F-674, D-01..D-12, plus the
  reference sections (Design System Inventory, Visual Atlas, Visual Library, Design Kit Shortlist,
  Coverage Tracker). Grant (28-11-26): add ALL of them, due date empty, don't check overlap.
- Per card: title "ID — name", priority, assignee Grant, estimate, To do column, page content
  (user story, acceptance criteria, definition of done, evidence/visual refs, depends-on), sub-items.
  Due date empty (Grant). Still skip IDs already on the board so a rerun doesn't duplicate.
- Route: WikiDatabaseService.ImportCsvAsync only fills properties; page bodies and sub-items need more.
  Sign-in: run it inside the Debug Mac app, which is signed in to production (Grant 28-11-26).
- [x] Built Boards > Import cards (KanbanCardImport + IKanbanBoardService.ImportCardsAsync +
      KanbanImportPanel, tests KanbanCardImportTests): JSON cards with column, priority (P0-P3),
      assignees ("me"), estimate, due, epic, Markdown page, sub-items; skips titles already there;
      one transaction per card, retries "database is locked"; runs in its own DI scope.
- [x] Import file generated from the PDFs: scratchpad backlog-tools/sentinel-redesign-import.json
      (782 cards = 15 E + 674 F + 12 D + 12 DS + 41 V + 7 K + 21 Coverage; Visual Library's 7 rows
      folded into their V cards; 3,701 sub-items). Copy kept at ~/Desktop/sentinel-redesign-import.json.
      Local end to end: 782 cards in 3.6 min; a stopped import resumed (93 added, 689 skipped).
- [x] Production (28-11-26, after 6e629542 deployed): imported through the Debug Mac app's own
      Import cards panel (a one-off Debug hook, removed after): 782 cards, 3,701 sub-items, ~23 min.
      Slows as the board grows (~4 cards/s at first, ~0.3/s near the end): each row save scans the
      board for its sort order and ID. Worth batching if imports this size become common.
- Progress (02-12-26): Grant asked for all board items to be worked through before he pushes.
  The live board has 785 cards, 782 open; E-001 was already In Progress. Sentinel ownership
  checks now ignore username capitalization, with access-service and developer API read tests
  covering ownership and denial of another user. E-001 remains In Progress: this establishes
  personal-content isolation, not the separate-workspace isolation the card asks to verify.
  The card's definition also requires shipping, which remains for Grant after the work is done.
  Grant confirmed that workspace membership must not grant access to pages automatically;
  members see only content explicitly shared with them. Existing content should move into
  personal workspaces; opening a shared page requires membership in its workspace.
  Migration keeps mixed-owner trees together in the root owner's workspace without changing
  page ownership, and gives existing share recipients membership so their access continues.
  Grant chose owner-managed membership: owners add members before sharing, and only owners
  can remove members. For existing department shares, migrate current members only; future
  department members must be added by the workspace owner.
  Focused access/API tests passed (27); verify-release.sh was PARTIAL with every run check
  passing. Workspace creation, migration, membership enforcement and the rest of the board
  are not implemented or completed yet.
  E-001 implementation must also account for the existing Boards admin bypass in
  KanbanBoardService.Access.cs and admin-only board operations: a membership check confined
  to SentinelAccessService would not isolate board reads or mutations. Preserve automation
  actors deliberately, and test the actual callers rather than only the access resolver.
  Grant chose to retain existing administrator board access; do not remove that bypass.
 - E-002 investigation: the existing portal cookie has an eight-hour non-sliding lifetime,
  and logout clears the admin and MFA-pending cookies. 44 existing focused identity,
  navigation and authorization tests passed, but they do not prove the complete login,
  logout, expiry and access-check flows. No acceptance criterion is claimed complete.
  An attempt to move E-002 to In Progress in the Mac app was not reflected on the board;
  it remains in To do as last observed. Investigate and verify the move before claiming it.
  An isolated local Development server using a fresh database verified anonymous admin
  denial, password login, authenticated admin access, and logout followed by denial.
  A separate fresh database in Production mode verified that password-only login cannot
  access admin, MFA enrollment grants access, and logout denies subsequent access.
  The admin cookie's actual HTTP expiry is now exercised through authentication middleware
  with a controlled clock: activity at seven hours does not renew it, and access is denied
  after eight hours. A WebApplicationFactory attempt was removed: paths read before its
  configuration overrides caused it to use the test output directory's database and keys
  rather than the intended temporary paths. Future endpoint tests must isolate configuration
  before application startup, including hosted services, and verify isolation before running.
  Production endpoint checks remain manual; the live board move has not been verified.
- [x] Waiting-on unblock (Grant 28-11-26): a card reaching Done any way (Status picker, bulk move,
      Undo, not only a drag) frees cards waiting on it, whatever their Blocked reason. Tests
      WaitingOn_ShouldUnblockEveryDependent_..., WaitingOn_ShouldStayBlocked_WhileAnotherDependencyIsOpen.
- [x] Native Clients' Apple MAUI job failed at "dotnet workload install maui" since 27-11: the xcode-27
      image gained a .NET 11 preview SDK, and with no global.json "dotnet" ran it, mixing its
      Emscripten manifest (sdk-manifests/11.0.100) with the 10.0.402 workload set. Each client job now
      writes a global.json pinning the .NET 10 SDK setup-dotnet installed (10.0.404, the same pair as
      the last green run on 24-11). actionlint clean; proven only on the next push (no push access).
- 30-11-26: wired Claude's screen-space clustering into the Mac map for cameras, incidents,
  World News and conflict pins. It recomputes on camera settle, preserves callouts and clears
  cached pins when a layer is removed. Native click-through remains to be verified.
