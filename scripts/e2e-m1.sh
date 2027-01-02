#!/usr/bin/env bash
# The M1 end-to-end proof (docs/spec/12-roadmap.md, M1).
#
#   1. Start Postgres 18 in Podman and the sample host (samples/Example.Cms).
#   2. Seed the site with its plan (aronia login, aronia seed: samples/seed/plan.yaml), then change it over HTTP.
#   3. Run `aronia codegen --from` against the host; the committed samples/web/src/aronia.gen.ts must not change.
#   4. Build and start the TanStack Start front end (samples/web) and fetch its pages over HTTP.
#   (G-A) GET /resolve?url= by the site's origin, an alias redirecting to it, and GET /sites with the origin.
#   4b. (M2-A) The seeded author, tag, sections and Norwegian variants: resolve, where-used and the rendered pages
#   (M6-A) The seed's hero image uploaded by the CLI, its preset rendered as WebP, a signed revalidation webhook
#      (byline, sections, /nb pages).
#   (M9) GraphQL: codegen's introspection and trusted documents match the host and the front end's sources, the
#      documents register (aronia graphql register) and run by id over GET with ETag/304, cache tags and a preview
#      token's no-store; a production host runs only registered documents, and the built front end renders the article
#      page's GraphQL part against it.
#   (issue 254) Statistics on that production pair, with a token the CLI made: headless Chromium (playwright-core, installed
#      once into ARONIA_E2E_PLAYWRIGHT, default ~/.cache/aronia/playwright) reads a page, searches, opens a result and
#      meets a missing page, and GPTBot fetches the page twice: the operations have them.
#   (multi-site) The sample's second site, the help centre (docs, https://docs.example.com): resolve?url= by its host, the
#      front end picking it by the request's host name (its pages, sitemap and robots.txt, the shared author in a guide's
#      byline, Vary: Host), a token of its site previewing its draft there, and neither site answering the other's pages.
#   5. Add a field to a copy of the C# Article type, build it, regenerate the TS types from its manifest into a copy
#      of the front end, and check the new field is typed and the copy still typechecks. No tracked file changes.
#
# Everything it starts is stopped and removed on exit. Needs: podman (or docker), dotnet, node, pnpm, curl.
# Ports and the container name can be changed with ARONIA_E2E_PG_PORT, ARONIA_E2E_CMS_PORT, ARONIA_E2E_WEB_PORT and
# ARONIA_E2E_CONTAINER (and ARONIA_E2E_PROD_PORT, ARONIA_E2E_PROD_WEB_PORT for the production host and its front end).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
PG_PORT="${ARONIA_E2E_PG_PORT:-55432}"
CMS_PORT="${ARONIA_E2E_CMS_PORT:-5181}"
WEB_PORT="${ARONIA_E2E_WEB_PORT:-3181}"
PROD_PORT="${ARONIA_E2E_PROD_PORT:-5186}"
PROD_WEB_PORT="${ARONIA_E2E_PROD_WEB_PORT:-3186}"
CONTAINER="${ARONIA_E2E_CONTAINER:-aronia-e2e-m1-pg-$$}"
WORK="$ROOT/artifacts/e2e-m1"
PLAYWRIGHT="${ARONIA_E2E_PLAYWRIGHT:-${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright}"
PLAYWRIGHT_VERSION="1.65.0"
CMS="http://127.0.0.1:$CMS_PORT"
WEB="http://127.0.0.1:$WEB_PORT"
PROD="http://127.0.0.1:$PROD_PORT"
PROD_WEB="http://127.0.0.1:$PROD_WEB_PORT"
TOKEN="aru_dev_local_example_token"
CONTAINER_CLI="$(command -v podman || command -v docker)"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0

CMS_PID=""
WEB_PID=""
HOOK_PID=""
CACHE_PID=""
PROD_PID=""
PROD_WEB_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$WEB_PID" ]] && kill "$WEB_PID" 2>/dev/null && wait "$WEB_PID" 2>/dev/null
  [[ -n "$HOOK_PID" ]] && kill "$HOOK_PID" 2>/dev/null && wait "$HOOK_PID" 2>/dev/null
  [[ -n "$CMS_PID" ]] && kill "$CMS_PID" 2>/dev/null && wait "$CMS_PID" 2>/dev/null
  [[ -n "$CACHE_PID" ]] && kill "$CACHE_PID" 2>/dev/null && wait "$CACHE_PID" 2>/dev/null
  [[ -n "$PROD_WEB_PID" ]] && kill "$PROD_WEB_PID" 2>/dev/null && wait "$PROD_WEB_PID" 2>/dev/null
  [[ -n "$PROD_PID" ]] && kill "$PROD_PID" 2>/dev/null && wait "$PROD_PID" 2>/dev/null
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  if [[ $status -ne 0 ]]; then
    echo "Logs are in $WORK (cms.log, web.log)." >&2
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

# api METHOD PATH [BODY]: an Authoring API call; prints the response body, fails on an HTTP error.
api() {
  local method="$1" path="$2" body="${3:-}"
  local out status
  out="$(mktemp)"
  status="$(curl -sS -o "$out" -w '%{http_code}' -X "$method" "$CMS/api/authoring/v1$path" \
    -H "Authorization: Bearer $TOKEN" ${body:+-H 'Content-Type: application/json' --data "$body"})"
  if [[ "$status" -ge 300 ]]; then
    cat "$out" >&2
    rm -f "$out"
    fail "$method $path returned HTTP $status"
  fi
  cat "$out"
  rm -f "$out"
}

# call TOKEN METHOD PATH [BODY] [EXTRA_HEADER]: an Authoring API call with another token; prints "STATUS BODY-FILE".
call() {
  local token="$1" method="$2" path="$3" body="${4:-}" extra="${5:-}"
  local out
  out="$(mktemp -p "$WORK")"
  local status
  status="$(curl -sS -o "$out" -D "$out.headers" -w '%{http_code}' -X "$method" "$CMS/api/authoring/v1$path" \
    -H "Authorization: Bearer $token" -H 'Content-Type: application/json' ${extra:+-H "$extra"} ${body:+--data "$body"})"
  echo "$status $out"
}

# expect_contains HAYSTACK_FILE NEEDLE DESCRIPTION
expect_contains() {
  grep -qF -- "$2" "$1" || { echo "--- $1:" >&2; head -c 4000 "$1" >&2; echo >&2; fail "$3: expected to find $2"; }
  ok "$3"
}
# expect_missing HAYSTACK_FILE NEEDLE DESCRIPTION
expect_missing() {
  ! grep -qF -- "$2" "$1" || fail "$3: didn't expect to find $2"
  ok "$3"
}

rm -rf "$WORK"
mkdir -p "$WORK"
cd "$ROOT"

if prebuilt; then
  require_built samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll src/Aronia.Cli/bin/Debug/net10.0/aronia.dll samples/web/dist/server/server.js
else
  step "Building the .NET solution and the npm packages"
  build_retry "$ROOT" "$WORK/build.log" dotnet build Aronia.slnx -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/build.log" >&2; fail "the solution didn't build"; }
  pnpm install --frozen-lockfile --silent
  pnpm --filter "./packages/*" build >/dev/null
  ok "built"
fi

step "Starting Postgres 18 ($CONTAINER on port $PG_PORT)"
"$CONTAINER_CLI" rm -f "$CONTAINER" >/dev/null 2>&1 || true
"$CONTAINER_CLI" run -d --name "$CONTAINER" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_e2e \
  -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
for _ in $(seq 1 60); do
  # pg_isready on the TCP socket: the image's init phase only listens on the Unix socket.
  if "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null 2>&1; then break; fi
  sleep 0.5
done
"$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null || fail "Postgres didn't start"
ok "Postgres is ready"

step "Starting the sample host at $CMS"
(
  cd samples/Example.Cms
  ASPNETCORE_ENVIRONMENT=Development \
  ConnectionStrings__aronia="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia_e2e" \
  "Aronia__Authoring__DevelopmentToken=$TOKEN" \
  Aronia__Plans__DryRunStepLimit=3 Aronia__Plans__ChunkSize=2 Aronia__Worker__RunInterval=00:00:00.500 \
  Blobs__Root="$WORK/blobs" Aronia__Media__StagingDirectory="$WORK/staging" \
  Aronia__Sites__main__Origin="https://www.example.com" Aronia__Sites__main__Aliases__0="example.com" \
  Aronia__Sites__docs__Origin="https://docs.example.com" \
  exec dotnet bin/Debug/net10.0/Example.Cms.dll --urls "$CMS"
) >"$WORK/cms.log" 2>&1 &
CMS_PID=$!
wait_for "$CMS/api/query/v1/schema" "The sample host"
ok "the host migrated the database, applied the schema plan and serves the Query API"

