#!/usr/bin/env bash
# The M7 proof (docs/spec/12-roadmap.md) as a manual run: "Claude signs in as a user, edits into its per-client
# changeset, and the user publishes". The automated twin is RemoteMcpTests in tests/Aronia.IntegrationTests.
#
#   1. Start Postgres 18 in Podman, a fake OIDC provider (scripts/mcp-claude.mjs oidc, which also serves the "Claude"
#      client's metadata document), and the sample host signing people in through it (kari@example.com is an editor).
#   2. Publish a front page with the development token.
#   3. "Claude" (scripts/mcp-claude.mjs claude): discovery from the 401, the authorization code flow with PKCE through
#      the provider and the consent page, then MCP: tools/list, whoami, find_entries, update_entry with Markdown (into
#      its per-client changeset), preview_link, and request_review (in review, with the approval page's URL: M8-B2).
#   4. The preview token shows the draft; the published page doesn't change.
#   5. The user publishes the changeset with a token of their own (the local developer's, from POST /auth/local).
#   6. The Query API serves the new content.
#   7. The aronia CLI signs in through the browser flow (--no-browser; mcp-claude.mjs browser plays the browser): PKCE on
#      a loopback redirect as the host's first-party CLI client, then whoami as the person, an agent's whoami with the
#      agent token minted from the sign-in, and logout revoking both.
#
# ARONIA_E2E_MCP_KEEP=1 keeps everything running afterwards, to connect a real MCP host to http://127.0.0.1:$CMS_PORT/mcp
# (Claude Code: claude mcp add --transport http aronia http://127.0.0.1:5183/mcp); Ctrl+C stops it. Everything it starts
# is stopped and removed on exit (by PID, in a uniquely named container). Ports: ARONIA_E2E_MCP_{PG,CMS,OIDC}_PORT.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
PG_PORT="${ARONIA_E2E_MCP_PG_PORT:-55433}"
CMS_PORT="${ARONIA_E2E_MCP_CMS_PORT:-5183}"
OIDC_PORT="${ARONIA_E2E_MCP_OIDC_PORT:-3290}"
CONTAINER="aronia-e2e-mcp-pg-$$"
# e2e-aot.sh runs this script too, maybe beside the gate's own run of it: it names a folder of its own.
WORK="${ARONIA_E2E_MCP_WORK:-$ROOT/artifacts/e2e-mcp}"
CMS="http://127.0.0.1:$CMS_PORT"
OIDC="http://127.0.0.1:$OIDC_PORT"
DEV_TOKEN="aru_dev_local_example_token"
CONTAINER_CLI="$(command -v podman || command -v docker)"
# The sample host, built here; ARONIA_E2E_HOST_BINARY names a published one to run instead (scripts/e2e-aot.sh does).
HOST_COMMAND=(dotnet run --no-build --no-launch-profile --)
[[ -n "${ARONIA_E2E_HOST_BINARY:-}" ]] && HOST_COMMAND=("$ARONIA_E2E_HOST_BINARY")
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_NOLOGO=1

CMS_PID=""
OIDC_PID=""
LOGIN_PID=""
step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$@"; }

cleanup() {
  local status=$?
  set +e
  [[ -n "$CMS_PID" ]] && kill "$CMS_PID" 2>/dev/null && wait "$CMS_PID" 2>/dev/null
  [[ -n "$OIDC_PID" ]] && kill "$OIDC_PID" 2>/dev/null && wait "$OIDC_PID" 2>/dev/null
  [[ -n "$LOGIN_PID" ]] && kill "$LOGIN_PID" 2>/dev/null && wait "$LOGIN_PID" 2>/dev/null
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  [[ $status -ne 0 ]] && echo "Logs are in $WORK (cms.log, oidc.log)." >&2
  exit $status
}
trap cleanup EXIT INT TERM

rm -rf "$WORK"
mkdir -p "$WORK"
cd "$ROOT"

