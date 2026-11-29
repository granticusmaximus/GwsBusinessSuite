# Navigation and consolidation audit (28-11-26, Grant: proposal for approval)

Grant: "consider what areas of the app can be combined into one part ... can the rails be
organized better? ... come back with ideas for me to approve." Nothing is built until he approves.

## What's there today
- Rail: 7 workspaces (Home, Content & Publishing, Relationships, Knowledge, Intelligence, Growth &
  Monetization, Platform) + pinned shortcuts + Settings. Icons only since 07-11-26.
- 89 admin pages. Sidebar/tab entries: Home 4, Content 13, Relationships 7, Knowledge 5,
  Intelligence 6, Growth 2, Platform 6.
- Reachable only from a Home dashboard tile: AI health, Articles to refresh, Cash-flow forecast,
  Client impact, Loose ends. (Mission Control is a redirect for old links; fine.)
- Most-used (production log events, Nov): Boards, Home, Sentinel, My day, Overwatch, World News.
- Pattern already in the app: AdminApps (one sidebar entry, a tab strip, every page keeps its own
  address, all tabs in ⌘K). Used by Community, CRM, SentinelGPT Builder, Site design, Affiliate.

## Proposed rail (7 -> 6 workspaces), ordered by use
1. Home: Dashboard (tabs: Overview | My day | Loose ends), SentinelGPT, Mail, Community
2. Work (was Knowledge): Sentinel, Boards, Mind maps
3. Intelligence: News (tabs: World | Watched topics | Civic), Overwatch, Threat Intelligence
4. Publishing (Content + Growth): Posts (All posts | AI studio | Calendar | Refresh),
   Site (Pages + SentinelGPT Builder, Site design, Media), Inbox (Comments | Form submissions),
   Reach (SEO, Localization), Audience & revenue (Growth Studio, Affiliate), Shows
5. Business (was Relationships): Clients (Contacts & deals | Deal scoring | Client impact),
   Support, Money (Billing | Time | Cash flow), Scheduling, Email campaigns, Reports (Business
   Intelligence)
6. Platform: Automation, Health (Logs | Containers), Trust & access (Users | Security audit |
   Privacy), Developer tools
- SentinelGPT entry gains tabs: What it did | AI health.

## Ideas (Grant approved all 15 on 28-11-26)
1. Growth folds into Publishing ("Audience & revenue"): 7 workspaces -> 6.
2. Rail ordered by use (Home, Work, Intelligence, Publishing, Business, Platform); Knowledge ->
   "Work", Relationships -> "Business".
3. Business Intelligence -> Business as "Reports"; User Management -> Platform.
4. Home tabs: Overview | My day | Loose ends.
5. Posts tabs: All posts | AI studio | Calendar | Refresh.
6. News tabs: World | Watched topics | Civic.
7. SentinelGPT tabs: What it did | AI health.
8. Clients tabs: Contacts & deals | Deal scoring | Client impact.
9. Money tabs: Billing | Time | Cash flow.
10. Inbox tabs: Comments | Form submissions.
11. Health tabs: Logs | Containers.
12. Trust & access tabs: Users | Security audit | Privacy.
13. SentinelGPT Builder becomes a tab on Pages.
14. Mind maps become a Sentinel page type (separate unit).
15. One news page: Media Watch and World News share one story list and reader (separate unit).