step "Seeding the site with its plan: aronia login and aronia seed (M5)"
# The CLI as a project uses it: from samples/ (aronia.json, seed/plan.yaml), with its own config folder for the token.
export ARONIA_CONFIG_DIR="$WORK/aronia-config" ARONIA_AGENT=0
aronia() { (cd "$ROOT/samples" && dotnet run --no-build --project ../src/Aronia.Cli -- "$@"); }
aronia login --env "$CMS" --json >"$WORK/login.json" || { cat "$WORK/login.json" >&2; fail "aronia login failed"; }
[[ "$(json '$.meta.environment.kind' <"$WORK/login.json")" == "development" ]] || fail "aronia login didn't reach a development environment"
aronia seed --env "$CMS" --json >"$WORK/seed.json" || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }
[[ "$(json '$.data.published' <"$WORK/seed.json")" == "true" ]] || fail "the seed plan didn't publish its changeset"
ok "aronia seed applied samples/seed/plan.yaml in one changeset and published it"
aronia seed --env "$CMS" --json >"$WORK/reseed.json" || { cat "$WORK/reseed.json" >&2; fail "aronia seed failed the second time"; }
[[ "$(json '$.data.steps.every(s => s.outcome === "unchanged")' <"$WORK/reseed.json")" == "true" ]] || fail "applying the seed again changed something"
ok "applying the seed again changes nothing (idempotent)"
aronia op tokens.create name="Website forms" kind=service 'scopes=["forms:submit"]' 'roles=["viewer"]' --env "$CMS" --json >"$WORK/forms-token.json" \
  || { cat "$WORK/forms-token.json" >&2; fail "making the forms token failed"; }
FORMS_TOKEN="$(json '$.data.secret' <"$WORK/forms-token.json")"
[[ "$FORMS_TOKEN" == ars_* ]] || fail "the forms token isn't a service token"
ok "made a service token with the forms:submit scope for the front end's /__aronia/form"
# The seed's ids are UUIDv5(namespace, key).
SEED_NS="$(sed -n 's/^namespace: *//p' samples/seed/plan.yaml)"
uuid5() {
  node -e 'const c=require("crypto");const h=c.createHash("sha1").update(Buffer.concat([Buffer.from(process.argv[1].replace(/-/g,""),"hex"),Buffer.from(process.argv[2])])).digest();h[6]=(h[6]&15)|80;h[8]=(h[8]&63)|128;const x=h.subarray(0,16).toString("hex");console.log(x.slice(0,8)+"-"+x.slice(8,12)+"-"+x.slice(12,16)+"-"+x.slice(16,20)+"-"+x.slice(20))' "$SEED_NS" "$1"
}
ROOT_ID="$(uuid5 home)"
NEWS_ID="$(uuid5 journal)"
CHILD_ID="$(uuid5 autumn-layering)"
AUTHOR_ID="$(uuid5 ingrid)"
aronia get "$CHILD_ID" --env "$CMS" --json >"$WORK/get.json" || { cat "$WORK/get.json" >&2; fail "aronia get failed"; }
[[ "$(json '$.data.fields.heading' <"$WORK/get.json")" == "Layering for autumn hikes" ]] || fail "aronia get doesn't return the seeded article"
ok "the front page $ROOT_ID, the journal $NEWS_ID and the article $CHILD_ID are the seed's (aronia get reads them)"

curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes" >"$WORK/resolve.json"
[[ "$(json '$.entry.fields.heading' <"$WORK/resolve.json")" == "Layering for autumn hikes" ]] || fail "resolve doesn't return the published heading"
ok "resolve on the Query API returns the published article below its mount"
# The v0 gap phase: a full URL, its site picked by the host (Aronia:Sites:main:Origin), resolves to the same body.
curl -fsS -D "$WORK/resolve-url.headers" "$CMS/api/query/v1/resolve?url=https%3A%2F%2Fwww.example.com%2Fjournal%2F2026%2Flayering-for-autumn-hikes%3Futm%3De2e" >"$WORK/resolve-url.json"
cmp -s "$WORK/resolve.json" "$WORK/resolve-url.json" || fail "resolve?url= doesn't return what resolve?path= does"
grep -qi "^cache-tag: .*e:$CHILD_ID" "$WORK/resolve-url.headers" || fail "resolve?url= doesn't carry the entry's cache tag"
[[ "$(curl -s -o "$WORK/resolve-host.json" -w '%{http_code}' "$CMS/api/query/v1/resolve?url=https%3A%2F%2Fcms.example.net%2F")" == "404" ]] || fail "an unknown host isn't a 404"
[[ "$(json '$.reason' <"$WORK/resolve-host.json")" == "host" ]] || fail "an unknown host isn't reason host"
ok "GET /resolve?url= picks the site by the URL's host and resolves like the path; an unknown host is not_found/host"
# An alias (Aronia:Sites:main:Aliases) answers with a redirect to the same path and query on the origin.
curl -fsS "$CMS/api/query/v1/resolve?url=http%3A%2F%2Fexample.com%2Fjournal%2F2026%2Flayering-for-autumn-hikes%3Futm%3De2e" >"$WORK/resolve-alias.json"
[[ "$(json '$.kind' <"$WORK/resolve-alias.json")" == "redirect" ]] || fail "resolve?url= on an alias isn't a redirect"
[[ "$(json '$.location' <"$WORK/resolve-alias.json")" == "https://www.example.com/journal/2026/layering-for-autumn-hikes?utm=e2e" ]] || fail "the alias doesn't redirect to the same path on the origin"
[[ "$(json '$.status' <"$WORK/resolve-alias.json")" == "308" ]] || fail "the alias's redirect isn't permanent (308)"
curl -fsS "$CMS/api/query/v1/sites" >"$WORK/sites.json"
[[ "$(json '$.items.find(s => s.id === "main").origin' <"$WORK/sites.json")" == "https://www.example.com" ]] || fail "GET /sites doesn't give the site's origin"
[[ "$(json '$.items.find(s => s.id === "main").indexable' <"$WORK/sites.json")" == "false" ]] || fail "a development host's site is indexable"
[[ "$(json '"aliases" in $.items[0]' <"$WORK/sites.json")" == "false" ]] || fail "GET /sites shows the aliases"
ok "an alias redirects to the origin (308, path and query kept); GET /sites gives the origin, not indexable in development, and no aliases"

step "aronia codegen from the host"
# --check writes nothing and fails (exit 5) if the host's manifest gives a different module.
(cd samples && dotnet run --no-build --project ../src/Aronia.Cli -- codegen --from "$CMS" --check --text)
ok "the host's manifest gives exactly the committed samples/web/src/aronia.gen.ts"
ok "and the committed GraphQL introspection and trusted documents (codegen.graphql in samples/aronia.json)"

step "GraphQL: trusted documents over GET, the caching contract and a production host (M9)"
aronia graphql register --env "$CMS" --json >"$WORK/register.json" || { cat "$WORK/register.json" >&2; fail "aronia graphql register failed"; }
[[ "$(json '$.data.created' <"$WORK/register.json")" == "1" ]] || fail "aronia graphql register didn't register the front end's document"
DOC_ID="$(json '$.data.items[0].id' <"$WORK/register.json")"
[[ "$(json 'Object.keys(require(process.cwd() + "/samples/web/src/aronia.documents.json"))[0]' <"$WORK/register.json")" == "$DOC_ID" ]] || fail "the registered id isn't the manifest's"
aronia graphql register --env "$CMS" --json >"$WORK/reregister.json"
[[ "$(json '$.data.created' <"$WORK/reregister.json")" == "0" ]] || fail "registering again stored something"
ok "aronia graphql register sent samples/web/src/aronia.documents.json (ArticleDetails, $DOC_ID); again, nothing new"
VARS="$(node -e 'console.log(encodeURIComponent(JSON.stringify({id:process.argv[1],site:"main",locale:"en"})))' "$CHILD_ID")"
curl -fsS -D "$WORK/gql.headers" -H 'Accept: application/graphql-response+json' "$CMS/api/query/v1/graphql?id=$DOC_ID&variables=$VARS" >"$WORK/gql.json"
[[ "$(json '$.data.entry.author.name' <"$WORK/gql.json")" == "Ingrid Haugland" ]] || { cat "$WORK/gql.json" >&2; fail "the trusted document doesn't return the expanded author"; }
grep -qi '^cache-control: public' "$WORK/gql.headers" || fail "a GET of a trusted document isn't public"
grep -qi "^cache-tag: .*e:$AUTHOR_ID" "$WORK/gql.headers" || fail "the trusted document's response doesn't carry the author's cache tag"
[[ "$(json '$.extensions.cacheTags.includes("e:'"$CHILD_ID"'")' <"$WORK/gql.json")" == "true" ]] || fail "extensions.cacheTags doesn't carry the article's tag"
GQL_ETAG="$(sed -n 's/^[Ee][Tt]ag: *//p' "$WORK/gql.headers" | tr -d '\r')"
[[ "$(curl -sS -o /dev/null -w '%{http_code}' -H "If-None-Match: $GQL_ETAG" "$CMS/api/query/v1/graphql?id=$DOC_ID&variables=$VARS")" == "304" ]] || fail "the trusted document's ETag doesn't give 304"
ok "GET /graphql?id= runs the trusted document: the expanded author, public, its cache tags in the header and extensions, 304 on its ETag"
GQL_PREVIEW="$(api POST /preview-tokens '{"site":"main","shared":true}' | json '$.secret')"
curl -fsS -D "$WORK/gql-preview.headers" -o /dev/null -H "Authorization: Bearer $GQL_PREVIEW" "$CMS/api/query/v1/graphql?id=$DOC_ID&variables=$VARS"
grep -qi '^cache-control: private, no-store' "$WORK/gql-preview.headers" || fail "a trusted document read with a preview token is cacheable"
ok "with a preview token: private, no-store"
UNKNOWN="$(printf '%064d' 0)"
[[ "$(curl -sS -o "$WORK/gql-unknown.json" -w '%{http_code}' "$CMS/api/query/v1/graphql?id=$UNKNOWN")" == "404" ]] || fail "an unregistered id isn't a 404"
[[ "$(json '$.errors[0].extensions.reason' <"$WORK/gql-unknown.json")" == "trustedDocument" ]] || fail "an unregistered id isn't reason trustedDocument"
ok "an unregistered id is not_found/trustedDocument"

