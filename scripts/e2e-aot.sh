#!/usr/bin/env bash
# The proof that a headless host runs as a native AOT binary (docs/spec/02-architecture.md#native-aot).
#
#   1. Publish the sample host with PublishAot (samples/Example.Cms, -p:ExampleAot=true); any trim or AOT warning fails it.
#   2. Start the binary on Postgres 18 in Podman, and seed it with the CLI (aronia login, aronia seed).
#   3. Check the Query API, search, the tree, GraphQL, the OpenAPI documents (against the committed ones), the Authoring
#      API (an operation by name, an edit with a dry run), an image preset, a job with typed input, and the admin's page.
#   4. Publish the package-model host with PublishAot (tests/Aronia.PackageModel.Host, -p:PackageHostAot=true) and check
#      that its package entry and components are written, published and read over REST, GraphQL and a typed read.
#   5. Run scripts/e2e-mcp.sh on the same sample binary: sign-in through an OIDC provider, OAuth with PKCE, the device flow
#      and dynamic registration, and the remote MCP server's tools as the signed-in person.
#   6. Run scripts/e2e-admin.sh on it (E2E_ONLY=m22b): passkeys, the review with step-up, the entry editor, previews and the
#      assistant in headless Chromium. It needs `pnpm build` first; ARONIA_E2E_AOT_ADMIN=0 skips it.
#
# ARONIA_E2E_STORAGE=sqlite runs it on a SQLite file, without step 5, whose script is written for Postgres.
#
# Needs podman (or docker), dotnet, node, pnpm, curl, and the AOT toolchain (clang and zlib's headers). Ports:
# ARONIA_E2E_AOT_{PG,CMS,PACKAGE}_PORT, and the other scripts' own. Everything it starts is stopped and removed on exit
# (by PID, in a uniquely named container); it changes no tracked file.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
PG_PORT="${ARONIA_E2E_AOT_PG_PORT:-55451}"
CMS_PORT="${ARONIA_E2E_AOT_CMS_PORT:-5202}"
PACKAGE_PORT="${ARONIA_E2E_AOT_PACKAGE_PORT:-5204}"
CONTAINER="aronia-e2e-aot-pg-$$"
WORK="$ROOT/artifacts/e2e-aot"
CMS="http://127.0.0.1:$CMS_PORT"
PACKAGE="http://127.0.0.1:$PACKAGE_PORT"
QUERY="$CMS/api/query/v1"
AUTHORING="$CMS/api/authoring/v1"
DEV_TOKEN="aru_dev_local_example_token"
STORAGE="${ARONIA_E2E_STORAGE:-postgres}"
[[ "$STORAGE" == postgres || "$STORAGE" == sqlite ]] || { echo "ARONIA_E2E_STORAGE is '$STORAGE': postgres or sqlite." >&2; exit 2; }
CONTAINER_CLI=true
if [[ "$STORAGE" == postgres ]]; then CONTAINER_CLI="$(command -v podman || command -v docker)"; fi
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_NOLOGO=1

CMS_PID=""
PACKAGE_PID=""
step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$@"; }
# The sample serves two sites: reads that aren't under /sites/{site} name the main one.
read_api() { local p="$1"; case "$p" in /entries*|/search*) [[ "$p" == *site=* ]] || { [[ "$p" == *\?* ]] && p="$p&site=main" || p="$p?site=main"; };; esac; curl -fsS "$QUERY$p"; }
authoring() { curl -fsS -H "Authorization: Bearer $DEV_TOKEN" -H 'Content-Type: application/json' "$@"; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$CMS_PID" ]] && kill "$CMS_PID" 2>/dev/null && wait "$CMS_PID" 2>/dev/null
  [[ -n "$PACKAGE_PID" ]] && kill "$PACKAGE_PID" 2>/dev/null && wait "$PACKAGE_PID" 2>/dev/null
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  [[ $status -ne 0 ]] && echo "Logs are in $WORK (publish.log, cms.log)." >&2
  exit $status
}
# Another process's host on the port would answer every check below.
for port in "$PG_PORT" "$CMS_PORT" "$PACKAGE_PORT" "${ARONIA_E2E_MCP_PG_PORT:-55433}" "${ARONIA_E2E_MCP_CMS_PORT:-5183}" "${ARONIA_E2E_MCP_OIDC_PORT:-3290}" \
  "${ARONIA_E2E_ADMIN_PG_PORT:-55434}" "${ARONIA_E2E_ADMIN_CMS_PORT:-5184}" "${ARONIA_E2E_ADMIN_OIDC_PORT:-3291}" "${ARONIA_E2E_ADMIN_WEB_PORT:-3292}" "${ARONIA_E2E_ADMIN_MODEL_PORT:-3293}"; do
  if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then fail "port $port is in use (see ARONIA_E2E_{AOT,MCP,ADMIN}_*_PORT)"; fi
