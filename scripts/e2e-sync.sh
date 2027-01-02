#!/usr/bin/env bash
# The M10-B end-to-end proof: environment sync and restored-mode detection (docs/spec/11-dx-testing.md#environment-sync).
#
#   1. Postgres 18 in Podman with three databases, and three sample hosts on them: "prod" (the source, seeded with the
#      sample's plan), "dev" (a development environment that pulls from prod, configured with prod as a sync source and
#      a read-only token of it) and "staging" (stamped by a development start, then run as staging).
#   2. aronia sync pull --from prod --scrub into dev: the seed comes over by id in one sync changeset, published; the
#      author's email ([PersonalData]) doesn't; the hero image falls through from prod on first use, and aronia sync
#      files fetches every other file at once (a second run fetches nothing).
#   3. A conflict: dev and prod both change the article; the pull leaves dev's alone and reports it, --theirs takes prod's.
#   4. A tag prod deletes is deleted on dev; once prod restores and publishes it again, the next pull brings it back.
#   5. Restored mode: staging starts against a database another environment stamped, reports it (aronia env status,
#      doctor) and runs nothing outbound until aronia env adopt (with the confirm token from its dry run).
#   6. aronia sync push --to staging from dev: a sync changeset there, waiting for approval; a person publishes it, and
#      the next push applies a change on dev with no conflicts.
#
# Everything it starts is stopped and removed on exit. Needs: podman (or docker), dotnet, node, curl. Ports and the
# container name can be changed with ARONIA_E2E_SYNC_PG_PORT, ARONIA_E2E_SYNC_PROD_PORT, ARONIA_E2E_SYNC_DEV_PORT,
# ARONIA_E2E_SYNC_STAGING_PORT and ARONIA_E2E_SYNC_CONTAINER.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
PG_PORT="${ARONIA_E2E_SYNC_PG_PORT:-55441}"
PROD_PORT="${ARONIA_E2E_SYNC_PROD_PORT:-5191}"
DEV_PORT="${ARONIA_E2E_SYNC_DEV_PORT:-5192}"
STAGING_PORT="${ARONIA_E2E_SYNC_STAGING_PORT:-5193}"
CONTAINER="${ARONIA_E2E_SYNC_CONTAINER:-aronia-e2e-sync-pg-$$}"
WORK="$ROOT/artifacts/e2e-sync"
PROD="http://127.0.0.1:$PROD_PORT"
DEV="http://127.0.0.1:$DEV_PORT"
STAGING="http://127.0.0.1:$STAGING_PORT"
TOKEN="aru_dev_local_example_token"
CONTAINER_CLI="$(command -v podman || command -v docker)"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0

PROD_PID=""
DEV_PID=""
STAGING_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }

# stop PID: stops a host this script started (started in a subshell, so it isn't this shell's child to wait for).
stop() {
  local pid="$1"
  [[ -z "$pid" ]] && return 0
  kill "$pid" 2>/dev/null || return 0
  for _ in $(seq 1 60); do
    kill -0 "$pid" 2>/dev/null || return 0
    sleep 0.25
  done
  kill -9 "$pid" 2>/dev/null
  return 0
}

cleanup() {
  local status=$?
  set +e
  stop "$PROD_PID"
  stop "$DEV_PID"
  stop "$STAGING_PID"
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  if [[ $status -ne 0 ]]; then
    echo "Logs are in $WORK (prod.log, dev.log, staging.log)." >&2
  fi
  exit $status
}
trap cleanup EXIT INT TERM

# json <expression>: reads JSON on stdin and prints the expression evaluated on it as `$` (strings unquoted).
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$1"; }

wait_for() {
  local url="$1" name="$2"
  for _ in $(seq 1 120); do
    if curl -fsS -o /dev/null "$url" 2>/dev/null; then return 0; fi
    sleep 0.5
  done
  fail "$name didn't come up at $url"
}

# api BASE METHOD PATH [BODY]: an Authoring API call with the development token; prints the body, fails on an HTTP error.
api() {
  local base="$1" method="$2" path="$3" body="${4:-}"
  local out status
  out="$(mktemp -p "$WORK")"
  status="$(curl -sS -o "$out" -w '%{http_code}' -X "$method" "$base/api/authoring/v1$path" \
    -H "Authorization: Bearer $TOKEN" ${body:+-H 'Content-Type: application/json' --data "$body"})"
  if [[ "$status" -ge 300 ]]; then
    cat "$out" >&2
    fail "$method $base$path returned HTTP $status"
  fi
  cat "$out"
}

