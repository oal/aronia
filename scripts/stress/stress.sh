#!/usr/bin/env bash
# The load and soak harness (phase 1 of the v1 stress tests): the sample host under a mixed read load, shared-draft
# writers and a 500-change changeset publish per minute, sampled over time, with the bars checked at the end.
#
# How to run (from anywhere; everything lands in artifacts/stress/<mode>-<time>/):
#
#   scripts/stress/stress.sh load                                         # 10 min: 100 000 pages, 200 reads/s
#   scripts/stress/stress.sh soak                                         # 30 min: 10 000 pages, 50 reads/s
#   STRESS_DURATION=60m scripts/stress/stress.sh load                     # longer runs: any duration (s, m, h)
#   STRESS_ENTRIES=10000 STRESS_DURATION=3m scripts/stress/stress.sh load # a smoke run
#
#   1. Builds samples/Example.Cms (Release; STRESS_SKIP_BUILD=1 skips it).
#   2. Starts Postgres 18 in Podman on the host's network (rootless Podman's published ports stall 8–32 KB results
#      by ~40 ms, docs/perf/v1.md) on 127.0.0.1:$STRESS_PG_PORT, capped at $STRESS_PG_MEMORY.
#   3. Issues a user token (`Example.Cms bootstrap-token`, a user granted admin in Aronia:Access:Grants), then starts
#      the host as one process in the Production environment: rate limits off (so the driver isn't throttled), the
#      roles in $STRESS_ROLES (default web,worker: the search indexer and webhooks must run for their lag to be
#      measured), ad-hoc GraphQL off (the driver registers trusted documents), an events webhook and a revalidate
#      webhook to the driver's receiver (private targets allowed).
#   4. Runs scripts/stress/driver.mjs: setup over the Authoring API, the bulk seed (seed.sql), a single-client
#      baseline, warm-up, the load (with the single client probing throughout), sampling every 10 s (RSS, dotnet-counters'
#      runtime counters and ASP.NET Core's request duration per route: the server time, since the host sends no
#      Server-Timing; Postgres connections, lock waits and table sizes, consumer lag, webhook deliveries, job runs) and
#      the catch-up after the load; it writes results.json, timeline.jsonl and summary.md and prints PASS/FAIL per bar.
#      `node scripts/stress/driver.mjs --mode load --rescore <dir>/results.json` checks a finished run's bars again.
#
# Environment (defaults for load / soak):
#   STRESS_ENTRIES (100000 / 10000)   STRESS_RATE (200 / 50)          STRESS_DURATION (10m / 30m)
#   STRESS_WRITERS (15 / 10)          STRESS_WRITER_INTERVAL (500ms / 2s)
#   STRESS_PUBLISH_EVERY (60s / 120s) STRESS_PUBLISH_SIZE (500)       STRESS_SAMPLE_EVERY (10s)
#   STRESS_ROLES (web,worker)         STRESS_PG_PORT (55450)          STRESS_CMS_PORT (5200)  STRESS_RECEIVER_PORT (5201)
#   STRESS_PG_MEMORY (3g)             STRESS_PG_ARGS (extra postgres -c settings)  STRESS_CONTAINER (unique per run)
#   STRESS_COUNTERS (1: install dotnet-counters into artifacts/stress/tools, record System.Runtime and server time; 0: off)
#   STRESS_DRIVER_ARGS (extra driver options, e.g. "--warmup 30s --catchup-max 300s")
#
# Exit code: the driver's (0 every bar passed, 1 a bar failed, 2 the harness failed). Everything it starts (the host,
# dotnet-counters, the Postgres container and its volume) is stopped and removed on exit, by PID and by name.
set -euo pipefail

MODE="${1:-load}"
[[ "$MODE" == "load" || "$MODE" == "soak" ]] || { echo "usage: $0 load|soak" >&2; exit 2; }
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
PG_PORT="${STRESS_PG_PORT:-55450}"
CMS_PORT="${STRESS_CMS_PORT:-5200}"
RECEIVER_PORT="${STRESS_RECEIVER_PORT:-5201}"
CONTAINER="${STRESS_CONTAINER:-aronia-stress-pg-$$}"
PG_MEMORY="${STRESS_PG_MEMORY:-3g}"
ROLES="${STRESS_ROLES:-web,worker}"
WORK="$ROOT/artifacts/stress/$MODE-$(date +%Y%m%d-%H%M%S)"
CMS="http://127.0.0.1:$CMS_PORT"
CONTAINER_CLI="$(command -v podman || command -v docker)"
DLL="$ROOT/samples/Example.Cms/bin/Release/net10.0/Example.Cms.dll"
COUNTERS_TOOL="$ROOT/artifacts/stress/tools/dotnet-counters"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0

