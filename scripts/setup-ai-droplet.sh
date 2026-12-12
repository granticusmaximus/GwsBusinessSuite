#!/usr/bin/env bash
# Sets up (or repairs) Ollama on the AI droplet, gws-ai: 4 vCPU, 8 GB RAM, no GPU (19-11-26).
# Safe to run again; each run makes the droplet match this file.
#
#   scp scripts/setup-ai-droplet.sh ollama/SentinelGPT.Modelfile root@<ai-droplet>:/root/gws-ai/
#   ssh root@<ai-droplet> 'bash /root/gws-ai/setup-ai-droplet.sh <ai-private-ip> [--prune]'
#
# What it fixes. On 19-11-26 Ollama answered nothing for hours: llama3.2 generated 0.1 tokens/s
# (normal is 10-20) because the service's MemoryHigh=5G sat below the model's real footprint
# (~6 GB with its repacked weights and mapped file), so the kernel throttled it 1.47 million times
# and pushed it into a full 4 GB swap. The web app's readiness check then failed and a deploy and
# its rollback were both refused.
#   1. Limits: no MemoryHigh (it throttles instead of failing), one hard MemoryMax of 7G, at most
#      512M of swap for Ollama (a model in swap is too slow to be useful; better to restart), and
#      vm.swappiness=10 so the rest of the box doesn't page the model out.
#   2. Models: only what fits in RAM. llama3.2 (chat, summaries), embeddinggemma (World News
#      headlines), and sentinelgpt rebuilt from the repo's profile on llama3.2 with an 8K
#      context. --prune removes anything else (gemma4 is 6.3 GB on an 8 GB box).
#      The web app sends the same context with every request (ContentStudio__ContextLength in
#      docker-compose.yml, 8192): a request with a different num_ctx makes Ollama reload the model.
#      Change all three together.
#   3. A watchdog on the droplet itself (the web app's watchdog only restarts a local container):
#      every minute it asks Ollama for its version; three misses in a row, or five minutes of
#      heavy memory stalls, restart it. At most one restart per 10 minutes, logged as
#      gws-ollama-watchdog in the journal.
#   4. Prompt cache (10-12-26). Ollama 0.40 runs llama.cpp's llama-server, which keeps the state of
#      past prompts in RAM to reuse their shared starts, up to 8192 MiB by default: more than the
#      7G limit with the ~3.6 GB chat runner and ~0.7 GB embedding runner loaded. Each new
#      background prompt added ~60-280 MiB until the kernel killed Ollama, about once an hour
#      (30 kills on 09/10-12-26). LLAMA_ARG_CACHE_RAM caps the cache at 1024 MiB.
#   5. Overnight model updates (12-12-26, SentinelGPT operator plan 1.5). The droplet never gets a new
#      model; its fixed set (llama3.2, and sentinelgpt rebuilt on it) updates itself at 03:30 UTC
#      (gws-ollama-update.timer), one model a night, only when ollama.com's public registry has a
#      newer build and the disk has room for a second copy plus 5 GB. Embedding models are pinned:
#      they update on both machines together from AI health. The web app sees the new digest and
#      lists the update on AI health and in admins' bells. Logged as gws-ollama-update.
set -euo pipefail

HOST_IP="${1:?usage: setup-ai-droplet.sh <ai-private-ip> [--prune]}"
PRUNE="${2:-}"
HERE="$(cd "$(dirname "$0")" && pwd)"
MODELFILE="$HERE/SentinelGPT.Modelfile"
OLLAMA_URL="http://$HOST_IP:11434"
KEEP_MODELS="llama3.2 embeddinggemma sentinelgpt"
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"

[ "$(id -u)" -eq 0 ] || { echo "Run as root." >&2; exit 1; }
[ -f "$MODELFILE" ] || { echo "Copy ollama/SentinelGPT.Modelfile next to this script first." >&2; exit 1; }
command -v ollama >/dev/null || { echo "Ollama isn't installed (curl -fsSL https://ollama.com/install.sh | sh)." >&2; exit 1; }

