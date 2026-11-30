# SentinelGPT: smarter models and a smarter assistant (proposal, 29-11-26)

Grant (29-11-26): "In what other ways would you make SentinelGPT and its Ollama models work better and
more intelligently? Is there a way to connect to Ollama's models directory so a free model I download
works alongside my other models? Could SentinelGPT auto pick the best local model for the type of
prompt I give it?" Then: "Expand on this first and then bring back what you have", and "Add this to
the list and expand even more and add 6 more features to consider".

Status: proposal. Nothing below is built yet. Follows `sentinelgpt-commands-and-smarts-2026-11-29.md`
(commands, memory, routines; done), which links here as its next piece of work.

## Where it stands (checked in code, 29-11-26)

- **Downloading models already works.** Mac app > SentinelGPT > Models: a suggested list
  (`ModelCatalog.SuggestedFreeModels`: gemma4, qwen3, qwen2.5-coder, phi4, mistral, llama3.2,
  deepseek-r1, gemma3, llava, two embedding models) and a box for any other name from
  ollama.com/library (`CustomModelEntry`, `OllamaModelInstaller.InstallAsync` = Ollama's `/api/pull`).
  Free, no account. Ollama has no public API that lists its whole library, so this is the right shape.
- **A downloaded model only half joins the others.**
  - This Mac's own chat lists every installed model with its capabilities
    (`OllamaClient.ListModelDetailsAsync`, `OllamaModelInfo.SupportsTools/Thinking`) and picks
    `sentinelgpt` or the first tool-capable one.
  - App turns (commands, app tools, the web panel through the relay) get only names: the Mac's relay
    sends `ListModelsAsync` (`SentinelAgentMacRelay.LoopAsync`) and the server keeps those in a fixed
    family list (`SentinelAgentModels.LocalCandidates`: sentinelgpt, gemma4, qwen3, qwen2.5,
    llama3.1/3.3, mistral, llama3.2). A new family (granite, llama4, a new phi) is ignored there even
    when it can use tools.
- **Model choice is fixed per chat.** The picker's model goes first, then that family order.
- **Every request runs the same way.** `think: false` always (gemma4/sentinelgpt is a thinking
  model), `num_ctx` 16k (8k on the backup), temperature 0.2 (`OllamaChatPayload.Build`, `OllamaClient`).
- **Nothing is looked up before the model answers.** `search_app` (hybrid suite search) is a tool the
  model may call; small models often don't.
- **Recall is by shared words.** `SentinelChatMemory` finds earlier exchanges sharing the most
  distinctive words with the new message (SQLite word search, ranked by overlap and recency).
- **Changes are checked; answers aren't.** A planned job ends with a read-only checking leg against
  each step's check (`SentinelAgentRunner.Jobs`), but a plain answer's facts (numbers, dates, names)
  are never compared with what its tools returned.
- Already there, so not proposed: Deep analysis (adviser models), approved-answer grounding
  (thumbs-up), background jobs with the bell, the open page and selected text sent with each turn,
  routines (scheduled commands), Automations (shared workflows).

## Rules this has to keep

- The Mac app's own chat runs only on that Mac's Ollama, never the droplet (`native-local-ai-only.md`).
  Server work stays Mac first, droplet only as backup, with no droplet-first option (AGENTS.md).
  "Auto" chooses a *model*, never a machine.
- No paid Ollama (no ollama.com API, no cloud models). Pulling public models is free.
- One Mac's memory: loading another model takes seconds and can push the loaded one out.
- Private by person: Sentinel content only through `ISentinelAccessService`, admin data only for
  admins, a person's memories, misses and questions only theirs.
- Zero warnings; every unit with tests; `docs/SENTINEL_USER_GUIDE.md` updated with each.

## Part A: the models

### 1. Every installed model joins in (small)

- **What changes:** the Mac's relay sends each model's capabilities and size with its name (it already
  has them from `ListModelDetailsAsync`). The server keeps any model that reports `tools` for app
  turns. Known families keep their order at the top (proven in the 04-09-26 competence pass), other
  tool-capable models follow; the "does not support tools" retry stays as the safety net.
- **Models panel:** a capability badge on each installed model (tools, vision, thinking, embedding),
  the model's size, and an **Open Ollama library** link (ollama.com/library in the browser, to copy a
  name into the box). No scraping of ollama.com.
