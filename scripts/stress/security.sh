#!/usr/bin/env bash
# The security sweep's API fuzzing (v1 stress tests): Schemathesis against the committed OpenAPI documents
# (docs/openapi/authoring.v1.json and query.v1.json) on the sample host, seeded with `aronia seed`, as a real process in
# the Production environment, with every kind of credential. The other security checks are integration tests
# (AuthorizationMatrixTests, VisibilitySweepTests, ForwardedHeaderRateLimitTests, HostileImageTests).
#
# How to run (from anywhere; everything lands in artifacts/security/<time>/):
#
#   scripts/stress/security.sh                         # about 20 minutes
#   SECURITY_EXAMPLES=5 SECURITY_MAX_TIME=60 scripts/stress/security.sh   # a smoke run
#   SECURITY_RUNS="authoring-admin query-anonymous" scripts/stress/security.sh
#
#   1. Installs Schemathesis into artifacts/security/venv (a Python venv; nothing global), once.
#   2. Builds samples/Example.Cms and the CLI (Release; SECURITY_SKIP_BUILD=1 skips it).
#   3. Starts Postgres 18 in Podman on the host's network on 127.0.0.1:$SECURITY_PG_PORT, capped at 2 GB.
#   4. Issues a user token (`Example.Cms bootstrap-token`, a user granted admin), starts the host (Production, roles
#      web,worker, rate limits off so the fuzzer isn't throttled, uploads in the run's folder), and seeds it with
#      `aronia seed` (the sample's seed plan, in a copy of samples/seed beside an aronia.json naming this host).
#   5. Makes the other credentials over the Authoring API: a content:read personal token, a read token (arr_) and a
#      shared preview token (arp_).
#   6. Runs Schemathesis (phases examples, coverage and fuzzing; stateless) per API and credential:
#        authoring-admin, authoring-content-read, authoring-read-token, authoring-preview-token,
#        query-anonymous, query-read-token, query-preview-token
#      with every built-in check plus Aronia's own (scripts/stress/security_hooks.py: errors are problem+json with a
#      documented reason and no stack trace; no response echoes the request's token).
#   7. Scans the host's log for errors and for token secrets at warning level or above, and writes summary.md.
#
# Environment: SECURITY_EXAMPLES (max examples per operation for the admin and anonymous runs, 25; the narrow-token
# runs use a third), SECURITY_MAX_TIME (seconds per run, 240), SECURITY_WORKERS (2), SECURITY_RUNS (all seven),
# SECURITY_PG_PORT (55480), SECURITY_CMS_PORT (5230), SECURITY_CONTAINER (unique per run), SECURITY_CHECKS (all).
#
# Exit code: 0 when the bar holds (no 5xx, no echoed token, no error or token secret in the host's log), 1 when it
# doesn't, 2 when the harness failed. Other failures are tallied in summary.md for triage either way. The host and the Postgres container are stopped and removed on exit, by PID and by name.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
PG_PORT="${SECURITY_PG_PORT:-55480}"
CMS_PORT="${SECURITY_CMS_PORT:-5230}"
CONTAINER="${SECURITY_CONTAINER:-aronia-sec-pg-$$}"
EXAMPLES="${SECURITY_EXAMPLES:-25}"
NARROW_EXAMPLES=$(( EXAMPLES / 3 > 0 ? EXAMPLES / 3 : 1 ))
MAX_TIME="${SECURITY_MAX_TIME:-240}"
WORKERS="${SECURITY_WORKERS:-2}"
CHECKS="${SECURITY_CHECKS:-all}"
RUNS="${SECURITY_RUNS:-authoring-admin authoring-content-read authoring-read-token authoring-preview-token query-anonymous query-read-token query-preview-token}"
WORK="$ROOT/artifacts/security/$(date +%Y%m%d-%H%M%S)"
CMS="http://127.0.0.1:$CMS_PORT"
CONTAINER_CLI="$(command -v podman || command -v docker)"
DLL="$ROOT/samples/Example.Cms/bin/Release/net10.0/Example.Cms.dll"
CLI="$ROOT/src/Aronia.Cli/bin/Release/net10.0/aronia.dll"
VENV="$ROOT/artifacts/security/venv"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0

CMS_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 2; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$CMS_PID" ]] && kill "$CMS_PID" 2>/dev/null && wait "$CMS_PID" 2>/dev/null
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  echo "Artifacts: $WORK (summary.md, <run>.log, <run>/ reports, cms.log)" >&2
  exit $status
}
trap cleanup EXIT INT TERM

mkdir -p "$WORK"
cd "$ROOT"

if [[ ! -x "$VENV/bin/schemathesis" ]]; then
  step "Installing Schemathesis into artifacts/security/venv (not global)"
  python3 -m venv "$VENV"
  "$VENV/bin/pip" install -q schemathesis