# A production host over the same database: trusted documents only (ad-hoc ones refused), no introspection. It knows
# the main site by its origin, counts statistics, and shows a term from its first search.
prod_host() {
  cd "$ROOT/samples/Example.Cms"
  ASPNETCORE_ENVIRONMENT=Production \
  ConnectionStrings__aronia="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia_e2e" \
  Aronia__Identity__Issuer="$PROD" Blobs__Root="$WORK/blobs" Aronia__Media__StagingDirectory="$WORK/staging-prod" \
  Aronia__Access__Grants__kari__User=kari@example.com Aronia__Access__Grants__kari__Roles__0=admin \
  Aronia__Sites__main__Origin="$PROD_WEB" Aronia__Statistics__FlushInterval=00:00:01 Aronia__Statistics__MinTermSearches=1 \
  exec dotnet bin/Debug/net10.0/Example.Cms.dll "$@"
}
(prod_host --urls "$PROD") >"$WORK/prod.log" 2>&1 &
PROD_PID=$!
wait_for "$PROD/api/query/v1/schema" "The production host"
[[ "$(curl -sS -o /dev/null -w '%{http_code}' "$PROD/api/query/v1/graphql?id=$DOC_ID&variables=$VARS")" == "200" ]] || fail "the production host doesn't run the registered document"
QUERY="$(node -e 'console.log(encodeURIComponent(require(process.cwd() + "/samples/web/src/aronia.documents.json")[process.argv[1]]))' "$DOC_ID")"
[[ "$(curl -sS -o "$WORK/prod-adhoc.json" -w '%{http_code}' "$PROD/api/query/v1/graphql?query=$QUERY&variables=$VARS")" == "403" ]] || fail "the production host runs an ad-hoc document"
[[ "$(json '$.errors[0].extensions.reason' <"$WORK/prod-adhoc.json")" == "adHocDocumentsOff" ]] || fail "an ad-hoc document isn't refused as adHocDocumentsOff"
[[ "$(curl -sS -o /dev/null -w '%{http_code}' "$PROD/api/query/v1/graphql?id=$UNKNOWN")" == "404" ]] || fail "the production host runs an unregistered id"
ok "a production host runs the registered document, refuses the same text sent ad hoc (403) and an unregistered id (404)"

step "Building and starting the TanStack Start front end at $WEB"
prebuilt || pnpm --filter example-web build >"$WORK/web-build.log" 2>&1 || { cat "$WORK/web-build.log" >&2; fail "the front end didn't build"; }
(
  cd samples/web
  NODE_ENV=production ARONIA_URL="$CMS" ARONIA_FORMS_TOKEN="$FORMS_TOKEN" exec node node_modules/srvx/bin/srvx.mjs serve --prod --entry ./dist/server/server.js \
    --static ../client --port "$WEB_PORT" --host 127.0.0.1
) >"$WORK/web.log" 2>&1 &
WEB_PID=$!
wait_for "$WEB/journal/2026/layering-for-autumn-hikes" "The front end"
# The same build against the production host, where only registered GraphQL documents run: the article page's author
# card comes from GraphQL, so it renders only if the front end sent the trusted document's id. It has a token for sending
# statistics, made by the CLI as a user (nothing the local developer makes works in production).
KARI="$( (prod_host bootstrap-token kari@example.com "The end-to-end test" admin content:read content:write) 2>"$WORK/bootstrap.log" | tail -1)"
[[ "$KARI" == aru_* ]] || { cat "$WORK/bootstrap.log" >&2; fail "bootstrap-token didn't print a token"; }
prod_op() { ARONIA_TOKEN="$KARI" aronia op "$@" --env "$PROD" --json; }
prod_op tokens.create name="Website statistics" kind=service 'scopes=["statistics:collect"]' 'roles=["viewer"]' >"$WORK/stats-token.json" || { cat "$WORK/stats-token.json" >&2; fail "making the statistics token failed"; }
PROD_SECRET="whsec_$(node -e 'console.log(require("crypto").randomBytes(32).toString("base64"))')"   # the page cache needs one
STATS_TOKEN="$(json '$.data.secret' <"$WORK/stats-token.json")"
(
  cd samples/web
  NODE_ENV=production ARONIA_URL="$PROD" ARONIA_FORMS_TOKEN="$FORMS_TOKEN" ARONIA_STATISTICS_TOKEN="$STATS_TOKEN" ARONIA_REVALIDATE_SECRET="$PROD_SECRET" exec node node_modules/srvx/bin/srvx.mjs serve --prod --entry ./dist/server/server.js \
    --static ../client --port "$PROD_WEB_PORT" --host 127.0.0.1
) >"$WORK/prod-web.log" 2>&1 &
PROD_WEB_PID=$!
wait_for "$PROD_WEB/" "The front end against the production host"
status="$(curl -sS -D "$WORK/prod-article.headers" -o "$WORK/prod-article.html" -w '%{http_code}' "$PROD_WEB/journal/2026/layering-for-autumn-hikes")"
[[ "$status" == "200" ]] || { tail -40 "$WORK/prod-web.log" >&2; fail "the article page against the production host returned HTTP $status"; }
expect_contains "$WORK/prod-article.html" '<h2>About Ingrid Haugland</h2>' "the article page's author card renders through a trusted document on the production host"
expect_contains "$WORK/prod-article.html" 'Designs our shells and insulation layers, and tests every one of them in the rain.' "the author's bio (only GraphQL expands the author) renders"
grep -qi "^cache-tag: .*e:$AUTHOR_ID" "$WORK/prod-article.headers" || fail "the page doesn't carry the GraphQL call's cache tags"
ok "the page's Cache-Tag carries the GraphQL call's tags (the author's) beside the resolve's"
# Production's site is indexable (no Aronia:Sites:main:Indexable, so true in production): only an article an editor hid
# (seo.noIndex) is noindex, robots.txt allows everything and names the sitemap, and the sitemap leaves the hidden one out.
expect_missing "$WORK/prod-article.html" '<meta name="robots" content="noindex"/>' "an indexable site's article isn't noindex"
curl -fsS -o "$WORK/prod-dealers.html" "$PROD_WEB/journal/2026/spring-2027-for-dealers"
expect_contains "$WORK/prod-dealers.html" '<meta name="robots" content="noindex"/>' "the article whose seo.noIndex is set is noindex"
curl -fsS -o "$WORK/prod-robots.txt" "$PROD_WEB/robots.txt"
expect_contains "$WORK/prod-robots.txt" 'Allow: /' "robots.txt allows everything on an indexable site"
expect_contains "$WORK/prod-robots.txt" "Sitemap: $PROD_WEB/sitemap.xml" "robots.txt names the sitemap (on the site's origin)"
curl -fsS -o "$WORK/prod-sitemap.xml" "$PROD_WEB/sitemap.xml"
expect_contains "$WORK/prod-sitemap.xml" "<loc>$PROD_WEB/journal/2026/layering-for-autumn-hikes</loc>" "the sitemap lists the articles"
expect_missing "$WORK/prod-sitemap.xml" 'spring-2027-for-dealers' "the sitemap leaves out the article hidden from search engines"

step "Statistics: a browser reads a page and searches, a bot fetches the page twice (issue 254)"
export PLAYWRIGHT_BROWSERS_PATH="$PLAYWRIGHT/browsers"
e2e_playwright "$PLAYWRIGHT" "$PLAYWRIGHT_VERSION" >"$WORK/playwright-install.log" 2>&1 || { cat "$WORK/playwright-install.log" >&2; fail "installing playwright-core and headless Chromium failed"; }
READ="/journal/2026/layering-for-autumn-hikes"
E2E_WEB="$PROD_WEB" E2E_READ="$READ" E2E_PLAYWRIGHT="$PLAYWRIGHT" node --input-type=module -e '
import { createRequire } from "node:module";
const { chromium } = createRequire(process.env.E2E_PLAYWRIGHT + "/node_modules/")("playwright-core");
const browser = await chromium.launch();
try {
  const page = await browser.newPage();
  // Every count the pages send, and the CMS never: what they post goes to the site.
  const posted = (type) => page.waitForResponse((r) => new URL(r.url()).pathname === "/__aronia/collect" && JSON.parse(r.request().postData()).type === type, { timeout: 15000 })
    .then((r) => { if (r.status() !== 204) throw new Error(`a ${type} was answered ${r.status()}`); });
  const step = (type, act) => Promise.all([posted(type), act()]);
  await step("view", () => page.goto(process.env.E2E_WEB + process.env.E2E_READ));
  await page.goto(process.env.E2E_WEB + "/search");
  await page.getByRole("searchbox", { name: "Search the site" }).fill("Workshop");
  await step("search", () => page.getByRole("button", { name: "Search" }).click());
  await step("searchClick", () => page.locator(".search-results a").first().click());
  await step("missing", () => page.goto(process.env.E2E_WEB + "/no-such-page"));
} finally {
  await browser.close();
}' || fail "the browser's part failed"
ok "a page, a search, a result opened and a missing page are posted to the site, which answers 204"
GPTBOT="Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; GPTBot/1.3; +https://openai.com/gptbot)"
for _ in 1 2; do curl -fsS -D "$WORK/bot.headers" -o /dev/null -A "$GPTBOT" "$PROD_WEB$READ"; done
grep -qi "^x-aronia-cache: hit" "$WORK/bot.headers" || fail "the bot's second fetch wasn't from the page cache"
! grep -qi "$CHILD_ID" <(grep -vi '^cache-tag:' "$WORK/bot.headers") || fail "a header but Cache-Tag names the entry"
READ_ID="$(curl -fsS "$PROD/api/query/v1/sites/main/resolve?path=$READ" | json '$.entry.id')"
for _ in $(seq 1 30); do
  prod_op statistics.entry entry="$READ_ID" >"$WORK/stats-entry.json" || { cat "$WORK/stats-entry.json" >&2; fail "statistics.entry failed"; }
  [[ "$(json '[$.data.views, $.data.fetches]' <"$WORK/stats-entry.json")" == "[1,2]" ]] && break
  sleep 1
