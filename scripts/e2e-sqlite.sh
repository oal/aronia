#!/usr/bin/env bash
# The proof that a site runs on SQLite storage as it would in production (docs/spec/02-architecture.md#sqlite-storage).
#
#   1. Publish the sample host (Release) and start it in the Production environment on a SQLite file: no database server.
#      A second process on the file is refused, and so is a host without the worker's role.
#   2. Seed it with the CLI (aronia login, aronia seed), register the front end's GraphQL documents, and fetch the built
#      front end's pages (samples/web).
#   3. Publish, preview, search, upload an image and render it, a signed webhook, the tree, doctor.
#   4. storage.backup run by the CLI; a SIGKILL after more publishes, and a restart that has them all.
#   5. The backup restored over the file with the killed host's log left beside it: the site as it was at the backup.
#   6. Moving: environment sync from the SQLite site into an empty site on Postgres, and from there into an empty SQLite
#      file; every page of the site and its files compared. It needs podman (or docker); ARONIA_E2E_SQLITE_MOVE=0 skips it.
#
# Needs dotnet, node, pnpm, curl. Ports: ARONIA_E2E_SQLITE_{CMS,OTHER,WEB,HOOK,PG}_PORT. Everything it starts is stopped
# and removed on exit (by PID, the container by its own name); it writes under artifacts/e2e-sqlite only.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
CMS_PORT="${ARONIA_E2E_SQLITE_CMS_PORT:-5206}"
OTHER_PORT="${ARONIA_E2E_SQLITE_OTHER_PORT:-5207}"
WEB_PORT="${ARONIA_E2E_SQLITE_WEB_PORT:-3206}"
HOOK_PORT="${ARONIA_E2E_SQLITE_HOOK_PORT:-3207}"
PG_PORT="${ARONIA_E2E_SQLITE_PG_PORT:-55452}"
CONTAINER="aronia-e2e-sqlite-pg-$$"
WORK="$ROOT/artifacts/e2e-sqlite"
CMS="http://127.0.0.1:$CMS_PORT"
OTHER="http://127.0.0.1:$OTHER_PORT"
WEB="http://127.0.0.1:$WEB_PORT"
MOVE="${ARONIA_E2E_SQLITE_MOVE:-1}"
CONTAINER_CLI=""
if [[ "$MOVE" == 1 ]]; then CONTAINER_CLI="$(command -v podman || command -v docker)"; fi
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_NOLOGO=1
export ARONIA_CONFIG_DIR="$WORK/cli-config" ARONIA_AGENT=0

CMS_PID=""
OTHER_PID=""
STARTED=""
WEB_PID=""
HOOK_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
# json <expression>: reads JSON on stdin and prints the expression evaluated on it as `$` (strings unquoted).
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$1"; }
stop() { if [[ -n "$1" ]]; then kill "${2:--TERM}" "$1" 2>/dev/null; wait "$1" 2>/dev/null; fi || true; }

cleanup() {
  local status=$?
  set +e
  stop "$WEB_PID"; stop "$HOOK_PID"; stop "$CMS_PID"; stop "$OTHER_PID"; stop "$STARTED"
  [[ -n "$CONTAINER_CLI" ]] && "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  [[ $status -ne 0 ]] && echo "Logs are in $WORK (cms.log, other.log, web.log)." >&2
  exit $status
}
# Another process's host on a port would answer the checks below.
for port in "$CMS_PORT" "$OTHER_PORT" "$WEB_PORT" "$HOOK_PORT" "$PG_PORT"; do
  if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then fail "port $port is in use (see ARONIA_E2E_SQLITE_*_PORT)"; fi
done
trap cleanup EXIT INT TERM