- **Done when:** a newly pulled tool-capable family answers an app command; an embedding-only or
  vision-only model never does; an older Mac app that sends names only still works (today's family
  list as the fallback).

### 2. A scorecard for this Mac's models (medium)

"Best" has to be measured on this Mac, not guessed from names.

- **Tasks, each with a checkable answer and no side effects** (about 6 per job type):
  - *App action:* fake tool definitions; did it call the right tool with the right arguments
    ("add milk to my groceries list" -> `add_todo_items` with that list and item), and did it leave
    tools alone when none were needed.
  - *Answer:* instructions with a checkable shape (three bullets, a dd-MM-yy date, one word, a table).
  - *Code:* small explain/fix tasks with an exact expected output.
  - *Reasoning:* arithmetic and logic questions with one right answer, with and without thinking.
  - *Vision* (vision models only): bundled test pictures with known contents.
  - *Speed:* tokens per second and load time from Ollama's own reply (`eval_count`, `eval_duration`,
    `load_duration`).
- **When it runs:** **Score models** in the Models panel, and by itself after a model is installed or
  updated: one model at a time, only while SentinelGPT is idle, stoppable.
- **Where it's kept:** the Mac app's data folder, shown as a table in the Models panel (model, score
  per job type, tokens/s, size, when scored). The relay sends it with the model list so app turns can
  use it.
- **Safety net:** re-run after updating a model; a drop on any job type is marked in red.
- **Done when:** the table fills for every installed chat model, scores repeat within a point on a
  re-run, and a deliberately weak model scores visibly lower.

### 3. Auto: the best model for each prompt (medium)

- **The picker** gets **Auto (best for each prompt)**. A model chosen by hand still wins.
- **What kind of job it is** (rules first: cheap, predictable, testable):
  - a command (`/brief`, `/news`, your own) or the area router finds app areas -> app action (only
    tool-capable models);
  - pictures attached -> vision;
  - a folder attached, or code in the prompt (code fences, file paths, stack traces) -> code;
  - Deep analysis on, or reasoning cues (why, compare, plan, prove, work out, figures) -> reasoning;
  - short and needs no app areas -> quick answer;
  - otherwise -> general answer.
- **Which model:** the best scorecard score for that job among installed models that can do it, with
  a switching cost: stay on the loaded model (Ollama `/api/ps`) unless another scores clearly higher
  (2+ points), and never pick one bigger than the Mac's free memory allows.
- **Task profiles:** where a scorecard winner would do better with its own instructions (a coder
  profile on qwen2.5-coder that knows this app's conventions), build it the way `sentinelgpt` is
  built (`ModelCatalog.SentinelProfile`, `OllamaClient.CreateModelAsync`) and let Auto choose it.
- **Says what it did:** status line `Auto: qwen2.5-coder (code)`; "What this answer used" adds
  `Model: qwen2.5-coder, chosen for code (9/10; gemma4 7/10)`.
- **Learns:** thumbs-down and Retry lower that (model, job) pair's score a little; Retry offers
  **Try another model**.
- **App turns and routines:** the same choice on the server's Mac-first path, among the Mac's scored
  models. When the droplet answers instead, it uses its default model.
- **Done when:** a code prompt, a picture and an app command each go to a different model when the
  scorecard says so, and a run of quick questions never swaps models.

### 4. Think when it's worth it (small)

- For reasoning jobs and Deep analysis send `think: true`; show "Thought for 12 s" with the thinking
  folded away. Everything else keeps it off for speed.
- The scorecard's with/without-thinking tasks decide whether it pays on this Mac, per model.

### 5. Right-sized context (small)

- Read each model's context length (Ollama `/api/show`) and set `num_ctx` to fit the model and the
  Mac's memory, instead of a fixed 16k: bigger-context models keep more of the chat, memories and tool
  results; quick models run faster with less. The 16k stays as the fallback.

## Part B: a smarter assistant

### 6. Look things up before answering (medium)

- When a question is about the person's own data (the area router picks a data area, or it names an
  app record), run the hybrid suite search first and put the top five results (title, snippet, link)
  in the prompt as "What I found in the app". Small models then answer from facts instead of deciding
  whether to search.
