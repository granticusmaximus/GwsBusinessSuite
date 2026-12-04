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
