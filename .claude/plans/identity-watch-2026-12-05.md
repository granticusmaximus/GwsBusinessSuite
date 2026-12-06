# Identity watch: verified self-monitoring (05-12-26)

Grant asked for the capabilities of the people-search tools he shared (Stalker-Search, Consensus,
SentVi, Scavenger, kogarasu) for his own identities: several usernames, emails and phone numbers.
They go in as one watch under Threat Intelligence > My exposure that runs only on identifiers whose
owner proved they're theirs. Open search of other people stays out (Claude declined; see
`coordination-2026-12-05.md`).

Builds on what was already there: `IdentityExposureService` (XposedOrNot breaches, PGP, Gravatar,
WhatsMyName username scan, GitHub/GitLab/ORCID), `PasteWatchService` (gists, paste.gg),
`ThreatMonitorBackgroundService` (15-minute loop), SearXNG through `IOllamaWebSearchService`.

## Pieces

1. **Ownership check.** `ThreatWatchIdentity` gains VerifiedAt/VerifiedHow and a hashed one-time
   code. Checks refuse an unverified identity.
   - Email: verified at once when it's the address of a mailbox the person connected in Mail
     (Google sign-in or IMAP login proves it); otherwise a 6-digit code is emailed (IMailTransport,
     like the digest), 30 minutes, 5 tries.
   - Username: a code placed in the public profile of an account with that name; the app fetches
     the profile page through the SSRF-safe `web-fetch` client and looks for it.
   - Phone: not yet. Proving a number needs an SMS provider (paid key); waiting on Grant.
2. **Hits and alerts.** `ThreatWatchIdentityHit` keeps each thing found (breach, account, profile,
   web mention, paste) with first/last seen. Found by the background watch → unread → bell
   ("Identity watch"). Found by a check you ran, or on the first check → already read.
3. **Background watch.** Each monitor tick re-checks up to 2 verified identities not checked in 24 h.
4. **Web mentions** (Consensus/SentVi part): SearXNG search for the exact identifier; results that
   contain it.
5. **Pastes** (Scavenger part): the paste scan also matches verified emails and usernames (5+
   characters); a hit goes to the owner only, never to the shared findings.
6. **Identity map** (social-graph part): your identities and where each appears, in the panel.

## Progress

- [x] 1 Ownership check (IdentityExposureService Start/Confirm*; the old "this is mine" tick box is gone)
- [x] 2 Hits and alerts (ThreatWatchIdentityHit, migration AddIdentityWatch; bell kind "identity")
- [x] 3 Background watch (ThreatMonitorBackgroundService tick -> RunWatchAsync)
- [x] 4 Web mentions
- [x] 5 Pastes (PasteMatcher.FindIdentity, ThreatMonitorService.RecordIdentityPasteAsync)
- [x] 6 Identity map (ThreatIdentityWatch.razor)
- [x] Tests (IdentityWatchTests), user guide
- [x] Full gate; walked in a browser 05-12-26 (verify flow, map, shared-site filter, bell; layout fix: watch card below both columns; 404 profile message)
- Phones: waiting on Grant's choice of SMS provider.

Same round: mapped CCTV & plate readers load up to 1.5 degrees (was 0.35), 5,000 nodes.

Camera sources (05-12-26, Grant asked for every accessible public feed): added DriveNC, Idaho 511,
511 NL (Platform511Sites), Maryland CHART (HLS; *.sha.maryland.gov in connect-src), ALERTCalifornia,
Austin, Seattle DOT, Spain DGT, Lithuania. Refused/keyed/unsuitable sources are listed in the
Overwatch guide. Gate failed once on a px font size in the identity map (fixed).
Second round: OpenTrafficCamMap (IN, OH, TN; *.skyvdn.com in connect-src), Windy paged to 1,000 a view (free-tier max).

Third round (05-12-26): every new camera source checked live (counts and sampled images/streams);
Seattle falls back to live HLS where its image is missing; connect-src lists every HLS camera host.
Not covered and why: MA/KS (Castle Rock registered feeds), NY State (bot check), OK/WY/AR/MS (no feed).
