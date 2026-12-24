#!/usr/bin/env bash
# The stress, crash and small-memory harness for SQLite storage (docs/perf/sqlite.md has results). The cases are in
# scripts/stress/sqlite.mjs (Node, no dependencies); the sample host runs in Production (Release) on a file of its own per case.
#
#   scripts/stress/sqlite.sh                  # every case in its short form, about 15 minutes
#   scripts/stress/sqlite.sh kill power       # some cases
#   SQLITE_DURATION=30m SQLITE_RATE=50 scripts/stress/sqlite.sh load     # a soak
#
#   load    SQLITE_PAGES pages made through the API, then a read mix at SQLITE_RATE requests a second for SQLITE_DURATION, with
#           editors saving drafts, a changeset of 200 pages published every 20 s, an upload with renderings, the admin's reads and a
#           backup. Bars: no failed request, reads' p95 under SQLITE_P95, the log under 70 MB, a sound file at the end.
#   small   the same in a container with SQLITE_MEMORY (256m, no swap) and SQLITE_CPUS (1), once for each .NET setting in
#           SQLITE_SMALL (see sqlite.mjs). Bar: not killed, and nothing failed. It needs podman (or docker).
#   kill    SIGKILL at random moments while pages and changesets are published, files uploaded and backups made, SQLITE_KILLS
#           times over one file. After each: the file's and the full-text indexes' checks, every confirmed publish is there,
#           every changeset is published whole or not at all, every blob a row names is stored, every backup is sound.
#   copy    the database and its log copied while the host is stopped for a moment (SIGSTOP), as a file-system snapshot
#           would, at SQLITE_COPIES random moments during writes: each copy opens, is sound and has every confirmed publish.
#   power   the host's writes and syncs of the files recorded (strace), and the files rebuilt as a power cut at SQLITE_CUTS
#           random moments could have left them: what was synced, and any part of what wasn't. The same checks. Skipped
#           without strace. It supposes a disk that keeps what it said it had synced. To see the checks notice a loss, run it with
#           Aronia__Storage__Sqlite__Durability=Normal: confirmed publishes are then gone, from a file that is still sound.
#
# Results in artifacts/stress/sqlite/<time>/ (summary.md, results.json, the hosts' logs; the databases are removed unless
# SQLITE_KEEP=1). Exit code: 0 every bar held, 1 one didn't, 2 the harness failed. Ports: SQLITE_PORT (5216). Containers are named
# aronia-stress-sqlite-<pid>. SQLITE_SKIP_BUILD=1 reuses the published host. Everything it starts is stopped and removed on exit.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
export SQLITE_HOST="$ROOT/artifacts/stress/sqlite/host"
export SQLITE_WORK="$ROOT/artifacts/stress/sqlite/$(date +%Y%m%d-%H%M%S)"
export SQLITE_CONTAINER="aronia-stress-sqlite-$$"
SQLITE_CONTAINER_CLI="$(command -v podman || command -v docker || true)"
export SQLITE_CONTAINER_CLI
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
NODE_PID=""

cleanup() {
  local status=$?
  set +e
  [[ -n "$NODE_PID" ]] && kill "$NODE_PID" 2>/dev/null && wait "$NODE_PID" 2>/dev/null
  if [[ -f "$SQLITE_WORK/pids" ]]; then
    while read -r pid; do grep -qsa Example.Cms "/proc/$pid/cmdline" && kill -9 "$pid"; done <"$SQLITE_WORK/pids"
  fi
  [[ -n "$SQLITE_CONTAINER_CLI" ]] && "$SQLITE_CONTAINER_CLI" rm -f -v "$SQLITE_CONTAINER" >/dev/null 2>&1
  [[ "${SQLITE_KEEP:-0}" == 1 ]] || rm -rf "$SQLITE_WORK"/data-*
  exit $status
}
trap cleanup EXIT INT TERM
mkdir -p "$SQLITE_WORK"

if [[ "${SQLITE_SKIP_BUILD:-0}" != 1 || ! -f "$SQLITE_HOST/Example.Cms.dll" ]]; then
  echo "Publishing the sample host (Release)"
  rm -rf "$SQLITE_HOST"
  build_retry "$ROOT" "$SQLITE_WORK/build.log" dotnet publish "$ROOT/samples/Example.Cms" -c Release -o "$SQLITE_HOST" -nologo -v q -clp:ErrorsOnly \
    || { tail -30 "$SQLITE_WORK/build.log" >&2; exit 2; }
fi
node --no-warnings "$ROOT/scripts/stress/sqlite.mjs" "$@" &
NODE_PID=$!
STATUS=0
wait "$NODE_PID" || STATUS=$?
NODE_PID=""
exit "$STATUS"