- Access rules exactly as `search_app`. Skipped for chit-chat and for commands with their own recipe.
- **Done when:** "what did we agree with Davis about the roof?" answers from the CRM note or page
  without the model calling a tool, and an Author never sees an admin-only result.

### 7. Recall by meaning, not just words (medium) - new

- Earlier chats and remembered facts are found by meaning as well as words: embed each exchange's
  question and gist and each fact (embeddinggemma, the model the area router already uses), keep the
  vectors, and rank recall by similarity plus recency. "My landlord" then finds the chat about "rent
  with Mr. Davis".
- Word search stays as the fallback when the embedding model is down (as the router does).
- **Done when:** a calibration set of 10 paraphrased follow-ups recalls the right earlier chat in at
  least 8, against the word search's score today.

### 8. Check answers against what was found (medium) - new

- After an answer that used tools or search, a short read-only pass compares its specific claims
  (figures, dates, names, quotes) with the tool results. A claim with nothing behind it is reworded as
  unconfirmed or removed, and the answer links each fact to where it came from.
- A small "Checked against 4 sources" line under the answer; "1 claim couldn't be confirmed" when so.
- Only for answers with tool results to check, so chit-chat stays fast.
- **Done when:** a seeded answer with a wrong invoice total is caught and corrected in tests, and a
  correct one passes untouched.

### 9. Learn from misses (medium) - new

- When a turn gets a thumbs-down, a Retry, an Undo, or the next message says it was wrong, it goes on
  a private **Misses** list (SentinelGPT activity page): the request, what it did, which model.
- From there Grant marks what should have happened (the right area, tool or answer) in one click or a
  line. Marked misses join the routing evaluation and the scorecard, so they're tested from then on.
- The 20 synthetic routing requests grow into a set drawn from real use.
- **Done when:** a marked miss shows up in the next evaluation run and its result is tracked over time.

### 10. Ask from anywhere on the Mac (medium) - new

- **Services menu:** select text in any app, then right-click > Services > **Ask SentinelGPT** (or
  **Summarize with SentinelGPT**). Provided by the menu-bar app (`GwsBusinessSuite.SentinelMenuBar`,
  AppKit, which can declare macOS Services); it opens the Mac app's SentinelGPT tab with the text
  attached.
- **About this window:** a menu-bar item that captures the front window (Screen Recording
  permission, asked once) and asks a vision model on this Mac about it.
- Local models only, like the rest of the Mac tab.
- **Done when:** selected text in Safari or Mail reaches a new SentinelGPT chat in one step, and a
  captured window gets a description from a vision model with nothing sent to the server.

### 11. Standing questions: "tell me when..." (medium) - new

- Ask in plain words: "tell me when the Smith invoice is paid", "tell me when a story about Robins AFB
  reaches 3 outlets", "tell me when anything in Launch goes overdue". SentinelGPT turns it into a
  check on existing data, shows it back for OK, then watches.
- Built on what's there: the routine runner checks it (every few minutes, read-only, as its owner),
  the existing change sources wake it early where they exist (board notifications, World News alerts,
  Media Watch), and it fires once to the bell and Web Push, then retires (or repeats, if asked).
- Personal, unlike Automations (shared workflows); event-based, unlike routines (clock-based).
- **Done when:** a standing question on an invoice fires within minutes of it being marked paid, once,
  and nobody else can see or trigger it.

### 12. Knows who and what you mean (medium) - new

