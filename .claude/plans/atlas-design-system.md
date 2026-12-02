# Atlas design system

## Progress

- [x] Confirm Grant selected Atlas and inspect the existing shared theme, News and Civic styles.
- [x] Apply the Atlas visual language to shared admin and public surfaces while retaining theme customization.
- [x] Align News, research and Civic surfaces with the shared system without removing workflows.
- [x] Update user guides and verify representative responsive layouts and theme overrides (41 focused tests passed).
- [x] Run `./scripts/verify-release.sh`: PARTIAL; local checks and the full automated suite passed.

The approved mockup includes illustrative workflows and layouts, not an instruction to invent
features or change data access. This pass updates the shared design system and existing dashboard,
News, Civic and public surfaces; it does not replace the site's CMS-authored content or layouts.
The signed-in live-page responsive audit still requires a local audit login.

The initial deploy gate failed because the custom-accent contrast test sampled an in-progress
theme transition; the deploy was skipped. The earlier local release run was interrupted before
completion. The test now waits for transitions; the rerun passed all local checks. Deployed-site
and signed-in responsive checks were not supplied.