# site URL DATABASE FOLDER [VAR=VALUE…]: the environment of a production host, one variable a line.
site() {
  local url="$1" database="$2" folder="$3"
  shift 3
  printf '%s\n' ASPNETCORE_ENVIRONMENT=Production "ConnectionStrings__aronia=$database" "Blobs__Root=$folder/blobs" "Aronia__Media__StagingDirectory=$folder/staging" \
    "Aronia__Identity__Issuer=$url" Aronia__RateLimits__Enabled=false Aronia__Webhooks__AllowPrivateTargets=true \
    Aronia__Access__Grants__ops__User=ops@example.com Aronia__Access__Grants__ops__Roles__0=admin Aronia__Access__Grants__ops__Roles__1=mover \
    Aronia__Access__Roles__mover__0=sync.readPersonalData Aronia__Access__Roles__mover__1=content.backdate Aronia__Sync__RequireScrub=false "$@"
}
# token SITE-VARIABLES…: a token for ops@example.com, made by the host's code while no host runs on the database.
token() {
  (cd "$WORK/host" && env "$@" dotnet Example.Cms.dll bootstrap-token ops@example.com e2e admin content:read content:write content:publish content:delete 2>>"$WORK/bootstrap.log" | grep -E '^aru_' | tail -n 1)
}
# start NAME URL SITE-VARIABLES…: starts the host in the background; its PID is in STARTED.
start() {
  local name="$1" url="$2"
  shift 2
  (cd "$WORK/host" && exec env "$@" dotnet Example.Cms.dll --urls "$url") >>"$WORK/$name.log" 2>&1 &
  STARTED=$!
  for _ in $(seq 1 120); do
    curl -fsS -o /dev/null "$url/health/ready" 2>/dev/null && return 0
    kill -0 "$STARTED" 2>/dev/null || { tail -30 "$WORK/$name.log" >&2; fail "$name exited"; }
    sleep 0.5
  done
  tail -30 "$WORK/$name.log" >&2
  fail "$name didn't become ready at $url"
}
# refused TEXT VAR=VALUE…: the host started with these variables too must stop by itself, saying TEXT.
refused() {
  local text="$1" status=0
  shift
  # A host that won't start ends with an unhandled exception: no core file, and not the shell's word for it.
  { (ulimit -c 0; cd "$WORK/host" && env "${SITE[@]}" "$@" timeout 60 dotnet Example.Cms.dll --urls "$OTHER" >"$WORK/refused.log" 2>&1); } 2>/dev/null || status=$?
  [[ "$status" != 0 && "$status" != 124 ]] || { tail -5 "$WORK/refused.log" >&2; fail "a host that should be refused ended with $status"; }
  grep -qF -- "$text" "$WORK/refused.log" || { tail -20 "$WORK/refused.log" >&2; fail "the refusal doesn't say '$text'"; }
}
# api METHOD PATH [BODY]: an Authoring API call on the SQLite site; prints the body, fails on an HTTP error.
api() {
  local out status
  out="$(mktemp -p "$WORK")"
  status="$(curl -sS -o "$out" -w '%{http_code}' -X "$1" "$CMS/api/authoring/v1$2" -H "Authorization: Bearer $TOKEN" ${3:+-H 'Content-Type: application/json' --data "$3"})"
  if [[ "$status" -ge 300 ]]; then cat "$out" >&2; fail "$1 $2 returned HTTP $status"; fi
  cat "$out"
}
# The sample serves two sites: reads that aren't under /sites/{site} name the main one.
read_api() { local p="$1"; case "$p" in /entries*|/search*) [[ "$p" == *site=* ]] || { [[ "$p" == *\?* ]] && p="$p&site=main" || p="$p?site=main"; };; esac; curl -fsS "$CMS/api/query/v1$p"; }
heading() { read_api "/entries/$1" | json '$.fields.heading'; }
# publish ID HEADING: edits an article and publishes it.
publish() { api PATCH "/entries/$1" "{\"set\":{\"heading\":\"$2\"}}" >/dev/null; api POST "/entries/$1/publish" '{}' >/dev/null; }
# until EXPRESSION COMMAND…: runs the command until the expression holds for the JSON it prints (what trails a publish).
until_true() {
  local expression="$1"
  shift
  for _ in $(seq 1 60); do
    "$@" >"$WORK/until.json" 2>"$WORK/until.err" && [[ "$(json "$expression" <"$WORK/until.json")" == true ]] && return 0
    sleep 0.5
  done
  cat "$WORK/until.json" "$WORK/until.err" >&2
  return 1
}
aronia() { (cd "$ROOT/samples" && dotnet run --no-build --project ../src/Aronia.Cli -- "$@"); }
# login URL TOKEN, then cli URL NAME ARGS…: the CLI against a site, its envelope in WORK/NAME.json.
login() { aronia login --token "$2" --env "$1" --json >"$WORK/login.json" || { cat "$WORK/login.json" >&2; fail "aronia login failed at $1"; }; }
cli() {
  local url="$1" name="$2"
  shift 2
  aronia "$@" --env "$url" --json >"$WORK/$name.json" || { cat "$WORK/$name.json" >&2; fail "aronia $* failed"; }
}

