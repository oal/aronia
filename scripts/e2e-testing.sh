#!/usr/bin/env bash
# The proof of @aronia-cms/testing (M10-C1, docs/spec/11-dx-testing.md#front-end-aronia-cmstesting): the sample front end's
# Playwright suite (samples/web/e2e) on the package's fixtures, against a real host and front end.
#
#   1. Playwright's headless Chromium, installed once into ARONIA_E2E_TESTING_PLAYWRIGHT (default
#      ${XDG_CACHE_HOME:-~/.cache}/aronia/playwright, shared with scripts/e2e-admin.sh), never into the repository.
#   2. Postgres 18 in a uniquely named container, the sample host (Development, its development token), the sample's
#      seed (aronia seed), and the built TanStack Start front end (srvx).
#   3. `playwright test` in samples/web with two workers: global setup applies the suite's typed plan (e2e/seed.ts;
#      twice here, to show it is idempotent), each worker writes into its own changeset and views the site through its
#      preview token, published state comes from a per-worker sandbox subtree, and the cms fixture cleans up.
#   4. Afterwards: both workers' changesets were abandoned, the sandboxes and what the tests published are gone, and
#      what a test kept (keep: true) is still there; the published greeting never changed.
#
# Needs: podman (or docker), dotnet, node, pnpm, curl. Ports and the container name: ARONIA_E2E_TESTING_PG_PORT,
# ARONIA_E2E_TESTING_CMS_PORT, ARONIA_E2E_TESTING_WEB_PORT, ARONIA_E2E_TESTING_CONTAINER. Everything it starts is stopped
# and removed on exit (by PID, and the container by its name).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
PG_PORT="${ARONIA_E2E_TESTING_PG_PORT:-55445}"
CMS_PORT="${ARONIA_E2E_TESTING_CMS_PORT:-5195}"
WEB_PORT="${ARONIA_E2E_TESTING_WEB_PORT:-3195}"
CONTAINER="${ARONIA_E2E_TESTING_CONTAINER:-aronia-e2e-testing-pg-$$}"
WORK="$ROOT/artifacts/e2e-testing"
CMS="http://127.0.0.1:$CMS_PORT"
WEB="http://127.0.0.1:$WEB_PORT"
TOKEN="aru_dev_local_example_token"
PLAYWRIGHT="${ARONIA_E2E_TESTING_PLAYWRIGHT:-${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright}"
CONTAINER_CLI="$(command -v podman || command -v docker)"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0

CMS_PID=""
WEB_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$1"; }
api() { curl -fsS -H "Authorization: Bearer $TOKEN" "$CMS/api/authoring/v1$1"; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$WEB_PID" ]] && kill "$WEB_PID" 2>/dev/null && wait "$WEB_PID" 2>/dev/null
  [[ -n "$CMS_PID" ]] && kill "$CMS_PID" 2>/dev/null && wait "$CMS_PID" 2>/dev/null
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  [[ $status -ne 0 ]] && echo "Logs are in $WORK (cms.log, web.log, playwright.log)." >&2
  exit $status
}
for port in "$PG_PORT" "$CMS_PORT" "$WEB_PORT"; do
  if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then fail "port $port is in use (see ARONIA_E2E_TESTING_*_PORT)"; fi
done
trap cleanup EXIT INT TERM
rm -rf "$WORK"
mkdir -p "$WORK"
cd "$ROOT"

if prebuilt; then
  require_built samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll src/Aronia.Cli/bin/Debug/net10.0/aronia.dll samples/web/dist/server/server.js
else
  step "Building the host, the npm packages and the front end"
  build_retry "$ROOT" "$WORK/build.log" dotnet build samples/Example.Cms -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the host didn't build"; }
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
  pnpm install --frozen-lockfile --silent
  pnpm --filter "./packages/*" build >/dev/null
  pnpm --filter example-web build >"$WORK/web-build.log" 2>&1 || { cat "$WORK/web-build.log" >&2; fail "the front end didn't build"; }
  ok "built"
fi

step "Playwright's headless Chromium ($PLAYWRIGHT)"
export PLAYWRIGHT_BROWSERS_PATH="$PLAYWRIGHT/browsers"
mkdir -p "$PLAYWRIGHT"
# Under the folder's lock (scripts/prebuilt.sh): other E2E scripts install there too.
(cd samples/web && flock "$PLAYWRIGHT/.install.lock" pnpm exec playwright install chromium-headless-shell) >"$WORK/playwright-browser.log" 2>&1 || { cat "$WORK/playwright-browser.log" >&2; fail "installing headless Chromium failed"; }
ok "headless Chromium for @playwright/test $(cd samples/web && pnpm exec playwright --version)"

step "Postgres, the sample host and its seed, the front end"
"$CONTAINER_CLI" run -d --name "$CONTAINER" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_e2e -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
for _ in $(seq 1 60); do
  "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null 2>&1 && break
  sleep 0.5
