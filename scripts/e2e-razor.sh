#!/usr/bin/env bash
# The proof of the Razor front end (M19-B, docs/spec/07-frontend.md#the-razor-front-end-m19): the sample site rendered twice
# over the same host and content, by samples/Example.Razor (the CMS and the site in one process, no Node) and by samples/web
# (TanStack Start), and the admin's preview pane on the Razor one. scripts/razor-e2e.mjs has the checks.
#
#   1. Postgres 18 in a uniquely named container, samples/Example.Razor published (Release) and started in Development on
#      http://localhost, the sample's seed (aronia seed), and the built TanStack front end reading from the same host.
#   2. compare: every page of the sitemap, in both locales, and the edges (a page hidden from search engines, 404s, redirects of
#      a page and of a section, odd spellings): status, Location, Cache-Control, cache tags, title, description, robots,
#      canonical, hreflang, structured data, the text, headings, landmarks, links and images say the same; every image
#      candidate answers. The differences that are meant are named in the script. Then the same for the sample's second
#      site, the help centre (docs, on http://docs.localhost), whose pages both front ends pick by the request's host name.
#   2b. docs: the help centre's draft previewed with a token of its site, at the preview address the host builds for it
#      and through the TanStack site's preview route; a main-site token doesn't show it.
#   3. look: pages on a desktop and a phone, light and dark: axe (serious and critical), no errors, no CSP violations, no
#      sideways scroll, and pictures of both sites. Then the TanStack site's pages and its preview under the policy it sends in
#      production (scripts/site-browser.mjs): nothing blocked, nothing unknown let in, framed by the CMS's origin and no other.
#   4. preview: the admin frames the page; typing shows there and the host renders the draft; a click opens the field, also of a
#      component in a list and inside rich text, and a shared component's in its own entry; editing in place; publishing from the editor changes the live page; a preview
#      link's badge, and Exit. Once with the admin on the site's origin, once on another (http://localhost and http://127.0.0.1).
#   5. site-only: a second host over the same database that serves the site alone (Aronia:Roles=site) on an origin of its own,
#      as a database user that may only read, beside the host with the CMS: the same pages, images from
#      /__aronia, nothing of the CMS's, the preview pane of the CMS's admin on it, forms sent through the CMS's own submit
#      endpoint while it runs and asked to try again while it is stopped, and what is published shows there. A page at /admin
#      is refused while the site and the CMS share a host name and allowed on the site's own.
#   5b. forms: the contact form on the cached page, with and without JavaScript, an error, a keyboard-only pass and preview.
#   6. The site in Production, its pages and its preview under its policy as in 3, then without its database (the site's own error page, 503) and with it again.
#
# Needs: podman (or docker), dotnet, node, npm, pnpm, curl. Ports: ARONIA_E2E_RAZOR_PG_PORT, ARONIA_E2E_RAZOR_PORT (the host and
# its site), ARONIA_E2E_RAZOR_SITE_PORT (the site-only host) and ARONIA_E2E_RAZOR_WEB_PORT (TanStack Start); ARONIA_E2E_RAZOR_CONTAINER names the container, and
# ARONIA_E2E_RAZOR_PLAYWRIGHT the folder playwright-core and headless Chromium are installed into once (default
# ${XDG_CACHE_HOME:-~/.cache}/aronia/playwright, shared with scripts/e2e-admin.sh). ARONIA_E2E_RAZOR_ONLY=compare (or docs, look,
# forms, preview, siteonly, production) runs one part while iterating. ARONIA_E2E_STORAGE=sqlite runs the host on a SQLite file in
# artifacts/e2e-razor/db instead of Postgres, without a container; 5 is then that a site-only host and a second process are refused, and
# 6 leaves out the missing database. Everything it starts is stopped and removed on exit (by PID, and the
# container by its name); it changes no tracked file. Logs and pictures are in artifacts/e2e-razor.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
PG_PORT="${ARONIA_E2E_RAZOR_PG_PORT:-55447}"
PORT="${ARONIA_E2E_RAZOR_PORT:-5197}"
WEB_PORT="${ARONIA_E2E_RAZOR_WEB_PORT:-3197}"
SITE_PORT="${ARONIA_E2E_RAZOR_SITE_PORT:-5198}"
CONTAINER="${ARONIA_E2E_RAZOR_CONTAINER:-aronia-e2e-razor-pg-$$}"
PLAYWRIGHT="${ARONIA_E2E_RAZOR_PLAYWRIGHT:-${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright}"
PLAYWRIGHT_VERSION="1.65.0"
WORK="$ROOT/artifacts/e2e-razor"
SITE="http://localhost:$PORT"
# The second site (the help centre): *.localhost is the loopback, so the same host answers it by its host name.
DOCS="http://docs.localhost:$PORT"
OTHER="http://127.0.0.1:$PORT"
ALONE="http://127.0.0.1:$SITE_PORT"
WEB="http://127.0.0.1:$WEB_PORT"
STORAGE="${ARONIA_E2E_STORAGE:-postgres}"
CONTAINER_CLI="$(command -v podman || command -v docker || true)"
CONNECTION="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia_e2e"
[[ "$STORAGE" == sqlite ]] && CONNECTION="Data Source=$WORK/db/aronia.db"
DEV_TOKEN="aru_dev_local_example_token"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_NOLOGO=1