done
[[ "$(json '[$.data.views, $.data.entrances, $.data.fetches]' <"$WORK/stats-entry.json")" == "[1,1,2]" ]] || { cat "$WORK/stats-entry.json" >&2; fail "the page doesn't have one view and two fetches"; }
prod_op statistics.site site=main >"$WORK/stats-site.json" || { cat "$WORK/stats-site.json" >&2; fail "statistics.site failed"; }
[[ "$(json '$.data.fetches' <"$WORK/stats-site.json")" == "2" ]] || { cat "$WORK/stats-site.json" >&2; fail "the site doesn't have the bot's two fetches"; }
prod_op statistics.searches site=main >"$WORK/stats-searches.json" || { cat "$WORK/stats-searches.json" >&2; fail "statistics.searches failed"; }
[[ "$(json '$.data.items.map((i) => [i.term, i.searches, i.clicks])' <"$WORK/stats-searches.json")" == '[["workshop",1,1]]' ]] || { cat "$WORK/stats-searches.json" >&2; fail "the search and its click aren't counted"; }
prod_op statistics.missing site=main >"$WORK/stats-missing.json" || { cat "$WORK/stats-missing.json" >&2; fail "statistics.missing failed"; }
expect_contains "$WORK/stats-missing.json" '/no-such-page' "the missing page is listed"
ok "aronia op statistics.entry has one view, an entrance, and GPTBot's two fetches (the second from the page cache), and statistics.searches the search with its click"
kill "$PROD_WEB_PID" 2>/dev/null; wait "$PROD_WEB_PID" 2>/dev/null; PROD_WEB_PID=""
kill "$PROD_PID" 2>/dev/null; wait "$PROD_PID" 2>/dev/null; PROD_PID=""

page="$WORK/layering.html"
status="$(curl -sS -D "$WORK/layering.headers" -o "$page" -w '%{http_code}' "$WEB/journal/2026/layering-for-autumn-hikes")"
[[ "$status" == "200" ]] || fail "/journal/2026/layering-for-autumn-hikes returned HTTP $status"
expect_contains "$page" "<h1>Layering for autumn hikes</h1>" "the heading renders"
expect_contains "$page" "Frost in the shade, sun on the summit and rain on the way down." "the summary renders"
expect_contains "$page" '<time dateTime="2026-10-14">14 October 2026</time>' "publishedOn renders"
expect_contains "$page" '<h2 id="three-layers">Three layers, three jobs</h2>' "the rich-text heading renders"
expect_contains "$page" '<li><p><strong>The base layer</strong> moves moisture away from your skin.' "rich-text lists and marks render"
expect_contains "$page" "Wool &amp; synthetics work; cotton does not." "rich-text text is escaped"
expect_contains "$page" '<a href="https://help.example.com/packing">packing lists</a>' "rich-text links render"
expect_contains "$page" '<blockquote class="pull-quote"><p>Take a layer off before you start to sweat, not after.</p><footer>Ingrid Haugland</footer></blockquote>' "a component embedded in rich text renders"
expect_contains "$page" '<p class="eyebrow kind kind-guide">Guide</p>' "the enum field renders"
expect_contains "$page" '<a href="/">Halvard Outdoor</a>' "breadcrumbs link to the front page"
expect_contains "$page" '<a href="/journal">Journal</a>' "breadcrumbs link to the mount page"
expect_contains "$page" '<title>Layering for autumn hikes</title>' "the page title comes from the entry"
expect_contains "$page" '<html lang="en">' "the document's language is the page's locale"
expect_contains "$page" '<a href="/nb/journalen/2026/lag-pa-lag-for-hostturer" hrefLang="nb" lang="nb">' "the language switcher links to the page's nb variant"
expect_contains "$page" '<a href="/about">About</a>' "the header's menu is the main menu (the built-in Menu type)"
expect_contains "$page" '<meta name="robots" content="noindex"/>' "a development site isn't indexable, so every page is noindex"
expect_contains "$page" '<link rel="canonical" href="https://www.example.com/journal/2026/layering-for-autumn-hikes"/>' "the canonical link is absolute on the site's origin"
expect_contains "$page" '<link rel="alternate" hrefLang="nb" href="https://www.example.com/nb/journalen/2026/lag-pa-lag-for-hostturer"/>' "hreflang alternates are absolute too"
expect_contains "$page" '"@type":"Article","@id":"https://www.example.com/journal/2026/layering-for-autumn-hikes#article"' "the structured data describes the article"
expect_contains "$page" '"@type":"BreadcrumbList","@id":"https://www.example.com/journal/2026/layering-for-autumn-hikes#breadcrumbs"' "the structured data has the breadcrumbs"
expect_contains "$page" '<h2 id="footer-company">Halvard</h2><ul aria-labelledby="footer-company"><li><a href="/about">About us</a></li><li><a href="/about/workshop">Our workshop</a></li>' "the footer shows the footer menu's nested groups"
grep -qi "^cache-tag: .*e:$CHILD_ID" "$WORK/layering.headers" || fail "the page has no Cache-Tag header for its entry"
ok "the page response carries the entry's cache tag"

home="$WORK/home.html"
curl -fsS -o "$home" "$WEB/"
expect_contains "$home" '<h1 class="front-name">Halvard Outdoor</h1>' "the front page renders at /"
expect_contains "$home" "Clothing and equipment for long days in the mountains, made by the fjord since 1998." "the front page's summary renders"
expect_contains "$home" '<a href="/journal/2026/layering-for-autumn-hikes">Layering for autumn hikes</a>' "the front page lists the newest articles"

status="$(curl -sS -o "$WORK/missing.html" -w '%{http_code}' "$WEB/no-such-page")"
[[ "$status" == "404" ]] || fail "/no-such-page returned HTTP $status, expected 404"
expect_contains "$WORK/missing.html" "<title>Page not found</title>" "a missing route renders the not-found page, with a title, as 404"
expect_contains "$WORK/missing.html" '<li><a href="/journal">Journal</a></li>' "the not-found page offers the main menu's links"
status="$(curl -sS -o "$WORK/missing-nb.html" -w '%{http_code}' "$WEB/nb/finnes-ikke")"
[[ "$status" == "404" ]] || fail "/nb/finnes-ikke returned HTTP $status, expected 404"
expect_contains "$WORK/missing-nb.html" '<html lang="nb">' "a missing nb path gets the not-found page in Norwegian"
expect_contains "$WORK/missing-nb.html" '<h1>Fant ikke siden</h1>' "with its heading in Norwegian"
expect_contains "$WORK/missing-nb.html" '<li><a href="https://help.example.com/">Hjelp</a></li>' "and the nb main menu's labels (Help is Hjelp)"

step "Site plumbing: menus per locale, the tree, redirects from the old site, robots.txt and the sitemap"
nbhome="$WORK/home-nb.html"
curl -fsS -o "$nbhome" "$WEB/nb"
expect_contains "$nbhome" '<nav class="main-nav" aria-label="Hovedmeny"><ul><li><a href="/nb/journalen">Journalen</a></li><li><a href="/nb/om-oss">Om oss</a></li><li><a href="/nb/kontakt">Kontakt</a></li><li><a href="https://help.example.com/">Hjelp</a></li></ul></nav>' "the nb header shows the main menu's nb labels"
expect_contains "$nbhome" '<h2 id="footer-read">Les</h2>' "the nb footer shows the footer menu's nb labels"
expect_contains "$nbhome" '<a href="/nb/om-oss">hvem vi er</a>' "a key link in the seed's Markdown (aronia:\$about) renders as the page's nb URL"
about="$WORK/about.html"
curl -fsS -o "$about" "$WEB/about/workshop"
expect_contains "$about" '<h2 id="section-nav-title"><a href="/about">About Halvard</a></h2><ul><li><a href="/about/workshop" aria-current="page">Our workshop</a></li><li><a href="/about/careers">Careers</a></li></ul>' "a page below About lists its section's pages from the tree, itself marked"
for redirect in "/about-us 301 /about" "/nb/om-halvard 301 /nb/om-oss" "/blog/2026/a-long-day-on-the-ridge 308 /journal/2026/a-long-day-on-the-ridge" "/nb/blogg/2026/en-lang-dag-pa-ryggen 308 /nb/journalen/2026/en-lang-dag-pa-ryggen"; do
  read -r from code to <<<"$redirect"
  status="$(curl -sS -o /dev/null -D "$WORK/old.headers" -w '%{http_code}' "$WEB$from")"
  [[ "$status" == "$code" ]] || fail "the front end answered the old site's $from with HTTP $status, expected $code"
  location="$(sed -n 's/^[Ll]ocation: *//p' "$WORK/old.headers" | tr -d '\r')"
  [[ "$location" == "$to" || "${location#*://*/}" == "${to#/}" ]] || fail "$from redirects to $location, expected $to"