done
"$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null || fail "Postgres didn't start"
(
  cd samples/Example.Cms
  ASPNETCORE_ENVIRONMENT=Development \
  ConnectionStrings__aronia="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia_e2e" \
  "Aronia__Authoring__DevelopmentToken=$TOKEN" \
  Blobs__Root="$WORK/blobs" Aronia__Media__StagingDirectory="$WORK/staging" \
  exec dotnet bin/Debug/net10.0/Example.Cms.dll --urls "$CMS"
) >"$WORK/cms.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$CMS_PID" || fail "the host exited"; sleep 0.5; done
curl -fsS -o /dev/null "$CMS/health/ready" || fail "the host didn't become ready"
export ARONIA_CONFIG_DIR="$WORK/aronia-config" ARONIA_AGENT=0
aronia() { (cd "$ROOT/samples" && dotnet run --no-build --project ../src/Aronia.Cli -- "$@"); }
aronia login --env "$CMS" --json >"$WORK/login.json" || { cat "$WORK/login.json" >&2; fail "aronia login failed"; }
aronia seed --env "$CMS" --json >"$WORK/seed.json" || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }
(
  cd samples/web
  NODE_ENV=production ARONIA_URL="$CMS" exec node node_modules/srvx/bin/srvx.mjs serve --prod --entry ./dist/server/server.js \
    --static ../client --port "$WEB_PORT" --host 127.0.0.1
) >"$WORK/web.log" 2>&1 &
WEB_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$WEB/" 2>/dev/null && break; kill -0 "$WEB_PID" || fail "the front end exited"; sleep 0.5; done
curl -fsS -o /dev/null "$WEB/" || fail "the front end didn't start"
ok "the host at $CMS (the sample seeded), the front end at $WEB"

step "playwright test: two workers on @aronia-cms/testing's fixtures"
export ARONIA_URL="$CMS" ARONIA_TOKEN="$TOKEN" E2E_WEB="$WEB"
(cd samples/web && pnpm exec playwright test) >"$WORK/playwright.log" 2>&1 || { cat "$WORK/playwright.log" >&2; fail "the Playwright suite failed"; }
grep -E "passed" "$WORK/playwright.log" | tail -1
grep -qE "\b8 passed\b" "$WORK/playwright.log" || { cat "$WORK/playwright.log" >&2; fail "the suite didn't pass all eight tests"; }
ok "the suite passed: drafts only through a worker's preview, isolated workers, the sandbox's published state, keep"
(cd samples/web && pnpm exec playwright test --grep "sandbox") >"$WORK/playwright-again.log" 2>&1 || { cat "$WORK/playwright-again.log" >&2; fail "running the suite again (global setup applying the seed again) failed"; }
ok "a second run applies the seed again (idempotent) and passes"

step "What the workers left behind"
api "/changesets?limit=100" >"$WORK/changesets.json"
workers="$(json '$.items.filter(c => c.title.startsWith("Playwright: worker"))' <"$WORK/changesets.json")"
[[ "$(echo "$workers" | json '$.length >= 2')" == "true" ]] || { echo "$workers" >&2; fail "fewer than two workers' changesets"; }
[[ "$(echo "$workers" | json '$.every(c => c.state === "abandoned")')" == "true" ]] || { echo "$workers" >&2; fail "a worker's changeset wasn't abandoned"; }
ok "every worker had its own changeset, abandoned when it ended ($(echo "$workers" | json '$.length') of them)"
curl -fsS "$CMS/api/query/v1/sites/main/routes?limit=500" >"$WORK/routes.json"
[[ "$(json '$.items.filter(r => r.path.startsWith("/playground/sandbox-")).length' <"$WORK/routes.json")" == "0" ]] || { json '$.items.map(r => r.path)' <"$WORK/routes.json" >&2; fail "a sandbox (or a page a test published in it) was left behind"; }
[[ "$(json '$.items.filter(r => /^\/playground\/draft-w/.test(r.path)).length' <"$WORK/routes.json")" == "0" ]] || fail "a page created in a worker's changeset was published"
kept="$(json '$.items.filter(r => /^\/playground\/kept-w\d+$/.test(r.path)).map(r => r.id)' <"$WORK/routes.json")"
[[ "$(echo "$kept" | json '$.length >= 1')" == "true" ]] || { json '$.items.map(r => r.path)' <"$WORK/routes.json" >&2; fail "the page a test kept (keep: true) is gone"; }
ok "the sandboxes and what the tests published are deleted; what a test kept is still published"
[[ "$(curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/playground/greeting" | json '$.entry.fields.heading')" == "Hello" ]] || fail "the published greeting changed"
ok "published content the tests drafted over never changed"
for id in $(echo "$kept" | json '$.join(" ")'); do
  curl -fsS -o /dev/null -X POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" --data '{"target":"shared"}' "$CMS/api/authoring/v1/entries/$id/delete" || fail "deleting the kept page failed"
done

step "@aronia-cms/testing end to end: passed"