HOST_PID=""
ALONE_PID=""
WEB_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
runs() { [[ -z "${ARONIA_E2E_RAZOR_ONLY:-}" || "$ARONIA_E2E_RAZOR_ONLY" == "$1" ]]; }

stop_host() {
  [[ -n "$HOST_PID" ]] && kill "$HOST_PID" 2>/dev/null && wait "$HOST_PID" 2>/dev/null
  HOST_PID=""
  return 0
}

stop_alone() {
  [[ -n "$ALONE_PID" ]] && kill "$ALONE_PID" 2>/dev/null && wait "$ALONE_PID" 2>/dev/null
  ALONE_PID=""
  return 0
}

cleanup() {
  local status=$?
  set +e
  stop_alone
  [[ -n "$WEB_PID" ]] && kill "$WEB_PID" 2>/dev/null && wait "$WEB_PID" 2>/dev/null
  stop_host
  [[ "$STORAGE" == sqlite ]] || "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  [[ $status -ne 0 ]] && echo "Logs and pictures are in $WORK (host-*.log, web.log, shots/)." >&2
  exit $status
}
for port in "$PG_PORT" "$PORT" "$SITE_PORT" "$WEB_PORT"; do
  if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then fail "port $port is in use (see ARONIA_E2E_RAZOR_*PORT)"; fi
done
trap cleanup EXIT INT TERM
rm -rf "$WORK"
mkdir -p "$WORK"
cd "$ROOT"

database_ready() {
  for _ in $(seq 1 60); do
    "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d aronia_e2e >/dev/null 2>&1 && return
    sleep 0.5
  done
  fail "Postgres didn't start"
}

# Starts the published host: a name for its log, its environment, and more variables.
start_host() {
  local log="$WORK/host-$1.log" environment="$2"
  shift 2
  stop_host
  local -a token=()
  [[ "$environment" == Development ]] && token=("Aronia__Authoring__DevelopmentToken=$DEV_TOKEN")
  (
    cd "$WORK/site"
    exec env "ASPNETCORE_ENVIRONMENT=$environment" "ASPNETCORE_URLS=$SITE" \
      "ConnectionStrings__aronia=$CONNECTION" \
      "${token[@]}" \
      "Blobs__Root=$WORK/blobs" "Aronia__Media__StagingDirectory=$WORK/staging" \
      "Aronia__Sites__main__Origin=$SITE" Aronia__Sites__main__Indexable=true \
      "Aronia__Sites__docs__Origin=$DOCS" Aronia__Sites__docs__Indexable=true Aronia__PageCache__Megabytes=8 "$@" dotnet Example.Razor.dll
  ) >"$log" 2>&1 &
  HOST_PID=$!
  for _ in $(seq 1 120); do
    curl -fsS -o /dev/null "$SITE/health/ready" 2>/dev/null && return
    kill -0 "$HOST_PID" 2>/dev/null || { tail -30 "$log" >&2; fail "the host exited"; }
    sleep 0.5
  done
  fail "the host didn't become ready"
}

