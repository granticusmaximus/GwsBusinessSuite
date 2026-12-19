#!/usr/bin/env bash
# Installs GWS Business Suite for Mac (and the Sentinel menu-bar companion) as real apps in
# /Applications, so they open from Spotlight, Launchpad, Finder or the Dock like any other app.
# Rebuilds from this repo first when the source has changed since the installed copy was built.
#
#   ./scripts/install-gws-mac.sh             build if needed and install
#   ./scripts/install-gws-mac.sh --open      ...then open the app (what `open gws` runs)
#   ./scripts/install-gws-mac.sh --relaunch  ...quit the running app first and reopen it after
#                                            (what "Check for Updates..." runs, via GWS Updater)
#   ./scripts/install-gws-mac.sh --check     only report whether an update is waiting (exit 10 if so)
#
# Local ad-hoc builds only (no Apple Developer signing): a locally built app carries no quarantine
# flag, so Gatekeeper opens it without prompts. See the Aug 2026 keychain note in the plan files
# for why the app isn't provisioned.
set -euo pipefail

# Started from the app (Check for Updates...), this runs with a GUI app's minimal PATH: add the
# usual dotnet / Homebrew locations.
export PATH="/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:$HOME/.dotnet:$PATH"

# -P: the real folder, not a symlink to it (the repo moved out of iCloud to ~/Developer on 30-10-26,
# leaving a link at the old path). MSBuild builds through a symlink with mixed paths, and its
# incremental clean then deletes outputs it has just written (CS0006: ref/...OllamaKit.dll missing).
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd -P)"
CONFIGURATION="Release"
APP_NAME="GWS Business Suite"
MENU_PROJECT_DIR="$REPO_ROOT/src/GwsBusinessSuite.SentinelMenuBar"
# The installer builds from its own copy of the sources, with its own bin/obj (12-11-26). Building
# in the repo shared src/*/bin/Release with every other Release build (the release check, a manual
# build): twice on 12-11-26 one wrote those folders mid-install and the app crashed at launch in
# load_aot_module (mixed AOT images).
BUILD_ROOT="$HOME/Library/Caches/gws-business-suite-build"
BUILD_PROJECTS="GwsBusinessSuite.App GwsBusinessSuite.Application GwsBusinessSuite.Domain GwsBusinessSuite.OllamaKit GwsBusinessSuite.SentinelAgentKit GwsBusinessSuite.SentinelMenuBar"
LSREGISTER="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
# The helper behind the app's "Check for Updates..." (see scripts/gws-updater.applescript). It has
# to live outside a temp folder for macOS to route its gws-update:// links to it.
SUPPORT_DIR="$HOME/Library/Application Support/GWS Business Suite"
UPDATER_APP="$SUPPORT_DIR/GWS Updater.app"
UPDATER_SOURCE="$REPO_ROOT/scripts/gws-updater.applescript"
UPDATE_LOG="$HOME/Library/Logs/GWS Business Suite/update.log"

OPEN_AFTER="false"
RELAUNCH="false"
CHECK_ONLY="false"
for arg in "$@"; do
  case "$arg" in
    --open) OPEN_AFTER="true" ;;
    --relaunch) RELAUNCH="true"; OPEN_AFTER="true" ;;
    --check) CHECK_ONLY="true" ;;
    *) echo "Unknown option: $arg" >&2; exit 2 ;;
  esac
done

case "$(uname -m)" in
  arm64) ARCH="arm64" ;;
  x86_64) ARCH="x64" ;;
  *) echo "Unsupported Mac architecture: $(uname -m)" >&2; exit 1 ;;
esac

if [ -w /Applications ]; then INSTALL_DIR="/Applications"; else INSTALL_DIR="$HOME/Applications"; mkdir -p "$INSTALL_DIR"; fi
INSTALLED_APP="$INSTALL_DIR/$APP_NAME.app"
INSTALLED_MENU="$INSTALL_DIR/Sentinel Menu Bar.app"
BUILT_APP="$BUILD_ROOT/src/GwsBusinessSuite.App/bin/$CONFIGURATION/net10.0-maccatalyst/maccatalyst-$ARCH/$APP_NAME.app"

