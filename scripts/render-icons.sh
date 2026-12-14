#!/bin/bash
# Renders every app icon from the SVG sources in branding/icons (04-12-26, slate blue design kit):
#   - the five standalone Mac workspace apps (scripts/workspace-icons/*.icns)
#   - the Windows app's Sentinel and Kanban icons (Platforms/Windows/WorkspaceIcons/*.ico)
#   - the Sentinel menu bar app (SentinelMenuBar AppIcon.appiconset)
#   - the Sentinel web clipper extension (extensions/sentinel-web-clipper/icons)
#   - the installed web app / home screen icons and favicon.png (wwwroot)
# The main Mac app's icon is MAUI's own (src/GwsBusinessSuite.App/Resources/AppIcon), built from SVG.
# Uses the headless Chromium Playwright installs (no extra tools); run from the repo root.
set -euo pipefail
cd "$(dirname "$0")/.."
SRC=branding/icons
CHROME=$(ls -d "$HOME"/Library/Caches/ms-playwright/chromium_headless_shell-*/chrome-headless-shell-mac-*/chrome-headless-shell 2>/dev/null | tail -1)
[ -x "$CHROME" ] || { echo "Headless Chromium not found; run the Playwright install the tests use first." >&2; exit 1; }
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

# render <svg> <size> <out.png>
render() {
  local svg size out html
  svg=$(cd "$(dirname "$1")" && pwd)/$(basename "$1"); size=$2; out=$3
  html="$WORK/page-$RANDOM.html"
  printf '<!doctype html><html><body style="margin:0;background:transparent"><img src="file://%s" width="%s" height="%s" style="display:block"></body></html>' "$svg" "$size" "$size" > "$html"
  "$CHROME" --headless --disable-gpu --hide-scrollbars --default-background-color=00000000 \
    --window-size="$size,$size" --screenshot="$out" "file://$html" >/dev/null 2>&1
  [ -s "$out" ] || { echo "Rendering $1 at $size failed" >&2; exit 1; }
}

# icns <svg> <out.icns>
icns() {
  local set="$WORK/$(basename "$1" .svg).iconset"
  mkdir -p "$set"
  for s in 16 32 128 256 512; do
    render "$1" "$s" "$set/icon_${s}x${s}.png"
    render "$1" "$((s * 2))" "$set/icon_${s}x${s}@2x.png"
  done
  iconutil -c icns "$set" -o "$2"
}

for app in kanban overwatch sentinel world-news threat-intel; do
  icns "$SRC/$app.svg" "scripts/workspace-icons/$app.icns"
done

# The Windows app's Sentinel and Kanban shortcuts and windows (14-12-26), as .ico (Pillow).
for app in kanban sentinel; do
  render "$SRC/$app.svg" 256 "$WORK/$app-256.png"
  python3 -c 'import sys; from PIL import Image; Image.open(sys.argv[1]).save(sys.argv[2], sizes=[(s, s) for s in (16, 24, 32, 48, 64, 128, 256)])' \
    "$WORK/$app-256.png" "src/GwsBusinessSuite.App/Platforms/Windows/WorkspaceIcons/$app.ico"
done

MENU=src/GwsBusinessSuite.SentinelMenuBar/Assets.xcassets/AppIcon.appiconset
for s in 16 32 64 128 256 512 1024; do render "$SRC/sentinel.svg" "$s" "$MENU/Icon$s.png"; done

for s in 16 32 48 128; do render "$SRC/web-clipper.svg" "$s" "extensions/sentinel-web-clipper/icons/icon-$s.png"; done

# The web app: rounded for the manifest's "any" icons, full-bleed for maskable and Apple's home screen
# (both crop to their own shape; maskable keeps the mark inside the centre 80%).
APPICONS=src/GwsBusinessSuite.Web/wwwroot/img/app-icons
variant() { sed -e "s/__RX__/$2/" -e "s/__SCALE__/$3/" "$SRC/gws-app.svg" > "$WORK/$1.svg"; }
variant any 112 4.4; variant bleed 0 3.4; variant touch 0 4.2
render "$WORK/any.svg" 192 "$APPICONS/icon-192.png"
render "$WORK/any.svg" 512 "$APPICONS/icon-512.png"
render "$WORK/bleed.svg" 192 "$APPICONS/icon-maskable-192.png"
render "$WORK/bleed.svg" 512 "$APPICONS/icon-maskable-512.png"
render "$WORK/touch.svg" 180 "$APPICONS/apple-touch-icon.png"
render src/GwsBusinessSuite.Web/wwwroot/favicon.svg 32 src/GwsBusinessSuite.Web/wwwroot/favicon.png
echo "Icons rendered."