rm -rf "$WORK"
mkdir -p "$WORK/data"
cd "$ROOT"

step "Publishing the sample host (Release)"
publish_args sqlite
build_retry "$ROOT" "$WORK/publish.log" dotnet publish samples/Example.Cms -c Release -o "$WORK/host" "${PUBLISH_ARGS[@]}" -nologo -v q \
  || { tail -30 "$WORK/publish.log" >&2; fail "the publish failed"; }
if prebuilt; then
  require_built src/Aronia.Cli/bin/Debug/net10.0/aronia.dll samples/web/dist/server/server.js
else
  step "Building the CLI and the front end"
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
  pnpm install --frozen-lockfile --silent
  pnpm --filter "./packages/*" build >"$WORK/web-build.log" 2>&1 && pnpm --filter example-web build >>"$WORK/web-build.log" 2>&1 || { tail -40 "$WORK/web-build.log" >&2; fail "the front end didn't build"; }
fi
ok "built"

step "Starting it in Production on data/aronia.db"
DB="$WORK/data/aronia.db"
mapfile -t SITE < <(site "$CMS" "Data Source=$DB" "$WORK/data" Aronia__EnvironmentName=production)
TOKEN="$(token "${SITE[@]}")"
[[ "$TOKEN" == aru_* ]] || { tail -20 "$WORK/bootstrap.log" >&2; fail "bootstrap-token printed no token"; }
start cms "$CMS" "${SITE[@]}"
CMS_PID=$STARTED
[[ -f "$DB" && "$(stat -c %a "$DB" 2>/dev/null || stat -f %Lp "$DB")" == 600 ]] || fail "the database isn't a file that only the host's user can read"
ok "the host made the file and its schema, and is ready"
refused "another process has the database" Aronia__Storage__Sqlite__LockTimeout=00:00:01
ok "a second process on the file is refused: $(grep -oE 'process [0-9]+ on [^,.]*' "$WORK/refused.log" | head -1 | sed -E 's/ on .*/ has it/')"
refused "SQLite storage is for one process, so no other can do the rest" Aronia__Roles=web
ok "a host without the worker's role is refused"

step "The seed (aronia login, aronia seed) and the front end"
login "$CMS" "$TOKEN"
if ! aronia seed --env "$CMS" --json >"$WORK/seed.json"; then
  CONFIRM="$(json '$.error?.details?.confirmToken ?? ""' <"$WORK/seed.json")"
  [[ -n "$CONFIRM" ]] || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }
  cli "$CMS" seed seed --confirm "$CONFIRM"
fi
[[ "$(json '$.data.published' <"$WORK/seed.json")" == true ]] || { cat "$WORK/seed.json" >&2; fail "the seed wasn't published"; }
cli "$CMS" register graphql register
(cd samples/web && exec env NODE_ENV=production ARONIA_URL="$CMS" node node_modules/srvx/bin/srvx.mjs serve --prod --entry ./dist/server/server.js \
  --static ../client --port "$WEB_PORT" --host 127.0.0.1) >"$WORK/web.log" 2>&1 &
