# Mac multitasking

## Plan

1. Extend the existing Sentinel scene mechanism to open Sentinel, Kanban, Overwatch,
   and World News in independently navigable windows, with native menu commands and
   safe scene restoration.
2. Package the same Mac application as four independently launchable, sandboxed
   applications. Keep their bundle identities and web sessions separate, use the
   existing Mac approval or normal sign-in, and prevent duplicate background relays
   and URL registrations.
3. Cover navigation, restoration, and packaging with focused tests; update the Mac
   user guide. Verify the app builds and run the complete release gate. Test native
   multi-window and sign-in behavior where the local environment permits.

## Progress

- [x] Confirmed current `origin/main` and inspected the existing Sentinel window,
  Mac sign-in, native Overwatch bridge, and installer.
- [x] Implement windows and menu commands.
- [x] Implement standalone application packaging and lifecycle isolation.
- [x] Update the user guide and exercise routing and Mac-approval browser tests.
- [x] Package, re-sign, verify and update isolated copies of the currently installed
  app; check that a conflicting app is not replaced.
- [x] Simplify the Mac toolbar while keeping its other features in menus, and align
  shared navigation, Sentinel and intelligence surfaces with the Atlas palette.
- [x] Exercise the palette in both themes and with a custom accent, and check the
  compact toolbar's menu alternatives.
- [x] Run the release gate on the final changes: PARTIAL, with all local checks passing;
  deployed-site and signed-in responsive checks were not run.
- [ ] Verify native window interaction, Overwatch and sign-in on a Mac with the
  newly built applications; the isolated packaging check used the existing build.
