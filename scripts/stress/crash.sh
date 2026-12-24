#!/usr/bin/env bash
# Crash and failure injection for v1 readiness: kills the sample host (kill -9) and breaks what it depends on (Postgres,
# the blob directory, a webhook receiver) at awkward moments, restarts it, and checks the bars:
#
#   - state is exactly as before or after the interrupted operation, never mixed (published state, routes, the event
#     log and its cache tags, changeset state);
#   - background work (runs, deliveries, scheduled publishing) finishes within about 60 s of the restart;
#   - no lock is left held (pg_locks, advisory locks, idle transactions), and a new write to the same entries succeeds;
#   - errors are typed problems (application/problem+json, never code "internal").
#
# How to run (from the repository root):
#
#   scripts/stress/crash.sh                 # every case
#   scripts/stress/crash.sh publish upload  # some cases, by name (or number)
#
# Cases: 1 publish (kill -9 during a 500-change changeset publish, several timings), 2 run (kill -9 during a chunked
# plan run), 3 webhook (kill -9 during a slow webhook delivery), 4 upload (kill -9 during a large upload), 5 sync
# (kill -9 of the target during a sync pull), 6 postgres (podman restart under a light read/write load), 7 readonly
# (the blob directory made read-only), 8 receiver (the webhook receiver gone, then back), 9 scheduled (a scheduled
# changeset comes due while the host is down).
#
# The cases are in scripts/stress/crash.mjs (Node, no dependencies). Artifacts (host logs, summary.txt, summary.json)
# go to artifacts/stress/crash/. Postgres 18 runs in Podman on the host network (--memory 2g, shared_buffers=256MB), one
# database per case; at most two hosts run at once (only the sync case). Everything started is stopped and removed on
# exit, by PID and by container name. Needs: podman (or docker), dotnet, node, curl. Ports and names:
# ARONIA_CRASH_PG_PORT (55460), ARONIA_CRASH_PORT_A/B/C (5210-5212), ARONIA_CRASH_RECEIVER_PORT (5213),
# ARONIA_CRASH_CONTAINER (aronia-crash-pg-<pid>). ARONIA_CRASH_NO_BUILD=1 skips the build.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
export ARONIA_CRASH_PG_PORT="${ARONIA_CRASH_PG_PORT:-55460}"
export ARONIA_CRASH_CONTAINER="${ARONIA_CRASH_CONTAINER:-aronia-crash-pg-$$}"
export ARONIA_CRASH_WORK="$ROOT/artifacts/stress/crash"
export ARONIA_CRASH_CONTAINER_CLI="$(command -v podman || command -v docker)"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
WORK="$ARONIA_CRASH_WORK"
CONTAINER="$ARONIA_CRASH_CONTAINER"
CONTAINER_CLI="$ARONIA_CRASH_CONTAINER_CLI"
NODE_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$NODE_PID" ]] && kill "$NODE_PID" 2>/dev/null
  # Hosts the cases started (each case also stops its own): by PID, from the list crash.mjs keeps.
  if [[ -f "$WORK/pids" ]]; then
    while read -r pid; do
      [[ -n "$pid" ]] && kill -9 "$pid" 2>/dev/null
    done <"$WORK/pids"
  fi
  # The blob directories a case made read-only.
  [[ -d "$WORK" ]] && chmod -R u+w "$WORK" 2>/dev/null
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  exit $status
}
trap cleanup EXIT INT TERM

rm -rf "$WORK"
mkdir -p "$WORK"
cd "$ROOT"

if [[ "${ARONIA_CRASH_NO_BUILD:-0}" != "1" ]]; then
  step "Building the sample host"
  build_retry "$ROOT" "$WORK/build.log" dotnet build samples/Example.Cms -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the sample host didn't build"; }
fi
[[ -f samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll ]] || fail "the sample host isn't built"

step "Starting Postgres 18 ($CONTAINER on port $ARONIA_CRASH_PG_PORT, host network, 2 GB)"
"$CONTAINER_CLI" rm -f "$CONTAINER" >/dev/null 2>&1 || true
"$CONTAINER_CLI" run -d --name "$CONTAINER" --network host --memory 2g -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=postgres \
  docker.io/library/postgres:18 -c port="$ARONIA_CRASH_PG_PORT" -c listen_addresses=127.0.0.1 -c shared_buffers=256MB -c max_connections=200 >/dev/null
for _ in $(seq 1 60); do
  if "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -p "$ARONIA_CRASH_PG_PORT" -U postgres >/dev/null 2>&1; then break; fi
  sleep 0.5
done
"$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -p "$ARONIA_CRASH_PG_PORT" -U postgres >/dev/null || fail "Postgres didn't start"

step "Running the cases"
set +e
node "$ROOT/scripts/stress/crash.mjs" "$@" &
NODE_PID=$!
wait "$NODE_PID"
STATUS=$?
NODE_PID=""
set -e
echo
cat "$WORK/summary.txt" 2>/dev/null || true
echo "Artifacts: $WORK"
exit $STATUS