done
ok "the old site's addresses redirect (Redirect entries: exact paths per locale with 301, prefixes keeping the rest with 308)"
curl -fsS -o "$WORK/robots.txt" "$WEB/robots.txt"
[[ "$(cat "$WORK/robots.txt")" == $'User-agent: *\nDisallow: /' ]] || { cat "$WORK/robots.txt" >&2; fail "robots.txt on a development site doesn't disallow everything"; }
ok "robots.txt disallows everything on a site that isn't indexable (development)"
curl -fsS -D "$WORK/sitemap.headers" -o "$WORK/sitemap.xml" "$WEB/sitemap.xml"
expect_contains "$WORK/sitemap.xml" '<loc>https://www.example.com/about/workshop</loc>' "the sitemap lists the pages on the site's origin"
expect_contains "$WORK/sitemap.xml" '<xhtml:link rel="alternate" hreflang="nb" href="https://www.example.com/nb/om-oss/verkstedet"/>' "with their hreflang alternates"
expect_missing "$WORK/sitemap.xml" 'spring-2027-for-dealers' "and without the article hidden from search engines"
grep -qi '^x-robots-tag: noindex' "$WORK/sitemap.headers" || fail "the sitemap of a site that isn't indexable isn't X-Robots-Tag: noindex"
grep -qi '^cache-tag: .*r:main:en' "$WORK/sitemap.headers" || fail "the sitemap doesn't carry the routes listing's cache tag"
ok "the sitemap is X-Robots-Tag: noindex on a site that isn't indexable, and tagged so a publish purges it"

step "The second site: the help centre (docs), on a host name of its own"
DOCS_HOST="docs.example.com"
WASH_ID="$(uuid5 wash-shells)"
PITCH_ID="$(uuid5 pitch-tent)"
curl -fsS "$CMS/api/query/v1/resolve?url=https%3A%2F%2F$DOCS_HOST%2Fcare%2Fwashing-shells" >"$WORK/docs-resolve.json"
[[ "$(json '$.entry.id' <"$WORK/docs-resolve.json")" == "$WASH_ID" && "$(json '$.route.site' <"$WORK/docs-resolve.json")" == "docs" ]] || fail "resolve?url= on the help centre's host doesn't find its guide"
[[ "$(json '$.entry.fields.author.sys.title' <"$WORK/docs-resolve.json")" == "Ingrid Haugland" ]] || fail "the guide doesn't name the shared author"
[[ "$(curl -sS -o /dev/null -w '%{http_code}' "$CMS/api/query/v1/resolve?url=https%3A%2F%2Fwww.example.com%2Fcare%2Fwashing-shells")" == "404" ]] || fail "the main site's host resolves the help centre's guide"
[[ "$(json '$.items.map(s => s.id + " " + s.origin).join(",")' <"$WORK/sites.json")" == "main https://www.example.com,docs https://docs.example.com" ]] || fail "GET /sites doesn't list both sites with their origins"
[[ "$(curl -sS -o "$WORK/docs-article.json" -w '%{http_code}' "$CMS/api/query/v1/entries?site=docs&type=article")" == "400" ]] || fail "the help centre lists articles, which only the main site may have"
ok "resolve?url= picks the help centre by its host; GET /sites lists both; articles belong to the main site only"
# The one front end, asked by each site's host name: 127.0.0.1 is the main site's (the first, on a probe host).
docs() { curl -sS -H "Host: $DOCS_HOST" "$@"; }
status="$(docs -D "$WORK/docs-guide.headers" -o "$WORK/docs-guide.html" -w '%{http_code}' "$WEB/care/washing-shells")"
[[ "$status" == "200" ]] || { tail -40 "$WORK/web.log" >&2; fail "the help centre's guide answered HTTP $status"; }
expect_contains "$WORK/docs-guide.html" '<h1>Washing and reproofing shell jackets</h1>' "the front end renders the help centre's guide on its host name"
expect_contains "$WORK/docs-guide.html" '<span class="wordmark-sub">Help</span>' "in the help centre's frame"
expect_contains "$WORK/docs-guide.html" '<span class="author">by Ingrid Haugland</span>' "with the shared author the journal's articles name"
expect_contains "$WORK/docs-guide.html" '<link rel="canonical" href="https://docs.example.com/care/washing-shells"/>' "its canonical link is on the help centre's origin"
expect_contains "$WORK/docs-guide.html" '<a href="/care" aria-current="page">Care</a>' "its header shows the help centre's own main menu"
grep -qi '^vary: .*host' "$WORK/docs-guide.headers" || fail "a page of an app serving two sites doesn't vary on Host"
grep -qi "^cache-tag: .*e:$WASH_ID" "$WORK/docs-guide.headers" || fail "the guide's page doesn't carry its cache tag"
docs -o "$WORK/docs-home.html" "$WEB/nb"
expect_contains "$WORK/docs-home.html" '<h1 class="front-name">Halvard Hjelp</h1>' "the help centre's front page in Norwegian"
expect_missing "$WORK/docs-home.html" 'Layering for autumn hikes' "without the journal's articles"
[[ "$(docs -o /dev/null -w '%{http_code}' "$WEB/journal")" == "404" ]] || fail "the main site's journal answers on the help centre's host name"
[[ "$(curl -sS -o /dev/null -w '%{http_code}' "$WEB/care/washing-shells")" == "404" ]] || fail "the help centre's guide answers on the main site's"
status="$(docs -o /dev/null -D "$WORK/docs-old.headers" -w '%{http_code}' "$WEB/vask")"
[[ "$status" == "301" ]] && grep -qi '^location: .*/care/washing-shells' "$WORK/docs-old.headers" || fail "the help centre's old address answered $status"
docs -o "$WORK/docs-sitemap.xml" "$WEB/sitemap.xml"
expect_contains "$WORK/docs-sitemap.xml" '<loc>https://docs.example.com/care/washing-shells</loc>' "the help centre's sitemap lists its guides on its origin"
expect_missing "$WORK/docs-sitemap.xml" 'journal' "and none of the main site's pages"
docs -o "$WORK/docs-robots.txt" "$WEB/robots.txt"
[[ "$(cat "$WORK/docs-robots.txt")" == $'User-agent: *\nDisallow: /' ]] || fail "the help centre's robots.txt isn't the development one"
ok "one front end serves both sites by the request's host name; neither answers the other's pages"
# A token of the help centre's site shows its draft through the front end's preview route, whatever the host name.
api PATCH "/entries/$PITCH_ID" '{"locale":"en","set":{"heading":"Pitching the Skjold 2, drafted"}}' >/dev/null
DOCS_TOKEN="$(api POST /preview-tokens '{"site":"docs","shared":true}')"
[[ "$(json '$.url' <<<"$DOCS_TOKEN")" == "https://docs.example.com/__aronia/preview?path=/#token=$(json '$.secret' <<<"$DOCS_TOKEN")" ]] || fail "the help centre's preview address isn't on its origin: $(json '$.url' <<<"$DOCS_TOKEN")"
curl -sS -o /dev/null -D "$WORK/docs-enter.headers" -H "Origin: $WEB" --data-urlencode "token=$(json '$.secret' <<<"$DOCS_TOKEN")" --data-urlencode "path=/pitching-skjold-2" "$WEB/__aronia/preview"
COOKIE="$(sed -n 's/^[Ss]et-[Cc]ookie: *\([^;]*\).*/\1/p' "$WORK/docs-enter.headers" | head -1)"
[[ -n "$COOKIE" ]] || { cat "$WORK/docs-enter.headers" >&2; fail "entering the help centre's preview set no cookie"; }
curl -fsS -D "$WORK/docs-preview.headers" -o "$WORK/docs-preview.html" -H "Cookie: $COOKIE" "$WEB/pitching-skjold-2"
expect_contains "$WORK/docs-preview.html" '>Pitching the Skjold 2, drafted</h1>' "a token of the help centre's site previews its draft (the token picks the site, on any host name)"
grep -qi '^cache-control: private, no-store' "$WORK/docs-preview.headers" || fail "the help centre's preview is cacheable"
docs -o "$WORK/docs-live.html" "$WEB/pitching-skjold-2"
expect_contains "$WORK/docs-live.html" '<h1>Pitching the Skjold 2</h1>' "visitors see the published guide"
api PATCH "/entries/$PITCH_ID" '{"locale":"en","set":{"heading":"Pitching the Skjold 2"}}' >/dev/null
ok "the help centre's preview is private, no-store; the guide's draft is put back"

step "References, components and a second locale (M2)"
ok "the seed gave the article an author, a tag and two sections, and Norwegian variants of the pages"

curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/nb/journalen/2026/lag-pa-lag-for-hostturer" >"$WORK/resolve-nb.json"
[[ "$(json '$.entry.locale' <"$WORK/resolve-nb.json")" == "nb" ]] || fail "resolve /nb/journalen/2026/lag-pa-lag-for-hostturer doesn't return the nb variant"
[[ "$(json '$.entry.sys.alternates.en' <"$WORK/resolve-nb.json")" == "/journal/2026/layering-for-autumn-hikes" ]] || fail "the nb variant doesn't list the en URL as an alternate"
[[ "$(json '$.entry.fields.author.sys.title' <"$WORK/resolve-nb.json")" == "Ingrid Haugland" ]] || fail "the author stub doesn't fall back to en"
ok "resolve returns the nb variant, its alternate and the author stub through the nb → en fallback"
api GET "/entries/$AUTHOR_ID/references" >"$WORK/where-used.json"
# The author writes for the help centre too (a guide of the docs site), so the article is one of the items.
grep -q "\"id\":\"$CHILD_ID\"" "$WORK/where-used.json" || fail "where-used doesn't list the article"
ok "where-used lists the article that references the author"

page="$WORK/layering-m2.html"
curl -fsS -o "$page" "$WEB/journal/2026/layering-for-autumn-hikes"
expect_contains "$page" '<span class="author">by Ingrid Haugland</span>' "the author stub renders as a byline"
expect_contains "$page" '<section class="hero"><h2>Built in layers</h2><p>Every layer we make is designed to work with the others. Read how we design them.</p><a class="button" href="/about">About Halvard</a></section>' "the banner component renders, its internal link resolved"
expect_contains "$page" '<blockquote class="quote"><p>I stopped carrying a spare jacket the year I learned to layer.</p><footer>A reader from the west coast</footer></blockquote>' "the quote component renders"
expect_contains "$page" '<h2 id="facts-facts">Layering at a glance</h2><ul><li>Base layer: merino or synthetic, close-fitting</li>' "the fact box renders its list"
expect_contains "$page" '<p class="fact-source">Source: <a href="https://help.example.com/layering">Halvard test team</a></p>' "the fact box's source renders with its link"
expect_contains "$page" '<li>Hiking</li>' "the tag renders"
nb="$WORK/layering-nb.html"
curl -fsS -o "$nb" "$WEB/nb/journalen/2026/lag-pa-lag-for-hostturer"
expect_contains "$nb" "<h1>Lag på lag for høstturer</h1>" "the nb variant renders at /nb/journalen/2026/lag-pa-lag-for-hostturer"
expect_contains "$nb" '<html lang="nb">' "its document is in Norwegian"
expect_contains "$nb" '<a href="/nb">Halvard Outdoor</a>' "its breadcrumb links to the nb front page"
expect_contains "$nb" '<a href="/journal/2026/layering-for-autumn-hikes" hrefLang="en" lang="en">' "the language switcher links back to the en variant"

step "Redirects: a slug change and a moved anchor (M2-D)"
api PATCH "/entries/$CHILD_ID" '{"set":{"slug":"layers-for-autumn"}}' >/dev/null
api POST "/entries/$CHILD_ID/publish" >/dev/null
curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes" >"$WORK/redirect.json"
[[ "$(json '$.kind' <"$WORK/redirect.json")" == "redirect" ]] || fail "the old URL doesn't redirect after the slug change"
[[ "$(json '$.location' <"$WORK/redirect.json")" == "/journal/2026/layers-for-autumn" ]] || fail "the redirect doesn't point to the new URL"
ok "after the slug change, the old URL redirects to /journal/2026/layers-for-autumn"
status="$(curl -sS -o /dev/null -D "$WORK/redirect.headers" -w '%{http_code}' "$WEB/journal/2026/layering-for-autumn-hikes")"
[[ "$status" == "301" ]] || fail "the front end answered the old URL with HTTP $status, expected 301"
grep -qi '^location: .*/journal/2026/layers-for-autumn' "$WORK/redirect.headers" || fail "the front end's redirect has no Location to the new URL"
ok "the front end answers the old URL with a 301 to the new one"

ROUTES_BEFORE="$("$CONTAINER_CLI" exec "$CONTAINER" psql -U postgres -d aronia_e2e -tAc "SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND anchor_route_id IS NOT NULL")"
api PATCH "/entries/$NEWS_ID" '{"set":{"slug":"field-notes"}}' >/dev/null
api POST "/entries/$NEWS_ID/publish" >/dev/null
curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/field-notes/2026/layers-for-autumn" >"$WORK/moved.json"
[[ "$(json '$.entry.id' <"$WORK/moved.json")" == "$CHILD_ID" ]] || fail "the article doesn't resolve below the renamed journal"
[[ "$(json '$.entry.sys.url' <"$WORK/moved.json")" == "/field-notes/2026/layers-for-autumn" ]] || fail "the article's URL doesn't follow the journal"
curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/journal/2026/layers-for-autumn" >"$WORK/prefix.json"
[[ "$(json '$.location' <"$WORK/prefix.json")" == "/field-notes/2026/layers-for-autumn" ]] || fail "the old prefix doesn't redirect to the new one"
ROUTES_AFTER="$("$CONTAINER_CLI" exec "$CONTAINER" psql -U postgres -d aronia_e2e -tAc "SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND anchor_route_id IS NOT NULL")"
[[ "$ROUTES_BEFORE" == "$ROUTES_AFTER" ]] || fail "moving the anchor rewrote the routes below it"
ok "renaming the journal moved the article with one row and one prefix redirect (/journal/* → /field-notes/*)"
page="$WORK/field-notes.html"
curl -fsS -o "$page" "$WEB/field-notes/2026/layers-for-autumn"
expect_contains "$page" "<h1>Layering for autumn hikes</h1>" "the article renders at its new URL"
expect_contains "$page" '<a href="/field-notes">Journal</a>' "its breadcrumb links to the renamed journal"

step "Listings through the query engine, and the journal's latest articles (M4-A)"
SECOND_ID="$(api POST /entries '{"type":"article","site":"main","fields":{"slug":"second","heading":"A second article","publishedOn":"2027-03-05"}}' | json '$.entry.id')"
api POST "/entries/$SECOND_ID/publish" >/dev/null
curl -fsS -D "$WORK/listing.headers" -o "$WORK/listing.json" "$CMS/api/query/v1/entries?site=main&type=article&sort=-publishedOn&limit=10&select=heading,author%7Bname%7D"
[[ "$(json '$.items.slice(0, 2).map(i => i.id).join(",")' <"$WORK/listing.json")" == "$SECOND_ID,$CHILD_ID" ]] || fail "the listing isn't newest first"
[[ "$(json '$.items[1].fields.author.fields.name' <"$WORK/listing.json")" == "Ingrid Haugland" ]] || fail "the selected author isn't expanded"
[[ "$(json 'Object.keys($.items[1].fields).join(",")' <"$WORK/listing.json")" == "heading,author" ]] || fail "select didn't project the fields"
grep -qi '^cache-tag: .*l:main:article:en' "$WORK/listing.headers" || fail "the listing has no listing cache tag"
ETAG="$(grep -i '^etag:' "$WORK/listing.headers" | cut -d' ' -f2 | tr -d '\r')"
status="$(curl -sS -o /dev/null -w '%{http_code}' -H "If-None-Match: $ETAG" "$CMS/api/query/v1/entries?site=main&type=article&sort=-publishedOn&limit=10&select=heading,author%7Bname%7D")"
[[ "$status" == "304" ]] || fail "If-None-Match with the listing's ETag returned HTTP $status, expected 304"
ok "GET /entries lists articles newest first, with select, the listing's cache tag and an ETag answered with 304"
page="$WORK/journal.html"
curl -fsS -o "$page" "$WEB/field-notes"
expect_contains "$page" '<a href="/field-notes/2027/second">A second article</a>' "the journal lists the newest article"
expect_contains "$page" '<a href="/field-notes/2026/layers-for-autumn">Layering for autumn hikes</a>' "the journal lists the seed's article"
ok "the journal renders its latest articles from a listing"

