# Distribute GWS for Mac through GitHub Releases

GitHub Releases hosts the installer as a release asset. Use a macOS-specific
`mac-vX.Y.Z` tag and the filename `GWS-Business-Suite-macOS-arm64.pkg`. The update
check reads public releases, ignores drafts and previews, and opens the official
release page when the installed version is older. Installation runs through macOS Installer.

## Prepare one release

1. On the release Mac, use matching Xcode and .NET Mac Catalyst workloads, install
   Developer ID Application and Developer ID Installer identities with their private
   keys, and create a local keychain profile with `xcrun notarytool store-credentials`.
   Keep credentials in the keychain. Never add them to the repository.
2. Run `./scripts/verify-release.sh`. Build from a clean checkout of the exact release
   commit. Set `GWS_MAC_APP_IDENTITY`, `GWS_MAC_INSTALLER_IDENTITY`, and
   `GWS_MAC_NOTARY_PROFILE` in your shell. Pick a three-part display version and increase
   the Apple bundle build number for each release. Example:

   ```bash
   dotnet build src/GwsBusinessSuite.App/GwsBusinessSuite.App.csproj \
     -c Release -f net10.0-maccatalyst -r maccatalyst-arm64 \
     -p:ApplicationDisplayVersion=1.1.0 -p:ApplicationVersion=2 \
     -p:EnableCodeSigning=true -p:UseHardenedRuntime=true \
     -p:CodesignKey="$GWS_MAC_APP_IDENTITY"
   bash scripts/package-gws-mac-release.sh \
     "src/GwsBusinessSuite.App/bin/Release/net10.0-maccatalyst/maccatalyst-arm64/GWS Business Suite.app" \
     artifacts/mac-release/1.1.0
   ```

3. Install the notarized package on a test Mac from a downloaded copy. Check all five
   bundle names and icons, sign-in, Open Apps and Settings. Test upgrading an older
   installation too. If you move from an ad-hoc installation, be ready to sign in and
   enroll Touch ID again.
4. Grant pushes the `mac-vX.Y.Z` tag for the tested commit and prepares the release.
   Example after the tag is on GitHub:

   ```bash
   gh release create mac-v1.1.0 artifacts/mac-release/1.1.0/GWS-Business-Suite-macOS-arm64.pkg \
     --verify-tag --draft --title "GWS Business Suite for Mac 1.1.0" --generate-notes
   ```

   Review the draft, then publish it in GitHub. Download the public asset and verify
   the package with `pkgutil --check-signature` and `xcrun stapler validate`. Confirm
   the older Mac app offers the new release.

## Progress

- [x] Select GitHub Releases and define the stable Mac release and updater contract.
- [x] Implement native Settings and signed package preparation.
- [x] Verify the unsigned package layout contains the five app bundles and validate
  the five non-relocatable Installer components.
- [x] Finish the local release gate. The server and Mac Catalyst Release builds and
  the full Playwright-enabled suite passed. The result was PARTIAL because deployed
  targets were omitted (`artifacts/release-readiness/release-20261204T015748Z.md`).
- [ ] Verify the first Developer ID signed, notarized package on a clean Apple silicon
  Mac. The development Mac currently has an Apple Development signing identity only.
- [ ] Grant publishes the first downloadable release and verifies the public update flow.

## Automatic updates without GitHub Releases (04-12-26, Grant)

- [x] `scripts/gws-auto-update.sh` + LaunchAgent `net.gwsapp.businesssuite.autoupdate` (set up by
  install-gws-mac.sh): every 4 minutes it fetches origin/main (public HTTPS, nothing on GitHub to
  set up) into ~/Library/Caches/gws-business-suite-source and installs every GWS app once none is
  open (Grant chose install-when-closed; it never quits an app, one notification when it waits).
  Verified live: installed eba7e8e6 at 19:41 and cebf28f1 at 19:53 with no `open gws`; the Dock
  restarted for the icon change. Log: ~/Library/Logs/GWS Business Suite/auto-update.log.
  Signed GitHub Releases (above) remain the route for other Macs.