fi
"$VENV/bin/schemathesis" --version

if [[ "${SECURITY_SKIP_BUILD:-0}" != "1" ]]; then
  step "Building samples/Example.Cms and the CLI (Release)"
  build_retry "$ROOT" "$WORK/build.log" dotnet build samples/Example.Cms -c Release -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the sample host didn't build"; }
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -c Release -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
  dotnet build-server shutdown >/dev/null 2>&1 || true
fi
[[ -f "$DLL" ]] || fail "$DLL is missing (build samples/Example.Cms -c Release)"
[[ -f "$CLI" ]] || fail "$CLI is missing (build src/Aronia.Cli -c Release)"

step "Starting Postgres 18 ($CONTAINER, host network, 127.0.0.1:$PG_PORT, 2 GB)"
"$CONTAINER_CLI" run -d --name "$CONTAINER" --network host --memory 2g --shm-size 512m \
  -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia \
  docker.io/library/postgres:18 \
  -c port="$PG_PORT" -c listen_addresses=127.0.0.1 -c shared_buffers=256MB >/dev/null
for _ in $(seq 1 60); do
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
  "Aronia__Access__Grants__security__User=security@example.com" "Aronia__Access__Grants__security__Roles__0=admin"
  "Blobs__Root=$WORK/blobs"
  "Aronia__Media__StagingDirectory=$WORK/staging"
  "Logging__LogLevel__Default=Warning"
  "Logging__LogLevel__Microsoft.Hosting.Lifetime=Information"
)

step "Issuing a user token (bootstrap-token for security@example.com, admin)"
TOKEN="$(cd "$(dirname "$DLL")" && env "${HOST_ENV[@]}" dotnet "$DLL" bootstrap-token security@example.com "Security sweep" admin content:read content:write content:publish content:delete schema:apply 2>"$WORK/bootstrap.log" | tail -1)"
[[ "$TOKEN" == aru_* ]] || { cat "$WORK/bootstrap.log" >&2; fail "bootstrap-token didn't print a token"; }

step "Starting the sample host ($CMS, Production)"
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

step "Seeding with aronia seed"
mkdir -p "$WORK/site"
cp -r "$ROOT/samples/seed" "$WORK/site/seed"
printf '{ "environments": { "sec": { "url": "%s" } } }\n' "$CMS" >"$WORK/site/aronia.json"
(cd "$WORK/site" && ARONIA_TOKEN="$TOKEN" ARONIA_AGENT=0 ARONIA_CONFIG_DIR="$WORK/cli-config" dotnet "$CLI" seed --env sec >"$WORK/seed.json" 2>&1) \
  || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }

api() { # method path [json]
  curl -fsS -X "$1" "$CMS/api/authoring/v1/$2" -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' ${3:+-d "$3"}
}
secret() { python3 -c 'import json,sys; print(json.load(sys.stdin)["secret"])'; }

step "Making the narrow credentials"
CONTENT_READ="$(api POST tokens '{"name":"Fuzz content:read","scopes":["content:read"]}' | secret)"
READ_TOKEN="$(api POST tokens '{"name":"Fuzz read","kind":"read","site":"main"}' | secret)"
PREVIEW_TOKEN="$(api POST preview-tokens '{"site":"main","shared":true}' | secret)"
[[ "$CONTENT_READ" == aru_* && "$READ_TOKEN" == arr_* && "$PREVIEW_TOKEN" == arp_* ]] || fail "couldn't make the credentials"

export SCHEMATHESIS_HOOKS="security_hooks"
export PYTHONDONTWRITEBYTECODE=1
export PYTHONPATH="$ROOT/scripts/stress${PYTHONPATH:+:$PYTHONPATH}"
export ARONIA_OPENAPI_DOCS="$ROOT/docs/openapi/authoring.v1.json:$ROOT/docs/openapi/query.v1.json"

declare -A RESULTS=()
run() { # name document base token examples [extra schemathesis args...]
  local name="$1" doc="$2" base="$3" token="$4" examples="$5"
  shift 5
  local auth=()
  [[ -n "$token" ]] && auth=(-H "Authorization: Bearer $token")
  step "Schemathesis: $name ($examples examples per operation, at most ${MAX_TIME}s)"
  set +e
  # From the run's folder, so Schemathesis' own .schemathesis cache lands there, not in the repository.
  (cd "$WORK" && "$VENV/bin/schemathesis" run "$ROOT/docs/openapi/$doc" --url "$CMS$base" "${auth[@]}" \
    --checks "$CHECKS" --phases examples,coverage,fuzzing --max-examples "$examples" --max-time "$MAX_TIME" \
    --workers "$WORKERS" --request-timeout 30 --seed 1 --no-color \
    --report junit,ndjson --report-dir "$WORK/$name" "$@" >"$WORK/$name.log" 2>&1)
  local status=$?
  set -e
  RESULTS[$name]=$status
  tail -25 "$WORK/$name.log"
}