done
trap cleanup EXIT INT TERM
rm -rf "$WORK"
mkdir -p "$WORK"
cd "$ROOT"

step "Publishing the sample host as native AOT"
publish_args aot
# The native compiler runs again, so that its warnings show.
NATIVE=samples/Example.Cms/obj/Release/net10.0/linux-x64/native
if prebuilt; then NATIVE=artifacts/e2e-build/aot/obj/Example.Cms/release/native; fi
build_retry "$ROOT" "$WORK/publish.log" bash -c 'rm -rf "$1" && exec dotnet publish samples/Example.Cms -p:ExampleAot=true -warnaserror -o "$2" "${@:3}"' _ "$NATIVE" "$WORK/host" "${PUBLISH_ARGS[@]}" \
  || { tail -30 "$WORK/publish.log" >&2; fail "the AOT publish failed"; }
[[ -d "$NATIVE" ]] || fail "the native compiler's output isn't at $NATIVE, so an old one wasn't removed and its warnings may be missing"
if grep -E '(warning|error) IL[0-9]{4}' "$WORK/publish.log" >&2; then fail "the AOT publish has trim or AOT warnings"; fi
BINARY="$WORK/host/Example.Cms"
[[ -x "$BINARY" && ! -e "$WORK/host/Example.Cms.dll" ]] || fail "the publish isn't a native binary"
if prebuilt; then
  require_built src/Aronia.Cli/bin/Debug/net10.0/aronia.dll
else
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
fi
ok "$(du -h "$BINARY" | cut -f1) binary, no trim or AOT warnings"

step "Starting it and seeding it with the CLI"
DATABASE="Data Source=$WORK/data/aronia.db"
if [[ "$STORAGE" == postgres ]]; then
  DATABASE="Host=127.0.0.1;Port=$PG_PORT;Database=aronia_e2e;Username=postgres;Password=postgres"
  "$CONTAINER_CLI" run -d --name "$CONTAINER" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_e2e -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
fi
for _ in $(seq 1 60); do "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null 2>&1 && break; sleep 0.5; done
(
  cd samples/Example.Cms
  exec env ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="$CMS" \
    "ConnectionStrings__aronia=$DATABASE" \
    "Aronia__Authoring__DevelopmentToken=$DEV_TOKEN" \
    "Blobs__Root=$WORK/blobs" Example__Reactions__Enabled=true "$BINARY"
) >"$WORK/cms.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$CMS_PID" 2>/dev/null || { tail -30 "$WORK/cms.log" >&2; fail "the host exited"; }; sleep 0.5; done
curl -fsS -o /dev/null "$CMS/health/ready" || fail "the host didn't become ready"
aronia() { (cd "$ROOT/samples" && env ARONIA_CONFIG_DIR="$WORK/cli-config" ARONIA_AGENT=0 dotnet run --no-build --project ../src/Aronia.Cli -- "$@"); }
aronia login --env "$CMS" --json >"$WORK/login.json" || { cat "$WORK/login.json" >&2; fail "aronia login failed"; }
aronia seed --env "$CMS" --json >"$WORK/seed.json" || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }
ok "migrated, the schema plan applied, seeded"