# Starts the site-only host over the same database and files: the same app, which sends what it counts to the CMS with TOKEN.
start_alone() {
  # Its database user may only read, as docs/spec/02-architecture.md makes it.
  "$CONTAINER_CLI" exec -i "$CONTAINER" psql -q -v ON_ERROR_STOP=1 -U postgres -d aronia_e2e >"$WORK/site-user.log" 2>&1 <<'SQL' || { cat "$WORK/site-user.log" >&2; fail "making the site-only host's database user failed"; }
DO $$ BEGIN IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'aronia_site') THEN CREATE ROLE aronia_site LOGIN PASSWORD 'reads'; END IF; END $$;
GRANT USAGE ON SCHEMA aronia TO aronia_site;
GRANT SELECT ON ALL TABLES IN SCHEMA aronia TO aronia_site;
ALTER DEFAULT PRIVILEGES IN SCHEMA aronia GRANT SELECT ON TABLES TO aronia_site;
SQL
  stop_alone
  (
    cd "$WORK/site"
    exec env ASPNETCORE_ENVIRONMENT=Development "ASPNETCORE_URLS=$ALONE" Aronia__Roles=site \
      "ConnectionStrings__aronia=Host=127.0.0.1;Port=$PG_PORT;Username=aronia_site;Password=reads;Database=aronia_e2e" \
      "Blobs__Root=$WORK/blobs" "Aronia__Sites__main__Origin=$ALONE" "Aronia__Admin__Origin=$SITE" \
      Aronia__Sites__main__Indexable=true Aronia__PageCache__Megabytes=8 Aronia__Statistics__Enabled=true "Aronia__Statistics__Forward__Url=$SITE" "Aronia__Statistics__Forward__Token=$1" \
      "Aronia__Forms__Forward__Url=$SITE" "Aronia__Forms__Forward__Token=$1" \
      dotnet Example.Razor.dll
  ) >"$WORK/host-site-only.log" 2>&1 &
  ALONE_PID=$!
  for _ in $(seq 1 120); do
    curl -fsS -o /dev/null "$ALONE/__aronia/health/ready" 2>/dev/null && return
    kill -0 "$ALONE_PID" 2>/dev/null || { tail -30 "$WORK/host-site-only.log" >&2; fail "the site-only host exited"; }
    sleep 0.5
  done
  fail "the site-only host didn't become ready"
}

# Runs one flow of the checks against the site.
check() { E2E_PLAYWRIGHT="$PLAYWRIGHT" E2E_SITE="${E2E_SITE:-$SITE}" E2E_ADMIN="$SITE" E2E_WEB="$WEB" E2E_DOCS="$DOCS" E2E_SHOTS="$WORK/shots" node scripts/razor-e2e.mjs "$1" || fail "$1"; }

step "Publishing the Razor site"
publish_args razor
build_retry "$ROOT" "$WORK/build.log" dotnet publish samples/Example.Razor -c Release -o "$WORK/site" "${PUBLISH_ARGS[@]}" -m:2 -v q -clp:ErrorsOnly \
  || { cat "$WORK/build.log" >&2; fail "the Razor site didn't build"; }
if prebuilt; then
  require_built src/Aronia.Cli/bin/Debug/net10.0/aronia.dll samples/web/dist/server/server.js
