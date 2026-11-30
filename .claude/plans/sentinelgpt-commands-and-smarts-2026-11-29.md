# SentinelGPT: smarter, with commands you can run (proposal, 29-11-26)

Grant: "How can we make SentinelGPT smarter and have more command options for me to run within the app?"

## Where it stands (checked in code, 29-11-26)
- The agent: 22 areas, about 117 tools (boards 14, CRM 12, pages 9, automations 9, databases 8, blog 8,
  billing 7, support, site pages, scheduling, forms, time, research, mail, reach, comments, settings,
  memory, media, insights, Overwatch 1, email 1). Plan-first jobs with Go, Undo on routine changes,
  Confirm on deletes and publishing, memories, the activity page. Mac model first, droplet backup.
- Research: search_app, search_world_news, search_web (SearXNG), read_web_page.
- An area's tools are offered only when the turn names it (one of its words in the request, on screen or
  earlier in the chat), to keep a 16k-token local model's context small. The model can ask with
  use_tools, but small models rarely do.
- The panel has free text plus three suggestion chips. No commands, no saved prompts, no schedules.

## Gaps
- Intelligence is nearly absent: no tools for Media Watch (topics, saved, clips), Civic Watch (meetings,
  bills, the new Events desk), World News story documents, similar stories, front pages or timelines,
  and one Overwatch tool.
- Nothing to run the same way every time: everything goes through the model's reading of free text.
- No routines ("every weekday at 07:00 ...").
- No tools for Logs/Health, Users, Podcasts, Affiliate, Developer tools.

## Proposal, in build order
1. **Commands in the panel and in Cmd-K.** Type "/" for a menu with autocomplete. Each command is a fixed,
   tested recipe (which tools, what output), so it works the same every time, even on the small model.
   Starter set: /brief (my day: cards due, mail that needs me, follow-ups, top world stories, today's local
   events, Overwatch alerts near home), /events [when] [town] [kind], /news <topic>, /story (the open
   story: summary, how outlets differ), /watch <topic>, /clip, /todo <text> [due], /remind <when> <what>,
   /draft reply|email|post, /summarize [selection|page|thread], /find <words>, /open <page>,
   /research <question>, /undo, /plan, /memory, /help.
2. **Your own commands.** Save any prompt as a command: a name, a prompt with {selection}, {page},
   {record}, {today}, and the areas it may use. Per person; shareable later.
3. **Intelligence tools (about 12).** Media Watch: list/add topics, saved articles, clip. Civic: meetings,
   watched bills, events by day/range/kind/town. World News: story document, similar stories, front
   pages, a situation's timeline. Overwatch: what's near a place (hazards, conflict, flights, cameras).
