#!/usr/bin/env bash

set -uo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"

# Git hooks launched from a GUI (VS Code, Xcode, a Git client) inherit a bare login PATH -
# typically /usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin - not the interactive shell's. npm,
# docker and git live in /usr/local/bin so they resolve there, but a Homebrew dotnet lives in
# /opt/homebrew/bin and does not, so the pre-push hook failed four checks with a bare
# "dotnet: command not found" while the same script passed in a terminal. Resolve dotnet from
# the usual install locations ourselves rather than depending on the caller's environment.
ensure_dotnet_on_path() {
  if command -v dotnet >/dev/null 2>&1; then
    return 0
  fi

  local candidate
  for candidate in \
    "${DOTNET_ROOT:-}" \
    /opt/homebrew/bin \
    /usr/local/share/dotnet \
    "$HOME/.dotnet" \
    /usr/local/bin
  do
    if [ -n "$candidate" ] && [ -x "$candidate/dotnet" ]; then
      PATH="$candidate:$PATH"
      export PATH
      return 0
    fi
  done

  echo "verify-release: 'dotnet' not found on PATH and not in any known install location." >&2
  echo "  PATH was: $PATH" >&2
  echo "  If dotnet is installed elsewhere, export DOTNET_ROOT to the directory containing it." >&2
  return 1
}

# --deployed-only needs no SDK (it only makes HTTP requests), so it must not fail on a machine or
# runner without dotnet.
case " $* " in
  *" --deployed-only "*) ;;
  *) ensure_dotnet_on_path || exit 1 ;;
esac
base_url=""
public_base_url=""
output_path=""
require_clean=false
skip_tests=false
install_playwright_deps=false
deployed_only=false
server_only=false
full=false
with_app=false
fast=false
test_filter=""

usage() {
  sed -n '2,80p' "$0" | sed -n '/^# Usage:/,/^$/p' | sed 's/^# \{0,1\}//'
}

# Usage:
#   ./scripts/verify-release.sh [--base-url https://admin.example.com]
#       [--public-base-url https://example.com] [--output artifacts/release-readiness/report.md]
#       [--require-clean] [--install-playwright-deps] [--skip-tests] [--deployed-only]
#       [--server-only] [--full] [--with-app] [--fast] [--filter <dotnet-test-filter>]
#
# --fast (16-12-26, Grant): local pre-push gate for `dev`. Runs every static/build check
# (breakpoint lint, whitespace, compose, restore, vulnerability audit, Release build, and Mac
# Release build when the branch touches the Mac app) plus the repo-wide guard tests and any
# --filter tests for the area changed, instead of duplicating the 10-minute full 6,100+ test
# suite that CI (`ci.yml`) runs once on `dev` before promoting to `main`.
#
# Default (since 12-11-26, also what --server-only means): restore, audit and build the test
# project, which references every server and shared project, then run the full suite - exactly
# CI's gate (ci.yml, on every push to dev). The native MAUI app isn't part of the server deploy (clients.yml builds and
# package-audits it), and building every platform of it, one project at a time, took 35-50
# minutes from a cold start locally and collided with `open gws` building the same folders.
#
# Mac app check: on a Mac, when this branch changes the app or a project it uses (App, Application,
# Domain, OllamaKit, SentinelAgentKit: committed but unpushed, staged, unstaged or new), the app is
# built for Mac Catalyst in Release for arm64, as clients.yml's Native Clients job builds it, but
# without the slow AOT step. Release is what compiles the XAML (XamlC): the Debug build used until
# 30-11-26 let "local:CommandMenu.Item" through, and Native Clients failed on every push for a day.
# The installer (`open gws`) builds in its own copy of the sources since 12-11-26, so Release folders
# here no longer mix into it. --with-app forces it.
#
# --full: the old whole-solution Release build (every MAUI platform, single-threaded) instead.
#
# Cheap checks (breakpoint lint, whitespace, compose) run first, so a slip fails in seconds.
#
# --deployed-only: run ONLY the deployed endpoint checks (needs --base-url and/or
# --public-base-url) - no restore, build, tests or local lint. deploy.yml uses it after a deploy;
# the code was already built and tested by the same workflow's test job. Each deployed check then
# retries for about a minute, since it runs right after the container swap (a cold app or the
# CDN can briefly answer 502/524 for a release that is fine).
#
# Runs privacy-safe local release gates and, when --base-url/--public-base-url are supplied,
# deployed endpoint checks. --base-url hits the admin app's own health/login surface;
# --public-base-url is a separate host (this app serves a second, unauthenticated public site
# by Host header - see Program.cs's IsPublicHost) and exercises real page-rendering (CMS/wiki
# content) rather than just a health probe, so a broken feature deep in the app that doesn't
# happen to touch DB/Ollama/backup health checks still has a chance of being caught here. The
# Markdown report contains statuses and durations only; command output remains in an
# automatically removed temporary directory and is printed only when a check fails.