step "Postgres, the fake OIDC provider and the sample host"
"$CONTAINER_CLI" run -d --name "$CONTAINER" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_e2e -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
node scripts/mcp-claude.mjs oidc "$OIDC_PORT" >"$WORK/oidc.log" 2>&1 &
OIDC_PID=$!
if prebuilt; then
  require_built src/Aronia.Cli/bin/Debug/net10.0/aronia.dll
  [[ -n "${ARONIA_E2E_HOST_BINARY:-}" ]] || require_built samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll
else
  if [[ -z "${ARONIA_E2E_HOST_BINARY:-}" ]]; then
    build_retry "$ROOT" "$WORK/build.log" dotnet build samples/Example.Cms -nologo -v q -clp:ErrorsOnly \
      || { cat "$WORK/build.log" >&2; fail "the sample host didn't build"; }
  fi
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
fi
for _ in $(seq 1 60); do "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null 2>&1 && break; sleep 0.5; done
(
  cd samples/Example.Cms
  exec env ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="$CMS" \
    "ConnectionStrings__aronia=Host=127.0.0.1;Port=$PG_PORT;Database=aronia_e2e;Username=postgres;Password=postgres" \
    "Aronia__Authoring__DevelopmentToken=$DEV_TOKEN" \
    "Aronia__Identity__Oidc__Authority=$OIDC" Aronia__Identity__Oidc__ClientId=aronia-host Aronia__Identity__Oidc__RequireHttpsMetadata=false \
    "Aronia__Access__Grants__kari__User=kari@example.com" "Aronia__Access__Grants__kari__Roles__0=editor" "Blobs__Root=$WORK/blobs" \
    "${HOST_COMMAND[@]}"
) >"$WORK/cms.log" 2>&1 &
CMS_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$CMS_PID" 2>/dev/null || { tail -30 "$WORK/cms.log" >&2; fail "the host exited"; }; sleep 0.5; done
curl -fsS -o /dev/null "$CMS/health/ready" || fail "the host didn't become ready"
ok "the host is ready at $CMS, signing people in through $OIDC"

step "A published front page"
HOME_ID="$(curl -fsS -X POST "$CMS/api/authoring/v1/entries" -H "Authorization: Bearer $DEV_TOKEN" -H 'Content-Type: application/json' \
  --data '{"type":"landingPage","site":"main","fields":{"slug":"home","heading":"Welcome","body":{"$markdown":"The old text."}}}' | json '$.entry.id')"
curl -fsS -o /dev/null -X POST "$CMS/api/authoring/v1/entries/$HOME_ID/publish" -H "Authorization: Bearer $DEV_TOKEN" -H 'Content-Type: application/json' --data '{}'
ok "the front page $HOME_ID is published"

step "Claude signs in over OAuth and edits through the remote MCP server"
node scripts/mcp-claude.mjs claude "$CMS" "$OIDC" >"$WORK/claude.json" 2> >(sed 's/^/  claude: /' >&2)
CHANGESET="$(tail -1 "$WORK/claude.json" | json '$.changeset')"
PREVIEW="$(tail -1 "$WORK/claude.json" | json '$.previewToken')"
ok "$(tail -1 "$WORK/claude.json" | json '$.client') edited the front page into its changeset $CHANGESET"
[[ "$(tail -1 "$WORK/claude.json" | json '$.approvalUrl')" == "$CMS/admin/changesets/$CHANGESET" ]] || fail "request_review didn't return the approval page"
[[ "$(curl -fsS -H "Authorization: Bearer $DEV_TOKEN" "$CMS/api/authoring/v1/changesets/$CHANGESET" | json '$.state')" == "in_review" ]] || fail "the changeset isn't in review"
ok "Claude asked for a review and got the approval page $CMS/admin/changesets/$CHANGESET"
[[ "$(curl -fsS -H "Authorization: Bearer $PREVIEW" "$CMS/api/query/v1/sites/main/resolve?path=/" | json '$.entry.fields.heading')" == "Welcome from Claude" ]] \
  || fail "the preview link doesn't show Claude's draft"
