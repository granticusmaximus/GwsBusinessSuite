#!/usr/bin/env bash
# Frees disk on the web droplet: Docker build cache past a cap, images nothing uses, old system
# journal and apt downloads. Shows what it would do unless given --apply.
#
# Runs ON the droplet. The deploy runs it with --apply after every successful release. By hand,
# from the repo:
#   ssh root@<droplet> 'bash -s -- --apply' < scripts/cleanup-server.sh
#
# Never touches: a running container or its image, the gwssuite-web images (the deploy keeps the
# release and its rollback copy), the .NET SDK base image, any volume unless named with
# --remove-volume, or anything inside the app's data and backups (the app runs its own retention:
# OperationalDataRetentionService, World News pruning and weekly VACUUM, BackupThinning).
#
# Why (10-12-26): the disk was 83% full. Docker's build cache held ~99 GB, because the deploy's
# `--reserved-space 8gb` is a floor to keep, not a ceiling, so the cache never shrank.
set -uo pipefail

APPLY=false
CACHE_CAP="${GWS_BUILD_CACHE_CAP:-10gb}"
CACHE_MAX_AGE="${GWS_BUILD_CACHE_MAX_AGE:-48h}"
CACHE_CLEAR_AT_PERCENT="${GWS_BUILD_CACHE_CLEAR_AT_PERCENT:-60}"
JOURNAL_CAP="${GWS_JOURNAL_CAP:-300M}"
MIN_IMAGE_AGE_HOURS=24
REMOVE_VOLUMES=()

usage() {
  sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//'
  echo
  echo "Options: --apply  --remove-volume NAME (repeatable)  --help"
}

while [ $# -gt 0 ]; do
  case "$1" in
    --apply) APPLY=true ;;
    --remove-volume) shift; REMOVE_VOLUMES+=("${1:?--remove-volume needs a name}") ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
  shift
done

say() { printf '%s\n' "$*"; }
# Runs a command with --apply; otherwise prints it.
run() {
  if $APPLY; then "$@" || say "  (failed, continuing: $*)"; else say "  would run: $*"; fi
}

docker_root=$(docker info --format '{{.DockerRootDir}}' 2>/dev/null || echo /var/lib/docker)
disk() { df -h "$docker_root" | awk 'NR==2 {print $3 " used, " $4 " free (" $5 ")"}'; }

say "Disk before: $(disk)"
$APPLY || say "Dry run: nothing is removed. Add --apply to clean up."

say ""
say "1. Docker build cache: capped at $CACHE_CAP, nothing unused for $CACHE_MAX_AGE, all of it past ${CACHE_CLEAR_AT_PERCENT}% disk"
# --max-used-space only counts cache records no other record shares. On 10-12-26 the cache held
# 128 GB, 114 GB of it shared, so the cap left it alone and the disk filled to 100% mid-deploy.
# The age filter removes shared records too, and a full clear is the backstop.
run docker builder prune -f --max-used-space "$CACHE_CAP"
run docker builder prune -af --filter "until=$CACHE_MAX_AGE"
used_percent=$(df -P "$docker_root" 2>/dev/null | awk 'NR==2 {gsub("%", "", $5); print $5}')
if [ -n "$used_percent" ] && [ "$used_percent" -ge "$CACHE_CLEAR_AT_PERCENT" ]; then
  say "Disk is ${used_percent}% full: clearing the whole build cache (the next build starts from scratch)."
  run docker builder prune -af
fi

say ""
say "2. Stopped containers, dangling images, unused networks"
run docker container prune -f
run docker image prune -f
run docker network prune -f

say ""
say "3. Images no container uses (older than ${MIN_IMAGE_AGE_HOURS} h; app and SDK images kept)"
in_use=$(docker ps -a --format '{{.Image}}' | xargs -r docker image inspect --format '{{.Id}}' 2>/dev/null | sort -u)
now=$(date +%s)
found=false
while read -r ref id created; do
  [ -z "$ref" ] && continue
  case "$ref" in
    gwssuite-web:*|mcr.microsoft.com/dotnet/*|"<none>:<none>") continue ;;
  esac
  full_id=$(docker image inspect --format '{{.Id}}' "$id" 2>/dev/null) || continue
  if printf '%s\n' "$in_use" | grep -qx "$full_id"; then continue; fi
  created_s=$(date -d "$created" +%s 2>/dev/null || echo "$now")
  [ $(( (now - created_s) / 3600 )) -lt "$MIN_IMAGE_AGE_HOURS" ] && continue
  found=true
  say "  unused: $ref"
  run docker rmi "$ref"
done < <(docker images --format '{{.Repository}}:{{.Tag}} {{.ID}} {{.CreatedAt}}' | awk '{print $1, $2, $3"T"$4}')
$found || say "  none"

say ""
say "4. Volumes no container uses (removed only when named with --remove-volume)"
in_use_volumes=$(docker ps -a --format '{{.Mounts}}' | tr ',' '\n' | sed 's/^ *//' | sort -u)
found=false
for volume in $(docker volume ls -q --filter dangling=true); do
  found=true
  size=$(du -sh "$(docker volume inspect -f '{{.Mountpoint}}' "$volume")" 2>/dev/null | cut -f1)
  say "  unused: $volume (${size:-?})"
done
$found || say "  none"
for volume in "${REMOVE_VOLUMES[@]+"${REMOVE_VOLUMES[@]}"}"; do
  if printf '%s\n' "$in_use_volumes" | grep -qx "$volume"; then
    say "  refusing to remove $volume: a container uses it"
    continue
  fi
  case "$volume" in
    *gwssuite-data|*gwssuite-backups) say "  refusing to remove $volume: it holds the app's data"; continue ;;
  esac
  run docker volume rm "$volume"
done

say ""
say "5. System journal (kept to $JOURNAL_CAP) and apt downloads"
if command -v journalctl >/dev/null 2>&1; then
  say "  journal now: $(journalctl --disk-usage 2>/dev/null | sed 's/.*take up //')"
  run journalctl --vacuum-size="$JOURNAL_CAP"
fi
command -v apt-get >/dev/null 2>&1 && run apt-get clean

say ""
say "Disk after: $(disk)"
