#!/usr/bin/env bash
# The large-content harness (v1 stress test 5): the sample host over 100 000 pages, with a section of 10 000 children,
# a changeset of 5 000 changes, an entry with thousands of versions, rich text at its limits, overlapping preview
# stacks and the largest listings and batches. Every request is timed; the bars are checked at the end.
#
# How to run (from anywhere; everything lands in artifacts/large/<time>/):
#
#   scripts/stress/large.sh                                  # every case (about 5 minutes after the build)
#   LARGE_CASES=1,6 scripts/stress/large.sh                  # some cases (1 children, 2 changeset, 3 versions,
#                                                            #   4 rich text, 5 preview stacks, 6 listings and batch)
#   LARGE_ENTRIES=20000 LARGE_CHANGES=1000 scripts/stress/large.sh   # a smaller run
#
#   1. Builds samples/Example.Cms (Release; LARGE_SKIP_BUILD=1 skips it).
#   2. Starts Postgres 18 in Podman on the host's network (127.0.0.1:$LARGE_PG_PORT, capped at 3 GB, shared_buffers
#      512 MB) and the sample host as one process in Production (a user granted admin in Aronia:Access:Grants, its
#      token from `bootstrap-token`; rate limits off; web and worker roles; autosave every millisecond so every
#      write after the first in a new draft leaves a checkpoint; checkpoints kept 20 seconds so versions.prune has
#      work when run by hand).
#   3. Runs scripts/stress/large.mjs: the root page over the Authoring API, $LARGE_ENTRIES pages under
#      $LARGE_SECTIONS sections in bulk (scripts/stress/seed.sql, so each section has entries/sections children), then
#      the cases. It samples the host's RSS every 200 ms (peaks per case) and writes results.json and summary.md.
#
# Environment: LARGE_ENTRIES (100000)  LARGE_SECTIONS (10)  LARGE_CHANGES (5000)  LARGE_VERSIONS (1500 publish
# cycles: a published version, an autosave and a saved checkpoint each)  LARGE_STACK (300 pages a changeset)
# LARGE_RICH_MB (25: the largest rich-text document written, in MB of JSON; Kestrel's request limit is 30 MB)
# LARGE_CASES (1,2,3,4,5,6)  LARGE_PG_PORT (55470)  LARGE_PORT (5220)  LARGE_SKIP_BUILD=1.
# Exit code: 0 when every bar passed, 1 when one failed, 2 when the harness failed. Everything it starts (the host by
# PID, the Postgres container and its volume) is stopped and removed on exit.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
PG_PORT="${LARGE_PG_PORT:-55470}"
PORT="${LARGE_PORT:-5220}"
CMS="http://127.0.0.1:$PORT"
CONTAINER="aronia-large-pg-$$"
CONTAINER_CLI="$(command -v podman || command -v docker)"
WORK="$ROOT/artifacts/large/$(date +%Y%m%d-%H%M%S)"
DLL="$ROOT/samples/Example.Cms/bin/Release/net10.0/Example.Cms.dll"
CLI="$ROOT/src/Aronia.Cli/bin/Debug/net10.0/aronia.dll"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0

CMS_PID=""
step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 2; }
cleanup() {
  local status=$?
  set +e
  if [[ -n "$CMS_PID" ]]; then kill "$CMS_PID" 2>/dev/null; wait "$CMS_PID" 2>/dev/null; fi
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  echo "Artifacts: $WORK (summary.md, results.json, cms.log)" >&2
  exit $status
}
trap cleanup EXIT INT TERM

mkdir -p "$WORK"
cd "$ROOT"
if [[ "${LARGE_SKIP_BUILD:-0}" != "1" ]]; then
  step "Building samples/Example.Cms (Release) and the CLI"
  build_retry "$ROOT" "$WORK/build.log" dotnet build samples/Example.Cms -c Release -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the sample host didn't build"; }
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
  dotnet build-server shutdown >/dev/null 2>&1 || true
fi
[[ -f "$DLL" ]] || fail "$DLL is missing (build samples/Example.Cms -c Release)"

step "Starting Postgres 18 ($CONTAINER, host network, 127.0.0.1:$PG_PORT, 3 GB)"
"$CONTAINER_CLI" run -d --name "$CONTAINER" --network host --memory 3g --shm-size 1g \
  -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia docker.io/library/postgres:18 \
  -c port="$PG_PORT" -c listen_addresses=127.0.0.1 -c shared_buffers=512MB -c effective_cache_size=2GB \
  -c work_mem=16MB -c maintenance_work_mem=256MB >/dev/null
for _ in $(seq 1 120); do
  if "$CONTAINER_CLI" exec "$CONTAINER" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1; then
    sleep 1
    "$CONTAINER_CLI" exec "$CONTAINER" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1 && break
  fi
  sleep 0.5
done

HOST_ENV=(
  "ASPNETCORE_ENVIRONMENT=Production"
  "ConnectionStrings__aronia=Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia"
  "Aronia__Identity__Issuer=$CMS"
  "Aronia__Roles=web,worker"
  "Aronia__RateLimits__Enabled=false"
  "Aronia__Access__Grants__large__User=large@example.com" "Aronia__Access__Grants__large__Roles__0=admin"
  "Aronia__History__AutosaveInterval=00:00:00.001"
  "Aronia__Retention__DraftCheckpoints=00:00:20"
  "Blobs__Root=$WORK/blobs"
  "Aronia__Media__StagingDirectory=$WORK/staging"
  "Logging__LogLevel__Default=Warning"
  "Logging__LogLevel__Microsoft.Hosting.Lifetime=Information"
)

step "Issuing a user token (bootstrap-token for large@example.com, admin)"
TOKEN="$(cd "$(dirname "$DLL")" && env "${HOST_ENV[@]}" dotnet "$DLL" bootstrap-token large@example.com "Large-content harness" admin content:read content:write content:publish 2>"$WORK/bootstrap.log" | tail -1)"
[[ "$TOKEN" == aru_* ]] || { cat "$WORK/bootstrap.log" >&2; fail "bootstrap-token didn't print a token"; }

step "Starting the sample host ($CMS, Production)"
( cd "$(dirname "$DLL")" && exec env "${HOST_ENV[@]}" dotnet "$DLL" --urls "$CMS" ) >"$WORK/cms.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do
  curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break
  kill -0 "$CMS_PID" 2>/dev/null || { tail -40 "$WORK/cms.log" >&2; fail "the host exited"; }
  sleep 0.5
done
curl -fsS -o /dev/null "$CMS/health/ready" || { tail -40 "$WORK/cms.log" >&2; fail "the host didn't become ready"; }

step "Running the cases"
set +e
node "$ROOT/scripts/stress/large.mjs" --base "$CMS" --token "$TOKEN" --out "$WORK" --host-pid "$CMS_PID" --host-log "$WORK/cms.log" \
  --psql "$CONTAINER_CLI exec -i $CONTAINER psql -h 127.0.0.1 -p $PG_PORT -U postgres -d aronia -Atq -v ON_ERROR_STOP=1" \
  --cli "$CLI" \
  --entries "${LARGE_ENTRIES:-100000}" --sections "${LARGE_SECTIONS:-10}" --changes "${LARGE_CHANGES:-5000}" \
  --versions "${LARGE_VERSIONS:-1500}" --stack "${LARGE_STACK:-300}" --rich-mb "${LARGE_RICH_MB:-25}" --cases "${LARGE_CASES:-1,2,3,4,5,6}" 2>&1 | tee "$WORK/driver.log"
STATUS=${PIPESTATUS[0]}
set -e
exit "$STATUS"