- When a message names a person, company, project or page ("Davis", "GW", "the roof job"), match it to
  the records it could mean (CRM contacts and companies, Sentinel pages with their "Also known as"
  names, boards) and put a short card for each in the prompt: who it is, how they're linked, the last
  contact or change. Two possible matches -> ask which, once.
- Uses the same access rules as search; remembers the answer to "which one" for the chat.
- **Done when:** "email Davis the roof quote" picks the right Davis (or asks), and a small model stops
  inventing a contact that isn't in the CRM.

### Dropped

- Ollama's JSON-schema `format`: it shapes the answer's text, not tool calls, so it wouldn't stop
  malformed tool arguments (from the first answer, 29-11-26; wrong on checking).

## Recommended order

1. **Unit 1** (small; makes downloaded models fully usable).
2. **Unit 2** (Auto, thinking and context all depend on measured scores).
3. **Units 3, 4, 5** (the model side, using the scorecard).
4. **Units 6 and 12** (facts into the prompt: the biggest accuracy gain for small models).
5. **Units 8 and 7** (checking answers, better recall).
6. **Unit 9** (keeps everything above honest over time).
7. **Units 10 and 11** (new ways to use it).

Units 1, 4, 5 and 6 each stand alone if Grant wants quick wins first.

## Grant's answers (29-11-26)

- Plan approved.
- **Auto is the default** once the scorecard exists (a hand-picked model still wins).
- **The Mac has 36 GB.** Auto's memory cap: keep about 8 GB for macOS and the app, so the largest model
  Auto loads is about 26 GB on disk, and it only switches to one that fits next to nothing else.
- **The droplet keeps copies** of the Mac's best few models (the scorecard's winners that fit it), so
  Auto's choice still works when the droplet answers. Pulled by the existing droplet model tools.
- **Screen Recording prompt (unit 10): yes.**
- **Misses (unit 9) and everything personal here are strictly per person:** user A sees only user A's
  misses, standing questions, memories and scores of their own turns; no admin view of anyone else's.

## Questions for Grant (answered above)

- Should Auto become the default once the scorecard exists, or stay a choice?
- How much memory does the Mac have? (It sets how big a model Auto may switch to.)
- Should the droplet keep a copy of the Mac's best few models, so Auto's choice survives a fallback?
- Unit 10: is a Screen Recording permission prompt on the Mac acceptable?
- Unit 9: should misses be kept for everyone's turns (each person reviewing their own) or Grant's only?

## Progress

- [x] Proposal written from the code (29-11-26); expanded with units 7-12 the same day.
- [x] Grant approved and answered (29-11-26, above).
- [x] Unit 1: every installed model joins in (29-11-26). The Mac relay sends `tools=` (models whose
  Ollama capabilities include tools; nothing when Ollama reports no capabilities at all) beside
  `models=`; `SentinelAgentRelay` keeps them and `SentinelAgentModels.Candidates` offers every
  tool-capable model, proven families first, others by name, embedding models never; no `tools=`
  falls back to `LocalCandidates`. `OllamaModelInfo` gained `SizeBytes`, `SupportsVision`,
  `IsEmbeddingOnly`. Models panel: `OllamaModelInstaller.Arrange` joins suggestions to installed
  copies and lists other installed models after them; `BrowsableModel.Headline` shows Ollama's size
  and badges; **Ollama library** button. Docs: SENTINEL_USER_GUIDE, CROSS_PLATFORM_CLIENTS.
- [x] Unit 2: scorecard (29-11-26). `ModelScorecard` (SentinelAgentKit): 26 tasks (6 app actions with
  fake tools add_todo_items/find_contact/create_calendar_event/search_app incl. 2 "no tool" checks;
  6 answers; 6 code; 6 reasoning, re-run with thinking for thinking models; 2 pictures), `JobsFor` from
  Ollama capabilities, `RunAsync` over a `ScoreChat` delegate (an HTTP error answer = fail, no answer at
  all = stop), speed from `OllamaTiming` (`eval_count`/`eval_duration`/`load_duration`, now parsed by
  `OllamaClient`), `Dropped` = a job 2+ lower than last time, `ModelScoreStore` (JSON in app data).
  Mac app: **Score models** / **Stop scoring** in the Models panel, `OllamaClient.PrimaryAddress` client
  (no fallback), waits while `_sending`, a newly installed model is scored by itself, `ScorecardPicture`
  draws the test image, score line under each model (red on a drop). Also fixed the download progress's
  `P0` format (invariant-culture rule). Moved to unit 3: sending the scorecard to the server, which only
  Auto needs.