CMS_PID=""
COUNTERS_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 2; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$COUNTERS_PID" ]] && kill "$COUNTERS_PID" 2>/dev/null && wait "$COUNTERS_PID" 2>/dev/null
  [[ -n "$CMS_PID" ]] && kill "$CMS_PID" 2>/dev/null && wait "$CMS_PID" 2>/dev/null
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  echo "Artifacts: $WORK (summary.md, results.json, timeline.jsonl, cms.log)" >&2
  exit $status
}
trap cleanup EXIT INT TERM

mkdir -p "$WORK"
cd "$ROOT"

if [[ "${STRESS_SKIP_BUILD:-0}" != "1" ]]; then
  step "Building samples/Example.Cms (Release)"
  build_retry "$ROOT" "$WORK/build.log" dotnet build samples/Example.Cms -c Release -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the sample host didn't build"; }
  dotnet build-server shutdown >/dev/null 2>&1 || true
fi
[[ -f "$DLL" ]] || fail "$DLL is missing (build samples/Example.Cms -c Release)"

if [[ "${STRESS_COUNTERS:-1}" == "1" && ! -x "$COUNTERS_TOOL" ]]; then
  step "Installing dotnet-counters into artifacts/stress/tools (not global)"
  dotnet tool install dotnet-counters --tool-path "$ROOT/artifacts/stress/tools" >/dev/null || echo "  (dotnet-counters unavailable: RSS from /proc only)"
fi

step "Starting Postgres 18 ($CONTAINER, host network, 127.0.0.1:$PG_PORT, memory $PG_MEMORY)"
# shellcheck disable=SC2086
"$CONTAINER_CLI" run -d --name "$CONTAINER" --network host --memory "$PG_MEMORY" --shm-size 1g \
  -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia \
  docker.io/library/postgres:18 \
  -c port="$PG_PORT" -c listen_addresses=127.0.0.1 -c shared_buffers=512MB -c effective_cache_size=2GB \
  -c work_mem=16MB -c maintenance_work_mem=256MB -c log_lock_waits=on ${STRESS_PG_ARGS:-} >/dev/null
for _ in $(seq 1 120); do
  "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -q -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia 2>/dev/null && break
  sleep 0.5
done
"$CONTAINER_CLI" exec "$CONTAINER" pg_isready -q -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia || fail "Postgres didn't start"
# The image's entrypoint restarts the server once after initdb: wait until a query succeeds twice in a row.
for _ in $(seq 1 60); do
  if "$CONTAINER_CLI" exec "$CONTAINER" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1; then
    sleep 1
    "$CONTAINER_CLI" exec "$CONTAINER" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1 && break
  fi
  sleep 0.5
done

# Webhook secrets are made per run, so no secret-shaped value is committed.
HOOK_SECRET="whsec_$(head -c 32 /dev/urandom | base64 -w0)"
REVALIDATE_SECRET="whsec_$(head -c 32 /dev/urandom | base64 -w0)"
# The host's configuration: environment variables only (env, because the grant's key has '@' and '.').
HOST_ENV=(
  "ASPNETCORE_ENVIRONMENT=Production"
  "ConnectionStrings__aronia=Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia"
  "Aronia__Identity__Issuer=$CMS"
  "Aronia__Roles=$ROLES"
  "Aronia__RateLimits__Enabled=false"
  "Aronia__Access__Grants__stress__User=stress@example.com" "Aronia__Access__Grants__stress__Roles__0=admin"
  "Aronia__Webhooks__AllowPrivateTargets=true"
  "Aronia__Webhooks__Endpoints__stress__Url=http://127.0.0.1:$RECEIVER_PORT/events"
  "Aronia__Webhooks__Endpoints__stress__Secret=$HOOK_SECRET"
  "Aronia__Webhooks__Endpoints__stress__Events__0=*"
  "Aronia__Webhooks__Endpoints__stressRevalidate__Url=http://127.0.0.1:$RECEIVER_PORT/revalidate"
  "Aronia__Webhooks__Endpoints__stressRevalidate__Secret=$REVALIDATE_SECRET"
  "Aronia__Webhooks__Endpoints__stressRevalidate__Kind=revalidate"
  "Blobs__Root=$WORK/blobs"
  "Aronia__Media__StagingDirectory=$WORK/staging"
  "Logging__LogLevel__Default=Warning"
  "Logging__LogLevel__Microsoft.Hosting.Lifetime=Information"
)

