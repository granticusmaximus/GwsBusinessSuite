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
- [ ] Paste watch (not started): a background job polling paste.gg's public list and GitHub's
  public gists (60 requests/hour unauthenticated) for watched domains, emails and identities,
  raising ThreatMonitor findings. Both list endpoints were confirmed live 04-12-26.

## Handoff (04-12-26, end of session)

Done and tested: phases 1, 2a-2c, 3, 4 (minus paste watch). Phase 2 was release-gated with the
responsive audit against a disposable server; phases 3-4 got a standard release gate at the end.
Not yet run through the responsive audit: the Cases tab and the new My exposure cards (the audit
has a Cases interaction; run the full gate with GWS_AUDIT_* set, as in the Phase 1 notes).
Remaining, in order: paste watch; Signals sources (ransomware.live with watched-vendor alerts,
CIRCL MISP OSINT feed, Mastodon infosec chatter, security news RSS with IOC extraction, MITRE
ATT&CK tagging); Toolbox (CVSS 3.1 calculator, photo check with ELA and metadata, document
metadata); Terminal (host picker adding gws-ai through the web droplet, saved passive commands);
Phase 5 Overwatch (all items listed above). JARM is out (needs hand-built TLS ClientHellos).
- [ ] Phase 5: Overwatch (shadow geolocation, pin status/categories, KML/KMZ/GeoJSON, swept
  grid, measuring, stop ordering, 90-day watched-camera keyframes, C2 layer).