WEB_PID=$!
for _ in $(seq 1 60); do curl -fsS -o /dev/null "$WEB/" 2>/dev/null && break; sleep 0.5; done
ARTICLE_PATH=/journal/2026/layering-for-autumn-hikes
# page PATH TEXT…: the front end's page has every text.
page() {
  local path="$1" text
  shift
  curl -fsS -o "$WORK/page.html" "$WEB$path" || { tail -20 "$WORK/web.log" >&2; fail "the front end doesn't serve $path"; }
  for text in "$@"; do grep -qF -- "$text" "$WORK/page.html" || fail "$path doesn't have '$text'"; done
}
page / '<h1 class="front-name">Halvard Outdoor</h1>' '<a href="/journal/2026/layering-for-autumn-hikes">Layering for autumn hikes</a>'
page "$ARTICLE_PATH" '<h1>Layering for autumn hikes</h1>' '<h2>About Ingrid Haugland</h2>' '<a href="/journal">Journal</a>'
page /nb/journalen/2026/lag-pa-lag-for-hostturer '<html lang="nb">'
curl -fsS -o "$WORK/sitemap.xml" "$WEB/sitemap.xml" && grep -q "$ARTICLE_PATH" "$WORK/sitemap.xml" || fail "the sitemap lacks the article"
[[ "$(curl -sS -o /dev/null -w '%{http_code}' "$WEB/no-such-page")" == 404 ]] || fail "a missing page isn't a 404"
ok "the front page, an article with its GraphQL part, the Norwegian page, the sitemap and a 404 render from it"

step "Publish, preview, search, upload, webhook"
read_api "/sites/main/resolve?path=$ARTICLE_PATH" >"$WORK/article.json"
ARTICLE="$(json '$.entry.id' <"$WORK/article.json")"
node -e '
  const http = require("http"), fs = require("fs");
  http.createServer((q, r) => { let b = ""; q.on("data", d => b += d).on("end", () => { fs.appendFileSync(process.argv[1], JSON.stringify({ headers: q.headers, body: b }) + "\n"); r.statusCode = 204; r.end(); }); })
    .listen(Number(process.argv[2]), "127.0.0.1");' "$WORK/hooks.jsonl" "$HOOK_PORT" >"$WORK/hook.log" 2>&1 &
HOOK_PID=$!
SECRET="whsec_$(node -e 'console.log(require("crypto").randomBytes(32).toString("base64"))')"
api POST /webhooks "{\"name\":\"front-end\",\"url\":\"http://127.0.0.1:$HOOK_PORT/\",\"kind\":\"revalidate\",\"secret\":\"$SECRET\"}" >/dev/null
api PATCH "/entries/$ARTICLE" '{"set":{"heading":"Layering for rainy mornings"}}' >/dev/null
[[ "$(heading "$ARTICLE")" == "Layering for autumn hikes" ]] || fail "the draft leaked into a published read"
PREVIEW="$(api POST /preview-tokens '{"site":"main","shared":true}' | json '$.secret')"
[[ "$(curl -fsS -H "Authorization: Bearer $PREVIEW" "$CMS/api/query/v1/entries/$ARTICLE?site=main" | json '$.fields.heading')" == "Layering for rainy mornings" ]] || fail "the preview doesn't show the draft"
api POST "/entries/$ARTICLE/publish" '{}' >/dev/null
[[ "$(heading "$ARTICLE")" == "Layering for rainy mornings" ]] || fail "the publish isn't served"
page "$ARTICLE_PATH" '<h1>Layering for rainy mornings</h1>'
ok "a draft shows in a preview only; published, the front end shows it"
until_true '$.items.some(i => i.id === "'"$ARTICLE"'")' read_api "/search?q=mornings" || fail "search doesn't find the new heading"
[[ "$(read_api "/search?q=morning&site=main" | json '$.items.length > 0')" == true ]] || fail "search doesn't match word forms"
ok "search finds the new heading, by another form of the word too"
for _ in $(seq 1 60); do [[ -s "$WORK/hooks.jsonl" ]] && break; sleep 0.5; done
node -e '
  const c = require("crypto"), [file, secret, entry] = process.argv.slice(1), m = JSON.parse(require("fs").readFileSync(file, "utf8").split("\n")[0]), h = m.headers;
  const expected = "v1," + c.createHmac("sha256", Buffer.from(secret.slice(6), "base64")).update(`${h["webhook-id"]}.${h["webhook-timestamp"]}.${m.body}`).digest("base64");
  process.exit(h["webhook-signature"].split(" ").includes(expected) && JSON.parse(m.body).data.tags.includes("e:" + entry) ? 0 : 1);' "$WORK/hooks.jsonl" "$SECRET" "$ARTICLE" || fail "the webhook wasn't delivered, signed and with the entry's tag"