step "A personal access token, an agent's confirm token and a run (M3)"
PAT="$(curl -fsS -X POST "$CMS/api/authoring/v1/auth/local" -H 'Content-Type: application/json' --data '{"client":"e2e-script"}' | json '$.secret')"
read -r status out <<<"$(call "$PAT" GET /meta)"
[[ "$status" == "200" && "$(json '$.actor.client' <"$out")" == "e2e-script" ]] || fail "the personal access token doesn't sign in (HTTP $status)"
ok "POST /auth/local issued a personal access token, which signs in"
AGENT="$(curl -fsS -X POST "$CMS/api/authoring/v1/auth/local" -H 'Content-Type: application/json' --data '{"client":"e2e-agent","agent":true}' | json '$.secret')"
read -r status out <<<"$(call "$AGENT" PATCH "/entries/$SECOND_ID" '{"set":{"heading":"A second article, edited by an agent"}}')"
[[ "$status" == "200" ]] || fail "the agent's write failed (HTTP $status)"
AGENT_CS="$(json '$.target.changeset.id' <"$out")"
[[ -n "$AGENT_CS" && "$AGENT_CS" != "undefined" ]] || fail "the agent's write didn't go to its changeset"
read -r status out <<<"$(call "$AGENT" POST "/changesets/$AGENT_CS/publish")"
[[ "$status" == "428" && "$(json '$.reason' <"$out")" == "confirmTokenRequired" ]] || fail "the agent published without confirming (HTTP $status)"
read -r status out <<<"$(call "$AGENT" POST "/changesets/$AGENT_CS/publish?dryRun=true")"
CONFIRM="$(grep -i '^aronia-confirm-token:' "$out.headers" | cut -d' ' -f2 | tr -d '\r')"
[[ "$status" == "200" && -n "$CONFIRM" ]] || fail "the dry run returned no confirm token (HTTP $status)"
read -r status out <<<"$(call "$AGENT" POST "/changesets/$AGENT_CS/publish" "" "Aronia-Confirm-Token: $CONFIRM")"
[[ "$status" == "200" ]] || fail "the confirmed publish failed (HTTP $status)"
curl -fsS "$CMS/api/query/v1/entries/$SECOND_ID?site=main" >"$WORK/agent-published.json"
[[ "$(json '$.fields.heading' <"$WORK/agent-published.json")" == "A second article, edited by an agent" ]] || fail "the agent's change isn't published"
ok "an agent's changeset publishes only with the confirm token from its dry run"
PLAN='{"plan":{"version":1,"namespace":"5b0c1a7e-0d2c-4e5a-9b1f-3c2d1e0f9a8b","changeset":{"title":"Imported authors"},"publish":true,"steps":[
  {"create":"author","key":"a1","fields":{"name":"Imported 1"}},{"create":"author","key":"a2","fields":{"name":"Imported 2"}},
  {"create":"author","key":"a3","fields":{"name":"Imported 3"}},{"create":"author","key":"a4","fields":{"name":"Imported 4"}},
  {"create":"author","key":"a5","fields":{"name":"Imported 5"}}]}}'
read -r status out <<<"$(call "$PAT" POST /plans/apply "$PLAN")"
[[ "$status" == "202" ]] || { cat "$out" >&2; fail "a plan over the dry-run limit didn't start a run (HTTP $status)"; }
RUN_ID="$(json '$.run.id' <"$out")"
for _ in $(seq 1 60); do
  read -r status out <<<"$(call "$PAT" GET "/runs/$RUN_ID")"
  [[ "$(json '$.state' <"$out")" == "succeeded" ]] && break
  sleep 0.5
done
[[ "$(json '$.state' <"$out")" == "succeeded" ]] || { cat "$out" >&2; fail "the run didn't succeed"; }
curl -fsS "$CMS/api/query/v1/entries?site=main&type=author&count=exact" >"$WORK/authors.json"
[[ "$(json '$.total' <"$WORK/authors.json")" == "8" ]] || fail "the run's authors aren't published (beside the seed's three)"
ok "a plan over the dry-run limit applied in chunks as a run and published as one step"

step "Preview, batch and search (M4-B)"
api PATCH "/entries/$SECOND_ID" '{"set":{"heading":"A second article, drafted"}}' >/dev/null
PREVIEW="$(api POST /preview-tokens '{"site":"main","shared":true}' | json '$.secret')"
curl -fsS "$CMS/api/query/v1/entries/$SECOND_ID?site=main" >"$WORK/unpreviewed.json"
[[ "$(json '$.fields.heading' <"$WORK/unpreviewed.json")" == "A second article, edited by an agent" ]] || fail "the draft leaked into a published read"
curl -fsS -D "$WORK/preview.headers" -H "Authorization: Bearer $PREVIEW" "$CMS/api/query/v1/sites/main/resolve?path=/field-notes/2027/second" >"$WORK/preview.json"
[[ "$(json '$.entry.fields.heading' <"$WORK/preview.json")" == "A second article, drafted" ]] || fail "the preview token doesn't show the draft"
grep -qi '^cache-control: private, no-store' "$WORK/preview.headers" || fail "the preview response is cacheable"
ok "a draft is visible with a preview token (private, no-store) and not without"
BATCH='{"latest":{"entries":{"limit":1,"select":"heading","site":"main","sort":"-publishedOn","type":"article"}},"page":{"resolve":{"path":"/field-notes/2027/second","site":"main"}}}'
curl -fsS -G --data-urlencode "q=$BATCH" -D "$WORK/batch.headers" "$CMS/api/query/v1/batch" >"$WORK/batch.json"
[[ "$(json '$.page.entry.id' <"$WORK/batch.json")" == "$SECOND_ID" && "$(json '$.latest.items[0].id' <"$WORK/batch.json")" == "$SECOND_ID" ]] || fail "the batch didn't answer both queries"
grep -qi "^cache-tag: .*e:$SECOND_ID" "$WORK/batch.headers" || fail "the batch has no merged cache tags"
ok "GET /batch answers a resolve and a listing in one round trip with their merged cache tags"
for _ in $(seq 1 40); do
  curl -fsS "$CMS/api/query/v1/search?site=main&q=second" >"$WORK/search.json"
  [[ "$(json '$.items.length' <"$WORK/search.json")" != "0" ]] && break
  sleep 0.5
done
[[ "$(json '$.items[0].id' <"$WORK/search.json")" == "$SECOND_ID" ]] || { cat "$WORK/search.json" >&2; fail "search didn't find the published article"; }
ok "GET /search finds the article once the worker's indexer has read the publish"