# Copies what the Mac builds need into BUILD_ROOT. Times are kept and bin/obj are left alone, so
# the build there stays incremental; --delete drops files removed from the repo.
mirror_sources() {
  mkdir -p "$BUILD_ROOT/src" "$BUILD_ROOT/ollama"
  cp -p "$REPO_ROOT/Directory.Build.props" "$REPO_ROOT/.editorconfig" "$BUILD_ROOT/"
  rsync -a --delete "$REPO_ROOT/ollama/" "$BUILD_ROOT/ollama/"
  for project in $BUILD_PROJECTS; do
    [ -d "$REPO_ROOT/src/$project" ] || continue
    rsync -a --delete --exclude bin --exclude obj "$REPO_ROOT/src/$project/" "$BUILD_ROOT/src/$project/"
  done
}

# Xcode 27 is newer than the .NET workload's pinned Xcode; the workload still builds with it.
VALIDATE_XCODE="true"
case "$(xcodebuild -version 2>/dev/null | awk 'NR == 1 { print $2 }')" in
  27.*) VALIDATE_XCODE="false" ;;
esac

# True when any source file under $1 is newer than $2 (or $2 doesn't exist).
sources_newer_than() {
  local source_dir="$1" stamp="$2"
  [ ! -e "$stamp" ] && return 0
  find "$source_dir" \( -path "$source_dir/bin" -o -path "$source_dir/obj" \) -prune -o \
    -type f -newer "$stamp" -print -quit | grep -q .
}

# One install at a time (11-12-26). `open gws`, Check for Updates... and the auto-update agent all
# build in BUILD_ROOT and each starts by deleting the app's obj folder, so two at once broke each
# other ("main.arm64.mm" missing) or could install a mixed bundle. A second install waits, then
# checks again, and usually finds the first one already installed what it would have. The lock
# holds the owner's pid, so one left by a killed install is cleared.
INSTALL_LOCK="$SUPPORT_DIR/install.lock"
release_install_lock() { rm -rf "$INSTALL_LOCK"; }
if [ "$CHECK_ONLY" != "true" ]; then
  mkdir -p "$SUPPORT_DIR"
  waited=0
  until mkdir "$INSTALL_LOCK" 2>/dev/null; do
    holder="$(cat "$INSTALL_LOCK/pid" 2>/dev/null || true)"
    if [ -n "$holder" ] && ! kill -0 "$holder" 2>/dev/null; then rm -rf "$INSTALL_LOCK"; continue; fi
    if [ -z "$holder" ] && [ -n "$(find "$INSTALL_LOCK" -maxdepth 0 -mmin +2 2>/dev/null)" ]; then rm -rf "$INSTALL_LOCK"; continue; fi
    [ "$waited" -eq 0 ] && echo "Another GWS install is running (they build in the same folder); waiting for it to finish..."
    waited=$((waited + 5))
    if [ "$waited" -ge 2700 ]; then echo "Still waiting after 45 minutes; try again later." >&2; exit 1; fi
    sleep 5
  done
  echo "$$" > "$INSTALL_LOCK/pid"
  trap release_install_lock EXIT
fi

# The app and the projects it is built from: a change in Application or OllamaKit is an update too.
app_needs_update="false"
for project in GwsBusinessSuite.App GwsBusinessSuite.Application GwsBusinessSuite.Domain GwsBusinessSuite.OllamaKit GwsBusinessSuite.SentinelAgentKit; do
  if sources_newer_than "$REPO_ROOT/src/$project" "$INSTALLED_APP/Contents/Info.plist"; then app_needs_update="true"; break; fi
done

workspaces_need_update="false"
for title in Sentinel Kanban Overwatch "World News" "Threat Intelligence"; do
  stamp="$INSTALL_DIR/GWS $title.app/Contents/Info.plist"
  if [ ! -f "$stamp" ] || [ "$INSTALLED_APP/Contents/Info.plist" -nt "$stamp" ] \
    || [ "$REPO_ROOT/scripts/install-gws-workspaces.sh" -nt "$stamp" ] \
    || [ -n "$(find "$REPO_ROOT/scripts/workspace-icons" -name '*.icns' -newer "$stamp" -print -quit)" ]; then
    workspaces_need_update="true"
    break
  fi