step "Issuing a user token (bootstrap-token for stress@example.com, admin)"
TOKEN="$(cd "$(dirname "$DLL")" && env "${HOST_ENV[@]}" dotnet "$DLL" bootstrap-token stress@example.com "Stress harness" admin content:read content:write content:publish 2>"$WORK/bootstrap.log" | tail -1)"
[[ "$TOKEN" == aru_* ]] || { cat "$WORK/bootstrap.log" >&2; fail "bootstrap-token didn't print a token"; }

step "Starting the sample host ($CMS, Production, roles $ROLES)"
(
  cd "$(dirname "$DLL")"
  exec env "${HOST_ENV[@]}" dotnet "$DLL" --urls "$CMS"
) >"$WORK/cms.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do
  curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break
  kill -0 "$CMS_PID" 2>/dev/null || { tail -40 "$WORK/cms.log" >&2; fail "the host exited"; }
  sleep 0.5
done
curl -fsS -o /dev/null "$CMS/health/ready" || { tail -40 "$WORK/cms.log" >&2; fail "the host didn't become ready"; }

COUNTERS_ARGS=()
if [[ "${STRESS_COUNTERS:-1}" == "1" && -x "$COUNTERS_TOOL" ]]; then
  "$COUNTERS_TOOL" collect -p "$CMS_PID" --refresh-interval 10 --format csv \
    -o "$WORK/counters.csv" --counters System.Runtime,Microsoft.AspNetCore.Hosting >"$WORK/counters.log" 2>&1 &
  COUNTERS_PID=$!
  COUNTERS_ARGS=(--counters "$WORK/counters.csv")
fi

step "Running the driver ($MODE)"
DRIVER_ARGS=(
  --mode "$MODE" --base "$CMS" --token "$TOKEN" --out "$WORK" --host-pid "$CMS_PID" --host-log "$WORK/cms.log"
  --psql "$CONTAINER_CLI exec -i $CONTAINER psql -h 127.0.0.1 -p $PG_PORT -U postgres -d aronia -Atq -v ON_ERROR_STOP=1"
  --receiver-port "$RECEIVER_PORT" "${COUNTERS_ARGS[@]}"
)
[[ -n "${STRESS_ENTRIES:-}" ]] && DRIVER_ARGS+=(--entries "$STRESS_ENTRIES")
[[ -n "${STRESS_RATE:-}" ]] && DRIVER_ARGS+=(--rate "$STRESS_RATE")
[[ -n "${STRESS_DURATION:-}" ]] && DRIVER_ARGS+=(--duration "$STRESS_DURATION")
[[ -n "${STRESS_WRITERS:-}" ]] && DRIVER_ARGS+=(--writers "$STRESS_WRITERS")
[[ -n "${STRESS_WRITER_INTERVAL:-}" ]] && DRIVER_ARGS+=(--writer-interval "$STRESS_WRITER_INTERVAL")
[[ -n "${STRESS_PUBLISH_EVERY:-}" ]] && DRIVER_ARGS+=(--publish-every "$STRESS_PUBLISH_EVERY")
[[ -n "${STRESS_PUBLISH_SIZE:-}" ]] && DRIVER_ARGS+=(--publish-size "$STRESS_PUBLISH_SIZE")
[[ -n "${STRESS_SAMPLE_EVERY:-}" ]] && DRIVER_ARGS+=(--sample-every "$STRESS_SAMPLE_EVERY")
# shellcheck disable=SC2206
[[ -n "${STRESS_DRIVER_ARGS:-}" ]] && DRIVER_ARGS+=(${STRESS_DRIVER_ARGS})
set +e
node "$ROOT/scripts/stress/driver.mjs" "${DRIVER_ARGS[@]}" 2>&1 | tee "$WORK/driver.log"
DRIVER_STATUS=${PIPESTATUS[0]}
set -e
exit "$DRIVER_STATUS"