ok "the publish went out as a signed webhook"
cli "$CMS" upload upload seed/files/autumn-fjord.jpg
SHA="$(json '$.data.sha256 ?? $.data.blob?.sha256' <"$WORK/upload.json")"
IMAGE="$(api POST /entries "{\"type\":\"image\",\"fields\":{\"blob\":{\"sha256\":\"$SHA\"},\"alt\":\"A fjord\"}}" | json '$.entry.id')"
api POST "/entries/$IMAGE/publish" '{}' >/dev/null
read_api "/entries/$ARTICLE?select=hero:card" >"$WORK/hero.json"
HERO="$(json '$.fields.hero.url' <"$WORK/hero.json")"
curl -fsS -o "$WORK/hero.jpg" "$CMS$HERO" && cmp -s "$WORK/hero.jpg" samples/seed/files/autumn-fjord.jpg || fail "the original isn't served as uploaded"
curl -fsS -o "$WORK/card.webp" "$CMS$(json '$.fields.hero.presets.card' <"$WORK/hero.json")" && [[ "$(head -c 4 "$WORK/card.webp")" == RIFF ]] || fail "the preset isn't rendered as WebP"
ok "an image uploaded by the CLI becomes an asset; the original and a WebP rendering are served"

step "A changeset, doctor and the backup job"
CHANGESET="$(api POST /changesets '{"title":"Two at once"}' | json '$.id ?? $.changeset.id')"
AUTHOR="$(read_api '/entries?site=main&type=author&limit=1' | json '$.items[0].id')"
api PATCH "/entries/$ARTICLE" "{\"changeset\":\"$CHANGESET\",\"set\":{\"heading\":\"At the backup\"}}" >/dev/null
api PATCH "/entries/$AUTHOR" "{\"changeset\":\"$CHANGESET\",\"set\":{\"name\":\"Author at the backup\"}}" >/dev/null
[[ "$(heading "$ARTICLE")" == "Layering for rainy mornings" ]] || fail "a changeset's draft is published"
api POST "/changesets/$CHANGESET/publish" '{}' >/dev/null
[[ "$(heading "$ARTICLE") $(read_api "/entries/$AUTHOR" | json '$.fields.name')" == "At the backup Author at the backup" ]] || fail "the changeset isn't published whole"
ok "a changeset published both its entries"
cli "$CMS" backup jobs run storage.backup
BACKUP="$(json '($.data.result ?? $.data.run?.result).path' <"$WORK/backup.json")"
[[ -f "$BACKUP" && "$BACKUP" == "$WORK/data/backups/aronia-"*.db ]] || { cat "$WORK/backup.json" >&2; fail "the job made no copy"; }
aronia doctor --env "$CMS" --json >"$WORK/doctor.json" || true
[[ "$(json '["backup","databaseFile"].every(c => $.data.findings.find(f => f.check === c)?.severity === "ok")' <"$WORK/doctor.json")" == true ]] || { cat "$WORK/doctor.json" >&2; fail "doctor doesn't report the file and its backup"; }
ok "aronia jobs run storage.backup made $(basename "$BACKUP"), and doctor reports it"