step "The pre-deploy check on the native binary"
set +e
(cd samples/Example.Cms && env ASPNETCORE_ENVIRONMENT=Development "ConnectionStrings__aronia=$DATABASE" "$BINARY" schema check --json) >"$WORK/schema-check.json" 2>"$WORK/schema-check.err"
CHECK=$?
set -e
if [[ "$STORAGE" == sqlite ]]; then
  [[ $CHECK -eq 4 && "$(json '$.error.reason' <"$WORK/schema-check.json")" == databaseLocked ]] || { cat "$WORK/schema-check.json" "$WORK/schema-check.err" >&2; fail "schema check on the locked SQLite file was not databaseLocked"; }
  ok "schema check exits 4 with databaseLocked and says to copy the file or stop the host"
else
  [[ $CHECK -eq 0 && "$(json '$.data.outcome' <"$WORK/schema-check.json")" == ok ]] || { cat "$WORK/schema-check.json" "$WORK/schema-check.err" >&2; fail "schema check on the native binary didn't pass"; }
  ok "schema check on the native binary passed without starting the host"
fi

step "The Query API, search, GraphQL, the documents"
read_api "/sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes" >"$WORK/article.json"
ARTICLE="$(json '$.entry.id' <"$WORK/article.json")"
[[ "$(json '$.entry.fields.heading' <"$WORK/article.json")" == "Layering for autumn hikes" ]] || fail "resolve doesn't give the article"
read_api "/sites/main/tree" >"$WORK/tree.json"
[[ "$(json '$.items.length > 3' <"$WORK/tree.json")" == true ]] || fail "the tree is empty"
for _ in $(seq 1 60); do
  read_api "/search?q=layering" >"$WORK/search.json"
  [[ "$(json '$.items.length' <"$WORK/search.json")" != 0 ]] && break
  sleep 0.5
done
[[ "$(json "\$.items.some(i => i.id === '$ARTICLE')" <"$WORK/search.json")" == true ]] || fail "search doesn't find the article"
ok "resolve, the tree and search"
curl -fsS -X POST "$QUERY/graphql" -H 'Content-Type: application/json' --data '{"query":"{ articles(site: \"main\", first: 3) { nodes { heading author { name } } } }"}' >"$WORK/graphql.json" || fail "GraphQL failed"
[[ "$(json '$.data.articles.nodes.length > 0 && !$.errors' <"$WORK/graphql.json")" == true ]] || { cat "$WORK/graphql.json" >&2; fail "GraphQL gives no articles"; }
curl -sS -X POST "$QUERY/graphql" -H 'Content-Type: application/json' --data '{"query":"{ nothing }"}' >"$WORK/graphql-error.json"
[[ "$(json '$.errors.length' <"$WORK/graphql-error.json")" == 1 ]] || { cat "$WORK/graphql-error.json" >&2; fail "an invalid GraphQL document has no error"; }
ok "a GraphQL document, and an invalid one's error"
curl -fsS "$CMS/api/query/v1/openapi.json" >"$WORK/query.json"
authoring "$AUTHORING/openapi.json" >"$WORK/authoring.json"
for document in query authoring; do
  node -e 'const [a, b] = process.argv.slice(1).map((f) => JSON.parse(require("fs").readFileSync(f))); require("assert").deepStrictEqual(a, b);' \
    "$WORK/$document.json" "docs/openapi/$document.v1.json" 2>"$WORK/$document.diff" || { head -40 "$WORK/$document.diff" >&2; fail "the $document OpenAPI document isn't the committed one"; }
done
ok "both OpenAPI documents are the committed ones"