echo "== 1. Service limits"
DROPIN=/etc/systemd/system/ollama.service.d/gws.conf
mkdir -p "$(dirname "$DROPIN")"
[ -f "$DROPIN" ] && cp "$DROPIN" "$DROPIN.bak-$STAMP"
cat > "$DROPIN" <<EOF
[Service]
Environment=OLLAMA_HOST=$HOST_IP:11434
Environment=OLLAMA_KEEP_ALIVE=-1
Environment=OLLAMA_NUM_PARALLEL=1
Environment=OLLAMA_MAX_LOADED_MODELS=2
Environment=OLLAMA_CONTEXT_LENGTH=8192
Environment=LLAMA_ARG_CACHE_RAM=1024
MemoryHigh=infinity
MemoryMax=7G
MemorySwapMax=512M
CPUQuota=350%
TasksMax=512
OOMPolicy=stop
Restart=always
RestartSec=3
EOF
echo "vm.swappiness=10" > /etc/sysctl.d/99-gws-ai.conf
sysctl -q --system
systemctl daemon-reload
systemctl restart ollama
for _ in $(seq 1 30); do curl -sf -m 5 "$OLLAMA_URL/api/version" >/dev/null && break; sleep 2; done
curl -sf -m 5 "$OLLAMA_URL/api/version" >/dev/null || { echo "Ollama didn't come back after the restart." >&2; exit 1; }
export OLLAMA_HOST="$HOST_IP:11434"

echo "== 2. Models"
ollama pull llama3.2
ollama pull embeddinggemma
PROFILE="/tmp/SentinelGPT.gws-ai.Modelfile"
sed -e 's/^FROM .*/FROM llama3.2/' -e 's/^PARAMETER num_ctx .*/PARAMETER num_ctx 8192/' "$MODELFILE" > "$PROFILE"
ollama create sentinelgpt -f "$PROFILE"
rm -f "$PROFILE"
if [ "$PRUNE" = "--prune" ]; then
  ollama list | tail -n +2 | awk '{print $1}' | while IFS= read -r installed; do
    base="${installed%:latest}"
    case " $KEEP_MODELS " in *" $base "*) continue ;; esac
    echo "Removing $installed (doesn't fit this droplet's memory)"
    ollama rm "$installed" || true
  done
fi
# Loads the everyday model now, so the first request after setup doesn't wait for it. That's
# sentinelgpt, the model production asks for (04-12-26): loading llama3.2 as well starts a
# second ~3.5 GB runner of the same weights, and two of them don't fit under MemoryMax.
curl -sf -m 300 "$OLLAMA_URL/api/generate" -d '{"model":"sentinelgpt","keep_alive":-1}' >/dev/null || true

echo "== 3. Watchdog"
cat > /usr/local/bin/gws-ollama-watchdog <<EOF
#!/usr/bin/env bash
# Installed by setup-ai-droplet.sh. Restarts Ollama when it stops answering or is stalled on memory.
set -u
URL="$OLLAMA_URL/api/version"
EOF
cat >> /usr/local/bin/gws-ollama-watchdog <<'EOF'
STATE=/run/gws-ollama-watchdog
CG=/sys/fs/cgroup/system.slice/ollama.service
mkdir -p "$STATE"
count() { cat "$STATE/$1" 2>/dev/null || echo 0; }
now=$(date +%s)
last=$(count last-restart)

if curl -sf -m 10 "$URL" >/dev/null; then echo 0 > "$STATE/misses"; else echo $(( $(count misses) + 1 )) > "$STATE/misses"; fi
# "full avg60": the share of the last minute in which every Ollama task waited on memory.
full=$(awk '/^full/ { split($2, a, "="); printf "%d", a[2] }' "$CG/memory.pressure" 2>/dev/null || echo 0)
if [ "${full:-0}" -ge 10 ]; then echo $(( $(count stalls) + 1 )) > "$STATE/stalls"; else echo 0 > "$STATE/stalls"; fi

reason=""
[ "$(count misses)" -ge 3 ] && reason="no answer to 3 checks in a row"
[ "$(count stalls)" -ge 5 ] && reason="memory stalls ${full}% for 5 minutes"
if [ -n "$reason" ] && [ $(( now - last )) -ge 600 ]; then
  logger -t gws-ollama-watchdog "Restarting Ollama: $reason"
  echo "$now" > "$STATE/last-restart"
  echo 0 > "$STATE/misses"; echo 0 > "$STATE/stalls"
  systemctl restart ollama
fi
EOF
chmod 755 /usr/local/bin/gws-ollama-watchdog
cat > /etc/systemd/system/gws-ollama-watchdog.service <<'EOF'
[Unit]
Description=Restart Ollama when it stops answering (GWS)
After=ollama.service

[Service]
Type=oneshot
ExecStart=/usr/local/bin/gws-ollama-watchdog
EOF
cat > /etc/systemd/system/gws-ollama-watchdog.timer <<'EOF'
[Unit]
Description=Check Ollama every minute (GWS)