step "SIGKILL after more publishes, and a restart"
publish "$ARTICLE" "After the backup"
stop "$CMS_PID" -KILL
[[ -s "$DB-wal" ]] || fail "the killed host left no log"
start cms "$CMS" "${SITE[@]}"
CMS_PID=$STARTED
[[ "$(heading "$ARTICLE")" == "After the backup" ]] || fail "a confirmed publish was lost with the process"
page "$ARTICLE_PATH" '<h1>After the backup</h1>'
ok "the publish confirmed before the kill is there, and the front end goes on"

step "Restoring the backup"
publish "$ARTICLE" "Lost with the restore"
stop "$CMS_PID" -KILL
cp "$BACKUP" "$DB"
start cms "$CMS" "${SITE[@]}"
CMS_PID=$STARTED
[[ "$(heading "$ARTICLE")" == "At the backup" ]] || fail "the restored site isn't the one that was copied"
[[ -f "$DB-wal-replaced" ]] || fail "the killed host's log wasn't moved aside"
publish "$ARTICLE" "After the restore"
until_true '$.items.some(i => i.id === "'"$ARTICLE"'")' read_api "/search?q=restore" || fail "search doesn't follow after the restore"
[[ "$(node --no-warnings -e 'const { DatabaseSync } = require("node:sqlite"); console.log(new DatabaseSync(process.argv[1], { readOnly: true }).prepare("PRAGMA integrity_check").get().integrity_check)' "$DB")" == ok ]] || fail "the restored file isn't sound"
ok "the site is as it was at the backup (a log left beside it was moved to aronia.db-wal-replaced), and publishing goes on"

