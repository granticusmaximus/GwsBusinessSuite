#!/usr/bin/env bash
# GWS automatic Mac update (04-12-26, Grant): keeps every installed GWS app (GWS Business Suite,
# the four workspace apps and Sentinel Menu Bar) on what's deployed, with no `open gws`.
#
# A LaunchAgent (net.gwsapp.businesssuite.autoupdate, installed by install-gws-mac.sh) runs this
# every few minutes. It follows origin/main, the code production runs, in its own clean worktree
# (SOURCE below), so your checkout and its uncommitted work are never touched or installed.
# When origin/main has Mac changes it waits until no GWS app is open, then installs them; while
# one is open it says once, in a notification, that an update is ready. It never quits an app.
#
#   gws-auto-update.sh            one pass (what the agent runs)
#   touch "$SUPPORT_DIR/auto-update-off"   pause automatic updates; delete the file to resume
set -uo pipefail
export PATH="/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:$HOME/.dotnet:/usr/bin:/bin:/usr/sbin:/sbin"

MAIN_REPO="__MAIN_REPO__"
SUPPORT_DIR="$HOME/Library/Application Support/GWS Business Suite"
SOURCE="$HOME/Library/Caches/gws-business-suite-source"
LOG="$HOME/Library/Logs/GWS Business Suite/auto-update.log"
LOCK="$SUPPORT_DIR/auto-update.lock"
NOTIFIED="$SUPPORT_DIR/auto-update-notified"
INSTALLED="$SUPPORT_DIR/auto-update-installed"
export GWS_AUTO_UPDATE=1

mkdir -p "$SUPPORT_DIR" "$(dirname "$LOG")"
log() { printf '%s %s\n' "$(date '+%d-%m-%y %H:%M:%S')" "$*" >> "$LOG"; }
notify() { /usr/bin/osascript -e "display notification \"$1\" with title \"GWS Business Suite\"" >/dev/null 2>&1 || true; }

[ -e "$SUPPORT_DIR/auto-update-off" ] && exit 0
# One pass at a time: a build can outlast the agent's interval. A lock older than an hour is stale.
if ! mkdir "$LOCK" 2>/dev/null; then
  [ -n "$(find "$LOCK" -maxdepth 0 -mmin +60 2>/dev/null)" ] && rm -rf "$LOCK" && mkdir "$LOCK" 2>/dev/null || exit 0
fi
trap 'rm -rf "$LOCK"' EXIT

[ -d "$MAIN_REPO/.git" ] || { log "The repo at $MAIN_REPO is gone; nothing to update from."; exit 0; }

# The deployed code. Fetching is read-only for your checkout; the worktree shares its objects.
if ! git -C "$MAIN_REPO" fetch --quiet origin main 2>>"$LOG"; then log "Couldn't reach GitHub; trying again next time."; exit 0; fi
TARGET="$(git -C "$MAIN_REPO" rev-parse origin/main)"
if [ ! -d "$SOURCE/.git" ] && [ ! -f "$SOURCE/.git" ]; then
  log "Creating the update source at $SOURCE ($TARGET)."
  git -C "$MAIN_REPO" worktree prune
  git -C "$MAIN_REPO" worktree add --quiet --detach "$SOURCE" "$TARGET" 2>>"$LOG" || { log "Couldn't create the update source."; exit 0; }
elif [ "$(git -C "$SOURCE" rev-parse HEAD)" != "$TARGET" ]; then
  # Only changed files are rewritten (fresh times), which is what the installer's check compares.
  git -C "$SOURCE" checkout --quiet --force --detach "$TARGET" 2>>"$LOG" || { log "Couldn't move the update source to $TARGET."; exit 0; }
  log "Update source moved to $TARGET."
fi

INSTALLER="$SOURCE/scripts/install-gws-mac.sh"
[ -f "$INSTALLER" ] || exit 0
/bin/bash "$INSTALLER" --check >/dev/null 2>&1
[ $? -eq 10 ] || { rm -f "$NOTIFIED"; exit 0; }

# An update is waiting. Install only when no GWS app is open, so nothing closes mid-task.
if /usr/bin/pgrep -f "/GWS [^/]*\.app/Contents/MacOS/" >/dev/null 2>&1; then
  if [ "$(cat "$NOTIFIED" 2>/dev/null)" != "$TARGET" ]; then
    notify "An update is ready. Quit GWS Business Suite and it installs by itself."
    printf '%s' "$TARGET" > "$NOTIFIED"
    log "Update ready ($TARGET); waiting for the GWS apps to close."
  fi
  exit 0
fi

log "Installing $TARGET..."
if /bin/bash "$INSTALLER" >> "$LOG" 2>&1; then
  rm -f "$NOTIFIED"
  # The Dock keeps old icons until it reloads; restart it only when an icon changed.
  PREVIOUS="$(cat "$INSTALLED" 2>/dev/null)"
  if [ -z "$PREVIOUS" ] || git -C "$SOURCE" diff --name-only "$PREVIOUS" "$TARGET" -- scripts/workspace-icons src/GwsBusinessSuite.App/Resources/AppIcon src/GwsBusinessSuite.SentinelMenuBar/Assets.xcassets 2>/dev/null | grep -q .; then
    /usr/bin/killall Dock >/dev/null 2>&1 || true
  fi
  printf '%s' "$TARGET" > "$INSTALLED"
  log "Installed $TARGET."
  notify "Updated to the latest version. Open it as usual."
else
  log "Install of $TARGET failed; it's tried again next time (see above)."
fi
