# Threat Intelligence reorganization and OSINT expansion

Grant asked (04-12-26) for Threat Intelligence to be smarter and better organized, for an
inventory of features from 10 shared OSINT posts (and the open-source tools behind them) against
what the app already has, with map/place/camera features going to Overwatch, and for two
designs to choose from. The review page with both designs and the full inventory is the
artifact "Threat Intel Redesign" (private to Grant).

## Decision needed

- Design A, "Investigation console" (recommended): search-first. One auto-detecting box, pivot
  chips on every result value, cases with a link graph and hypotheses. Tabs: Investigate,
  Signals, My exposure, Toolbox, Terminal.
- Design B, "Watch floor": monitor-first. Four attention tiles, a side list of the same
  sections, an Overview of "needs attention" plus "since your last visit".
- A common blend: A's layout with B's attention tiles.

Nothing gets built until Grant approves a design, with or without changes.

## Findings that shape the work

- The SSH terminal already exists (`SshTerminalPanel`, `ISshTerminalService`) and reaches only
  the web droplet. Plan: a Terminal tab, a host picker that adds gws-ai through the web droplet
  over the private network (firewall unchanged), and saved passive commands. No scanning of
  other people's hosts (DigitalOcean's acceptable use policy).
- Already built: RDAP, DNS, TLS, IP reputation, Shodan InternetDB, Tor exit, Spamhaus DROP,
  crt.sh, urlscan, Wayback, CVE/EPSS/KEV, OTX, HIBP breaches, abuse.ch, history and Sentinel
  export, watched assets, email security, stack vs KEV, digest. In Overwatch: map notes with
  share links, trips, directions, the camera time machine (144 frames, 500 MB), EXIF photo
  placement, world-signal layers.
- The Live intel tab still uses `bg-white` card headers. Move it to the neumorphic tokens.
- Key-less sources only. People and leak features are self-checks of Grant's own and staff
  identifiers. No Pastebin scraping, Google automation or Tor search.

## Progress

- [x] Research: 10 posts traced (Reddit refuses automated reads, so through repos and project
  sites; 2 posts not traceable to one project), 12 READMEs read, both pages taken stock of.
- [x] Review page published with two designs and a 91-feature inventory (32 have, 33 Threat
  Intel, 15 Overwatch, 11 skip).
- [x] Grant picked design A (04-12-26).
- [x] Phase 1 (04-12-26): five tabs (Investigate, Signals, My exposure, Toolbox, Terminal) with
  `?view=` deep links; live "recognised as" label on the search box; Recent beside it.
  `ThreatSignalStream` (Application, tested) merges KEV (40 newest), new CVEs, OTX, briefings,
  breaches, malicious packages and SEC filings into one stream with source chips and "new since
  my last visit"; "All" keeps only new CVEs scored 7+. The KEV chip opens the full catalog and
  abuse.ch has its own defanged view. `IThreatFeedService` moved to Application (the Web layer
  injected the Infrastructure class); `ThreatFreshFeedsPanel` removed. Toolbox: CVE lookup,
  defang/refang, links. Terminal: `SshTerminalPanel` embedded. Bare spinners replaced with
  `LoadingIndicator`. The responsive audit now opens every tab (4 interactions).
- [ ] Phase 2: more indicator types, pivots, batch, defang, IOC extraction, website report.
- [ ] Phase 3: cases (private Sentinel pages via ISentinelAccessService), graph, hypotheses,
  timeline, masked export.
- [ ] Phase 4: My exposure self-checks (Pwned Passwords, XposedOrNot, Hudson Rock, WhatsMyName,
  footprint, lookalike domains, DNS blocklists, score, scoped paste watch).
- [ ] Phase 5: Overwatch (shadow geolocation, pin status/categories, KML/KMZ/GeoJSON, swept
  grid, measuring, stop ordering, 90-day watched-camera keyframes, C2 layer).
