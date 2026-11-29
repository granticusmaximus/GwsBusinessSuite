# News headline audit (29-11-26)

Grant: "rerun the audit that makes sure that any and all news get correctly connected to its
headline", a new audit after an Overwatch window ("Military force by A Us against American in
Washington") whose words and link came from different articles.

## Method
- Code: every place a headline is put together with a link or with grouped reports.
- Data (local copies of production's stores, 28/29-11-26): each recent story's headline against its own
  reports (word overlap); 45 sampled links fetched at a reader's pace (robots.txt respected) and the
  page's own title compared with the headline shown.
- Rerunnable: `scripts/audit-news-headlines.py WORLDNEWS_DB [--links N]`.

## Findings and fixes
- [x] Overwatch GDELT pins: text and link from different events; most "conflict" was crashes, fires,
  sport (161 -> 38 kept, nearly all real). GdeltConflictCheck; one representative event per pin.
- [x] Overwatch UCDP pins: title and link from the deadliest conflict, description from the area's newest
  event of any conflict. Now that conflict's own latest event; total notes the other conflicts.
- [x] World News story headlines: first or newest translated report, so strays headlined groups (72 of
  887 recent stories fit under a third of their reports). HeadlinePicker + RepickHeadlines (after
  grouping, merges, splits, translations, and hourly for two days): 518 stories changed, 72 -> 29.
- [x] Grouping of template headlines: fixtures of different teams, round-ups of different days
  (HeadlineTemplates in GroupingRules, TemplateGuard). Existing groups age out within 48 h.
- [x] Civic events without a page of their own (Perry's calendar, the Grand's homepage links): the row says so.
- Links: World News 26/26 reachable reports open their own story (4 sites refuse automated readers);
  Media Watch items match (headline and link come from the same feed item); translations and AI
  summaries couldn't be checked locally (no AI on the local copy) - rerun the script on the droplet's store.