if [[ "$MOVE" == 1 ]]; then
  step "Moving to Postgres by environment sync"
  "$CONTAINER_CLI" run -d --name "$CONTAINER" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_e2e -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
  for _ in $(seq 1 60); do "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null 2>&1 && break; sleep 0.5; done
  api PATCH "/entries/$AUTHOR" '{"set":{"email":"author@example.com"}}' >/dev/null
  api POST "/entries/$AUTHOR/publish" '{}' >/dev/null
  # A page with a new address, so that the old one redirects.
  WORKSHOP="$(read_api "/sites/main/resolve?path=/about/workshop" | json '$.entry.id')"
  api PATCH "/entries/$WORKSHOP" '{"set":{"slug":"the-workshop"}}' >/dev/null
  api POST "/entries/$WORKSHOP/publish" '{}' >/dev/null
  [[ "$(read_api "/sites/main/resolve?path=/about/workshop" | json '$.location')" == /about/the-workshop ]] || fail "the old address doesn't redirect"
  DRAFT="$(api POST /entries '{"type":"tag","fields":{"label":"Never published"}}' | json '$.entry.id')"

  # contents URL TOKEN FILE: every page of the site, and every author, as JSON without what an environment sets itself.
  contents() {
    node --input-type=module - "$1" "$2" "$3" <<'JS'
import { writeFileSync } from "node:fs";
const [base, token, file] = process.argv.slice(2);
const read = async path => { const r = await fetch(base + path, path.startsWith("/api/authoring") ? { headers: { authorization: `Bearer ${token}` } } : {}); if (!r.ok) throw new Error(`${path}: ${r.status}`); return r.json(); };
const clean = v => Array.isArray(v) ? v.map(clean) : v && typeof v === "object"
  ? Object.fromEntries(Object.entries(v).filter(([k]) => !["version", "createdAt", "updatedAt", "publishedAt", "meta"].includes(k)).map(([k, x]) => [k, clean(x)])) : v;
const all = {};
for (const locale of ["en", "nb"]) {
  for (let after = ""; after != null;) {
    const routes = await read(`/api/query/v1/sites/main/routes?limit=100&locale=${locale}${after}`);
    for (const { path } of routes.items) all[`${locale} ${path}`] = clean(await read(`/api/query/v1/sites/main/resolve?path=${encodeURIComponent(path)}`));
    after = routes.next && `&cursor=${encodeURIComponent(routes.next)}`;
  }
}
const pages = Object.keys(all).length;
if (pages < 10) throw new Error(`only ${pages} pages`);
for (const type of ["author", "tag", "image"]) all[type] = clean((await read(`/api/query/v1/entries?site=main&type=${type}&limit=100`)).items).sort((a, b) => a.id < b.id ? -1 : 1);
for (const author of all.author) all[`email ${author.id}`] = (await read(`/api/authoring/v1/entries/${author.id}`)).entry?.fields?.email ?? null;
writeFileSync(file, JSON.stringify(all, null, 1));
console.log(pages);
JS
  }
  # move FROM-URL FROM-TOKEN TO-URL TO-FOLDER TO-DATABASE: pulls FROM's content into a new site, then fetches every file from FROM (aronia sync files).
  move() {
    local from="$1" from_token="$2" to="$3" folder="$4" database="$5" step_file="$WORK/pull.json"
    mkdir -p "$folder"
    mapfile -t TARGET < <(site "$to" "$database" "$folder" Aronia__EnvironmentName=moved "Aronia__Sync__Sources__old__Url=$from" "Aronia__Sync__Sources__old__Token=$from_token" Aronia__Sync__Sources__old__AllowPrivateNetworks=true)
    TARGET_TOKEN="$(token "${TARGET[@]}")"
    [[ "$TARGET_TOKEN" == aru_* ]] || { tail -20 "$WORK/bootstrap.log" >&2; fail "bootstrap-token printed no token for $to"; }
    start other "$to" "${TARGET[@]}"
    login "$to" "$TARGET_TOKEN"
    # The source's feed trails its commits for a moment, so pull until the newest change is here.
    for _ in $(seq 1 30); do
      cli "$to" pull sync pull --from old
      [[ "$(json '$.data.conflicts.length' <"$step_file")" == 0 ]] || { cat "$step_file" >&2; fail "the pull has conflicts"; }
      contents "$from" "$from_token" "$WORK/from.json" >"$WORK/pages"
      contents "$to" "$TARGET_TOKEN" "$WORK/to.json" >/dev/null 2>&1 && cmp -s "$WORK/from.json" "$WORK/to.json" && break
      sleep 1
    done
    # A pull doesn't copy files: each falls through to the old site until it is fetched. Copying the folder of uploads doesn't
    # move them either, since the new site keeps each file under a key of its own (02, "Moving to Postgres, or back", step 4).
    cli "$to" files-dry sync files --from old --dry-run
    local expected
    expected="$(json '$.data.wouldFetch + $.data.present' <"$WORK/files-dry.json")"
    (( expected > 0 )) || { cat "$WORK/files-dry.json" >&2; fail "no file falls through after the pull"; }
    cli "$to" files sync files --from old
    [[ "$(json '$.data.failed.length + "/" + $.data.left' <"$WORK/files.json")" == "0/0" ]] || { cat "$WORK/files.json" >&2; fail "sync files left files behind"; }
    [[ "$(json '$.data.fetched + $.data.present' <"$WORK/files.json")" == "$expected" ]] || { cat "$WORK/files.json" >&2; fail "sync files didn't fetch every file it listed"; }
    # Safe to run again: nothing is left to fetch.
    cli "$to" files-again sync files --from old
    [[ "$(json '$.data.fetched + $.data.present + $.data.failed.length + $.data.left' <"$WORK/files-again.json")" == 0 ]] || { cat "$WORK/files-again.json" >&2; fail "sync files fetched something again"; }
    FETCHED="$expected"
  }
  # files URL: every image's file, and the article's hero, are served.
  files() {
    local id url
    for id in $(json '$.image.map(i => i.id).join(" ")' <"$WORK/to.json"); do
      url="$(curl -fsS "$1/api/query/v1/entries?site=main&type=image&limit=100" | json '$.items.find(i => i.id === "'"$id"'").fields.blob.url')"
      curl -fsS -o /dev/null "$1$url" || fail "a file wasn't there after the move ($url)"
    done
    curl -fsS -o "$WORK/hero-moved.jpg" "$1$(curl -fsS "$1/api/query/v1/entries/$ARTICLE?site=main&select=hero" | json '$.fields.hero.url')" && cmp -s "$WORK/hero-moved.jpg" samples/seed/files/autumn-fjord.jpg || fail "the hero wasn't there after the move"
    # A preset is rendered here, from the fetched file: transforms aren't fetched.
    curl -fsS -o "$WORK/card-moved.webp" "$1$(curl -fsS "$1/api/query/v1/entries/$ARTICLE?site=main&select=hero:card" | json '$.fields.hero.presets.card')" && [[ "$(head -c 4 "$WORK/card-moved.webp")" == RIFF ]] || fail "the hero's card preset wasn't rendered after the move"
  }
  PG="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia_e2e"
  move "$CMS" "$TOKEN" "$OTHER" "$WORK/moved-postgres" "$PG"
  OTHER_PID=$STARTED
  diff "$WORK/from.json" "$WORK/to.json" >"$WORK/move.diff" || { head -40 "$WORK/move.diff" >&2; fail "the site on Postgres differs"; }
  grep -q 'author@example.com' "$WORK/to.json" || fail "the personal data didn't come over"
  ok "$(cat "$WORK/pages") pages, the authors, tags and images answer the same on Postgres, the author's email too"
  stop "$CMS_PID"; CMS_PID=""
  files "$OTHER"
  ok "aronia sync files fetched $FETCHED file(s) (a second run nothing); with the old host gone they are served, and the hero's card preset renders"
  [[ "$(curl -sS -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $TARGET_TOKEN" "$OTHER/api/authoring/v1/entries/$DRAFT")" == 404 ]] || fail "a draft came over (the documentation says it doesn't)"
  [[ "$(curl -fsS -H "Authorization: Bearer $TARGET_TOKEN" "$OTHER/api/authoring/v1/webhooks" | json '$.items.length')" == 0 ]] || fail "a webhook came over (the documentation says it doesn't)"
  [[ "$(curl -sS -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $TOKEN" "$OTHER/api/authoring/v1/meta")" == 401 ]] || fail "a token of the old site signs in"
  [[ "$(curl -sS -o /dev/null -w '%{http_code}' "$OTHER/api/query/v1/sites/main/resolve?path=/about/workshop")" == 404 ]] || fail "an old address's redirect came over (the documentation says it doesn't)"
  VERSIONS="$(curl -fsS -H "Authorization: Bearer $TARGET_TOKEN" "$OTHER/api/authoring/v1/entries/$ARTICLE/versions" | json '$.items.length')"
  ok "what stays behind: drafts, webhooks, tokens, the redirects from pages' old addresses, and history (the article has $VERSIONS version(s) there)"

  step "And back to SQLite"
  POSTGRES_TOKEN="$TARGET_TOKEN"
  move "$OTHER" "$POSTGRES_TOKEN" "$CMS" "$WORK/moved-sqlite" "Data Source=$WORK/moved-sqlite/aronia.db"
  CMS_PID=$STARTED
  diff "$WORK/from.json" "$WORK/to.json" >"$WORK/move.diff" || { head -40 "$WORK/move.diff" >&2; fail "the site back on SQLite differs"; }
  stop "$OTHER_PID"; OTHER_PID=""
  files "$CMS"
  ok "the same pages and files on a new SQLite file ($FETCHED fetched by aronia sync files), and the card preset renders"
fi

step "SQLite end to end: passed"