# host NAME PORT DATABASE ENVIRONMENT [VAR=VALUE…]: starts the sample host; prints its PID.
host() {
  local name="$1" port="$2" database="$3" environment="$4"
  shift 4
  local -a token=()
  [[ "$environment" == Development ]] && token=("Aronia__Authoring__DevelopmentToken=$TOKEN")
  (
    cd "$ROOT/samples/Example.Cms"
    exec env ASPNETCORE_ENVIRONMENT="$environment" \
      ConnectionStrings__aronia="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=$database" \
      "${token[@]}" \
      Blobs__Root="$WORK/blobs-$name" Aronia__Media__StagingDirectory="$WORK/staging-$name" "$@" \
      dotnet bin/Debug/net10.0/Example.Cms.dll --urls "http://127.0.0.1:$port"
  ) >>"$WORK/$name.log" 2>&1 &
  echo $!
}

rm -rf "$WORK"
mkdir -p "$WORK"
cd "$ROOT"

if prebuilt; then
  require_built samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll src/Aronia.Cli/bin/Debug/net10.0/aronia.dll
else
  step "Building the .NET solution"
  build_retry "$ROOT" "$WORK/build.log" dotnet build Aronia.slnx -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the solution didn't build"; }
  ok "built"
fi

step "Starting Postgres 18 ($CONTAINER on port $PG_PORT) with three databases"
"$CONTAINER_CLI" rm -f "$CONTAINER" >/dev/null 2>&1 || true
"$CONTAINER_CLI" run -d --name "$CONTAINER" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_prod \
  -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
for _ in $(seq 1 60); do
  if "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_prod >/dev/null 2>&1; then break; fi
  sleep 0.5
done
"$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_prod >/dev/null || fail "Postgres didn't start"
for db in aronia_dev aronia_staging; do
  "$CONTAINER_CLI" exec "$CONTAINER" psql -h 127.0.0.1 -U postgres -q -c "CREATE DATABASE $db" >/dev/null
done
ok "Postgres is ready: aronia_prod, aronia_dev, aronia_staging"

export ARONIA_CONFIG_DIR="$WORK/aronia-config" ARONIA_AGENT=0
aronia() { (cd "$ROOT/samples" && dotnet run --no-build --project ../src/Aronia.Cli -- "$@"); }

step "Starting prod at $PROD and seeding it (aronia seed)"
PROD_PID="$(host prod "$PROD_PORT" aronia_prod Development Aronia__EnvironmentName=prod)"
wait_for "$PROD/api/query/v1/schema" "prod"
aronia login --env "$PROD" --json >"$WORK/login-prod.json" || { cat "$WORK/login-prod.json" >&2; fail "aronia login (prod) failed"; }
aronia seed --env "$PROD" --json >"$WORK/seed.json" || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }
SEED_NS="$(sed -n 's/^namespace: *//p' samples/seed/plan.yaml)"
uuid5() {
  node -e 'const c=require("crypto");const h=c.createHash("sha1").update(Buffer.concat([Buffer.from(process.argv[1].replace(/-/g,""),"hex"),Buffer.from(process.argv[2])])).digest();h[6]=(h[6]&15)|80;h[8]=(h[8]&63)|128;const x=h.subarray(0,16).toString("hex");console.log(x.slice(0,8)+"-"+x.slice(8,12)+"-"+x.slice(12,16)+"-"+x.slice(16,20)+"-"+x.slice(20))' "$SEED_NS" "$1"
}
ARTICLE_ID="$(uuid5 autumn-layering)"
AUTHOR_ID="$(uuid5 ingrid)"
api "$PROD" PATCH "/entries/$AUTHOR_ID" '{"set":{"email":"ingrid@example.com"}}' >/dev/null
api "$PROD" POST "/entries/$AUTHOR_ID/publish" >/dev/null
[[ "$(api "$PROD" GET /status | json '$.identity.name')" == "prod" ]] || fail "prod didn't stamp its database as prod"
# A read-only token of prod for dev's sync source.
SOURCE_TOKEN="$(aronia token create "dev's sync" --scope content:read --env "$PROD" --json | json '$.data.secret')"
[[ "$SOURCE_TOKEN" == aru_* ]] || fail "no token for the sync source"
ok "prod is seeded (article $ARTICLE_ID, author $AUTHOR_ID with an email), and dev has a content:read token of it"

