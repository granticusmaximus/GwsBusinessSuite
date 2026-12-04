#!/usr/bin/env bash
# Package a Developer ID signed Apple silicon build as a notarized GitHub release asset.
set -euo pipefail

if [ "$#" -ne 2 ]; then
  echo "Usage: bash $0 SIGNED_SOURCE.app OUTPUT_DIRECTORY" >&2
  exit 2
fi
: "${GWS_MAC_APP_IDENTITY:?Set GWS_MAC_APP_IDENTITY to the Developer ID Application identity.}"
: "${GWS_MAC_INSTALLER_IDENTITY:?Set GWS_MAC_INSTALLER_IDENTITY to the Developer ID Installer identity.}"
: "${GWS_MAC_NOTARY_PROFILE:?Set GWS_MAC_NOTARY_PROFILE to a notarytool keychain profile.}"
case "$GWS_MAC_APP_IDENTITY" in "Developer ID Application: "*) ;; *) exit 2 ;; esac
case "$GWS_MAC_INSTALLER_IDENTITY" in "Developer ID Installer: "*) ;; *) exit 2 ;; esac

script_dir="$(cd "$(dirname "$0")" && pwd -P)"
app="$1"
plist="$app/Contents/Info.plist"
plistbuddy="/usr/libexec/PlistBuddy"
asset="GWS-Business-Suite-macOS-arm64.pkg"
output="$2/$asset"

version="$("$plistbuddy" -c 'Print :CFBundleShortVersionString' "$plist")"
if [[ ! "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] \
  || [ "$("$plistbuddy" -c 'Print :CFBundleIdentifier' "$plist")" != net.gwsapp.businesssuite ]; then
  echo "Expected the main GWS app with an X.Y.Z version." >&2
  exit 1
fi
executable="$("$plistbuddy" -c 'Print :CFBundleExecutable' "$plist")"
if [ "$(lipo -archs "$app/Contents/MacOS/$executable")" != arm64 ]; then
  echo "Expected an Apple silicon (arm64) build." >&2
  exit 1
fi
if [ -e "$output" ] || [ -L "$output" ]; then
  echo "Output already exists: $output" >&2
  exit 1
fi

verify_app() {
  /usr/bin/codesign --verify --deep --strict "$1"
  local details
  details="$(/usr/bin/codesign -dv --verbose=4 "$1" 2>&1)"
  if ! grep -Fxq "Authority=$GWS_MAC_APP_IDENTITY" <<<"$details" \
    || ! grep -Eq 'flags=.*\(.*runtime' <<<"$details"; then
    echo "Expected a hardened-runtime signature from $GWS_MAC_APP_IDENTITY on $1" >&2
    return 1
  fi
}

verify_app "$app"
work="$(mktemp -d "${TMPDIR:-/tmp}/gws-mac-release.XXXXXX")"
trap 'rm -rf "$work"' EXIT
root="$work/Applications"
mkdir "$root"
/usr/bin/ditto "$app" "$root/GWS Business Suite.app"
GWS_WORKSPACE_SIGN_IDENTITY="$GWS_MAC_APP_IDENTITY" \
  bash "$script_dir/install-gws-workspaces.sh" "$root/GWS Business Suite.app" "$root" --no-register
for bundle in "$root"/*.app; do verify_app "$bundle"; done

components="$work/components.plist"
pkgbuild --analyze --root "$root" "$components"
for index in 0 1 2 3 4; do
  "$plistbuddy" -c "Delete :$index:BundleIsRelocatable" "$components" 2>/dev/null || true
  "$plistbuddy" -c "Add :$index:BundleIsRelocatable bool false" "$components"
done
pkgbuild --root "$root" --component-plist "$components" --install-location /Applications \
  --identifier net.gwsapp.businesssuite.installer --version "$version" \
  --sign "$GWS_MAC_INSTALLER_IDENTITY" "$work/$asset"

notary_result="$(xcrun notarytool submit "$work/$asset" --keychain-profile "$GWS_MAC_NOTARY_PROFILE" --wait --output-format json)"
if [ "$(plutil -extract status raw -o - - <<<"$notary_result")" != Accepted ]; then
  echo "$notary_result" >&2
  exit 1
fi
xcrun stapler staple "$work/$asset"
xcrun stapler validate "$work/$asset"
pkgutil --check-signature "$work/$asset"
spctl --assess --type install "$work/$asset"

mkdir -p "$2"
mv -n "$work/$asset" "$output"
test ! -e "$work/$asset"
echo "Prepared $output for GitHub release mac-v$version."