step "The Authoring API, images, a job, the admin"
[[ "$(authoring "$AUTHORING/operations/entries.get" | json '$.name')" == "entries.get" ]] || fail "GET /operations/{name} doesn't describe the operation"
edit() { authoring -X PATCH "$AUTHORING/entries/$ARTICLE$1" --data '{"set":{"heading":"Edited natively"}}'; }
edit "?dryRun=true" >"$WORK/dry-run.json" || fail "the dry run failed"
edit "" >"$WORK/edit.json" || fail "the edit failed"
[[ "$(authoring "$AUTHORING/entries/$ARTICLE" | json '$.fields.heading')" == "Edited natively" ]] || fail "the draft doesn't hold the edit"
authoring -X POST "$AUTHORING/entries/$ARTICLE/publish" --data '{}' >"$WORK/publish.json" || fail "publishing failed"
[[ "$(read_api "/entries/$ARTICLE" | json '$.fields.heading')" == "Edited natively" ]] || fail "the published edit isn't served"
ok "an operation described, an edit as a dry run and for real, published"
CARD="$(read_api "/entries/$ARTICLE?select=heading,hero:card" | json '$.fields.hero.presets.card')"
curl -fsS -H 'Accept: image/webp' -D "$WORK/card.headers" -o "$WORK/card.webp" "$CMS$CARD"
grep -qi '^content-type: image/webp' "$WORK/card.headers" && [[ "$(head -c 4 "$WORK/card.webp")" == RIFF ]] || fail "the image preset isn't a WebP"
ok "an image preset rendered as WebP"
RUN="$(authoring -X POST "$AUTHORING/jobs/demo.report/run" --data '{"input":{"title":"Native","count":3}}' | json '$.id')"
for _ in $(seq 1 60); do
  authoring "$AUTHORING/jobs/runs/$RUN" >"$WORK/job.json"
  [[ "$(json '$.state' <"$WORK/job.json")" == succeeded ]] && break
  sleep 0.5
done
[[ "$(json '$.result?.title + $.result?.count' <"$WORK/job.json")" == Native3 ]] || { cat "$WORK/job.json" >&2; fail "the job with typed input didn't run"; }
ok "a job with typed input"
curl -fsS "$CMS/admin/" | grep -q '<div id="root">' || fail "the host doesn't serve the admin"
ok "the admin's page"
kill "$CMS_PID"; wait "$CMS_PID" 2>/dev/null || true
CMS_PID=""

step "Content types from a package in a native AOT host"
publish_args package-aot
PACKAGE_NATIVE=tests/Aronia.PackageModel.Host/obj/Release/net10.0/linux-x64/native
if prebuilt; then PACKAGE_NATIVE=artifacts/e2e-build/package-aot/obj/Aronia.PackageModel.Host/release/native; fi
build_retry "$ROOT" "$WORK/package-publish.log" bash -c 'rm -rf "$1" && exec dotnet publish tests/Aronia.PackageModel.Host -p:PackageHostAot=true -warnaserror -o "$2" "${@:3}"' _ "$PACKAGE_NATIVE" "$WORK/package-host" "${PUBLISH_ARGS[@]}" \
  || { tail -30 "$WORK/package-publish.log" >&2; fail "the package host's AOT publish failed"; }