4. **Routines.** Run any command on a schedule ("/brief every weekday 07:00 into a Sentinel page and a
   notification"), through the automation engine's schedules, Mac model first.
5. **Smarter routing and checking.** Choose areas by meaning (the request against each area's
   description) as well as by words; one "search everything" tool over the existing semantic index
   (HybridSemanticSearchService); an evaluation set of about 20 everyday requests run against the current
   model, scored on the AI health page, so a model change that makes it worse shows.
6. **Remaining areas.** Logs/Health ("what broke today", with Copy for Claude), Users and security
   (read-only), Podcasts, Affiliate.

Recommended first: 1, 2 and 3 together (the biggest everyday gain, and recipes suit the local model),
then 4, then 5 and 6.

## Progress
- Grant (29-11-26): "Do that" (the recommended order), plus "work up a UI update" for SentinelGPT in the
  macOS app, plus "make SentinelGPT smarter, and have it remember conversations better".
- [x] Unit 1: commands. SentinelCommands (17 built in: recipes with forced areas; /help /commands /open
  direct; typo suggestions), SentinelCommandLibrary + SentinelCommandDefinition (migration
  SentinelCommands), runner expands commands in RunAsync (all callers: panel, Mac tab, relay) and keeps
  what was typed as the turn's question. Panel "/" menu (Tab/arrows in app.js), Commands page
  (/admin/sentinelgpt/commands, a SentinelGPT activity tab), Cmd-K "Run in SentinelGPT", Mac tab sends
  every non-session command to the app (SlashCommands.IsSessionCommand). New toolsets: brief
  (daily_brief), news (get_story, similar_stories, front_pages), watch (list/add topics, saved, clip),
  civic (find_local_events, list_civic_meetings, list_watched_bills). /open reads every admin route
  (SentinelPageDirectory). /remind dropped: no reminder system to drive yet.
- [x] Unit 2: memory and smarts. SentinelChatMemory: older turns condensed into the prompt, recall of up
  to 3 earlier exchanges (word search in SQLite, ranked in memory), search_past_chats tool; system
  prompt saves lasting facts without being asked. SentinelAreaRouter: areas by meaning (embeddinggemma,
  bar 0.34, margin 0.05; 12 of 15 calibration requests right, chit-chat under 0.33), words still decide
  when it's slow or down. Keywords added for boards, support, watch.
- [ ] Unit 3: Mac app SentinelGPT UI redesign (implementation in progress; native visual acceptance remains).
  - 29-11-26: design posted for Grant (private canvas https://claude.ai/artifact/PWMRfHTGA6HVPgXQZPnQiL):
    conversation (grouped/pinned chat list with search, model chip showing Mac or backup server, line icons
    instead of emoji, collapsible steps, change cards with Open/Undo, "/" command menu in the composer,
    a "What this answer used" panel: remembered facts, earlier chats recalled, tools, changes), new chat
    (starter commands, your commands, what it remembers) and a Memory sheet (two switches, facts with
    Forget/Add, search earlier chats).
  - 29-11-26: Grant approved the direction and Claude began the native implementation. Codex continued
    the handoff: chats are grouped Today/Yesterday/Earlier and searchable across their contents; answers
    render Markdown as native styled spans; typing `/` opens a filtered command menu containing app and
    Mac-session commands; app conversation ids persist with local sessions so resumed chats continue the
    same server thread. Focused Mac UI tests and a MacCatalyst build pass. Still to finish before marking
    this unit done: pinned-chat persistence/control, the Memory sheet, answer-evidence disclosure, final
    icon/step polish, native visual interaction acceptance, and the full release gate.
- 29-11-26 continuation: Mac pinning, memory controls/search, server command discovery, and
  answer evidence are wired. Native interaction, toolbar icons and precise Mac/backup attribution remain open.
- 29-11-26 (Claude, after Grant's own palette pass in 25b1c278): attribution and icons done.
  - Where it ran: `OllamaMachineTrail` (Application/Abstractions, AsyncLocal) is begun per turn in
    `SentinelAgentTurns.RunAsync`; `RelayedOllamaService` notes "your Mac", `FailoverOllamaService` notes
    "SentinelGPT's Mac" or "backup server" for answered generate/stream/chat/image calls (not embeddings,
    warm-ups or model lists: embeddings are droplet-only by design and would read as a fallback).
    `Snapshot.RanOn` carries it; the Mac tab's status line says `model · App agent · on your Mac [+ backup
    server]` and the evidence ends with "Ran on: … (n calls)" (`AnswerOrigin` in SentinelAgentKit).
    Mac-tab turns always think on the person's Mac (relay); the server/backup names appear only when a
    tool used server AI.
  - Icons: SF Symbols beside the toolbar words (New chat, Folder, Models, Settings, Memory), pin/pin.fill
    and xmark image buttons in the chat list, chevron on "What this answer used". `SfSymbolImageSource`
    now draws each symbol/colour/size once.
  - Still open: native visual acceptance on screen (Claude has no screen control in these sessions).
  - 29-11-26 (Grant's screenshot): toolbar/composer buttons showed a smaller lighter box inside a bordered
    frame: the Mac-idiom push-button bezel (#2D2B29) inside MAUI's frame. `FilledButton` +
    `FilledButtonHandler` (UIBehavioralStyle.Pad) now fill the whole button with #2D2B29
    (`AdminControlFill`); New chat, Folder, Models, Settings, Memory, Send, Browse commands, Review memory.
    The chat search's black surround was UISearchBar's own bar: minimal style + empty background image,
    field #2D2B29 (`FlattenChatSearch`).
  - 29-11-26 (second screenshot): icons were 2x (stream images read at 1 px/pt; now saved as @2x files),
    empty-state titles wrapped (NoWrap + padding), the "/" menu collapsed to a sliver (WidthRequest 560).
    Native Clients had failed on every push since 25b1c278: XamlC can't resolve the nested
    `local:CommandMenu.Item`; it's now top-level `CommandMenuItem` (`kit:` xmlns). The deploy of e68b6619
    failed on the spinner guard (Run now used spinner-border; now InlineProgress). Note: verify-release's
    Debug Mac build doesn't run XamlC, so it didn't catch the CommandMenu error; CI's Release build does.
  - 29-11-26 (third screenshot): chat text couldn't be copied (a Mac Label can't be selected). Each message
    now copies whole: a Copy icon under answers (checkmark for 1.5 s) and right-click > Copy on any bubble.
    Selecting part of a message would need a read-only UITextView handler for the Markdown spans: not built.
- [x] Unit 4: scheduled routines. The automation engine has a public `/news` node. Personal
  commands including `/brief` require an owner-only execution and output path because workflows are shared.
  - 29-11-26 (Claude): built that owner-only path outside Automations. `SentinelRoutine` (migration
    SentinelRoutines): owner, command, Days bitmask (Mon=1..Sun=64), MinuteOfDay (server local, TZ),
    on/off, last run/id/outcome/failed, PageId. `SentinelRoutineLibrary` (Application): only
    /brief /events /news /find /research or the owner's own commands; /news etc. need their input; 20 each.
    `SentinelRoutineSchedule.Due`: its days, from its time, once, up to 3 h late (catch-up after a restart
    or while the model is down; `ServerAiUnavailableException` waits and retries each minute).
    `SentinelRoutineRunner` (Infrastructure, hosted, one run at a time, 10 min cap): runs as the active
    owner with `ReadOnly: true` on the server model (Mac first, droplet backup), writes
    `sentinelgpt-routine-{id:N}:{owner}` through `SentinelPersonalPages.WriteAsync` (owner's own page),
    raises `Ran` -> bell (`RecentRunsAsync`, own scope, 24 h) and `WebPushDispatcher`. UI: Routines card on
    the Commands page (add, Run now, Pause/Resume, Delete, Open page). Not run live (needs prod login).
- [x] Unit 5: 20 synthetic requests score the configured model's classification on AI health.
  The existing `search_app` uses the hybrid suite search. Production router measurement and
  trend history remain open.
  - 29-11-26 (Claude): AI health now also scores the real router on the same 20 requests
    (`SentinelRoutingEvaluation.RunRouterAsync`: embeddinggemma, `SentinelAreaRouter.Describe` and `Pick`
    over every registered area, without the live 2.5 s budget) and keeps each check
    (`SentinelRoutingScore`, migration SentinelRoutingScores, last 30) in a table under the button.
    Run it on production's AI health page for the production numbers (needs Grant's login).
- [ ] Unit 6: added admin read-only tools for grouped issues, container health, security and account
  summary, podcast episodes and affiliate offers. Logs links to the existing trace-copy surface.
  Live acceptance remains open.

## Next

- [ ] **Smarter models and a smarter assistant**: `sentinelgpt-model-intelligence-2026-11-29.md`
  (proposal, 29-11-26). Part A, the models: every installed model joins in, a scorecard per Mac, Auto
  model choice, thinking when it pays, right-sized context. Part B, the assistant: look things up first,
  recall by meaning, check answers against sources, learn from misses, ask from anywhere on the Mac,
  standing "tell me when" questions, knows who and what you mean. Waiting for Grant's go.