[Timer]
OnBootSec=3min
OnUnitActiveSec=1min
AccuracySec=5s

[Install]
WantedBy=timers.target
EOF
systemctl daemon-reload
systemctl enable --now gws-ollama-watchdog.timer

echo "== 4. Overnight model updates"
cat > /usr/local/bin/gws-ollama-update <<EOF
#!/usr/bin/env bash
# Installed by setup-ai-droplet.sh. One model update a night, never a new model, never embeddings.
set -u
export OLLAMA_HOST="$HOST_IP:11434"
EOF
cat >> /usr/local/bin/gws-ollama-update <<'EOF'
log() { logger -t gws-ollama-update "$*"; }
ollama list >/dev/null 2>&1 || { log "Ollama isn't answering; no update tonight."; exit 0; }
ollama list | tail -n +2 | awk '{print $1}' | while IFS= read -r model; do
  case "$model" in sentinelgpt*|*embed*) continue ;; esac
  repo="${model%%:*}"; tag="${model#*:}"; [ "$tag" = "$model" ] && tag=latest
  case "$repo" in */*) path="$repo" ;; *) path="library/$repo" ;; esac
  # A refusal (403/405/429) gives no digest: nothing more tonight, and no other route.
  remote=$(curl -sf -m 20 -H "Accept: application/vnd.docker.distribution.manifest.v2+json" \
    "https://registry.ollama.ai/v2/$path/manifests/$tag" | sha256sum | awk '{print $1}')
  [ -n "$remote" ] && [ "$remote" != "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" ] || continue
  local_id=$(ollama list | awk -v m="$model" '$1 == m {print $2}')
  case "$remote" in "$local_id"*) continue ;; esac
  model_kb=$(curl -sf -m 10 "http://$OLLAMA_HOST/api/tags" | python3 -c "import json,sys; d=json.load(sys.stdin); print(next((m['size']//1024 for m in d['models'] if m['name']==sys.argv[1]),0))" "$model")
  free_kb=$(df -Pk /usr/share/ollama 2>/dev/null | awk 'NR==2 {print $4}')
  if [ "${free_kb:-0}" -lt $(( ${model_kb:-0} + 5 * 1024 * 1024 )) ]; then
    log "$model has an update but the disk is short (${free_kb:-0} KB free); skipped."
    exit 0
  fi
  base_from=$(ollama show "$model" --modelfile 2>/dev/null | awk '/^FROM / {print $2; exit}')
  profile_from=$(ollama show sentinelgpt --modelfile 2>/dev/null | awk '/^FROM / {print $2; exit}')
  log "Updating $model (the registry has a newer build)."
  ollama pull "$model" || { log "Pulling $model failed."; exit 0; }
  if [ -n "$base_from" ] && [ "$base_from" = "$profile_from" ]; then
    ollama show sentinelgpt --modelfile | sed "s|^FROM .*|FROM $model|" > /tmp/gws-sentinelgpt.Modelfile
    ollama create sentinelgpt -f /tmp/gws-sentinelgpt.Modelfile && log "Rebuilt sentinelgpt on the new $model."
    rm -f /tmp/gws-sentinelgpt.Modelfile
    curl -sf -m 300 "http://$OLLAMA_HOST/api/generate" -d '{"model":"sentinelgpt","keep_alive":-1}' >/dev/null || true
  fi
  # One model a night.
  exit 0
done
EOF
chmod 755 /usr/local/bin/gws-ollama-update
cat > /etc/systemd/system/gws-ollama-update.service <<'EOF'
[Unit]
Description=One overnight model update (GWS)
After=ollama.service

[Service]
Type=oneshot
Nice=10
ExecStart=/usr/local/bin/gws-ollama-update
EOF
cat > /etc/systemd/system/gws-ollama-update.timer <<'EOF'
[Unit]
Description=Check for one model update each night (GWS)

[Timer]
OnCalendar=*-*-* 03:30:00 UTC
RandomizedDelaySec=15min

[Install]
WantedBy=timers.target
EOF
systemctl daemon-reload
systemctl enable --now gws-ollama-update.timer

echo "== Done"
ollama list
systemctl show ollama -p MemoryHigh -p MemoryMax -p MemorySwapMax --no-pager
systemctl list-timers gws-ollama-watchdog.timer gws-ollama-update.timer --no-pager | head -4