step "Starting dev at $DEV with prod as its sync source"
DEV_PID="$(host dev "$DEV_PORT" aronia_dev Development Aronia__Sync__Sources__prod__Url="$PROD" Aronia__Sync__Sources__prod__Token="$SOURCE_TOKEN")"
wait_for "$DEV/api/query/v1/schema" "dev"
aronia login --env "$DEV" --json >"$WORK/login-dev.json" || { cat "$WORK/login-dev.json" >&2; fail "aronia login (dev) failed"; }
curl -fsS -o /dev/null -w '%{http_code}' "$DEV/api/query/v1/entries/$ARTICLE_ID?site=main" 2>/dev/null | grep -q 200 && fail "dev has the article before any sync"
ok "dev is up and empty"

step "aronia sync pull --from prod --scrub into dev"
pull() {
  local out="$1"
  shift
  for _ in $(seq 1 30); do
    aronia sync pull --from prod --env "$DEV" --json "$@" >"$out" || { cat "$out" >&2; fail "aronia sync pull failed"; }
    # The source's feed trails its commits for a moment (it is read in transaction order): pull until something comes.
    [[ "$(json '$.data.step' <"$out")" != "upToDate" ]] && return 0
    sleep 0.5
  done
}
pull "$WORK/pull.json" --scrub
[[ "$(json '$.data.step' <"$WORK/pull.json")" == "published" ]] || { cat "$WORK/pull.json" >&2; fail "the pull didn't publish its sync changeset"; }
CHANGESET="$(json '$.data.changeset' <"$WORK/pull.json")"
[[ "$(api "$DEV" GET "/changesets/$CHANGESET" | json '$.kind')" == "sync" ]] || fail "the pull didn't write a sync changeset"
curl -fsS "$DEV/api/query/v1/entries/$ARTICLE_ID?site=main&select=heading,hero" >"$WORK/dev-article.json"
[[ "$(json '$.fields.heading' <"$WORK/dev-article.json")" == "Layering for autumn hikes" ]] || { cat "$WORK/dev-article.json" >&2; fail "dev doesn't serve the article by its id"; }
curl -fsS "$DEV/api/query/v1/entries/$AUTHOR_ID?site=main" >"$WORK/dev-author.json"
[[ "$(json '$.fields.name' <"$WORK/dev-author.json")" == "Ingrid Haugland" ]] || { cat "$WORK/dev-author.json" >&2; fail "dev doesn't serve the author"; }
[[ "$(json '$.fields.email' <"$WORK/dev-author.json")" == "null" ]] || fail "the author's email ([PersonalData]) came over despite --scrub"
ok "the seed came over by id in sync changeset $CHANGESET, published; the author's email was scrubbed"
aronia sync pull --from prod --env "$DEV" --json >"$WORK/pull-again.json"
[[ "$(json '$.data.step' <"$WORK/pull-again.json")" == "upToDate" ]] || { cat "$WORK/pull-again.json" >&2; fail "pulling again wasn't up to date"; }
ok "pulling again: up to date (dev keeps the cursor)"