else
  step "Building the CLI and the TanStack site"
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -m:2 -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
  pnpm install --frozen-lockfile --silent
  pnpm --filter "./packages/*" build >"$WORK/web-build.log" 2>&1 || { cat "$WORK/web-build.log" >&2; fail "the npm packages didn't build"; }
  pnpm --filter example-web build >>"$WORK/web-build.log" 2>&1 || { cat "$WORK/web-build.log" >&2; fail "the TanStack site didn't build"; }
fi
ok "built"

step "Playwright and headless Chromium ($PLAYWRIGHT)"
e2e_playwright "$PLAYWRIGHT" "$PLAYWRIGHT_VERSION" >"$WORK/playwright-install.log" 2>&1 || { cat "$WORK/playwright-install.log" >&2; fail "installing playwright-core and headless Chromium failed"; }
export PLAYWRIGHT_BROWSERS_PATH="$PLAYWRIGHT/browsers"
ok "playwright-core $PLAYWRIGHT_VERSION with headless Chromium"

step "The database ($STORAGE), the Razor site with its admin, the seed, the TanStack site"
[[ "$STORAGE" == sqlite ]] || "$CONTAINER_CLI" run -d --name "$CONTAINER" --memory "${ARONIA_E2E_RAZOR_PG_MEMORY:-2g}" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_e2e -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
[[ "$STORAGE" == sqlite ]] || database_ready
start_host same-origin Development
aronia() { (cd "$ROOT/samples" && ARONIA_CONFIG_DIR="$WORK/aronia-config" ARONIA_AGENT=0 dotnet run --no-build --project ../src/Aronia.Cli -- "$@"); }
aronia login --env "$SITE" --json >"$WORK/login.json" || { cat "$WORK/login.json" >&2; fail "aronia login failed"; }
aronia seed --env "$SITE" --json >"$WORK/seed.json" || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }
(
  cd samples/web
  NODE_ENV=production ARONIA_URL="$SITE" exec node node_modules/srvx/bin/srvx.mjs serve --prod --entry ./dist/server/server.js \
    --static ../client --port "$WEB_PORT" --host 127.0.0.1
) >"$WORK/web.log" 2>&1 &
WEB_PID=$!
for _ in $(seq 1 120); do curl -fsS -o /dev/null "$WEB/" 2>/dev/null && break; kill -0 "$WEB_PID" 2>/dev/null || fail "the TanStack site exited"; sleep 0.5; done
curl -fsS -o /dev/null "$WEB/" || fail "the TanStack site didn't start"
ok "the Razor site at $SITE with its admin, the TanStack site at $WEB"

if runs compare; then
  step "The two sites say the same"
  check compare
fi

if runs docs; then
  step "The help centre in preview, with a token of its site"
  check docs
fi

if runs look; then
  step "The pages in a browser"
  check look
  check policy
fi

if runs forms; then
  step "Forms on the Razor site"
  check forms
fi

if runs preview; then
  step "The preview pane, the admin on the site's own origin"
  check preview
  step "The preview pane, the admin on another origin"
  start_host cross-origin Development "Aronia__Sites__main__Origin=$OTHER" "Aronia__Admin__Origin=$SITE"
  E2E_SITE="$OTHER" check preview
fi

if runs siteonly; then
  step "An address of the CMS, on a shared host name"
  start_host shared Development
  check refused
fi

