# Sentinel Redesign: design decisions (03-12-26)

These are the decisions for the Design (D-01..D-12, DS), Visual references (V-001..V-041), Design kits
(K-01..K-07) and Research coverage cards on the Sentinel Redesign board. Progress is tracked in
`sentinel-redesign-backlog-2026-12-03.md`.

## Ground rules

- The neumorphic surface system (`--neu-*` tokens, `--gws-type-*` type scale, Bootstrap Icons) is the
  visual language. References give us layout and interaction patterns only. We copy no product's look.
- Admin breakpoints use `@container gws-main`. Auto-fill grids cap their minimum column at
  `min(100%, …)`. `DesignSystemGuardTests` guards both rules.
- Contrast target: WCAG 2.2 AA (`DesignContrastTests`), with a high-contrast toggle in the shell.

## Design kits (K)

| Card | Decision | Why |
| --- | --- | --- |
| K-01 Fluent 2 | Borrow ideas, don't adopt | Good density and focus-ring guidance; its visuals conflict with neu. |
| K-02 shadcn/ui | Reject | React only. Its copy-in component idea matches how our components already live in-repo. |
| K-03 MudBlazor | Reject | Material visuals fight the neu tokens, and it would be a second component system. |
| K-04 Radix Primitives | Reject the library, borrow its accessibility patterns | Menus, dialogs and popovers follow Radix's keyboard and focus behaviour (roving focus, Esc closes, focus returns). |
| K-05 Material Design 3 | Reject | Visual conflict with neu. |
| K-06 Carbon | Borrow ideas, don't adopt | The data-table density and notification taxonomy informed `DS — Data components` and `DS — Feedback`. |
| K-07 Atlassian | Reject | React only, plus its usage terms. |

## Visual references (V): patterns taken

- Tables (V-001, V-006, V-008, V-022): typed columns, status chips, a filter bar anyone can use
  without changing others' views (V-022: Sentinel quick filters, Only mine, the search box), and
  view options in a side panel (V-001 / V-009: the View style menu with gridlines, wrap, freeze
  first column and hide New row).
- View switching (V-002, V-011, V-029, V-040): a layout picker grid of view types (table, board,
  timeline, calendar, list, gallery, chart, mind map, workload, embed, dashboard).
- Record detail (V-010, V-021, V-026): per-property "always show / hide when empty / always hide",
  backlinks, then comments. Sentinel row pages and page types (`SentinelPageTypes`) match this.
- Navigation (V-015, V-018, V-025): workspace or space list, sections, a resizable sidebar
  (sidebar resize, `SentinelSidebarResizeBrowserTests`), a workspace switcher.
- Lists (V-013, V-014): grouped lists with coloured group headers. These are already the board's
  grouped table and Kanban.
- Calendar and timeline (V-007, V-034): month, week and day modes (`WikiDatabaseCalendarModes`),
  an hourly schedule, and timeline milestones with a critical path.
- Canvas and graph (V-003, V-005, V-016, V-019, V-031, V-041): infinite board, connected cards,
  zoom controls and a minimap (`SentinelCanvasBrowserTests`), and a document/canvas toggle (canvas
  blocks inside pages).
- Graph (V-004, V-017, V-020, V-030): local and global link graph. This is the existing Sentinel graph.
- Editor (V-012, V-024): a slash menu with recents (`WikiBlockEditorSlashRecentBrowserTests`).
- Dashboards and galleries (V-023, V-027, V-036, V-037, V-038): dashboard widgets
  (`WikiDashboardWidgetTests`), a gallery view and Sentinel Home (`SentinelHomeBrowserTests`).
- Ask and knowledge base (V-039): SentinelGPT with sources.
- Onboarding and walkthroughs (V-032, V-033): starter templates (`SentinelStarterTemplates`)
  with template instructions.

## Design (D) and design system (DS): evidence

| Card | Evidence |
| --- | --- |
| D-01 Shell / navigation | Workspace switcher, sidebar sections and customize, tabs, resizable sidebar, Home |
| D-02 Block editor | Block menu, slash recents, inline equations, emoji, search and HTML blocks; editor browser tests |
| D-03 Database views | View style menu, quick filters, new view types; `WikiDatabaseControlBrowserTests` |
| D-04 Record inspector | Row pages, page types, property visibility, column access |
| D-05 Calendar / timeline | Calendar modes, hourly, critical path, print; timeline tests |
| D-06 Dashboard | Dashboard widgets, chart types and palettes |
| D-07 Forms | Public forms with files, cover and icon; `SentinelPublicFormExtrasTests` |
| D-08 Automation / formulas | Automation canvas, connector allow-list, formula properties |
| D-09 Sharing | Share panel, access requests, inherited-access explanation (`ExplainAccessAsync`) |
| D-10 Settings / history / import | Page history, archive, import service, notification settings |
| D-11 AI surfaces | SentinelGPT side panel, page AI actions |
| D-12 Canvas / graph | Whiteboard minimap, graph |
| DS Color | neu tokens, light/dark, high contrast; `DesignContrastTests` |
| DS Typography | `--gws-type-*` scale; `DesignSystemGuardTests` |
| DS Spacing | neu spacing and radius tokens; container-sized padding |
| DS Icons | Bootstrap Icons, plus an emoji picker for page icons |
| DS Controls | neu buttons and inputs; `MacMenuPickerHandler` on Mac |
| DS Overlays | `gwsPrompt` (ask and confirm), side peek, popovers with Esc and focus return |
| DS Data components | Database table, chips, number formats, colour rules |
| DS Layout | `@container gws-main`, capped grids, resizable sidebar |
| DS Editor | Block editor styles and the type scale inside pages |
| DS Feedback | `LoadingIndicator`, `BusyOverlay`, toasts, notification bell |
| DS Visual workspace | Canvas, minimap, mind map |
| DS Accessibility | Keyboard shortcuts sheet, focus rings, contrast toggle, WCAG AA target |

## Research coverage

The 21 Coverage cards ask for hands-on product comparisons, which needs accounts in each
product. Marked `[-]`: the V cards above cover the public screenshots and help pages, and a
hands-on comparison is for Grant to schedule.