while (($# > 0)); do
  case "$1" in
    --base-url)
      base_url="${2:-}"
      shift 2
      ;;
    --public-base-url)
      public_base_url="${2:-}"
      shift 2
      ;;
    --output)
      output_path="${2:-}"
      shift 2
      ;;
    --require-clean)
      require_clean=true
      shift
      ;;
    --skip-tests)
      skip_tests=true
      shift
      ;;
    --install-playwright-deps)
      install_playwright_deps=true
      shift
      ;;
    --deployed-only)
      deployed_only=true
      shift
      ;;
    --server-only)
      server_only=true
      shift
      ;;
    --full)
      full=true
      shift
      ;;
    --with-app)
      with_app=true
      shift
      ;;
    --fast)
      fast=true
      shift
      ;;
    --filter)
      test_filter="${2:-}"
      shift 2
      ;;
    --help|-h)
      usage
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

if [[ -n "$base_url" ]]; then
  base_url="${base_url%/}"
  if [[ ! "$base_url" =~ ^https:// ]] \
      && [[ ! "$base_url" =~ ^http://(127\.0\.0\.1|localhost)(:[0-9]+)?$ ]]; then
    echo "--base-url must use HTTPS unless it targets localhost." >&2
    exit 2
  fi
fi

if [[ -n "$public_base_url" ]]; then
  public_base_url="${public_base_url%/}"
  if [[ ! "$public_base_url" =~ ^https:// ]] \
      && [[ ! "$public_base_url" =~ ^http://(127\.0\.0\.1|localhost)(:[0-9]+)?$ ]]; then
    echo "--public-base-url must use HTTPS unless it targets localhost." >&2
    exit 2
  fi
fi

if [[ "$deployed_only" == true && -z "$base_url" && -z "$public_base_url" ]]; then
  echo "--deployed-only needs --base-url and/or --public-base-url." >&2
  exit 2
fi

if [[ -z "$output_path" ]]; then
  timestamp="$(date -u +%Y%m%dT%H%M%SZ)"
  output_path="$repo_root/artifacts/release-readiness/release-$timestamp.md"
elif [[ "$output_path" != /* ]]; then
  output_path="$repo_root/$output_path"
fi

mkdir -p "$(dirname "$output_path")"
temp_dir="$(mktemp -d)"
trap 'rm -rf "$temp_dir"' EXIT
rows_file="$temp_dir/rows.md"
failed=0

slugify() {
  printf '%s' "$1" | tr '[:upper:] ' '[:lower:]-' | tr -cd 'a-z0-9_-'
}

run_check() {
  local name="$1"
  shift
  local log_file="$temp_dir/$(slugify "$name").log"
  local started ended elapsed
  started="$(date +%s)"
  echo "Checking: $name"
  if "$@" >"$log_file" 2>&1; then
    status="PASS"
  else
    status="FAIL"
    failed=1
    echo "Failed: $name" >&2
    tail -80 "$log_file" >&2
  fi
  ended="$(date +%s)"
  elapsed=$((ended - started))
  printf '| %s | %s | %ss |\n' "$name" "$status" "$elapsed" >>"$rows_file"
}

check_clean_worktree() {
  [[ -z "$(git status --porcelain=v1 --untracked-files=all)" ]]
}

check_http_200() {
  local url="$1"
  local code
  code="$(curl --silent --show-error --location --output /dev/null --write-out '%{http_code}' \
    --connect-timeout 10 --max-time 30 "$url")"
  [[ "$code" == "200" ]]
}

# --deployed-only runs straight after the container swap: retry a while before calling it failed.
check_http_200_with_retry() {
  local url="$1"
  local attempt
  for attempt in 1 2 3 4 5 6 7 8 9 10 11 12; do
    if check_http_200 "$url"; then
      return 0
    fi
    echo "Attempt $attempt: $url not 200 yet; retrying in 5s."
    sleep 5
  done
  check_http_200 "$url"
}

# A static script must answer 200 as JavaScript itself - no redirects followed, since a missing
# file redirects to the login page, which answers 200.
check_script_asset() {
  local url="$1"
  local attempts=1
  local result
  [[ "$deployed_only" == true ]] && attempts=12
  for ((i = 1; i <= attempts; i++)); do
    result="$(curl --silent --show-error --output /dev/null --write-out '%{http_code} %{content_type}' \
      --connect-timeout 10 --max-time 30 "$url" || true)"
    if [[ "$result" == 200\ *javascript* ]]; then
      return 0
    fi
    echo "Attempt $i: $url answered '$result', not a 200 script."
    ((i < attempts)) && sleep 5
  done
  return 1
}

cd "$repo_root"
commit="$(git rev-parse --verify HEAD 2>/dev/null || printf 'unknown')"
branch="$(git branch --show-current 2>/dev/null || printf 'detached')"
worktree_state="Clean"
if [[ -n "$(git status --porcelain=v1 --untracked-files=all)" ]]; then
  worktree_state="Modified"
fi

http_check=check_http_200
if [[ "$deployed_only" == true ]]; then
  # Local gates skipped (the deploy workflow's test job already ran them on this commit).
  http_check=check_http_200_with_retry
else
# -c Release: GwsBusinessSuite.App's MacCatalyst RuntimeIdentifiers are genuinely
# configuration-dependent (see its own csproj comment - Release gets both maccatalyst-x64 and
# maccatalyst-arm64, any other configuration gets only the host RID). A configuration-less
# restore evaluates as Debug and never fetches maccatalyst-x64 on this arm64 machine, so the
# "Release build" step below (which does pass -c Release, and passes --no-restore to reuse this
# step's output) then fails with NETSDK1047 on a truly clean obj/ - confirmed reproducible on a
# fresh checkout, not just a stale-cache artifact. Matching the configuration here avoids that.
# dotnet restore has no -c/--configuration switch (confirmed: MSB1001 "Unknown switch") -
# Configuration is an MSBuild property, so it must go through -p: instead.
run_check "Responsive breakpoint lint" python3 scripts/check-responsive-breakpoints.py
run_check "Patch whitespace" git diff --check
run_check "Docker Compose rendering" docker compose config --quiet

build_target="tests/GwsBusinessSuite.Tests/GwsBusinessSuite.Tests.csproj"
build_parallelism=()
if [[ "$full" == true ]]; then
  build_target="GwsBusinessSuite.slnx"
  # The whole solution keeps building one project at a time, as it always has.
  build_parallelism=(-m:1)
fi
run_check "Restore" dotnet restore "$build_target" -p:Configuration=Release
run_check "Dependency vulnerability audit" \
  dotnet list "$build_target" package --vulnerable --include-transitive --no-restore
# RunAOTCompilation=false: GwsBusinessSuite.App's Android target defaults to AOT compilation in
# Release config, which needs a separate set of per-architecture AOT cross-compiler runtime packs
# that neither this CI image nor a fresh local machine has installed by default (confirmed: even
# after installing the android workload, Microsoft.NETCore.App.Runtime.AOT.Cross.android-* still
# can't be resolved) - clients.yml's own Android publish step already disables it for the exact
# same reason. This whole-solution build only needs to prove the code compiles, not produce an
# AOT-optimized binary, so disabling it here carries no real cost.
# ValidateXcodeVersion=false: this whole-solution build's only job for the iOS/MacCatalyst TFMs
# is proving the code compiles - real mobile release builds (with the correct pinned Xcode and
# actual signing) happen separately in clients.yml's macOS job. This script itself only ever
# runs on ubuntu-latest in CI (see ci.yml/deploy.yml), where those TFMs are excluded from
# GwsBusinessSuite.App's TargetFrameworks entirely (its .csproj conditions them out on Linux) -
# so this flag is a no-op there. It only takes effect on a local macOS dev machine, where it
# stops an installed-Xcode-vs-required-Xcode mismatch (e.g. a newer Xcode beta than the current
# .NET workload's pinned version) from blocking every push for a reason that has nothing to do
# with the actual code change being verified.
# EnableCodeSigning=false: for the same "just prove it compiles" reason, iOS/MacCatalyst codesign
# is skipped too - clients.yml's macOS job already does this for its own maccatalyst build
# (`-p:EnableCodeSigning=false`) for the same underlying reason. Confirmed needed on a machine
# where this repo's location (~/Desktop, under iCloud Drive's "Desktop & Documents Folders" sync -
# see GwsBusinessSuite.App.csproj's StripICloudExtendedAttributesFromAppBundle target) causes
# codesign to intermittently refuse a freshly-built net10.0-ios .app bundle ("resource fork,
# Finder information, or similar detritus not allowed") even after that target strips the
# offending extended attributes - skipping codesigning here sidesteps the race entirely, and
# costs nothing since this build's output is never run or distributed.
run_check "Release build" \
  dotnet build "$build_target" -c Release --no-restore --disable-build-servers ${build_parallelism[@]+"${build_parallelism[@]}"} -p:RunAOTCompilation=false -p:ValidateXcodeVersion=false -p:EnableCodeSigning=false

# The Mac app, only when this branch touches it or what it builds on (see the header).
app_changes() {
  {
    git diff --name-only "@{upstream}...HEAD" 2>/dev/null || git diff --name-only origin/main...HEAD 2>/dev/null || true
    git diff --name-only
    git diff --name-only --cached
    git ls-files --others --exclude-standard
  } | grep -E '^src/GwsBusinessSuite\.(App|Application|Domain|OllamaKit|SentinelAgentKit)/' >/dev/null
  # Not grep -q: it stops reading at the first match, the git commands still writing get SIGPIPE,
  # and pipefail turns that into 141, "no app changes". That skipped the Mac build exactly when
  # app files had uncommitted changes and anything was listed after them (29-11-26).
}
if [[ "$(uname -s)" == "Darwin" && "$full" != true ]] && { [[ "$with_app" == true ]] || app_changes; }; then
  run_check "Mac app build (Release, as CI)" \
    dotnet build src/GwsBusinessSuite.App/GwsBusinessSuite.App.csproj -f net10.0-maccatalyst -c Release \
      -p:GwsClientTargetFramework=net10.0-maccatalyst -p:RuntimeIdentifier=maccatalyst-arm64 -p:RunAOTCompilation=false \
      --nologo -v quiet -p:ValidateXcodeVersion=false -p:EnableCodeSigning=false
elif [[ "$full" != true ]]; then
  printf '| Mac app build (Release, as CI) | NOT RUN (no app changes, or not a Mac) | 0s |\n' >>"$rows_file"
fi

if [[ "$install_playwright_deps" == true ]]; then
  # This step normally finishes in well under a minute, but its underlying `apt-get install`
  # (from --with-deps) has been observed to hang completely silently for 30+ minutes in CI with
  # no error and no further output - almost certainly a stalled package mirror or an unanswered
  # interactive prompt, not anything this app's own code can control. Bounding it turns a
  # multi-hour silent hang (blocking every subsequent deploy until someone notices and manually
  # cancels the run) into a fast, clear, retryable failure instead.
  # A stalled mirror has also failed the gate outright (2026-10-26, the apt step cut off by the
  # timeout mid-download on the same runner image that had just passed), so it gets one more try
  # before it fails.
  # apt settings for this install, on runners with passwordless sudo (CI): a stalled mirror
  # connection is dropped after 30 s and retried by apt itself, rather than sitting until the
  # timeout below; and an apt-get that finds another one running waits for the lock.
  if sudo -n true 2>/dev/null; then
    printf '%s\n' 'Acquire::http::Timeout "30";' 'Acquire::https::Timeout "30";' 'Acquire::Retries "3";' \
      'DPkg::Lock::Timeout "180";' | sudo -n tee /etc/apt/apt.conf.d/99gws-release-gate >/dev/null || true
  fi
  # When the timeout stops an attempt, the apt-get Playwright started as root keeps running (timeout
  # can't signal a root process) and holds the package lock, so the retry failed at once on the lock
  # (07-11-26, b360926). Stop it, let dpkg finish what it was doing, and repair before trying again.
  stop_leftover_apt() {
    sudo -n true 2>/dev/null || return 0
    sudo -n pkill -TERM -x apt-get 2>/dev/null || true
    local waited=0
    while (pgrep -x apt-get || pgrep -x dpkg) >/dev/null && ((waited < 60)); do
      sleep 2
      waited=$((waited + 2))
    done
    sudo -n dpkg --configure -a >/dev/null 2>&1 || true
  }
  install_playwright() {
    local attempt
    for attempt in 1 2; do
      if timeout 300 pwsh tests/GwsBusinessSuite.Tests/bin/Release/net10.0/playwright.ps1 install --with-deps chromium; then
        return 0
      fi
      echo "Playwright browser install attempt $attempt failed or timed out."
      stop_leftover_apt
    done
    return 1
  }
  run_check "Playwright browser install" install_playwright
fi

if [[ "$skip_tests" == true ]]; then
  printf '| Full automated suite | NOT RUN | 0s |\n' >>"$rows_file"
elif [[ "$fast" == true ]]; then
  guard_filter="FullyQualifiedName~DesignSystemGuardTests|FullyQualifiedName~DesignSystemDocsTests|FullyQualifiedName~RazorTemplateGuardTests|FullyQualifiedName~DockerfileProjectsTests|FullyQualifiedName~CssClassReferenceTests|FullyQualifiedName~MigrationTests"
  combined_filter="$guard_filter"
  if [[ -n "$test_filter" ]]; then
    combined_filter="${guard_filter}|${test_filter}"
  fi
  run_check "Fast guard and targeted suite" \
    dotnet test tests/GwsBusinessSuite.Tests/GwsBusinessSuite.Tests.csproj \
      -c Release --no-build --disable-build-servers -m:1 \
      --filter "$combined_filter" \
      --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none
else
  # Supplying a running audit target opts into real responsive gates, not report-only checks.
  # --blame-hang-timeout: a single stuck test (seen 2026-10-18: a run sat 70+ minutes on one
  # test) fails within 5 minutes, naming the test, instead of holding the deploy until the job
  # timeout. The whole suite takes about 3.5 minutes. No memory dump - just the name.
  hang_timeout=5m
  if [[ -n "${GWS_AUDIT_ADMIN_BASE:-}" ]]; then
    export GWS_AUDIT_ENFORCE=1
    # The audit is one test that loads about 100 pages on each of 12 device sizes (about
    # 20 minutes at the default parallelism), so 5 minutes killed it every time (04-12-26).
    hang_timeout=45m
  fi
  test_args=(
    test tests/GwsBusinessSuite.Tests/GwsBusinessSuite.Tests.csproj
    -c Release --no-build --disable-build-servers -m:1
    --blame-hang --blame-hang-timeout "$hang_timeout" --blame-hang-dump-type none
  )
  if [[ -n "$test_filter" ]]; then
    test_args+=(--filter "$test_filter")
  fi
  run_check "Full automated suite" dotnet "${test_args[@]}"
fi

if [[ -n "${GWS_AUDIT_ADMIN_BASE:-}" && "$skip_tests" != true ]]; then
  printf '| Responsive audit gates | ENFORCED in automated suite | - |\n' >>"$rows_file"
else
  printf '| Responsive audit gates | NOT RUN (target absent or tests skipped) | - |\n' >>"$rows_file"
fi

if [[ "$require_clean" == true ]]; then
  run_check "Clean working tree" check_clean_worktree
fi
fi

if [[ -n "$base_url" ]]; then
  run_check "Deployed liveness" "$http_check" "$base_url/health/live"
  run_check "Deployed readiness" "$http_check" "$base_url/health/ready"
  run_check "Deployed login surface" "$http_check" "$base_url/admin/login"
  # Every button on the site depends on this script; a build without it (18-10-26) still passed
  # the health checks above while nothing on any page could be clicked.
  run_check "Deployed Blazor script" check_script_asset "$base_url/_framework/blazor.web.js"
else
  printf '| Deployed liveness | NOT RUN | 0s |\n' >>"$rows_file"
  printf '| Deployed readiness | NOT RUN | 0s |\n' >>"$rows_file"
  printf '| Deployed login surface | NOT RUN | 0s |\n' >>"$rows_file"
  printf '| Deployed Blazor script | NOT RUN | 0s |\n' >>"$rows_file"
fi

if [[ -n "$public_base_url" ]]; then
  # Deliberately not a /health endpoint - the public site is routed by Host header to an
  # entirely separate code path (CMS page lookup + render), so this actually exercises a real
  # feature rather than a liveness probe that would pass even if that path were broken.
  run_check "Deployed public homepage" "$http_check" "$public_base_url/"
else
  printf '| Deployed public homepage | NOT RUN | 0s |\n' >>"$rows_file"
fi

overall="PASS"
if ((failed != 0)); then
  overall="FAIL"
elif [[ "$deployed_only" == true ]]; then
  # Only deployed checks were in scope, and they all passed.
  overall="PASS (deployed checks only)"
elif [[ "$skip_tests" == true || "$fast" == true || -z "$base_url" || -z "$public_base_url" ]]; then
  overall="PARTIAL"
fi

cat >"$output_path" <<EOF
# GWS release verification

- Generated (UTC): $(date -u +%Y-%m-%dT%H:%M:%SZ)
- Commit: \`$commit\`
- Branch: \`$branch\`
- Working tree: **$worktree_state**
- Overall: **$overall**
- Deployed target: $(if [[ -n "$base_url" ]]; then printf '`%s`' "$base_url"; else printf 'Not supplied'; fi)
- Deployed public target: $(if [[ -n "$public_base_url" ]]; then printf '`%s`' "$public_base_url"; else printf 'Not supplied'; fi)

The report intentionally contains no command output, credentials, prompts, imported content,
or private application data. Failed command output was shown only in the invoking terminal.

| Check | Status | Duration |
| --- | --- | ---: |
$(cat "$rows_file")
EOF

echo "Release verification: $overall"
echo "Report: $output_path"
exit "$failed"