done

if [ "$CHECK_ONLY" = "true" ]; then
  if [ "$app_needs_update" = "true" ] || [ "$workspaces_need_update" = "true" ]; then echo "An update is waiting to be installed."; exit 10; fi
  echo "GWS Business Suite is up to date."
  exit 0
fi

# An install this account doesn't own (one run with sudo, 17-12-26) can't be replaced: rm -rf then
# printed a "Permission denied" line for every file after a full build. Stop before building.
foreign_owned=()
for bundle in "$INSTALLED_APP" "$INSTALLED_MENU" "$INSTALL_DIR"/GWS\ {Sentinel,Kanban,Overwatch,World\ News,Threat\ Intelligence}.app; do
  if [ -e "$bundle" ] && [ -n "$(find "$bundle" ! -user "$(id -u)" -print -quit 2>/dev/null)" ]; then
    foreign_owned+=("$bundle")
  fi
done
if [ "${#foreign_owned[@]}" -gt 0 ]; then
  echo "These installed apps belong to another account (probably installed with sudo), so they can't be replaced:" >&2
  printf '  %s\n' "${foreign_owned[@]}" >&2
  echo "Give them back to $(id -un), then run this again:" >&2
  printf '  sudo chown -R %s:staff' "$(id -un)" >&2
  printf ' "%s"' "${foreign_owned[@]}" >&2
  echo >&2
  exit 1
fi

if [ "$app_needs_update" = "true" ]; then
  for title in Sentinel Kanban Overwatch "World News" "Threat Intelligence"; do
    workspace_app="$INSTALL_DIR/GWS $title.app"
    if /usr/bin/pgrep -f "$workspace_app/Contents/MacOS/" >/dev/null; then
      echo "Quit GWS $title before updating the apps, then run the installer again." >&2
      exit 1
    fi
  done
fi

if [ "$RELAUNCH" = "true" ]; then
  # Ask the running app to quit: it treats SIGTERM as a normal Quit (AppDelegate). A signal rather
  # than an Apple event, so macOS doesn't ask for permission to control the app. Last resort after
  # 30 seconds: force it, or the reinstall below would replace a running app.
  pkill -TERM -f "$APP_NAME.app/Contents/MacOS" >/dev/null 2>&1 || true
  for _ in $(seq 1 30); do
    pgrep -f "$APP_NAME.app/Contents/MacOS" >/dev/null 2>&1 || break
    sleep 1
  done
  pkill -KILL -f "$APP_NAME.app/Contents/MacOS" >/dev/null 2>&1 || true
fi

