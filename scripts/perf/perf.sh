#!/usr/bin/env bash
# What everyday work takes on small machines, and how that changes over time: time, the host's CPU, what it allocates, its SQL and
# its memory, for seeding, editing, the admin, the site's pages and previews, search, images, starting and doing nothing. The site,
# the admin and the CMS are one process: the benchmark site (scripts/perf/site/Bench.Site, Release, in Production), on a pinned
# public-domain corpus, in containers with a small machine's cores and memory. What each action does and how to read the numbers:
# docs/perf/actions.md.
#
#   scripts/perf/perf.sh                                # every profile, three rounds each on an empty database
#   scripts/perf/perf.sh run tiny small                 # some profiles
#   scripts/perf/perf.sh run small-slow                 # any profile with 40 % of its CPU, as an old or a shared processor has
#   scripts/perf/perf.sh run vps-large                  # the base site plus 4 800 pages, always one round
#   scripts/perf/perf.sh run vps --project ../my-site   # a real site (a folder with aronia.json), its own packages and its seed
#   scripts/perf/perf.sh run --save "Before the fix"    # keep the results in docs/perf/history/ and write docs/perf/trend.md again
#   scripts/perf/perf.sh compare <a.json> <b.json>      # what changed between two results
#   scripts/perf/perf.sh trend                          # write docs/perf/trend.md from docs/perf/history/
#
#   tiny     SQLite, 1 core, 256 MB. The goal: it is reported, and may fail
#   small    SQLite, 1 core, 384 MB
#   vps      Postgres and the host on the same 2 cores, 1 GB together (448 MB and 576 MB), and at most
#            16 connections (with 65, the default before #184, Postgres is killed for memory)
#   desktop  Postgres and the host without limits
#
#   -large after any profile adds the large site's 4 800 pages and is always one round; -slow gives 40 % of its CPU.
#
# Options: --rounds 3, --project <folder>, --save <label>, --only <text> (actions whose name has it; the ones
# that make the content always run). Environment: PERF_IDLE (seconds watched doing nothing, 10), PERF_PORT
# (5217; the next two are Postgres' and the probe's), PERF_DOTNET (none; settings for the host, as in
# "DOTNET_GCConserveMemory=9 DOTNET_GCgen0size=..."), PERF_POSTGRES (none; as in "jit=off shared_buffers=32MB"),
# PERF_CONNECTIONS (the profile's; the host's Postgres pool), PERF_IMAGE,
# PERF_SKIP_BUILD=1 reuses the published host and CLI, PERF_KEEP=1 keeps the databases.
#
# Needs podman (or docker), Node and Linux's cgroup v2. Results in artifacts/perf/<time>/ (a JSON file per profile, summary.md, the
# hosts' logs). A saved result names the processor, not the machine. Exit code: 0 done, 1 an action failed in a profile that must
# work, 2 the harness failed (or the pinned site changed). Containers are named aronia-perf-<pid>-*; everything it starts is removed
# on exit. Run it with nothing else running: times are only as steady as the machine is quiet.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
# release.sh copies the helper beside perf.sh; an older benchy layout without it still runs with PERF_SKIP_BUILD=1.
if [[ -f "$ROOT/scripts/build-retry.sh" ]]; then
  source "$ROOT/scripts/build-retry.sh"
elif [[ "${PERF_SKIP_BUILD:-0}" == 1 ]]; then
  build_retry() {
    local dir="$1" log="$2"
    shift 2
    (cd "$dir" && "$@") >"$log" 2>&1
  }
else
  echo "perf.sh needs $ROOT/scripts/build-retry.sh to build; copy it beside scripts/perf." >&2
  exit 2
