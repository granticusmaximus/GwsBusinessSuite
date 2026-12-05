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

## Round 2 sources (04-12-26)

A second sweep beyond Grant's links: 42 more tools and sources, none in the app today (27 Threat
Intel, 9 Overwatch, 6 skipped). The full table is in the review page's "Round 2" section. Where
they fit into the phases below:

- Phase 2 (Investigate): pivot links to VirusTotal, Shodan, Censys and others (browser, no keys);
  network panel (RIPEstat with abuse contact, Team Cymru over DNS, PeeringDB, Onionoo, SANS ISC,
  GreyNoise at about 10 a day without a key); blocklist sweep (FireHOL, IPsum, Emerging Threats,
  blocklist.de, C2-Tracker, Phishing.Database, phishunt, OpenPhish); CIRCL hashlookup known-good;
  exploit availability (Exploit-DB, Nuclei templates, PoC-in-GitHub) and CISA Vulnrichment SSVC on
  CVEs; website report sources (MDN Observatory, redirect chain, webappanalyzer fingerprints,
  favicon hash and JARM); GLEIF LEI and official sanctions lists for organisations.
- Phase 3 (Cases): Wayback "save now" evidence snapshots; MISP galaxy actor profiles.
- Signals: ransomware.live victims with watched-vendor alerts (personal-use terms, rate-limited),
  the CIRCL MISP OSINT feed, Mastodon infosec chatter.
- Toolbox: photo check (Error Level Analysis, metadata) and document metadata.
- Phase 5 (Overwatch): Esri World Imagery Wayback with two-date compare (check terms), OSM
  surveillance cameras and ALPR, Panoramax, vision-model photo location, OpenInfraMap,
  OpenRailwayMap, submarine cables, Overpass "what's here", reverse image search links, and a
  sanctions check on ships.
- Skipped: IntelOwl/SpiderFoot as services (parallel platforms), SSL Labs v4 (registration),
  keyed APIs (reached through pivot links instead), Certstream, dark-web/Telegram crawlers,
  OpenSanctions (non-commercial licence).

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
- [x] Phase 2a (04-12-26): pivot links (ThreatPivotLinks), clickable result values
  (PivotTarget), network panel (NetworkIntelService: RIPEstat incl. abuse contact, PeeringDB, Team
  Cymru over DoH), public exploits + CISA SSVC on every CVE (ExploitIntelService: Exploit-DB CSV and
  Nuclei cves.json indexed daily, PoC-in-GitHub and Vulnrichment per CVE), known-file hashes
  (KnownFileService, CIRCL hashlookup). Snapshot fields are optional so old saves load.
- [x] Phase 2b (04-12-26): BlocklistService (FireHOL L1, IPsum, ET compromised, blocklist.de,
  Phishing.Database, OpenPhish, phishunt), also in ThreatMonitorService for watched assets;
  IpActivityService (SANS ISC, GreyNoise Community with daily-limit pause, Onionoo exact-address).
  C2-Tracker dropped: archived 13-04-26, data removed.
- [x] Phase 2c (04-12-26): new kinds (Email, Asn, Cidr, BitcoinAddress, EthereumAddress),
  ThreatIndicatorExtractor + list check with quick check, WebsiteReportService (MDN Observatory,
  redirect chain, security headers, webappanalyzer fingerprints via TechnologyFingerprints,
  favicon mmh3, security.txt; connect-time guard refuses non-public addresses),
  CryptoAddressService (mempool.space, Blockscout), SanctionsService (OFAC sdn/alt/comments, UK
  FCDO list, EU list; crypto address index), OrganisationIntelService (GLEIF + sanctions),
  UpdateInvestigationAsync for on-demand website reports. Live-checked against every source.
  JARM not built: it needs ten hand-built TLS ClientHellos, which .NET's SslStream can't send.
- [x] Phase 3 (04-12-26): cases in their own tables (ThreatCase, ThreatCaseEntry,
  ThreatCaseLink; migration AddThreatCases), private by CreatedBy with no admin bypass, rather than
  as Sentinel pages (the graph and hypotheses need structure); export goes through IWikiService.
  ThreatCaseService (indicators from saved investigations, notes, hypotheses with for/against
  links and verdicts, evidence files hashed while written to ThreatIntel:EvidencePath, Wayback
  Save Page Now), ThreatCaseAnalysis (graph, timeline, masked Markdown), ThreatCasesPanel (Cases
  tab), owner-only evidence download endpoint, "Add to case" and ?investigation= on the page,
  ThreatActorService (MISP galaxy) in the Toolbox. Evidence files are in the backups
  (threat-evidence/, counted as EvidenceFileCount in backup verification).
