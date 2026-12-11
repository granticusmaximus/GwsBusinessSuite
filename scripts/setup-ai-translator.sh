#!/usr/bin/env bash
# SUPERSEDED 10-12-26: LibreTranslate now runs beside the app on the web droplet (docker-compose.yml,
# service "libretranslate"), with 3 GB and 17 languages; here it had 1.4 GB and swapped all day. Keep this
# only to recreate the old setup; once the web droplet's copy answers, stop this one:
#   docker rm -f libretranslate   (on the AI droplet)
# Sets up LibreTranslate (free, open-source machine translation, AGPL) on the AI droplet, for World
# News headlines (05-12-26): the language model managed a few dozen reports a day against 26,000
# arriving; machine translation does a headline in a fraction of a second on CPU.
#
#   scp scripts/setup-ai-translator.sh root@<ai-droplet>:/root/gws-ai/
#   ssh root@<ai-droplet> 'bash /root/gws-ai/setup-ai-translator.sh <private-ip>'
#
# Reach the AI droplet through the web droplet (ssh -J root@<web droplet> root@<ai-droplet>).
# Safe to run again: it replaces the container.
#
# Memory is the limit: the droplet has 8 GB and Ollama may use 7. The container gets a hard 1.4 GB cap
# with no swap, so it can never push Ollama into swap (that once slowed it to 0.1 tokens a second), and
# loads only the busiest languages (most of World News' foreign reports). Other languages keep the
# language model. It listens on the private address only; the droplet's DOCKER-USER chain already lets
# only the web droplet reach any container.
set -euo pipefail

PRIVATE_IP="${1:?usage: setup-ai-translator.sh <private-ip>}"
PORT="${GWS_TRANSLATOR_PORT:-5000}"
# Busiest languages in World News over 72 h on 05-12-26: Spanish, Chinese, Korean, Arabic, Japanese,
# German, Portuguese, French.
LANGUAGES="${GWS_TRANSLATOR_LANGUAGES:-en,es,zh,ko,ar,ja,de,pt,fr}"
MEMORY="${GWS_TRANSLATOR_MEMORY:-1400m}"
IMAGE="libretranslate/libretranslate:latest"

available_mb=$(awk '/MemAvailable/ { print int($2 / 1024) }' /proc/meminfo)
running=$(docker ps -q -f name='^libretranslate$' || true)
if [[ -z "$running" && "$available_mb" -lt 1500 ]]; then
  echo "Only ${available_mb} MB of memory is available; LibreTranslate needs about 1.4 GB. Not installing." >&2
  exit 1
fi

docker pull "$IMAGE"
docker rm -f libretranslate >/dev/null 2>&1 || true
docker volume create gws-libretranslate >/dev/null
docker run -d --name libretranslate --restart unless-stopped \
  -p "${PRIVATE_IP}:${PORT}:5000" \
  --memory "$MEMORY" --memory-swap "$MEMORY" --cpus 1.5 \
  -v gws-libretranslate:/home/libretranslate/.local \
  -e LT_LOAD_ONLY="$LANGUAGES" \
  -e LT_UPDATE_MODELS=true \
  -e LT_DISABLE_WEB_UI=true \
  -e LT_THREADS=2 \
  "$IMAGE"

echo "Waiting for LibreTranslate to download its language models and start (several minutes the first time)..."
for _ in $(seq 1 120); do
  if curl -fsS -m 5 "http://${PRIVATE_IP}:${PORT}/languages" >/dev/null 2>&1; then
    echo "LibreTranslate is up on ${PRIVATE_IP}:${PORT}:"
    curl -fsS -m 5 "http://${PRIVATE_IP}:${PORT}/languages" | tr ',' '\n' | grep -o '"code":"[^"]*"' | tr '\n' ' '
    echo
    curl -fsS -m 30 -X POST "http://${PRIVATE_IP}:${PORT}/translate" -H 'Content-Type: application/json' \
      -d '{"q":"Hola mundo","source":"es","target":"en","format":"text"}'
    echo
    docker stats --no-stream libretranslate
    exit 0
  fi
  if [[ "$(docker inspect -f '{{.State.Restarting}}' libretranslate 2>/dev/null)" == "true" ]]; then
    echo "LibreTranslate keeps restarting (out of memory?):" >&2
    docker logs --tail 30 libretranslate >&2
    exit 1
  fi
  sleep 10
done
echo "LibreTranslate didn't answer within 20 minutes:" >&2
docker logs --tail 30 libretranslate >&2
exit 1
