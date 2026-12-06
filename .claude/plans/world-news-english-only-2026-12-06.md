# World News: English only, and faster translation (06-12-26)

Grant reads English only and saw "English translation pending" everywhere. Production numbers that
day: ~26,000 reports a day, 24 translated in 24 h, backlog 392k foreign + 162k English summaries. The
AI droplet (4 vCPU, 8 GB, llama3.2 3B on CPU) ran at 0.4 tokens/s: CPU pressure 98%, the language
model and the embedding model each in their own process.

## Done
- English only: `WorldArticle.IsReadable`, `EventOverview.IsReadable`; TopEvents/TopSituations/World,
  story sources, map sources, Find, grouping, desk search, archive and language lists filter on it.
  The shared PDF still reads every source (it translates them first).
- Headline pass first (`HeadlinesDueEnglish`, `SaveEnglishHeadlines`): LibreTranslate on the AI
  droplet (`LibreTranslateClient`, `IMachineTranslator`), 100 a pass; else the model, 40 a call.
- 72 h window (`WorldNewsStore.EnglishWindow`) for headlines and summaries.
- Per-report summaries only for reports in a story (`StorySummariesOnly`, default true).
- Loop gap after progress 30 s -> 5 s.
- LibreTranslate installed on the AI droplet 06-12-26 (`scripts/setup-ai-translator.sh`), 8
  languages, 600 MB of a 1.4 GB cap; ~1.4 s a headline on the busy CPU.

## Not done / next
- Languages beyond the 8 still use the model (Greek, Turkish, Vietnamese, Indonesian, Polish, ...).
  More languages fit only if memory allows (about 100-150 MB each).
- The embedding model's CPU use (about 1.5 cores, all day) is the next thing to look at for speed.