## Progress
- [x] Unit A: 1-13 (navigation, tabs, names). Every page keeps its address.
  - AdminApps: per-tab access (AdminTabAccess = the page's policy), Feature (Settings' hide switch),
    NativeAppOnly, Exact; NavAudience; HrefFor (first tab this person can open); ForTabPage (tab strip
    on a tab's own page only). 9 new apps; PageBuilder became Pages; Crm labelled Clients.
  - NavAudienceProvider (scoped) feeds NavMenu and AppTabs; AppTabs hides when one tab is left.
    PageHeader shows an app's tabs without each page naming its app.
  - NavMenuGroups: Home, Work, Intelligence, Publishing, Business, Platform (keys unchanged); Growth gone.
  - Tests: NavMenuGroupsTests/AdminAppsTests updated + EachApp_ShouldLiveInOneWorkspace,
    EachTab_ShouldMatchItsPagesAuthorizePolicy, ForTabPage, Tabs_ShouldFollowRoleMacAppAndHiddenFeatures.
  - Checked locally: 9 pages open in the right workspace, entry current, tabs right; responsive audit
    of 11 tab pages x 4 widths: 0 problems. Guides: USER_GUIDES, CRM, Intelligence, Sentinel, Platform.
- [x] Unit B: 14 - mind maps are Sentinel pages.
  - `mindmap` block (WikiBlockTypes.MindMap; SentinelMindMap: normalize/limits, topics as rich text,
    outline HTML/Markdown) wired into WikiService save, realtime compare, HTML/Markdown/page export,
    preview; Wiki.razor new-page "Mind map" + full-page mode (is-canvas-page).
  - sentinel-mindmap.js over the already-loaded jsMind 0.4.6 (support_html off; Tab/Enter/F2/Delete;
    keys stay in the map; re-centres after layout; full-page height fitted to the window); editor
    `/mindmap`. Full-page boards and maps get a compact heading (no cover prompt).
  - MindMap.MigratedToWikiPageId (migration MindMapsToSentinelPages); MindMapPageMigrator copies each
    owner's maps into their own "Mind maps" folder (SentinelPersonalPages "mind-maps"), at start-up and
    on opening /admin/mind-maps (now a redirect; /{id} opens that map's page). Old Mind Maps screens
    removed; MindMapService kept for the example seed (which the migrator then copies).
  - Sidebar entry removed (Work: Sentinel, Boards); ⌘K "Mind maps".
  - Tests: SentinelMindMapTests, MindMapPageMigratorTests, SentinelMindMapBrowserTests.
  - Checked locally: both example maps copied per owner; roadmap page draws 92 topics full page at
    1440 and 390; new map from the menu saves and reloads; /mindmap inserts a map.
- [ ] Unit C: 15 - one news page. Two phases.
  - [x] Phase 1: World News gets a **Watched** tab, and one reader for every report.
    - WatchedNews (Infrastructure): StoriesAsync reads each active topic on its own (Media Watch's
      per-topic cap, so the general pool can't crowd them out) and groups them with NewsStoryClusterer;
      Join maps each report's address through ArticleNormalizer.IdFor and WorldNewsStore.EventsForArticles
      (500 at a time) to World News's stories; Merge joins a topic story to the World News story
      holding most of its reports, gives topic stories in one World News story one row, keeps the
      rest alone, and orders breaking first, then newest. ToNewsItem gives a World News report Media
      Watch's shape.
    - WorldNewsBrowse: WorldNewsTab.Watched ("watched"), no ranges; state Topic and Story (alone
      rows' "w"+url hash) kept in the address on that tab only.
    - WorldNews.razor: topic chips + Manage topics; Watched rows through Row(); a joined row opens
      the World News event detail plus "From your topics"; an alone row opens its own detail. Not
      reloaded on every News.Changed (it reads every topic's feed). Phone tabs: nowrap, scroll
      sideways if ever needed.
    - NewsReader (Components): ArticleReaderModal with Media Watch's tools (read later, finished,
      clip with notes, reading time, follow writer, mark read), loading its own state on first open.
      WorldNewsReportText uses it, so World News reports gain the tools.
    - Tests: WatchedNewsTests (7, incl. Join over a real WorldNewsStore), WorldNewsBrowseTests.
    - Checked locally (seeded scratch topics): joined, merged-across-topics and alone rows; deep link
      reload; reader tools on both kinds; topic chip; Latest unaffected; Chromium + WebKit at 1440,
      390, 360, no page errors.
  - [ ] Phase 2: Media Watch's topic editing, Saved, Trends, Web search and Settings as panels of
    the news page; /admin/news-intelligence redirects; NewsIntelligence.razor removed; News app
    tabs and guides updated. NewsIntelligence.razor's own reader handlers go with it (NewsReader
    replaces them).