fi
export PERF_ROOT="$ROOT" PERF_CALLER="$PWD"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
case "${1:-run}" in
  compare | trend) exec node --no-warnings "$ROOT/scripts/perf/report.mjs" "$@" ;;
  run) [[ $# -gt 0 ]] && shift ;;
esac

PROJECT=""
for ((i = 1; i <= $#; i++)); do
  [[ "${!i}" == --project ]] && { j=$((i + 1)); PROJECT="$(cd "${!j}" && pwd)"; }
done
OUT="$ROOT/artifacts/perf"
export PERF_WORK="$OUT/$(date +%Y%m%d-%H%M%S)" PERF_CONTAINER="aronia-perf-$$" PERF_PROJECT="$PROJECT"
export PERF_APP="$OUT/host" PERF_CLI="$OUT/cli" PERF_PROBE="$OUT/probe"
PERF_CONTAINER_CLI="$(command -v podman || command -v docker || true)"
export PERF_CONTAINER_CLI
[[ -n "$PERF_CONTAINER_CLI" ]] || { echo "It needs podman or docker." >&2; exit 2; }
NODE_PID=""

cleanup() {
  local status=$?
  trap - EXIT INT TERM
  set +e
  if [[ -n "$NODE_PID" ]]; then
    # Its children too (a podman run, the CLI), or one of them can start a container after the removal below.
    pkill -TERM -P "$NODE_PID" 2>/dev/null
    kill "$NODE_PID" 2>/dev/null && wait "$NODE_PID" 2>/dev/null
    sleep 1
  fi
  "$PERF_CONTAINER_CLI" rm -f -v "$PERF_CONTAINER-host" "$PERF_CONTAINER-pg" >/dev/null 2>&1
  if [[ "${PERF_KEEP:-0}" != 1 ]] && ! rm -rf "$PERF_WORK"/data-* 2>/dev/null; then
    # With docker the host's files are root's.
    "$PERF_CONTAINER_CLI" run --rm -v "$PERF_WORK:/work" --entrypoint sh "${PERF_IMAGE:-mcr.microsoft.com/dotnet/aspnet:10.0}" -c 'rm -rf /work/data-*'
  fi
  exit $status
}
trap cleanup EXIT INT TERM
mkdir -p "$PERF_WORK"

publish() { # <project> <folder>
  if [[ "${PERF_SKIP_BUILD:-0}" == 1 && -d "$2" ]]; then return; fi
  echo "Publishing $(basename "$1") (Release)"
  rm -rf "$2"
  # Lock files of its own: a newer SDK would otherwise write the committed ones again.
  build_retry "$ROOT" "$PERF_WORK/build.log" dotnet publish "$1" -c Release -o "$2" -p:NuGetLockFilePath=obj/perf.packages.lock.json -nologo -v q -clp:ErrorsOnly \
    || { tail -30 "$PERF_WORK/build.log" >&2; exit 2; }
}
publish "$ROOT/scripts/perf/probe" "$PERF_PROBE"
publish "$ROOT/src/Aronia.Cli" "$PERF_CLI"
if [[ -n "$PROJECT" ]]; then
  HOST="$(node -p 'JSON.parse(require("fs").readFileSync(process.argv[1], "utf8")).dev?.host ?? ""' "$PROJECT/aronia.json")"
  [[ -n "$HOST" ]] || { echo "$PROJECT/aronia.json names no dev.host, the host project to publish." >&2; exit 2; }
  # A real site's host makes its own first token (bootstrap-token), as the starter's does.
  PERF_APP="$OUT/project-host" PERF_DLL="$(basename "$HOST").dll"
  export PERF_BOOTSTRAP_DLL="$PERF_DLL"
  publish "$PROJECT/$HOST" "$PERF_APP"
else
  PERF_DLL=Bench.Site.dll
  export PERF_BOOTSTRAP_DLL="$PERF_DLL"
  publish "$ROOT/scripts/perf/site/Bench.Site" "$PERF_APP"
fi
# The host that made the first token is the site itself: Bench.Site handles bootstrap-token too.
export PERF_BOOTSTRAP="$PERF_APP" PERF_APP PERF_DLL
# A release from before the Razor front end (preview.4) has no Aronia.Razor.dll: the CMS alone.
if [[ ! -e "$PERF_APP/Aronia.Razor.dll" ]]; then export PERF_HEADLESS=1; else unset PERF_HEADLESS; fi

node --no-warnings "$ROOT/scripts/perf/perf.mjs" "$@" &
NODE_PID=$!
STATUS=0
wait "$NODE_PID" || STATUS=$?
NODE_PID=""
exit "$STATUS"