step "Blob fall-through: the hero image comes from prod on first use"
HERO_URL="$(json '$.fields.hero.url' <"$WORK/dev-article.json")"
[[ "$HERO_URL" == /api/query/v1/assets/* ]] || { cat "$WORK/dev-article.json" >&2; fail "the article's hero has no asset URL on dev"; }
[[ -z "$(find "$WORK/blobs-dev" -type f 2>/dev/null)" ]] || fail "dev copied files up front"
curl -fsS -o "$WORK/hero-dev.jpg" "$DEV$HERO_URL" || fail "dev doesn't serve the hero"
curl -fsS -o "$WORK/hero-prod.jpg" "$PROD$HERO_URL" || fail "prod doesn't serve the hero"
cmp -s "$WORK/hero-dev.jpg" "$WORK/hero-prod.jpg" || fail "dev served other bytes than prod's"
[[ -n "$(find "$WORK/blobs-dev" -type f)" ]] || fail "dev didn't keep the fetched file"
ok "dev fetched the hero from prod when it was first asked for (checked by its SHA-256) and kept it"

step "aronia sync files: every other file at once"
aronia sync files --from prod --env "$DEV" --json >"$WORK/files.json" || { cat "$WORK/files.json" >&2; fail "aronia sync files failed"; }
[[ "$(json '$.data.failed.length + "/" + $.data.left' <"$WORK/files.json")" == "0/0" ]] || { cat "$WORK/files.json" >&2; fail "aronia sync files left files behind"; }
[[ "$(json '$.data.present' <"$WORK/files.json")" -ge 1 ]] || { cat "$WORK/files.json" >&2; fail "the hero, fetched on first use, wasn't found here already"; }
[[ "$(find "$WORK/blobs-dev" -type f | wc -l)" -ge "$(json '$.data.fetched + $.data.present' <"$WORK/files.json")" ]] || fail "dev didn't keep the files it fetched"
aronia sync files --from prod --env "$DEV" --json >"$WORK/files-again.json" || { cat "$WORK/files-again.json" >&2; fail "aronia sync files failed the second time"; }
[[ "$(json '$.data.fetched + $.data.present + $.data.left' <"$WORK/files-again.json")" == 0 ]] || { cat "$WORK/files-again.json" >&2; fail "a second run fetched something"; }
ok "aronia sync files fetched $(json '$.data.fetched' <"$WORK/files.json") file(s), found the hero here, and a second run had nothing to do"

step "A conflict: dev and prod both change the article"
api "$DEV" PATCH "/entries/$ARTICLE_ID" '{"locale":"en","set":{"heading":"Layering, from dev"}}' >/dev/null
api "$DEV" POST "/entries/$ARTICLE_ID/publish" >/dev/null
api "$PROD" PATCH "/entries/$ARTICLE_ID" '{"locale":"en","set":{"heading":"Layering, from prod"}}' >/dev/null
api "$PROD" POST "/entries/$ARTICLE_ID/publish" >/dev/null
for _ in $(seq 1 30); do
  aronia sync pull --from prod --env "$DEV" --json >"$WORK/pull-conflict.json" || { cat "$WORK/pull-conflict.json" >&2; fail "the pull failed"; }
  [[ "$(json '$.data.conflicts.length' <"$WORK/pull-conflict.json")" != "0" ]] && break
  sleep 0.5
done
[[ "$(json '$.data.conflicts[0].entry' <"$WORK/pull-conflict.json")" == "$ARTICLE_ID" ]] || { cat "$WORK/pull-conflict.json" >&2; fail "the pull didn't report the article as a conflict"; }
[[ "$(curl -fsS "$DEV/api/query/v1/entries/$ARTICLE_ID?site=main" | json '$.fields.heading')" == "Layering, from dev" ]] || fail "the pull overwrote dev's change"
ok "the pull reported the article as a conflict and left dev's change"
aronia sync pull --from prod --theirs --env "$DEV" --json >"$WORK/pull-theirs.json" || { cat "$WORK/pull-theirs.json" >&2; fail "the pull with --theirs failed"; }
[[ "$(curl -fsS "$DEV/api/query/v1/entries/$ARTICLE_ID?site=main" | json '$.fields.heading')" == "Layering, from prod" ]] || { cat "$WORK/pull-theirs.json" >&2; fail "--theirs didn't take prod's change"; }
ok "--theirs took prod's state"

step "An entry deleted on prod, then restored and published there, comes back on dev"
# pull_until URL STATUS: pulls from prod until dev answers URL with STATUS (the source's feed trails its commits).
pull_until() {
  local url="$1" want="$2"
  for _ in $(seq 1 30); do
    aronia sync pull --from prod --env "$DEV" --json >"$WORK/pull-until.json" || { cat "$WORK/pull-until.json" >&2; fail "the pull failed"; }
    [[ "$(curl -sS -o /dev/null -w '%{http_code}' "$url")" == "$want" ]] && return 0
    sleep 0.5
  done
  cat "$WORK/pull-until.json" >&2
  fail "dev didn't answer $want for $url"
}
api "$PROD" POST /entries '{"type":"tag","fields":{"label":"Restorable"}}' >"$WORK/restorable.json"
RESTORABLE="$(json '$.entry.id' <"$WORK/restorable.json")"
api "$PROD" POST "/entries/$RESTORABLE/publish" >/dev/null
pull_until "$DEV/api/query/v1/entries/$RESTORABLE?site=main" 200
api "$PROD" POST "/entries/$RESTORABLE/delete" >/dev/null
pull_until "$DEV/api/query/v1/entries/$RESTORABLE?site=main" 404
api "$PROD" POST "/entries/$RESTORABLE/restore" >/dev/null
api "$PROD" POST "/entries/$RESTORABLE/publish" >/dev/null
pull_until "$DEV/api/query/v1/entries/$RESTORABLE?site=main" 200
aronia sync pull --from prod --env "$DEV" --json >"$WORK/pull-after-restore.json" || { cat "$WORK/pull-after-restore.json" >&2; fail "a pull after the restore failed"; }
ok "the tag was deleted on dev with prod, came back once prod restored it, and pulls go on"

step "Restored mode: staging over a database a development start stamped"
STAGING_PID="$(host staging "$STAGING_PORT" aronia_staging Development)"
wait_for "$STAGING/api/query/v1/schema" "staging (development start)"
aronia login --env "$STAGING" --json >"$WORK/login-staging-dev.json" || fail "aronia login (staging, development) failed"
# What the local developer made there works only on a development host (M10-C2): its service token too.
DEV_MADE="$(api "$STAGING" POST /tokens '{"kind":"service","name":"e2e","scopes":["content:read","admin"],"roles":["admin"]}' | json '$.secret')"
[[ "$DEV_MADE" == ars_* ]] || fail "no service token from the development start"
stop "$STAGING_PID"
STAGING_VARS=(Aronia__Environment=staging Aronia__Sync__PushFrom__0=development Aronia__Identity__Issuer="$STAGING" Aronia__RateLimits__Enabled=false "Aronia__Access__Grants__ops__User=ops@example.com" "Aronia__Access__Grants__ops__Roles__0=admin")
# Host code's bootstrap issues the first token on staging, as a user granted admin there (the sample's bootstrap-token).
STAGING_TOKEN="$(cd "$ROOT/samples/Example.Cms" && env ASPNETCORE_ENVIRONMENT=Staging \
  ConnectionStrings__aronia="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia_staging" \
  Blobs__Root="$WORK/blobs-staging" "${STAGING_VARS[@]}" dotnet bin/Debug/net10.0/Example.Cms.dll bootstrap-token ops@example.com e2e admin 2>>"$WORK/staging.log" | grep -E '^aru_' | tail -n 1)"
[[ "$STAGING_TOKEN" == aru_* ]] || fail "the bootstrap issued no token for staging"
STAGING_PID="$(host staging "$STAGING_PORT" aronia_staging Staging "${STAGING_VARS[@]}")"
wait_for "$STAGING/api/query/v1/schema" "staging"
[[ "$(curl -sS -o /dev/null -w '%{http_code}' "$STAGING/api/authoring/v1/status" -H "Authorization: Bearer $DEV_MADE")" == "401" ]] \
  || fail "a token the local developer made signs in on staging"
aronia login --token "$STAGING_TOKEN" --env "$STAGING" --json >"$WORK/login-staging.json" || { cat "$WORK/login-staging.json" >&2; fail "aronia login --token (staging) failed"; }
aronia env status --env "$STAGING" --json >"$WORK/env-status.json" || { cat "$WORK/env-status.json" >&2; fail "aronia env status failed"; }
[[ "$(json '$.data.restored' <"$WORK/env-status.json")" == "true" ]] || { cat "$WORK/env-status.json" >&2; fail "staging didn't detect the database as restored"; }
grep -q "restored mode" "$WORK/staging.log" || fail "staging didn't log restored mode"
aronia doctor --env "$STAGING" --json >"$WORK/doctor.json" || true
[[ "$(json '$.data.findings.find(f => f.check === "restored").severity' <"$WORK/doctor.json")" == "warning" ]] || { cat "$WORK/doctor.json" >&2; fail "doctor didn't warn about restored mode"; }
# Outside production adopting turns off what came with the copy, so it needs the confirm token from its dry run.
aronia env adopt --env "$STAGING" --json >"$WORK/adopt-refused.json" 2>/dev/null && fail "aronia env adopt ran without confirming"
ADOPT_CONFIRM="$(json '$.error.details.confirmToken' <"$WORK/adopt-refused.json")"
[[ -n "$ADOPT_CONFIRM" ]] || { cat "$WORK/adopt-refused.json" >&2; fail "aronia env adopt gave no confirm token"; }
aronia env adopt --env "$STAGING" --confirm "$ADOPT_CONFIRM" --json >"$WORK/adopt.json" || { cat "$WORK/adopt.json" >&2; fail "aronia env adopt failed"; }
[[ "$(json '$.data.kind' <"$WORK/adopt.json")" == "staging" ]] || fail "adopting didn't stamp staging"
[[ "$(aronia env status --env "$STAGING" --json | json '$.data.restored')" == "false" ]] || fail "staging still reports restored after adopting"
ok "staging reported the database as restored (env status, doctor) until aronia env adopt"

step "aronia sync push --to staging from dev: a sync changeset waiting for approval"
api "$DEV" POST /entries '{"type":"tag","fields":{"label":"Synced"}}' >"$WORK/tag.json"
TAG_ID="$(json '$.entry.id' <"$WORK/tag.json")"
api "$DEV" POST "/entries/$TAG_ID/publish" >/dev/null
for _ in $(seq 1 30); do
  aronia sync push --to "$STAGING" --env "$DEV" --json >"$WORK/push.json" || { cat "$WORK/push.json" >&2; fail "aronia sync push failed"; }
  [[ "$(json '$.data.step' <"$WORK/push.json")" == "awaitingApproval" ]] && break
  sleep 0.5
done
[[ "$(json '$.data.step' <"$WORK/push.json")" == "awaitingApproval" ]] || { cat "$WORK/push.json" >&2; fail "the push to staging doesn't wait for approval"; }
PUSHED="$(json '$.data.changeset' <"$WORK/push.json")"
[[ "$(json '$.data.approvalUrl' <"$WORK/push.json")" == "$STAGING/admin/changesets/$PUSHED" ]] || fail "the push gave no approval link"
STATE="$(curl -fsS "$STAGING/api/authoring/v1/changesets/$PUSHED" -H "Authorization: Bearer $STAGING_TOKEN" | json '$.state')"
[[ "$STATE" == "in_review" ]] || fail "the pushed changeset is $STATE, not in_review"
curl -sS -o /dev/null -w '%{http_code}' "$STAGING/api/query/v1/entries/$TAG_ID?site=main" | grep -q 404 || fail "the pushed tag is published on staging before approval"
ok "the push became sync changeset $PUSHED on staging, in review, nothing published yet"

step "A person publishes the push on staging; the next push applies a change with no conflicts"
curl -fsS -X POST "$STAGING/api/authoring/v1/changesets/$PUSHED/publish" -H "Authorization: Bearer $STAGING_TOKEN" -H 'Content-Type: application/json' \
  --data '{}' >"$WORK/publish-push.json" || { cat "$WORK/publish-push.json" >&2; fail "publishing the pushed changeset on staging failed"; }
[[ "$(curl -sS -o /dev/null -w '%{http_code}' "$STAGING/api/query/v1/entries/$TAG_ID?site=main")" == "200" ]] || fail "the tag isn't published on staging"
api "$DEV" PATCH "/entries/$TAG_ID" '{"set":{"label":"Synced again"}}' >/dev/null
api "$DEV" POST "/entries/$TAG_ID/publish" >/dev/null
for _ in $(seq 1 30); do
  aronia sync push --to "$STAGING" --env "$DEV" --json >"$WORK/push-again.json" || { cat "$WORK/push-again.json" >&2; fail "the second push failed"; }
  [[ "$(json '$.data.written' <"$WORK/push-again.json")" != "0" ]] && break
  sleep 0.5
done
[[ "$(json '$.data.written' <"$WORK/push-again.json")" != "0" ]] || { cat "$WORK/push-again.json" >&2; fail "the second push wrote nothing"; }
[[ "$(json '$.data.conflicts.length' <"$WORK/push-again.json")" == "0" ]] || { cat "$WORK/push-again.json" >&2; fail "the second push reported what the first brought as conflicts"; }
[[ "$(json '$.data.step' <"$WORK/push-again.json")" == "awaitingApproval" ]] || { cat "$WORK/push-again.json" >&2; fail "the second push doesn't wait for approval"; }
ok "after the first push was published, the second applied the tag's change with no conflicts and waits for approval"

step "All environment sync and restored-mode checks passed"
