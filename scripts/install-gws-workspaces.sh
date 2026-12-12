#!/usr/bin/env bash
# Install independent sandboxed copies of an already-built GWS Mac application.
set -euo pipefail

if [ "$#" -lt 2 ] || [ "$#" -gt 3 ]; then
  echo "Usage: $0 SOURCE.app INSTALL_DIRECTORY [--no-register]" >&2
  exit 2
fi

source_app="$1"
install_dir="$2"
register="${3:-}"
if [ -n "$register" ] && [ "$register" != "--no-register" ]; then
  echo "Unknown option: $register" >&2
  exit 2
fi
script_dir="$(cd "$(dirname "$0")" && pwd -P)"
entitlements="$script_dir/../src/GwsBusinessSuite.App/Platforms/MacCatalyst/Entitlements.plist"
icons="$script_dir/workspace-icons"
plistbuddy="/usr/libexec/PlistBuddy"
lsregister="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
if [ ! -f "$source_app/Contents/Info.plist" ] || [ ! -d "$install_dir" ]; then
  echo "The built GWS app and installation directory must exist." >&2
  exit 1
fi
for key in sentinel kanban overwatch world-news threat-intel; do
  if [ ! -f "$icons/$key.icns" ]; then
    echo "Missing icon: $icons/$key.icns" >&2
    exit 1
  fi
done
/usr/bin/codesign --verify --deep --strict "$source_app"

needs_update() {
  local target="$1"
  [ ! -f "$target/Contents/Info.plist" ] \
    || [ "$source_app/Contents/Info.plist" -nt "$target/Contents/Info.plist" ] \
    || [ "$0" -nt "$target/Contents/Info.plist" ] \
    || [ -n "$(find "$icons" -name '*.icns' -newer "$target/Contents/Info.plist" -print -quit)" ]
}

validate_target() {
  local key="$1" title="$2"
  local target="$install_dir/GWS $title.app"
  local bundle_id="net.gwsapp.businesssuite.workspace.$key"
  local current_id
  if [ -L "$target" ]; then
    echo "Refusing to replace a symlink: $target" >&2
    return 1
  fi
  if [ -e "$target" ]; then
    current_id="$("$plistbuddy" -c 'Print :CFBundleIdentifier' "$target/Contents/Info.plist")"
    if [ "$current_id" != "$bundle_id" ]; then
      echo "Refusing to replace an unrelated application: $target" >&2
      return 1
    fi
    if needs_update "$target" && /usr/bin/pgrep -f "$target/Contents/MacOS/" >/dev/null; then
      echo "Quit GWS $title before updating it, then run the installer again." >&2
      return 1
    fi
  fi
}

install_workspace() (
  local key="$1" title="$2"
  local target="$install_dir/GWS $title.app"
  local bundle_id="net.gwsapp.businesssuite.workspace.$key"
  local work="" built plist
  local backup_moved="false"
  cleanup() {
    if [ "$backup_moved" = "true" ] && [ ! -e "$target" ]; then
      if ! mv "$work/previous.app" "$target"; then
        echo "Could not restore the previous app; it remains at $work/previous.app." >&2
        return
      fi
    fi
    [ -z "$work" ] || rm -rf "$work"
  }
  trap cleanup EXIT

  validate_target "$key" "$title"
  if ! needs_update "$target"; then
    if [ "$register" != "--no-register" ]; then "$lsregister" -f "$target"; fi
    return 0
  fi

  work="$(mktemp -d "$install_dir/.gws-workspace.XXXXXX")"
  built="$work/GWS $title.app"
  /usr/bin/ditto "$source_app" "$built"
  /usr/bin/xattr -cr "$built"
  plist="$built/Contents/Info.plist"
  "$plistbuddy" -c "Set :CFBundleIdentifier $bundle_id" "$plist"
  "$plistbuddy" -c "Set :CFBundleName GWS $title" "$plist"
  if "$plistbuddy" -c 'Print :CFBundleDisplayName' "$plist" >/dev/null 2>&1; then
    "$plistbuddy" -c "Set :CFBundleDisplayName GWS $title" "$plist"
  else
    "$plistbuddy" -c "Add :CFBundleDisplayName string GWS $title" "$plist"
  fi
  # Each app gets its own icon. The asset catalog's "appicon" would win over CFBundleIconFile,
  # so the name is removed and the file is named instead.
  /bin/cp "$icons/$key.icns" "$built/Contents/Resources/workspace.icns"
  if "$plistbuddy" -c 'Print :CFBundleIconName' "$plist" >/dev/null 2>&1; then
    "$plistbuddy" -c 'Delete :CFBundleIconName' "$plist"
  fi
  if "$plistbuddy" -c 'Print :CFBundleIconFile' "$plist" >/dev/null 2>&1; then
    "$plistbuddy" -c 'Set :CFBundleIconFile workspace' "$plist"
  else
    "$plistbuddy" -c 'Add :CFBundleIconFile string workspace' "$plist"
  fi
  if "$plistbuddy" -c 'Print :CFBundleURLTypes' "$plist" >/dev/null 2>&1; then
    "$plistbuddy" -c 'Delete :CFBundleURLTypes' "$plist"
  fi
  "$plistbuddy" -c 'Add :CFBundleURLTypes array' "$plist"
  "$plistbuddy" -c 'Add :CFBundleURLTypes:0 dict' "$plist"
  "$plistbuddy" -c 'Add :CFBundleURLTypes:0:CFBundleTypeRole string Viewer' "$plist"
  "$plistbuddy" -c "Add :CFBundleURLTypes:0:CFBundleURLName string $bundle_id" "$plist"
  "$plistbuddy" -c 'Add :CFBundleURLTypes:0:CFBundleURLSchemes array' "$plist"
  "$plistbuddy" -c "Add :CFBundleURLTypes:0:CFBundleURLSchemes:0 string gws-workspace-$key" "$plist"
  /usr/bin/plutil -convert xml1 -o "$work/entitlements.plist" "$entitlements"
  if [ -n "${GWS_WORKSPACE_SIGN_IDENTITY:-}" ]; then
    /usr/bin/codesign --force --sign "$GWS_WORKSPACE_SIGN_IDENTITY" --options runtime \
      --entitlements "$work/entitlements.plist" --timestamp "$built"
  else
    /usr/bin/codesign --force --sign - --entitlements "$work/entitlements.plist" --timestamp=none "$built"
  fi
  /usr/bin/codesign --verify --deep --strict "$built"
  if [ -d "$target" ]; then
    mv "$target" "$work/previous.app"
    backup_moved="true"
  fi
  if ! mv "$built" "$target"; then
    echo "Could not install GWS $title." >&2
    return 1
  fi
  touch "$target/Contents/Info.plist"
  if [ "$register" != "--no-register" ]; then "$lsregister" -f "$target"; fi
  echo "Installed GWS $title."
)

validate_target sentinel Sentinel
validate_target kanban Kanban
validate_target overwatch Overwatch
validate_target world-news "World News"
validate_target threat-intel "Threat Intelligence"

install_workspace sentinel Sentinel
install_workspace kanban Kanban
install_workspace overwatch Overwatch
install_workspace world-news "World News"
install_workspace threat-intel "Threat Intelligence"