- [x] Unit 3a: Auto in the Mac tab (30-11-26). `ModelAuto` (SentinelAgentKit): `Classify` (pictures ->
  vision; command -> app work; folder or code marks -> code; Deep analysis, reasoning words or arithmetic
  -> reasoning; app words -> app work; 8 words or fewer -> quick; else general), `Choose` (scored,
  tool-capable, fits memory budget = physical RAM - 10 GB, vision only for vision; best points out of 6,
  reasoning = max of with/without thinking; quick = fastest scoring 5+; loaded model kept unless 2+
  better; penalties; exclude), `ModelFeedbackStore` (0.5 per Try another model in 30 days, cap 2).
  `OllamaClient.ListLoadedAsync` (`/api/ps`). Mac tab: Auto first in the picker and selected once any
  model is scored (also added live after a scoring run, without resetting the chat); per-prompt choice
  moves the conversation onto the chosen agent; app turns get it as the preferred model; restored chats
  keep Auto; status "Auto · ..."; "Model: ..., chosen for ..." in What this answer used; Try another
  model on Auto answers. Tests: ModelAutoTests (14).
- [x] Unit 3b: Auto on server paths (30-11-26). Shared types moved to OllamaKit (`ModelScores.cs`:
  ModelJob, ModelJobScore, ModelScore, ModelJobs; `ModelAuto.cs`), which already reaches the server via
  WorldNewsKit, so no Dockerfile change. `ISentinelModelChooser` (Application) / `SentinelModelChooser`
  (Infrastructure): Settings override wins; else, Mac up and scores in, `ModelAuto.Choose` with the
  Mac's `/api/ps`; else the default. `MacModelScores` keeps the report only from an Admin's Mac whose
  Ollama host:port matches ServerAi:PrimaryOllamaUrl (else `LastRefusal`, shown on AI health); POST
  `/admin/api/native/agent/model-scores`. Mac app sends via `ModelScoreReport` (relay start, every 30 min,
  after scoring). Used by `SentinelAiService` (panel answers: needsTools false; agent run: true),
  routines and the /news node. Droplet: `BackupModelOllamaService` wraps the secondary and swaps in the
  default model when `OllamaFailoverMonitor.SecondaryHas` says the droplet lacks the chosen one. AI health
  "Auto: which model answers": winner per kind, on the backup or not, Copy to backup (pull on the droplet;
  a button rather than automatic, since the droplet's disk and memory aren't known to the app).
  Tests: ServerAutoTests (3). Note: if the server's PrimaryOllamaUrl names the Mac by Tailscale IP while
  the Mac app uses its hostname, the scores are refused (AI health says so); align the two.
- [x] Unit 4: thinking when it pays (30-11-26). `OllamaThinking` (Application/Abstractions, AsyncLocal
  scope like MacRelayScope) read by `OllamaChatPayload.Build` and `OllamaService`'s generate payloads
  (were hard-coded `think: false`). `ModelAuto.ThinkingPays` (reasoning only, 1+ more task right with
  thinking) sets `AutoChoice.Think` and adds "thinking on (x/6 with it, y/6 without)" to the reason;
  `SentinelModelChoice.Think`. On for: Mac local agent (`CreateAgent(model, thinkOn)`, rebuilt with the
  history when it changes), Mac-tab app turns (`think` on the turn request -> `SentinelAgentTurns`),
  routines and the /news node. Not for the web panel's answers-only stream (`SentinelAiService` is an
  async iterator, where an AsyncLocal set inside isn't reliable across yields): it stays off there.
  Tests: thinking choice, payload scope, relay turn asks the Mac to think once and not after.