[[ -d "$PACKAGE_NATIVE" ]] || fail "the native compiler's output isn't at $PACKAGE_NATIVE"
if grep -E '(warning|error) IL[0-9]{4}' "$WORK/package-publish.log" >&2; then fail "the package host's AOT publish has trim or AOT warnings"; fi
PACKAGE_BINARY="$WORK/package-host/Aronia.PackageModel.Host"
[[ -x "$PACKAGE_BINARY" && ! -e "$WORK/package-host/Aronia.PackageModel.Host.dll" ]] || fail "the package host's publish isn't a native binary"
mkdir -p "$WORK/package"
PACKAGE_TOKEN="aru_dev_package_aot_token"
(
  cd tests/Aronia.PackageModel.Host
  exec env ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="$PACKAGE" \
    "ConnectionStrings__aronia=Data Source=$WORK/package/data.db" \
    Aronia__Environment=development Aronia__Authoring__DevelopmentToken="$PACKAGE_TOKEN" "$PACKAGE_BINARY"
) >"$WORK/package-host.log" 2>&1 &
PACKAGE_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$PACKAGE/health/ready" 2>/dev/null && break; kill -0 "$PACKAGE_PID" 2>/dev/null || { tail -30 "$WORK/package-host.log" >&2; fail "the package host exited"; }; sleep 0.5; done
curl -fsS -o /dev/null "$PACKAGE/health/ready" || fail "the package host didn't become ready"
package_authoring() { curl -fsS -H "Authorization: Bearer $PACKAGE_TOKEN" -H 'Content-Type: application/json' "$@"; }
package_authoring -X POST "$PACKAGE/api/authoring/v1/entries" --data '{"type":"surveyForm","site":"main","fields":{"name":"How was your stay?","tags":["one"],"meta":{"source":"web","public":true},"inputs":[{"type":"surveyText","key":"question","fields":{"prompt":"How are we?","required":true}},{"type":"surveyNote","key":"note","fields":{"text":"A note from the site"}}]}}' >"$WORK/package-created.json" || fail "creating package content failed"
PACKAGE_ID="$(json '$.entry.id' <"$WORK/package-created.json")"
package_authoring -X POST "$PACKAGE/api/authoring/v1/entries/$PACKAGE_ID/publish" --data '{}' >"$WORK/package-publish.json" || fail "publishing package content failed"
curl -fsS "$PACKAGE/api/query/v1/entries/$PACKAGE_ID?site=main" >"$WORK/package-rest.json" || fail "REST reading package content failed"
[[ "$(json '$.fields.name + "|" + $.fields.anonymous + "|" + $.fields.rounds + "|" + $.fields.hint + "|" + $.fields.tone + "|" + $.fields.meta.source + "|" + $.fields.inputs[0].type + ":" + $.fields.inputs[0].fields.prompt + "|" + $.fields.inputs[1].type + ":" + $.fields.inputs[1].fields.text' <"$WORK/package-rest.json")" == "How was your stay?|true|3|Say it plainly|friendly|web|surveyText:How are we?|surveyNote:A note from the site" ]] || { cat "$WORK/package-rest.json" >&2; fail "REST reading package content didn't match"; }
PACKAGE_GRAPHQL='{"query":"{ surveyForms(site: \"main\") { nodes { name anonymous rounds hint tone tags meta { source } inputs { __typename ... on SurveyText { prompt required } ... on SurveyNote { text } } } } }"}'
curl -fsS -X POST "$PACKAGE/api/query/v1/graphql" -H 'Content-Type: application/json' --data "$PACKAGE_GRAPHQL" >"$WORK/package-graphql.json" || fail "GraphQL reading package content failed"
[[ "$(json '$.data.surveyForms.nodes[0].name + "|" + $.data.surveyForms.nodes[0].anonymous + "|" + $.data.surveyForms.nodes[0].rounds + "|" + $.data.surveyForms.nodes[0].hint + "|" + $.data.surveyForms.nodes[0].tone + "|" + $.data.surveyForms.nodes[0].inputs[0].__typename + ":" + $.data.surveyForms.nodes[0].inputs[0].prompt + ":" + $.data.surveyForms.nodes[0].inputs[0].required + "|" + $.data.surveyForms.nodes[0].inputs[1].__typename + ":" + $.data.surveyForms.nodes[0].inputs[1].text' <"$WORK/package-graphql.json")" == "How was your stay?|true|3|Say it plainly|friendly|SurveyText:How are we?:true|SurveyNote:A note from the site" ]] || { cat "$WORK/package-graphql.json" >&2; fail "GraphQL reading package content didn't match"; }
[[ "$(curl -fsS "$PACKAGE/typed/$PACKAGE_ID")" == "How was your stay?|True|3|Say it plainly|Friendly|one|web|text:How are we?:True,note:A note from the site" ]] || fail "the typed read of package content didn't match"
kill "$PACKAGE_PID"; wait "$PACKAGE_PID" 2>/dev/null || true
PACKAGE_PID=""
ok "package entry and both components written, published and read over REST, GraphQL and a typed read in native AOT"

export ARONIA_E2E_HOST_BINARY="$BINARY"
if [[ "$STORAGE" == postgres ]]; then
  step "Sign-in, OAuth and MCP: scripts/e2e-mcp.sh on the binary"
  # In the gate, e2e-mcp.sh may be running by itself at the same time: a work folder of this script's own.
  if prebuilt; then export ARONIA_E2E_MCP_WORK="$WORK/mcp"; fi
  scripts/e2e-mcp.sh
fi
if [[ "${ARONIA_E2E_AOT_ADMIN:-1}" != 0 ]]; then
  step "Passkeys, the admin and the assistant: scripts/e2e-admin.sh on the binary"
  E2E_ONLY=m22b scripts/e2e-admin.sh
fi

printf '\n\033[32mThe AOT E2E passed (%s): the sample host, published as a native binary without warnings, serves the APIs, images and the admin.\033[0m\n' "$STORAGE"