[[ "$(curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/" | json '$.entry.fields.heading')" == "Welcome" ]] || fail "Claude's draft leaked into the published page"
ok "the preview token shows the draft; the published page is unchanged"

step "The user publishes the changeset"
USER_TOKEN="$(curl -fsS -X POST "$CMS/api/authoring/v1/auth/local" -H 'Content-Type: application/json' --data '{"client":"e2e-mcp"}' | json '$.secret')"
curl -fsS -o "$WORK/publish.json" -X POST "$CMS/api/authoring/v1/changesets/$CHANGESET/publish" -H "Authorization: Bearer $USER_TOKEN" -H 'Content-Type: application/json' --data '{}' \
  || { cat "$WORK/publish.json" >&2; fail "publishing the changeset failed"; }
[[ "$(json '$.changeset.state' <"$WORK/publish.json")" == "published" ]] || fail "the changeset isn't published"
curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/" >"$WORK/home.json"
[[ "$(json '$.entry.fields.heading' <"$WORK/home.json")" == "Welcome from Claude" ]] || fail "the Query API doesn't serve the published edit"
grep -q "drafted by an assistant" "$WORK/home.json" || fail "the Markdown edit isn't in the published body"
ok "the Query API serves Claude's edit, published by the user"

step "The CLI signs in through the browser"
aronia() { (cd "$WORK" && env ARONIA_CONFIG_DIR="$WORK/cli-config" ARONIA_AGENT="${AGENT:-0}" dotnet run --no-build --project "$ROOT/src/Aronia.Cli" -- "$@"); }
aronia login --env "$CMS" --browser --no-browser --timeout 60 --json >"$WORK/login.json" 2>"$WORK/login.err" &
LOGIN_PID=$!
AUTHORIZE=""
# Whole lines only (read fails on one without its line break): the CLI may be in the middle of writing the URL.
whole_lines() { local line; while IFS= read -r line; do printf '%s\n' "$line"; done <"$1"; }
for _ in $(seq 1 120); do AUTHORIZE="$(whole_lines "$WORK/login.err" | grep -o "$CMS/oauth/authorize?[^ ]*" | head -1 || true)"; [[ -n "$AUTHORIZE" ]] && break; sleep 0.5; done
[[ -n "$AUTHORIZE" ]] || { cat "$WORK/login.err" >&2; fail "aronia login printed no authorization URL"; }
[[ "$AUTHORIZE" == *"client_id=$(node -e 'console.log(encodeURIComponent(process.argv[1]))' "$CMS/oauth/clients/aronia-cli")"* && "$AUTHORIZE" == *"code_challenge_method=S256"* ]] \
  || fail "the authorization URL isn't the first-party CLI client's with PKCE: $AUTHORIZE"
node scripts/mcp-claude.mjs browser "$AUTHORIZE" 2> >(sed 's/^/  browser: /' >&2)
wait "$LOGIN_PID" || { cat "$WORK/login.err" "$WORK/login.json" >&2; fail "aronia login failed"; }
LOGIN_PID=""
[[ "$(json '$.data.method' <"$WORK/login.json")" == "browser" && "$(json '$.data.refreshable' <"$WORK/login.json")" == "true" ]] || fail "the login wasn't a refreshable browser sign-in"
aronia whoami --env "$CMS" --json >"$WORK/whoami.json" || { cat "$WORK/whoami.json" >&2; fail "aronia whoami failed after the browser sign-in"; }
[[ "$(json '[$.data.actor.id, $.data.actor.client, $.data.actor.agent].join(" ")' <"$WORK/whoami.json")" == "kari@example.com aronia-cli false" ]] \
  || fail "the CLI isn't signed in as the person: $(cat "$WORK/whoami.json")"
ok "aronia login signed in as kari@example.com through the browser"
AGENT=1 aronia whoami --env "$CMS" --json >"$WORK/agent.json" || { cat "$WORK/agent.json" >&2; fail "the agent's whoami failed"; }
[[ "$(json '[$.data.actor.client, $.data.actor.agent].join(" ")' <"$WORK/agent.json")" == "aronia-agent true" ]] || fail "an agent running the CLI isn't an agent: $(cat "$WORK/agent.json")"
ok "an agent running the CLI acts with the agent token minted from the sign-in"
aronia logout --env "$CMS" --json >"$WORK/logout.json" || fail "aronia logout failed"
[[ "$(json '$.data.removed.some(r => !r.agent && r.revoked)' <"$WORK/logout.json")" == "true" ]] || fail "logout didn't revoke the sign-in: $(cat "$WORK/logout.json")"
# On a development host the next command signs in by itself, as the local developer: never as the person who signed out.
aronia whoami --env "$CMS" --json >"$WORK/signed-out.json" || { cat "$WORK/signed-out.json" >&2; fail "whoami after logout didn't sign in as the local developer"; }
[[ "$(json '[$.data.actor.id, $.data.actor.client, $.data.actor.agent].join(" ")' <"$WORK/signed-out.json")" == "local-developer aronia-cli false" ]] \
  || fail "the CLI isn't the local developer after logout: $(cat "$WORK/signed-out.json")"
ok "aronia logout revoked the sign-in"

step "The CLI signs in with a code entered on another device"
aronia login --env "$CMS" --device --timeout 120 --json >"$WORK/device.json" 2>"$WORK/device.err" &
LOGIN_PID=$!
LINK=""
for _ in $(seq 1 120); do LINK="$(grep -o "$CMS/oauth/device?user_code=[A-Z-]*" "$WORK/device.err" | head -1 || true)"; [[ -n "$LINK" ]] && break; sleep 0.5; done
[[ -n "$LINK" ]] || { cat "$WORK/device.err" >&2; fail "aronia login --device printed no link"; }
node scripts/mcp-claude.mjs device "$LINK" 2> >(sed 's/^/  phone: /' >&2)
wait "$LOGIN_PID" || { cat "$WORK/device.err" "$WORK/device.json" >&2; fail "aronia login --device failed"; }
LOGIN_PID=""
[[ "$(json '$.data.method' <"$WORK/device.json")" == "device" ]] || fail "the login wasn't a device sign-in: $(cat "$WORK/device.json")"
aronia connections ls --env "$CMS" --json >"$WORK/connections.json" || { cat "$WORK/connections.json" >&2; fail "aronia connections ls failed"; }
[[ "$(json '$.data.items.filter(c => c.kind === "cli").length' <"$WORK/connections.json")" == "1" ]] || fail "the device sign-in isn't a CLI connection: $(cat "$WORK/connections.json")"
ok "aronia login --device signed in as kari@example.com; aronia connections lists the sign-in"
aronia logout --env "$CMS" --json >/dev/null || fail "aronia logout failed"

step "An MCP host without a metadata document registers itself and connects"
node scripts/mcp-claude.mjs register "$CMS" >"$WORK/register.json" 2> >(sed 's/^/  agent: /' >&2) || fail "the registered client couldn't connect"
[[ "$(tail -1 "$WORK/register.json" | json '$.clientId')" == dcr_* ]] || fail "no dynamically registered client id: $(cat "$WORK/register.json")"
ok "a dynamically registered client ($(tail -1 "$WORK/register.json" | json '$.clientId')) connected over MCP"

printf '\n\033[32mThe M7 E2E passed: Claude signed in as a user, edited into its per-client changeset, and the user published; the CLI signed in through the browser and with a device code; a self-registered MCP host connected.\033[0m\n'
if [[ "${ARONIA_E2E_MCP_KEEP:-}" == "1" ]]; then
  printf '\nStill running. Connect an MCP host to %s/mcp (it signs in as kari@example.com through the fake provider), e.g.\n' "$CMS"
  printf '  claude mcp add --transport http aronia %s/mcp\nCtrl+C stops everything.\n' "$CMS"
  wait "$CMS_PID"
fi