# (Re)builds GWS Updater when its source, or this repo's location, changed since it was built.
install_updater() {
  local stamp="$UPDATER_APP/Contents/Resources/gws-repo-root"
  if [ -d "$UPDATER_APP" ] && [ ! "$UPDATER_SOURCE" -nt "$stamp" ] && [ "$(cat "$stamp" 2>/dev/null)" = "$REPO_ROOT" ]; then
    return 0
  fi
  echo "Installing the GWS Updater helper..."
  mkdir -p "$SUPPORT_DIR"
  local work
  work="$(mktemp -d)"
  # Fills in the paths as AppleScript string literals (backslashes and quotes escaped), with a
  # literal replace - awk's gsub would treat '&' and '\' in a path specially.
  SCRIPT_PATH="$REPO_ROOT/scripts/install-gws-mac.sh" LOG_PATH="$UPDATE_LOG" /usr/bin/awk '
    function esc(text,   out, i, c) {
      out = ""
      for (i = 1; i <= length(text); i++) { c = substr(text, i, 1); if (c == "\\" || c == "\"") out = out "\\"; out = out c }
      return out
    }
    function rep(line, key, value,   i) {
      while ((i = index(line, key)) > 0) line = substr(line, 1, i - 1) value substr(line, i + length(key))
      return line
    }
    { print rep(rep($0, "__INSTALL_SCRIPT__", esc(ENVIRON["SCRIPT_PATH"])), "__LOG_FILE__", esc(ENVIRON["LOG_PATH"])) }' \
    "$UPDATER_SOURCE" > "$work/gws-updater.applescript"
  /usr/bin/osacompile -o "$work/GWS Updater.app" "$work/gws-updater.applescript"
  local plist="$work/GWS Updater.app/Contents/Info.plist"
  /usr/libexec/PlistBuddy -c "Add :CFBundleIdentifier string net.gwsapp.businesssuite.updater" \
    -c "Add :LSUIElement bool true" \
    -c "Add :CFBundleURLTypes array" -c "Add :CFBundleURLTypes:0 dict" \
    -c "Add :CFBundleURLTypes:0:CFBundleURLName string net.gwsapp.businesssuite.update" \
    -c "Add :CFBundleURLTypes:0:CFBundleURLSchemes array" \
    -c "Add :CFBundleURLTypes:0:CFBundleURLSchemes:0 string gws-update" "$plist"
  printf '%s' "$REPO_ROOT" > "$work/GWS Updater.app/Contents/Resources/gws-repo-root"
  /usr/bin/codesign --force --sign - "$work/GWS Updater.app" >/dev/null 2>&1
  [ -d "$UPDATER_APP" ] && "$LSREGISTER" -u "$UPDATER_APP" >/dev/null 2>&1 || true
  rm -rf "$UPDATER_APP"
  /usr/bin/ditto "$work/GWS Updater.app" "$UPDATER_APP"
  rm -rf "$work"
  "$LSREGISTER" -f "$UPDATER_APP" >/dev/null 2>&1 || true
}
install_updater

if [ "$app_needs_update" = "true" ]; then
  echo "Building $APP_NAME ($CONFIGURATION)..."
  mirror_sources
  # Always a clean app build (12-11-26). Incrementally, a change in the app's own code re-trims
  # shared assemblies (Microsoft.CodeAnalysis) without recompiling the AOT code built against them
  # (Microsoft.CodeAnalysis.CSharp), and the app aborted at launch in load_aot_module ("a dependency
  # cannot be found or it is out of date"). The referenced projects stay incremental; ~2 minutes.
  rm -rf "$BUILD_ROOT/src/GwsBusinessSuite.App/bin/$CONFIGURATION" "$BUILD_ROOT/src/GwsBusinessSuite.App/obj/$CONFIGURATION"
  dotnet build "$BUILD_ROOT/src/GwsBusinessSuite.App/GwsBusinessSuite.App.csproj" \
    --framework net10.0-maccatalyst --configuration "$CONFIGURATION" --runtime "maccatalyst-$ARCH" \
    --nologo -v quiet -p:ValidateXcodeVersion="$VALIDATE_XCODE"
  echo "Installing to $INSTALLED_APP..."
  rm -rf "$INSTALLED_APP"
  # ditto keeps the bundle's signature and symlinks intact.
  /usr/bin/ditto "$BUILT_APP" "$INSTALLED_APP"
  # Fresh timestamp: the next check compares the source against this install.
  touch "$INSTALLED_APP/Contents/Info.plist"
  "$LSREGISTER" -f "$INSTALLED_APP" >/dev/null 2>&1 || true
else
  echo "$APP_NAME is already up to date in $INSTALL_DIR."
fi