- [x] Unit 5: right-sized context (30-11-26). `ContextWindow` (OllamaKit): 32k for a model of 6 GB or
  less when the memory budget leaves 12 GB beside it, else 16k, never past the model's own limit
  (`LimitFromShow` reads `<arch>.context_length` from `/api/show`; `OllamaClient.GetContextLimitAsync`
  caches it). `OllamaClient.ChatAsync/ChatStreamAsync` and `OllamaToolCallingAgent` take `numCtx`; the
  Mac tab works out each chat model's window when models load (`LoadContextWindowsAsync`) and
  `SentinelAgentMacRelay` rewrites relayed requests' `num_ctx` (`ContextWindow.Apply`) before running
  them. Server requests that go to the Mac directly (FailoverOllamaService) keep 16k. Tests:
  ContextWindowTests (3).
- [x] Unit 6: look things up before answering (30-11-26). `SentinelLookFirst` (Application): `Wanted` =
  4+ words, not a command, and a personal-data area offered (crm, boards, sentinel, databases, support,
  billing, blog, site, time, scheduling, forms, mail, comments, automations, reach, media) or "my/our/we/
  us/me"; `FindAsync` searches the 3 most distinctive words (`SentinelChatMemory.Keywords`) one by one
  through `ISuiteSearchService` as the person (its substring matching misses whole sentences), ranks by
  words matched, top 5, 3 s cap; the runner inserts "What I found in the app ..." just before the
  question and emits "Looked in the app first: n matches". Skipped for commands (`request.Areas`) and
  routines (`ReadOnly`). Tests: Wanted cases, ranking, searched-as-the-person, general question untouched.
- [x] Unit 12: knows who and what you mean (30-11-26). `SentinelEntities` (Application): `Names` = quoted
  phrases, runs of capitalised words (ended by a lowercase word or punctuation), acronyms of 2-5
  capitals, minus common sentence words, days and months, and minus a lone capitalised word opening a
  sentence; at most 3. `ResolveAsync` searches each name through `ISuiteSearchService` as the person
  (contacts, companies, Sentinel pages with their aliases, boards), up to 3 matches, 3 s cap. `Describe`
  cards: one match = who it is; several = list and "ask which one before doing anything"; none = "don't
  invent one". The runner inserts them before the question (after the look-first results) and emits
  "Matched Davis (2 possible), GW (Sentinel page), Perry (not in the app)"; skipped for routines.
  "Which one" carries through the chat history. Tests: 7 name cases, the three card kinds, searched as
  the person.