step "Media and revalidation (M6-A): the seed's hero image, a preset rendered as WebP, a signed revalidation webhook"
# The seed's $asset uploaded samples/seed/files/autumn-fjord.jpg through the CLI; the article's stub carries its URL and presets.
curl -fsS "$CMS/api/query/v1/entries/$CHILD_ID?site=main&select=heading,hero:card" >"$WORK/hero.json"
HERO_URL="$(json '$.fields.hero.url' <"$WORK/hero.json")"
CARD_URL="$(json '$.fields.hero.presets.card' <"$WORK/hero.json")"
[[ "$HERO_URL" == /api/query/v1/assets/*/autumn-fjord.jpg\?v=* ]] || { cat "$WORK/hero.json" >&2; fail "the article's hero has no asset URL"; }
[[ "$(json '$.fields.hero.width' <"$WORK/hero.json")" == "1600" ]] || fail "the hero's stub has no dimensions"
curl -fsS -D "$WORK/hero.headers" -o "$WORK/hero.jpg" "$CMS$HERO_URL"
cmp -s "$WORK/hero.jpg" samples/seed/files/autumn-fjord.jpg || fail "the hero's URL doesn't serve the uploaded file"
grep -qi '^cache-control: public, max-age=31536000, immutable' "$WORK/hero.headers" || fail "the asset URL isn't cached as immutable"
grep -qi '^x-content-type-options: nosniff' "$WORK/hero.headers" || fail "the asset is served without nosniff"
curl -fsS -D "$WORK/card.headers" -o "$WORK/card.webp" "$CMS$CARD_URL"
grep -qi '^content-type: image/webp' "$WORK/card.headers" || fail "the card preset isn't WebP"
[[ "$(node -e 'const b=require("fs").readFileSync(process.argv[1]);console.log(b.subarray(0,4).toString()+b.subarray(8,12).toString())' "$WORK/card.webp")" == "RIFFWEBP" ]] || fail "the card preset isn't a WebP file"
ok "the hero image ($HERO_URL) is served as uploaded, and its card preset renders as WebP"
status="$(curl -sS -o /dev/null -w '%{http_code}' "$CMS$HERO_URL&w=641")"
[[ "$status" == "403" ]] || fail "an unsigned transform outside the policy answered $status"
ok "a transform outside the policy needs a signature (403 without one)"

# A webhook receiver: records each request (headers and body) as a line of JSON.
HOOK_PORT="${ARONIA_E2E_HOOK_PORT:-3191}"
node -e '
  const http = require("http"), fs = require("fs");
  http.createServer((req, res) => {
    let body = ""; req.on("data", d => body += d).on("end", () => {
      fs.appendFileSync(process.argv[1], JSON.stringify({ headers: req.headers, body }) + "\n");
      res.statusCode = 204; res.end();
    });
  }).listen(Number(process.argv[2]), "127.0.0.1");' "$WORK/hooks.jsonl" "$HOOK_PORT" >"$WORK/hook.log" 2>&1 &
HOOK_PID=$!
SECRET="whsec_$(node -e 'console.log(require("crypto").randomBytes(32).toString("base64"))')"
api POST /webhooks "{\"name\":\"front-end\",\"url\":\"http://127.0.0.1:$HOOK_PORT/__aronia/revalidate\",\"kind\":\"revalidate\",\"secret\":\"$SECRET\"}" >/dev/null
api PATCH "/entries/$SECOND_ID" '{"set":{"heading":"A second article, revalidated"}}' >/dev/null
api POST "/entries/$SECOND_ID/publish" >/dev/null
for _ in $(seq 1 60); do
  [[ -s "$WORK/hooks.jsonl" ]] && break
  sleep 0.5
done
[[ -s "$WORK/hooks.jsonl" ]] || fail "the revalidation webhook got nothing after a publish"
node -e '
  const c = require("crypto"), fs = require("fs");
  const [file, secret, entry] = process.argv.slice(1);
  const m = JSON.parse(fs.readFileSync(file, "utf8").trim().split("\n")[0]);
  const h = m.headers;
  const expected = "v1," + c.createHmac("sha256", Buffer.from(secret.slice(6), "base64")).update(`${h["webhook-id"]}.${h["webhook-timestamp"]}.${m.body}`).digest("base64");
  if (!h["webhook-signature"].split(" ").includes(expected)) { console.error("bad signature"); process.exit(1); }
  const p = JSON.parse(m.body);
  if (p.type !== "aronia.revalidate" || !p.data.tags.includes("e:" + entry)) { console.error("unexpected payload " + m.body); process.exit(1); }' \
  "$WORK/hooks.jsonl" "$SECRET" "$SECOND_ID" || fail "the revalidation payload isn't signed as Standard Webhooks or lacks the entry's tag"
ok "a publish sent the front end a signed aronia.revalidate payload with e:$SECOND_ID (Standard Webhooks signature verified)"

step "The front end's page cache: HEAD never poisons it, a page's server functions merge their tags, a publish purges"
# A second instance of the built front end, with a revalidate secret (so it keeps a page cache) and its own webhook.
CACHE_PORT="${ARONIA_E2E_CACHE_PORT:-3192}"
CACHE_WEB="http://127.0.0.1:$CACHE_PORT"
FRONT_SECRET="whsec_$(node -e 'console.log(require("crypto").randomBytes(32).toString("base64"))')"
(
  cd samples/web
  NODE_ENV=production ARONIA_URL="$CMS" ARONIA_FORMS_TOKEN="$FORMS_TOKEN" ARONIA_REVALIDATE_SECRET="$FRONT_SECRET" exec node node_modules/srvx/bin/srvx.mjs serve --prod \
    --entry ./dist/server/server.js --static ../client --port "$CACHE_PORT" --host 127.0.0.1
) >"$WORK/web-cache.log" 2>&1 &
CACHE_PID=$!
wait_for "$CACHE_WEB/about" "The caching front end"
api POST /webhooks "{\"name\":\"cached front end\",\"url\":\"$CACHE_WEB/__aronia/revalidate\",\"kind\":\"revalidate\",\"secret\":\"$FRONT_SECRET\"}" >/dev/null
status="$(curl -sS -I -o /dev/null -w '%{http_code}' "$CACHE_WEB/field-notes")"
[[ "$status" == "200" ]] || fail "HEAD /field-notes answered $status"
curl -fsS -D "$WORK/cache1.headers" -o "$WORK/cache1.html" "$CACHE_WEB/field-notes"
grep -qi "^x-aronia-cache: miss" "$WORK/cache1.headers" || fail "the GET after a HEAD was served from the cache (the HEAD was stored)"
expect_contains "$WORK/cache1.html" "<h1>" "a GET after a HEAD renders the page (a HEAD's empty body is never stored)"
curl -fsS -D "$WORK/cache2.headers" -o "$WORK/cache2.html" "$CACHE_WEB/field-notes"
grep -qi "^x-aronia-cache: hit" "$WORK/cache2.headers" || fail "the journal isn't kept in the page cache"
expect_contains "$WORK/cache2.html" '<a href="/field-notes/2027/second">' "the cached journal has its body"
tags="$(grep -i '^cache-tag:' "$WORK/cache2.headers")"
[[ "$tags" == *"e:$NEWS_ID"* && "$tags" == *"l:main:article:en"* ]] || fail "the journal's Cache-Tag doesn't merge both server functions' tags: $tags"
ok "the journal's Cache-Tag has the page's own tag (loadPage) and the listing's (latestArticles)"
api PATCH "/entries/$NEWS_ID" '{"set":{"heading":"Journal, revalidated"}}' >/dev/null
api POST "/entries/$NEWS_ID/publish" >/dev/null
for _ in $(seq 1 60); do
  curl -fsS -o "$WORK/cache3.html" "$CACHE_WEB/field-notes" && grep -q "<h1>Journal, revalidated</h1>" "$WORK/cache3.html" && break
  sleep 0.5
done
expect_contains "$WORK/cache3.html" "<h1>Journal, revalidated</h1>" "publishing the page purges it by its loadPage tag (the first server function's), though a later one set its own"

step "Forms: the sample's contact form on the TanStack Start site (issue 830)"
mkdir -p "$WORK/shots"
FORMS_PREVIEW="$(api POST /preview-tokens '{"site":"main","shared":true}' | json '$.secret')"
E2E_WEB="$CACHE_WEB" E2E_SHOTS="$WORK/shots" E2E_PLAYWRIGHT="$PLAYWRIGHT" E2E_PREVIEW_TOKEN="$FORMS_PREVIEW" \
  node scripts/m1-forms-e2e.mjs forms || fail "the contact form failed on the TanStack Start site"
count_submissions() { "$CONTAINER_CLI" exec "$CONTAINER" psql -U postgres -d aronia_e2e -tAc "SELECT count(*) FROM aronia.forms_submissions"; }
BEFORE_PREVIEW="$(count_submissions)"
E2E_WEB="$CACHE_WEB" E2E_SHOTS="$WORK/shots" E2E_PLAYWRIGHT="$PLAYWRIGHT" E2E_PREVIEW_TOKEN="$FORMS_PREVIEW" \
  node scripts/m1-forms-e2e.mjs preview || fail "the contact form failed in preview"
AFTER_PREVIEW="$(count_submissions)"
[[ "$BEFORE_PREVIEW" == "$AFTER_PREVIEW" ]] || fail "a preview send stored a submission ($BEFORE_PREVIEW -> $AFTER_PREVIEW)"
[[ "$AFTER_PREVIEW" -gt "0" ]] || fail "the contact form stored no submission"
ok "a send in preview stored nothing; normal sends stored submissions ($AFTER_PREVIEW in all)"
kill "$CMS_PID" 2>/dev/null; wait "$CMS_PID" 2>/dev/null; CMS_PID=""
E2E_WEB="$CACHE_WEB" E2E_SHOTS="$WORK/shots" E2E_PLAYWRIGHT="$PLAYWRIGHT" \
  node scripts/m1-forms-e2e.mjs forms-down || fail "the contact form failed with the CMS stopped"
if grep -qF "Offline Ada" "$WORK/web-cache.log" "$WORK/cms.log"; then fail "an answer reached the site's or CMS's log"; fi
ok "with the CMS stopped no answer went into the site's or CMS's log"

step "A change to the C# type flows through to the TS types"
TRACKED_BEFORE="$(git status --porcelain -- samples)"
mkdir -p "$WORK/Example.Model"
(cd samples/Example.Model && tar --exclude=bin --exclude=obj -cf - .) | (cd "$WORK/Example.Model" && tar -xf -)
sed -i "s#\.\./\.\./src/#$ROOT/src/#" "$WORK/Example.Model/Example.Model.csproj"
# Add a field after PublishedOn in the copy of the Article type.
sed -i 's#^\(    public required DateOnly PublishedOn { get; init; }\)$#\1\n\n    [Range(1, 120)]\n    public int ReadingMinutes { get; init; } = 5;#' "$WORK/Example.Model/Article.cs"
grep -q "ReadingMinutes" "$WORK/Example.Model/Article.cs" || fail "couldn't add the field to the copy of Article.cs"
# The copy's manifest is meant to change, so the CI stale-manifest check is off for this one build. The copy references the
# model libraries in src/: built already, they are used as they are, since other steps read them.
REFERENCES=()
if prebuilt; then REFERENCES=(-p:BuildProjectReferences=false); fi
build_retry "$ROOT" "$WORK/model-build.log" dotnet build "$WORK/Example.Model/Example.Model.csproj" -nologo -v q -clp:ErrorsOnly -p:AroniaVerifyManifest=false "${REFERENCES[@]}" \
  || { cat "$WORK/model-build.log" >&2; fail "the changed model didn't build"; }
grep -q '"key": "readingMinutes"' "$WORK/Example.Model/aronia.schema.json" || fail "the build didn't add readingMinutes to the manifest"
ok "building the changed model rewrote its manifest with readingMinutes"

# A copy of the front end's sources, resolving packages through the real one's node_modules.
mkdir -p "$WORK/web"
cp -r samples/web/src "$WORK/web/src"
ln -s "$ROOT/samples/web/node_modules" "$WORK/web/node_modules"
cat >"$WORK/web/tsconfig.json" <<JSON
{ "extends": "$ROOT/samples/web/tsconfig.json", "include": ["src"] }
JSON
(cd samples && dotnet run --no-build --project ../src/Aronia.Cli -- codegen --manifest "$WORK/Example.Model/aronia.schema.json" --out "$WORK/web/src/aronia.gen.ts" --text)
grep -qF "  readingMinutes: number;" "$WORK/web/src/aronia.gen.ts" || fail "the regenerated module has no readingMinutes: number"
ok "the regenerated aronia.gen.ts has readingMinutes: number"
cat >"$WORK/web/src/model-change.check.ts" <<'TS'
// The new C# field is a typed TS field.
import type { Article } from "./aronia.gen";
export const minutes = (article: Article): number => article.fields.readingMinutes;
TS
"$ROOT/node_modules/.bin/tsc" --noEmit -p "$WORK/web/tsconfig.json" >"$WORK/typecheck.log" 2>&1 || { cat "$WORK/typecheck.log" >&2; fail "the front end doesn't typecheck against the changed model"; }
ok "the front end's sources typecheck against the changed types, and article.fields.readingMinutes is a number"
[[ "$(git status --porcelain -- samples)" == "$TRACKED_BEFORE" ]] || fail "the model-change step changed files under samples/"
ok "no tracked file changed"

step "End to end (M1, M2-A, M2-D, M3, M4-A, M4-B, M5, M6-A, M9 and forms): passed"