for name in $RUNS; do
  case "$name" in
    authoring-admin) run "$name" authoring.v1.json /api/authoring/v1 "$TOKEN" "$EXAMPLES" ;;
    authoring-content-read) run "$name" authoring.v1.json /api/authoring/v1 "$CONTENT_READ" "$NARROW_EXAMPLES" ;;
    authoring-read-token) run "$name" authoring.v1.json /api/authoring/v1 "$READ_TOKEN" "$NARROW_EXAMPLES" ;;
    authoring-preview-token) run "$name" authoring.v1.json /api/authoring/v1 "$PREVIEW_TOKEN" "$NARROW_EXAMPLES" ;;
    query-anonymous) run "$name" query.v1.json /api/query/v1 "" "$EXAMPLES" ;;
    query-read-token) run "$name" query.v1.json /api/query/v1 "$READ_TOKEN" "$NARROW_EXAMPLES" ;;
    # The preview stream stays open (until the request timeout) for a preview token, which starves the workers: this run
    # leaves it out (the anonymous and read-token runs still send it everything; PreviewStreamTests cover the stream).
    query-preview-token) run "$name" query.v1.json /api/query/v1 "$PREVIEW_TOKEN" "$NARROW_EXAMPLES" --exclude-path /preview/stream ;;
    *) fail "unknown run $name" ;;
  esac
done

step "Scanning the host's log"
ERRORS="$(grep -cE '^(fail|crit):' "$WORK/cms.log" || true)"
SECRETS="$(grep -nE 'ar[usrpc]_[A-Za-z0-9_-]{8,}' "$WORK/cms.log" | grep -vE "^[0-9]+:info:" | head -5 || true)"
UNHANDLED="$(grep -c 'An unhandled exception' "$WORK/cms.log" || true)"

# The bar: no 5xx (ST101), no echoed token, no error or token in the host's log. The other failures (a schema-valid
# request refused, a lenient one accepted, a 405 without a problem body) are tallied for triage: most are the documents
# being looser than the binder (each run's log has every case with a curl to reproduce it).
count() { # log pattern: the number after the pattern in the run's Failures block, 0 without one
  awk -v pat="$2" 'index($0, pat) { n = $NF } END { print n + 0 }' "$1"
}
HARD=0
{
  echo "# Security sweep: API fuzzing ($(date -Iseconds))"
  echo
  echo "Schemathesis $("$VENV/bin/schemathesis" --version | awk '{print $NF}'), checks: $CHECKS + aronia_problem_shape, aronia_no_secret_echo;"
  echo "examples per operation: $EXAMPLES (narrow tokens $NARROW_EXAMPLES), at most ${MAX_TIME}s per run, $WORKERS workers."
  echo
  echo "| Run | Exit | Test cases | 5xx (ST101) | Typed 503 | Token echoed | Other failures |"
  echo "|---|---|---|---|---|---|---|"
  for name in $RUNS; do
    log="$WORK/$name.log"
    cases="$(grep -E '^  [0-9]+ generated' "$log" | awk '{print $1}' | head -1 || true)"
    st101="$(count "$log" 'ST101 Server error:')"
    # A typed 503 (code unavailable, e.g. emailUnavailable: this host has no email sender) is an answer, not a crash.
    typed="$(grep -A4 '^- ST101 Server error' "$log" | grep -c '"code":"unavailable"' || true)"
    st101=$(( st101 - typed ))
    echoed="$(count "$log" 'aronia_no_secret_echo`:')"
    other="$(awk '/^Failures:/ { f = 1; next } f && /^$/ { f = 0 } f' "$log" | grep -vE 'ST101|aronia_no_secret_echo' \
      | sed -E 's/^ *[^A-Za-z]* *//' | paste -sd ';' | sed 's/|/\\|/g' || true)"
    echo "| $name | ${RESULTS[$name]} | ${cases:-?} | $st101 | $typed | $echoed | ${other:-none} |"
    if (( st101 + echoed > 0 )) || ! grep -q '^Test cases:' "$log"; then HARD=1; fi
  done
  echo
  echo "Host log: $ERRORS fail/crit entries, $UNHANDLED unhandled exceptions; token-shaped strings at warning or above: ${SECRETS:-none}."
} >"$WORK/summary.md"
cat "$WORK/summary.md"

[[ "$HARD" == "0" && "$ERRORS" == "0" && -z "$SECRETS" ]] || exit 1
exit 0
