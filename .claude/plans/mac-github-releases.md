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
- [ ] Run the release gate and verify the first Developer ID signed, notarized package
  on a clean Apple silicon Mac.
- [ ] Grant publishes the first downloadable release and verifies the public update flow.
