# Threat Intelligence workflows from reference tools

## Progress

- [x] Reviewed the six references. The author of the Reddit post linked to
  [People OSINT Console](https://www.reddit.com/r/osinttools/comments/1ycey66/i_built_an_osint_people_investigation_tool/).
- [x] Compared [Consensus OSINT](https://github.com/OSINT-Experts-Society/Consensus-OSINT)
  and [Stalker Search](https://github.com/Venky7514/Stalker-Search) with GWS identity
  checks. GWS already provides registered identity checks from multiple public sources.
  Added exact email, username, and international-phone matching within a locally
  selected dataset for authorized reviews. Inputs and results stay in the browser.
- [x] Extended username checks with GitLab's public Users API. GitHub and GitLab
  results can be saved individually to an owned case as profile indicators with
  source and check time. They appear in its link graph, timeline, and reports.
  WhatsMyName's archived catalog remains available through its existing URL.
- [x] Compared [SentVi](https://sentvi.com/) and
  [Kogarasu](https://github.com/23R0534ZXT/kogarasu) with GWS Cases. Existing tools include
  an owner-only case workspace, link graph, hypotheses and evidence, timeline, and
  exports. Added a country-centre map and date and source filters to case timelines.
- [x] Compared [Scavenger](https://github.com/rndinfosecguy/Scavenger) with existing
  redacted paste alerts for watched domains. GWS supports public gists and paste.gg.
- [x] Local validation passed. Focused browser and case checks passed (10 tests).
  Verified the map, date filter, and dataset form on a disposable published GWS
  server with synthetic data. The full suite and both Release builds passed.
  Release verification reported PARTIAL because deployed targets were absent
  (`release-20261205T155208Z.md`).

GWS provides workflows for authorized investigations. This continuation does not add
unrestricted personal data or credential harvesting, automated account recovery probes,
random enumeration of paste IDs, or circumvention of access controls. It does not reproduce
SentVi's Windows interface or claim feature parity with the reference products.

## Authorized investigation continuation (05-12-26)

- [x] Show the locations of exact matches in a locally selected dataset while keeping the file,
  search identifiers and results in the browser; cover line endings and bounded output.
- [x] Focused Chromium test passed for dataset match locations.
- [x] Release verification for the dataset match-location changes passed locally (PARTIAL:
  deployed checks omitted; `release-20261205T163511Z.md`). The build started before concurrent
  case changes and does not verify their final state.

### Coordination

- Codex is working on case graph evidence, hypothesis review, and reports. Copilot is handling
  the local dataset workflow; coordinate any case-saving interface before changing shared code.
- Claude has been asked to collaborate; its exact work allocation is not yet known.
