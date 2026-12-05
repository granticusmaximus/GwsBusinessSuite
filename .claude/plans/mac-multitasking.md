# Mac multitasking

## Plan

1. Extend the existing Sentinel scene mechanism to open Sentinel, Kanban, Overwatch,
   and World News in independently navigable windows, with native menu commands and
   safe scene restoration.
2. Package the same Mac application as four independently launchable, sandboxed
   applications. Keep their bundle identities and web sessions separate, use the
   existing Mac approval or normal sign-in, and prevent duplicate background relays
   and URL registrations.
3. Cover navigation, restoration, and packaging with focused tests; update the Mac
   user guide. Verify the app builds and run the complete release gate. Test native
   multi-window and sign-in behavior where the local environment permits.

## Progress

- [x] Confirmed current `origin/main` and inspected the existing Sentinel window,
  Mac sign-in, native Overwatch bridge, and installer.
- [x] Implement windows and menu commands.
- [x] Implement standalone application packaging and lifecycle isolation.
- [x] Update the user guide and exercise routing and Mac-approval browser tests.
- [x] Package, re-sign, verify and update isolated copies of the currently installed
  app; check that a conflicting app is not replaced.
- [x] Simplify the Mac toolbar while keeping its other features in menus, and align
  shared navigation, Sentinel and intelligence surfaces with the Atlas palette.
- [x] Exercise the palette in both themes and with a custom accent, and check the
  compact toolbar's menu alternatives.
- [x] Run the release gate on the final changes: PARTIAL, with all local checks passing;
  deployed-site and signed-in responsive checks were not run.
- [ ] Verify native window interaction, Overwatch and sign-in on a Mac with the
  newly built applications; the isolated packaging check used the existing build.

## Data sync follow-up (02-12-26)

- [x] Status strip follows the browser's online/offline events; the Mac app re-syncs the
  moment it returns to the foreground (`App.OnResume`).
- [x] Incremental offline sync: the app sends the page versions it holds
  (`POST /admin/api/native/offline-pages`), the server renders and sends only changed or
  newly kept pages (`SentinelOfflinePageCopy.Unchanged`), and the full list still carries removals.
- [-] General offline write queue for Kanban: not built. Kanban edits happen in the web view
  over the Blazor circuit, so there is no native write path to queue, and the web app is
  deliberately online-only (`SentinelOffline`). Quick Notes (the only native write) already queue.
- [-] Shared sign-in token for the standalone apps: not built. They are sandboxed with
  separate containers, and sharing a secret needs `keychain-access-groups`, which stops the app
  launching (AGENTS.md). "Approve on my Mac" stays the way to sign in.
- [-] Notifier backplane: only needed if the web app ever runs on more than one instance.

## Standalone app icons (02-12-26)

- [x] Grant picked Sentinel A, Kanban A, Overwatch A, World News B. Cropped to a standard
  macOS icon canvas and built into `scripts/workspace-icons/<key>.icns`.
- [x] `install-gws-workspaces.sh` gives each bundle its own icon (`CFBundleIconFile`, with the
  catalog's `CFBundleIconName` removed); both installers re-install when an icon changes.
- [ ] Look at the real Dock and Finder icons after `open gws` (Finder may need `killall Dock`
  to drop its icon cache).

## Standalone app isolation and launcher

### Progress

- [x] Inspect the existing standalone bundles, navigation, scene restoration and menus.
- [x] Keep each standalone app in its own workspace, including client-side navigation and restored scenes.
- [x] Provide a main-app dropdown that launches the installed independent apps.
- [x] Update the Mac guide and test the routing and isolated installer.
- [x] Include the public World News live and corrections pages; verify the browser download using
  an actual local HTTP response rather than a Playwright-fulfilled download.
- [x] Run the release gate: PARTIAL, all local checks passed, including the Mac Release build and
  full automated suite; deployed-site checks were not run.
- [ ] Verify native interaction, launcher and Finder/Dock icons with the updated installed apps
  after the matching server and app builds are installed.
  - On 04-12-26, launched all five installed bundles. The four standalone window titles matched
    their apps; their installed `.icns` files match the four distinct source icons, and each
    standalone bundle registers its own launch URL scheme. Before sign-in, all four showed the
    shared GWS landing/login page, including suite-wide Sentinel/CRM/Automation promotional
    content, but no suite navigation controls. After Grant approved the Mac sign-in challenge,
    Sentinel loaded its own workspace with no suite navigation or links to the other apps. The
    main app restored its existing signed-in dashboard. The other three standalone apps remain
    unsigned. The native Open Apps submenu is present in `AppDelegate`, but its UI launch behavior
    and actual Dock/Finder rendering remain unchecked.

## Privacy and live sync audit (03-12-26)

Gaps found across the standalone apps (all share one server, so sync and privacy live there):

- [x] Boards ignored Sentinel's private-per-person rule: every Admin saw and changed every board,
  and a username that didn't exactly match a non-admin (wrong case, blank) got full access.
  `KanbanBoardService.Access.cs` now sends every person through owner + Sentinel grants
  (batched `GetAccessibleTargetsAsync`), fails closed for blank and unknown names, and keeps the
  Admin role only for what reaches past a board. On an existing board those actions also need
  FullAccess (delete, restore, publish, email) or Edit (links, tickets).
- [x] Developer API `/api/v1/boards` listed and wrote to every board: now the key owner's only.
- [x] My Day, Support's "Add to board" and the board-notification sweep (bell + digest email)
  used the unfiltered list or told every Admin: now per person.
- [x] Live sync: `WikiDatabaseChangeInterceptor` also publishes `SentinelTreeChanged` (page or
  database added, renamed, moved, trashed, deleted, shared). Sentinel's tree reloads on it, through
  its access filter. Database-level changes and shares also reach `WikiDatabaseChangeNotifier`, so
  an open board follows a rename, trash or revoked share, and the Boards list updates live.
- [-] Overwatch areas and alerts were already scoped per user; World News is public data.
- [ ] Watch it on two signed-in apps at once (main + standalone Kanban/Sentinel).

## Detached Sentinel layout and CI follow-up

- [x] Replaced the independent height estimates on the detached Sentinel route with a
  full-height workspace, independently scrolling panes and a narrow single-column layout.
- [x] Replaced the generic page load wait in the standalone Blazor test with a check that
  the navigated document installed its guard.
- [x] Checked the detached Sentinel route at phone, tablet-landscape and laptop widths on
  a disposable published GWS build. No overflow, covered controls, or undersized targets
  were detected in those profiles.
- [x] Verified `verify-release.sh --with-app`: both Release builds and all 5,414 tests
  passed. Overall PARTIAL because deployed targets were absent
  (`release-20261205T030817Z.md`). The browser regressions passed in Chromium and the
  pane geometry also passed in a WebKit fixture.
- [ ] Retest with the installed Sentinel app after the hosted update.
