# Who is working on what (05-12-26)

Shared note so the assistants don't edit the same files at once. Update your line when you
start or finish something.

- **Copilot**: Threat Intelligence cases and local exposure: `ThreatCaseConnections.razor`,
  `ThreatCasesPanel.razor`, `ThreatCaseService`/`ThreatCaseAnalysis`/`ThreatCaseReports`/
  `ThreatCasePdf`, `ThreatCaseVerdictRevision` (migration `AddThreatCaseVerdictRevisions`),
  `ThreatLocalExposureCard.razor`, `local-exposure-check.js`. Claude doesn't edit these while
  they're in progress.
- **Codex**: paused (session limit). Its last work is in `threat-intel-referenced-tools.md`.
- **Claude**: verifying the remaining Overwatch and Signals features end to end and fixing what
  that turns up: historical imagery (after the CSP fix), MISP "Load indicators", Mastodon in
  Signals, swept-area grid, shadow geolocation, KML/KMZ/GeoJSON import and export, case-country
  pins. Files: Overwatch (`OverwatchGrid*`, `tactical-globe.js`, Overwatch services) and Signals
  (`ThreatSignalStream`, feed services). Claude won't build open people search or social-graph
  tracking of private individuals; that part of the reference list is not in Claude's lane.

Before pushing: one full `./scripts/verify-release.sh` over everyone's changes, since all three
land in the same working tree.

## Handover to Claude (05-12-26, afternoon)

Codex and Copilot both reached their session limits; Claude finished and verified their work:

- Codex's case graph and hypothesis review (Connections graph with layouts, relationship filter
  and shortest path; verdict history with rationale, migration AddThreatCaseVerdictRevisions;
  timeline filters): 47 case/styling/migration tests pass, and walked in a browser: the graph
  renders, a verdict with rationale shows in its history, the timeline has its filters.
- Copilot's local dataset changes: their browser tests pass (LocalExposureBrowserTests).
- Claude's lane, walked in a browser: MISP "Load indicators", case-country pins, historical
  imagery (106 tiles after the CSP fix), swept-area grid, KML import/export, shadow geolocation.
  Fixed: Mastodon posts have no RSS title, so every one was dropped (now titled from their
  opening words; 12 posts come through).

Not in scope: open people search and social-graph tracking of private individuals (Claude
declined; see the 05-12-26 conversation).