# Automatic updates (04-12-26, Grant): a LaunchAgent runs gws-auto-update.sh every few minutes,
# installing what origin/main has once no GWS app is open (see that script). Its copy lives in
# SUPPORT_DIR with the main repo's path filled in. Run by the agent itself (GWS_AUTO_UPDATE=1), only
# the script is refreshed: reloading the agent would stop the very job running this install.
install_auto_update() {
  local label="net.gwsapp.businesssuite.autoupdate" main_repo script plist work
  main_repo="$(dirname "$(git -C "$REPO_ROOT" rev-parse --path-format=absolute --git-common-dir 2>/dev/null)")"
  [ -d "$main_repo/.git" ] || return 0
  script="$SUPPORT_DIR/gws-auto-update.sh"
  plist="$HOME/Library/LaunchAgents/$label.plist"
  work="$(mktemp)"
  MAIN="$main_repo" /usr/bin/awk '{ i = index($0, "__MAIN_REPO__"); if (i > 0) $0 = substr($0, 1, i - 1) ENVIRON["MAIN"] substr($0, i + 13); print }' \
    "$REPO_ROOT/scripts/gws-auto-update.sh" > "$work"
  mkdir -p "$SUPPORT_DIR" "$HOME/Library/LaunchAgents"
  cmp -s "$work" "$script" || { mv "$work" "$script"; chmod +x "$script"; }
  rm -f "$work"
  [ "${GWS_AUTO_UPDATE:-}" = "1" ] && return 0
  cat > "$plist.new" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>$label</string>
  <key>ProgramArguments</key><array><string>/bin/bash</string><string>$script</string></array>
  <key>StartInterval</key><integer>240</integer>
  <key>RunAtLoad</key><true/>
  <key>ProcessType</key><string>Background</string>
  <key>LowPriorityIO</key><true/>
  <key>Nice</key><integer>10</integer>
</dict></plist>
PLIST
  if cmp -s "$plist.new" "$plist" && launchctl print "gui/$(id -u)/$label" >/dev/null 2>&1; then rm -f "$plist.new"; return 0; fi
  mv "$plist.new" "$plist"
  launchctl bootout "gui/$(id -u)/$label" >/dev/null 2>&1 || true
  launchctl bootstrap "gui/$(id -u)" "$plist" && echo "Automatic updates are on (every 4 minutes, installed when the GWS apps are closed)."
}
install_auto_update

# Each copy has its own sandbox and web session, but uses the same server and account.
bash "$REPO_ROOT/scripts/install-gws-workspaces.sh" "$INSTALLED_APP" "$INSTALL_DIR"

# The menu-bar companion (optional: skipped quietly when its project or workload isn't there).
if [ -d "$MENU_PROJECT_DIR" ] && sources_newer_than "$MENU_PROJECT_DIR" "$INSTALLED_MENU/Contents/Info.plist"; then
  echo "Building the Sentinel menu-bar companion..."
  mirror_sources
  if dotnet build "$BUILD_ROOT/src/GwsBusinessSuite.SentinelMenuBar/GwsBusinessSuite.SentinelMenuBar.csproj" -c "$CONFIGURATION" --nologo -v quiet \
       -p:ValidateXcodeVersion=false -p:EnableCodeSigning=false; then
    built_menu="$(find "$BUILD_ROOT/src/GwsBusinessSuite.SentinelMenuBar/bin/$CONFIGURATION" -maxdepth 3 -name '*.app' -type d | head -1)"
    if [ -n "$built_menu" ]; then
      running_menu="false"
      if pgrep -f "Sentinel Menu Bar.app/Contents/MacOS" >/dev/null 2>&1 || pgrep -f "$(basename "$built_menu")/Contents/MacOS" >/dev/null 2>&1; then
        running_menu="true"
        pkill -f "Sentinel Menu Bar.app/Contents/MacOS" >/dev/null 2>&1 || true
      fi
      rm -rf "$INSTALLED_MENU"
      /usr/bin/ditto "$built_menu" "$INSTALLED_MENU"
      touch "$INSTALLED_MENU/Contents/Info.plist"
      "$LSREGISTER" -f "$INSTALLED_MENU" >/dev/null 2>&1 || true
      [ "$running_menu" = "true" ] && /usr/bin/open "$INSTALLED_MENU"
      echo "Installed the menu-bar companion to $INSTALLED_MENU."
    fi
  else
    echo "The menu-bar companion didn't build - skipped (the main app is installed)." >&2
  fi
fi

if [ "$OPEN_AFTER" = "true" ]; then
  echo "Opening $APP_NAME..."
  /usr/bin/open "$INSTALLED_APP"
fi
