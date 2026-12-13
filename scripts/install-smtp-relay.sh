#!/bin/bash
# Installs the Mac mail relay (scripts/smtp-relay-gate.py) as a LaunchAgent and offers it to the
# tailnet with Tailscale Serve (13-12-26). The GWS server sends its SMTP through it while
# DigitalOcean blocks mail ports on the droplet. Safe to run again.
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
LABEL="com.gws.smtp-relay"
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
PORT="${SMTP_RELAY_PORT:-1587}"
TAILSCALE="$(command -v tailscale || echo /Applications/Tailscale.app/Contents/MacOS/Tailscale)"

mkdir -p "$HOME/Library/LaunchAgents"
cat > "$PLIST.new" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
    <key>Label</key><string>$LABEL</string>
    <key>ProgramArguments</key>
    <array>
        <string>/usr/bin/python3</string>
        <string>$REPO_ROOT/scripts/smtp-relay-gate.py</string>
    </array>
    <key>EnvironmentVariables</key><dict><key>SMTP_RELAY_PORT</key><string>$PORT</string></dict>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><true/>
    <key>StandardOutPath</key><string>/tmp/gws-smtp-relay.log</string>
    <key>StandardErrorPath</key><string>/tmp/gws-smtp-relay.log</string>
</dict></plist>
PLIST
mv "$PLIST.new" "$PLIST"
launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
launchctl bootstrap "gui/$(id -u)" "$PLIST"

# Tailnet only: Tailscale Serve never exposes it to the internet (that would be Funnel).
"$TAILSCALE" serve --bg --tcp "$PORT" "tcp://127.0.0.1:$PORT"
echo "Mail relay running on 127.0.0.1:$PORT, offered to the tailnet on port $PORT."
