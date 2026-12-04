# Password-only staff sign-in

Use the same GWS username and password in the browser, installed web app, and all five
Mac apps. Each Mac bundle manages its own session. The ordinary staff login uses an
eight-hour session cookie with a fixed expiration.

Remove biometric and Mac approval sign-in, MFA enrollment and challenge routes, and
shared Touch ID setup work. Keep password attempt limits, per-account lockout, antiforgery,
security audit, and local return destinations. Provisioned Macs still prove device access
for Mac-only tools using the existing device credential in addition to the staff credentials.

Sentinel page unlocking and recovery remain separate from staff sign-in. Previously enrolled
authenticator secrets can still support locked-page recovery. The separate client portal uses
its own account and session.

## Progress

- [x] Removed the retired server endpoints and sign-in options across staff clients.
- [x] Rejected cookies issued by the retired device-key, passkey and Mac approval flows.
- [x] Updated navigation and cookie tests, README, and local guides.
- [x] Updated backup restore verification to check for an active administrator.
- [x] Verified the password flow on a disposable Production-mode server, including invalid
  credentials, antiforgery, session issuance and sign-out, standalone workspace scope, and
  retired routes.
- [x] Submitted the rendered login form and signed out in Chrome with separate browser
  contexts for the suite and all four standalone workspace scopes.
- [x] Verified that configured Mac access requires both password and device secret and
  that its one-time handoff rejects replay.
- [x] Ran `./scripts/verify-release.sh` after the responsive audit fix. All local checks,
  both Release builds, and the full suite passed. The result was PARTIAL because deployed
  and responsive audit targets were absent.

### Standalone return after sign-in

The installed Sentinel app recorded a navigation to the public root after returning to the
login page without a return destination. The Mac guard blocked the public root.

- [x] Resolve sign-in returns inside the requesting workspace in the login page, password
  endpoint, and configured-Mac handoff. Preserve workspace deep links.
- [x] Add regression coverage that checks the resolved workspace home against the native guard.
- [x] Mac guard: a same-origin site root (`/`) now opens the workspace home instead of being
  blocked, so a stray root redirect (an older server, a future fallback) can't strand the app.
- [x] Checked on a disposable local server (04-12-26): signing in as each workspace app
  (Sentinel, Kanban, Overwatch, World News) redirects to that app's home, the browser still
  goes to `/admin`, and a stale form posting `returnUrl=/` from Kanban lands on `/admin/boards`.
- [x] Full release gate with every row run (deployed checks and the enforced responsive
  audit, against that server). Making that possible needed:
  - `verify-release.sh`: a 45-minute hang timeout when the audit is on (it is one ~20-minute
    test, so the 5-minute timeout always killed it).
  - The audit answers the new account's one-time compact-layout toast, waits for Overwatch's
    boot screen to finish fading, and puts the caret at the end of a Sentinel block with a
    `caret:end` step (End stopped at a wrapped line, which split the paragraph).
  - Real fixes it found: the page-lock page lost its `.gws-account-touchid` wrapper in
    3ed0aafb, so the panel floated over the heading (dead scoped CSS removed too); the World
    News briefing's "Explore"/"Manage" links get full touch targets (`gws-touch-link`).
- [x] Deployed in 3b51e45d (deploy passed). The live login page now carries each workspace's
  home as its return destination (checked with each app's user agent on 04-12-26).
- [ ] Grant: sign in once in each installed app after rebuilding with `open gws`.