if runs siteonly && [[ "$STORAGE" == sqlite ]]; then
  step "A second process on the file, and a site-only host, are refused"
  # refused WHY LOG VARIABLES…: the published host with these doesn't start, and says why.
  refused() {
    local why="$1" log="$WORK/$2"; shift 2
    # It ends with an unhandled exception: no core file, and not the shell's word for it.
    if { (ulimit -c 0; cd "$WORK/site" && env ASPNETCORE_ENVIRONMENT=Development "ASPNETCORE_URLS=$ALONE" "ConnectionStrings__aronia=$CONNECTION" "Blobs__Root=$WORK/blobs" "$@" timeout 60 dotnet Example.Razor.dll >"$log" 2>&1); } 2>/dev/null; then fail "a second host started ($why)"; fi
    grep -qF "$why" "$log" || { tail -20 "$log" >&2; fail "the second host doesn't say: $why"; }
    ok "refused: $why"
  }
  refused "SQLite storage is for one process" refused-site-only.log Aronia__Roles=site
  refused "another process has the database" refused-second.log Aronia__Storage__Sqlite__LockTimeout=00:00:01
  curl -fsS -o /dev/null "$SITE/about" || fail "the first host doesn't serve after a second one was refused"
fi

if runs siteonly && [[ "$STORAGE" != sqlite ]]; then
  step "The site in a host of its own, beside the one with the CMS"
  start_host with-cms Development "Aronia__Sites__main__Origin=$ALONE" "Aronia__Admin__Origin=$SITE" \
    Aronia__Statistics__Enabled=true Aronia__Statistics__FlushInterval=00:00:01
  aronia op tokens.create name="Website site-only" kind=service 'scopes=["statistics:collect","forms:submit"]' 'roles=["viewer"]' --env "$SITE" --json >"$WORK/stats-token.json" || { cat "$WORK/stats-token.json" >&2; fail "making the site-only token failed"; }
  start_alone "$(node -p 'JSON.parse(require("fs").readFileSync(process.argv[1], "utf8")).data.secret' "$WORK/stats-token.json")"
  E2E_SITE="$ALONE" check siteonly
  E2E_SITE="$ALONE" E2E_LABEL=site-only check forms
  E2E_SITE="$ALONE" E2E_LABEL=site-only check preview
  step "Forms on the site-only host with the CMS stopped"
  stop_host
  E2E_SITE="$ALONE" E2E_LABEL=site-only check forms-down
  stop_alone
fi

if runs production; then
  step "The site in Production, and without its database"
  # Nothing the local developer made works there, so the draft in the pane is a user's.
  stop_host
  GRANT=(Aronia__Access__Grants__kari__User=kari@example.com Aronia__Access__Grants__kari__Roles__0=admin)
  USER_TOKEN="$( (cd "$WORK/site" && env ASPNETCORE_ENVIRONMENT=Production "ConnectionStrings__aronia=$CONNECTION" "Blobs__Root=$WORK/blobs" "Aronia__Identity__Issuer=$SITE" "Aronia__Sites__main__Origin=$SITE" "${GRANT[@]}" \
    timeout 60 dotnet Example.Razor.dll bootstrap-token kari@example.com "The end-to-end test" admin content:read content:write) 2>"$WORK/bootstrap.log" | tail -1)"
  [[ "$USER_TOKEN" == aru_* ]] || { cat "$WORK/bootstrap.log" >&2; fail "bootstrap-token didn't print a token"; }
  # Without the page cache, which would still answer with a kept page when the database is gone.
  start_host production Production "Aronia__Identity__Issuer=$SITE" Aronia__PageCache__Megabytes=0 "${GRANT[@]}"
  E2E_TOKEN="$USER_TOKEN" check production
fi

if runs production && [[ "$STORAGE" != sqlite ]]; then
  "$CONTAINER_CLI" stop -t 5 "$CONTAINER" >/dev/null
  check down
  "$CONTAINER_CLI" start "$CONTAINER" >/dev/null
  database_ready
  for _ in $(seq 1 40); do [[ "$(curl -s -o /dev/null -w '%{http_code}' "$SITE/about")" == "200" ]] && break; sleep 0.5; done
  [[ "$(curl -s -o /dev/null -w '%{http_code}' "$SITE/about")" == "200" ]] || fail "the site didn't come back with its database"
  ok "with its database back, the site is too"
fi

step "The Razor front end end to end on $STORAGE: passed"