- [x] Unit 8: check answers against what was found (30-11-26). `SentinelClaimCheck` (Application):
  `Figures` = dates (dd-MM-yy, ISO, slashes), times, percentages and amounts written with $, a thousands
  comma or decimals (plain whole numbers left alone: counts and computed answers); `Check` compares by
  value (dates as days, times as HH:mm, numbers as decimals) against the turn's system, user and tool
  messages (not the model's own earlier answers). Runner `CheckFiguresAsync` after the answer, only when
  the turn had tool results or a lookup that found records: pass -> step "Checked the answer's figures
  against n sources"; fail -> one correction round (no tools), then "(I couldn't confirm ... against what
  I found in the app.)". Tests: SentinelClaimCheckTests (2), corrected / stubborn / right turns.
- [x] Unit 7: recall by meaning (30-11-26). `SentinelRecallIndex` (Application, singleton): the person's
  200 newest exchanges embedded once (embeddinggemma, `IOllamaService.EmbedAsync`), cosine against the
  message, bar 0.5 (calibrate with real chats), 2.5 s cap, word search only when slow/down; merged
  meaning-first with the word search (`SentinelChatMemory.Merge`), 3 in all. Facts are all in the prompt
  already, so this is for earlier chats. Tests: "landlord" recalls "rent with Mr. Davis"; another person
  doesn't see it.
- [x] Unit 9: learn from misses (30-11-26). `SentinelMiss` (migration SentinelMisses; owner, chat,
  question, answer gist, model, kind, ExpectedArea / ExpectedNote, LastPassed / LastTestedAt).
  `SentinelMisses` (Application): kinds said-wrong / undone / tried-another-model, `SaysWrong` cues,
  `RecordAsync` (dedupe per chat+question+kind, newest 200 per person). Recorded by the runner ("that's
  wrong" -> the previous exchange; `UndoCoreAsync` -> the turn that made the change) and by the Mac app's
  Try another model (POST `/admin/api/native/agent/misses`). Runner `ListMissesAsync`, `MissAreaChoices`,
  `MarkMissAsync`, `DeleteMissAsync`, `TestMissesAsync` (the areas its words name plus the meaning router;
  pass = the expected area offered, or none for "just answer"), all filtered by owner, no admin view
  (Grant's rule). Activity page **Misses** tab. Tests: SaysWrong cases; recorded from "that's wrong" and
  Undo; another user can't see, mark or remove; marked and tested pass/fail. The Mac scorecard doesn't
  take misses (it's per Mac and synthetic); routing re-tests do.
- [x] Unit 11: "tell me when" questions (30-11-26). `SentinelStandingQuestion` (migration
  SentinelStandingQuestions). `SentinelStandingQuestions` (Application): `Prompt` (YES/NO first line, then
  why), `Read`, `Due` (active, 10 min), `AddAsync` (10 active each, `Tidy` drops "tell me when"),
  List/SetActive/Delete by owner. `SentinelRoutineRunner.CheckQuestionsAsync` each minute (+ `CheckQuestionNowAsync`):
  runs the prompt as the owner (`ReadsOnly`), fires on NO->YES once (`FiredId`, bell + Web Push via `Ran`,
  shown in the bell for a day via `RecentRunsAsync`), one-offs retire, repeats keep watching. Agent tools
  (`StandingQuestionAgentTools`, area "alerts": watch_for with Undo, list_watching, stop_watching with Undo).
  Commands page "Tell me when…" section. Not built: waking early from the change notifiers (the 10-minute
  check covers it). Tests: answer reading, fires once / repeats, owner-only, chat + Undo.
  - Found and fixed on the way: routines ran with `ReadOnly`, the public-news mode (World News search
    only, public-report prompt, no custom commands), so `/brief` and custom-command routines couldn't
    read the person's data. New `SentinelAgentRequest.ReadsOnly`: every Read-risk tool, the person's own
    prompt and commands, no jobs or changes. Routines and standing questions use it; the /news node
    keeps `ReadOnly`.
- [x] Unit 10: ask from anywhere on the Mac (30-11-26). `SentinelLink` (SentinelAgentKit): 
  `gwssuite://sentinelgpt?ask=` (8,000 chars), registered in the Mac app's Info.plist
  (`CFBundleURLTypes`), read in `SceneDelegate.WillConnect` (launch) and the `SceneOpenUrl` lifecycle
  event (running) -> `SentinelLaunch` switches to the SentinelGPT tab and fills the box (never sends).
  Menu-bar app: `NSServices` "Ask SentinelGPT" and "Summarize with SentinelGPT" (`NSRequiredContext`,
  on by default), `AppDelegate.AskSentinelGpt/SummarizeWithSentinelGpt` build the same link. Pictures:
  a picture button in the composer takes the clipboard image (Control-Shift-Command-4) or a chosen file
  (`PictureAttachment`, max 1600 px, JPEG), and `RunPictureTurnAsync` asks a vision model chosen by Auto
  / the picker / smallest vision model, through a primary-only `OllamaClient` (never leaves the Mac).
  Deviation from the plan: no Screen Recording capture from the menu-bar app; the sandboxed apps use the
  system screenshot shortcut instead, which needs no permission and works today (a ScreenCaptureKit
  capture couldn't be tested here). Tests: link round trip and refusals. Services and pictures need a
  check on screen.
- [x] verify-release's Mac build matches CI (Release, XAML compiled), added in `2388c972`.