- [x] Phase 4 (04-12-26), except the paste watch: ThreatWatchIdentity (migration
  AddThreatWatchIdentities, private by CreatedBy), IdentityExposureService (XposedOrNot,
  keys.openpgp.org, Gravatar, WhatsMyName with a 75 s budget, LookalikeDomains + DoH + phishing
  feeds, DNSBL via the server's resolver), ExposureScore, ThreatIdentityPanel in My exposure,
  browser-only Pwned Passwords (wwwroot/js/pwned-password.js; CSP connect-src allows
  api.pwnedpasswords.com). Hudson Rock dropped: 403 to automated requests (respect refusals).
- [x] Paste watch (04-12-26): PasteWatchService reads every new public gist (newest 100 = about
  30 min; the monitor ticks every 15) and paste.gg paste, PasteMatcher finds hosts/addresses under
  watched domains (masked), ThreatMonitor raises "paste" events (ThreatCheckScope.Pastes, due every
  tick). Watched domains only: identities are private per person and findings are shared.
  Also fixed: the ransomware key now has family "ransomware-claim", an event closed by acknowledging.

- [x] Ransomware victims (04-12-26): RansomLook /api/recent (ransomware.live's free API is retired)
  as a Signals source, and ThreatMonitor raises a critical finding when a group claims a watched
  domain or a stack vendor/product.
- [x] Email analyzer (04-12-26): EmailAnalyzer (MimeKit) in the Toolbox; hops, SPF/DKIM/DMARC,
  links, attachment hashes, warnings, indicators to Investigate.
- [x] CVSS 3.1 calculator (04-12-26): CvssCalculator (FIRST equations) and ThreatCvssCard.
- [x] Security news (04-12-26): SecurityNewsService, 7 key-less RSS feeds; SecurityNewsText keeps
  only marked indicators (hashes, CVEs, wallets; defanged hosts/IPs; plain IPs from SANS ISC).
  Signals source News; All shows only articles with non-CVE indicators.
- [x] CIRCL MISP OSINT feed + ATT&CK tags (04-12-26): MispFeedService (manifest, 180 days, 25
  events; actors, malware, techniques from galaxy tags); an event's to_ids attributes load on
  demand (20 MB cap). Fixed on the way: the classifier read "443" as 0.0.1.187 (IPv4 shorthand).
- [x] Server crash found by the gate (04-12-26): Wiki.razor/SentinelSidePane disposed their save
  SemaphoreSlim while a save still held it; Release threw from a fire-and-forget task and ended the
  process. Semaphores no longer disposed; ComponentSemaphoreGuardTests.

- [x] Toolbox file metadata and ELA. Wired the parked EXIF reader, PNG text, PDF information,
  Office document properties, and SkiaSharp JPEG recompression analysis. Toolbox supports an
  Overwatch link for coordinates embedded in the file. Uploaded files are processed in memory.

## Handoff (04-12-26, end of session)

Done and tested: phases 1, 2a-2c, 3, 4 (minus paste watch). Phase 2 was release-gated with the
responsive audit against a disposable server; phases 3-4 got a standard release gate at the end.
Responsive follow-up (04-12-26): a disposable published build passed the Threat Intelligence
page and tab interactions, including Cases and My exposure, at 390 × 844, 1024 × 768 and
1440 × 900. Live production acceptance is separate.
Remaining, in order: paste watch; Signals sources (ransomware.live with watched-vendor alerts,
CIRCL MISP OSINT feed, Mastodon infosec chatter, security news RSS with IOC extraction, MITRE
ATT&CK tagging); Toolbox (CVSS 3.1 calculator, photo check with ELA and metadata, document
metadata); Terminal (host picker adding gws-ai through the web droplet, saved passive commands);
Phase 5 Overwatch (all items listed above). JARM is out (needs hand-built TLS ClientHellos).
- [x] Phase 5: Overwatch. Done: shadow geolocation, pin status/categories, KML/KMZ/GeoJSON,
  measuring (already existed), BEST ORDER stop ordering (OSRM trip), SUBMARINE CABLES
  (TeleGeography, CC BY-NC-SA), BOTNET C2 (Feodo by country), ship sanctions flag (OFAC/UK vessel
  names on the ships layer), "what's here" (already existed: hover card via Overpass).
  Continued (04-12-26): My Case Countries draws one country-centre pin with a count of the
  signed-in owner's cases linked to that country by saved IP lookups. Pins carry no case titles
  or indicator values. Cesium and native MapKit use the same marker data.
  The focused case and renderer checks passed (88 tests). A Chrome fixture with a simulated
  Mac host checked pin selection and clearing. Live MapKit interaction is pending.
  The country-layer release gate passed both Release builds and all 5,370 tests
  (report `release-20261204T221147Z.md`).

### Continuation

- [x] Swept-area grid with two map corners, selectable density, and completion marks shared
  by the web and MapKit measurement renderers.
- [x] Watched-camera keyframes with one capture per six-hour UTC slot, a 90-day age limit,
  a separate storage budget, and access scoped to the camera watcher's account.
- [x] Vision-model photo location with country-level hints using the configured GWS model.
- [x] Public Mastodon #infosec RSS in the Signals News source.
- [x] Terminal host picker and read-only command presets. The gws-ai option uses the web
  droplet's existing SSH alias and requires a pinned host key on that droplet.
- [x] CI fix (04-12-26, Claude): the push of 4f93f880 failed CssClassReferenceTests because
  OverwatchCameraHistory.razor (a child component) used tg-sun-tool, tg-toggle, tg-input and
  tg-favorites-empty, styled only in OverwatchGrid.razor.css; those rules now have
  `.tg-side-panel ::deep` forms.
- [x] Final release gate (04-12-26): passed with the CI fix (release-20261204T233354Z.md);
  f5ace67b pushed.
- Acceptance checks:
  - [ ] gws-ai Terminal alias: checked 04-12-26, the web droplet had NO "gws-ai" SSH alias
    (root's config lists only github.com), so the Terminal's "gws-ai via the web droplet" can't
    connect. Port 22 on gws-ai is reachable from the web droplet. Setting it up creates new trust
    between the droplets, which the permission checker leaves to Grant: run
    setup-gws-ai-alias.sh (dedicated key, host key pinned to SHA256:H7qrQtDS…, Host block).
  - [ ] Vision-model photo location: needs the vision model set in Settings → SentinelGPT;
    no local model answered to test it.
  - [ ] Installed MapKit interactions: on screen in the Mac app after `open gws`.

## Gaps closed and end-to-end check (05-12-26, Claude)

Gaps from the inventory, all built: Explain with AI (investigation results); case report PDF/CSV/JSON
(ThreatCaseReports, ThreatCasePdf, /admin/threat-intel/cases/{id}/report.{format}); GitHub and ORCID
footprint (IdentityExposureService); pin photos and videos (OverwatchMapNoteMedia, migration
AddMapNoteMedia, MapNoteMediaService, Overwatch:NoteMediaPath, in backups); "open this spot in"
(ExternalMapLinks); power & telecom layer from OSM via Overpass (InfrastructureService; OpenInfraMap's
own tiles have no terms for other apps); terminal OSINT lookups with save-to-case (TerminalCommands,
RDAP over curl since the droplet has no whois); ATT&CK technique lookup (AttackTechniqueService from
the MISP galaxy); source health card (SourceHealthService). Overwatch layer rows all have glyphs
(OverwatchLayerGlyphTests). Overpass failover also treats an error "remark" as a failure.

Walked in a real browser against a disposable server with live data: CVSS, ATT&CK, source health
(23/23), sanctions, threat actors, email analyzer, file metadata, Signals (news 53, MISP 25,
ransomware 100), terminal lookups, Investigate + Explain with AI, GitHub footprint, case reports
(PDF/CSV/JSON 200), pin photo upload and serving, open-in links; Overwatch cables (1,952), C2,
mapped CCTV (802), power & telecom (769), railways, case countries, historical imagery, glyphs.
Bugs it found and fixed: railways and Esri Wayback tiles blocked by CSP connect-src; ATT&CK parser
expected "mitre-attack:" (real kill chains are "attack-<platform>:<tactic>"); BEST ORDER threw on the
geometry-less as-typed route (ParseOsrmDistance). BEST ORDER's OSRM call fails TLS only under .NET on
macOS (curl and the Linux droplet are fine; production has never logged an OSRM failure).
