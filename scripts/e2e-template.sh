#!/usr/bin/env bash
# The M6 proof (docs/spec/12-roadmap.md): `dotnet new aronia && aspire run` gives a working, previewable site that
# revalidates on publish.
#
#   1. Pack every Aronia NuGet package (one shared version) into a local feed, and the npm packages as tarballs
#      (scripts/e2e-pack.sh).
#   2. Install Aronia.Templates from the feed (into a private template hive) and run
#      `dotnet new aronia -n Example --frontend tanstack --skill`; point the project at the feed and the tarballs
#      (a nuget.config and npm overrides written here, never part of the template).
#   3. Restore the local tool (aronia), build with zero warnings and a current manifest, check codegen, run the
#      project's integration tests.
#   4. Start the AppHost (what `aspire run` starts; Podman as the container runtime): Postgres with a persistent
#      volume, the host, the seed, codegen --watch and the front end. Wait for health and the seeded page.
#   5. Preview: draft a change in a changeset, make a preview link, enter preview through the front end's handshake
#      route (HttpOnly cookie), see the draft (with editable attributes) only in preview, the bridge's event stream,
#      and exit.
#   6. Revalidation: the dev server keeps no page cache (a changed template shows on the next request); publish the
#      change, the front end serves it, and the signed revalidate webhook was delivered.
#   7. aronia dev: the same loop without Aspire.
#   8. The Astro starter (`--frontend astro`, M10-C1): built and type-checked (astro check, astro build), then run
#      under aronia dev: the seeded page through the catch-all page, preview (the handshake, the HttpOnly cookie, the
#      draft with editable attributes, the bridge's stream, exit), no page cache under the dev server, and a publish seen
#      on the next request; beside it the built server (node dist/server/entry.mjs, production) with a revalidate
#      webhook of its own: its page cache serves the page until the publish's signed webhook purges it, and an alias named by the Host header redirects to the origin; then under its own AppHost (M10-C2): the seeded page through AddJavaScriptApp.
#   9. The Razor starter (`--frontend razor`, M19-C) with a dotted name, without Node on the PATH: built with zero
#      warnings (and ARN0034, from the packed analyzer, when a content type loses its template), tested, then under
#      aronia dev: the seeded page, a 404, preview (the handshake, the cookie, the draft, exit) and a publish seen on
#      the next request; its `dotnet publish` output in Production over the same database; then under its own AppHost.
#  10. The blog starter (`--starter blog`) with each front end, Razor, TanStack Start and Astro: built with zero warnings and a
#      current manifest, types and skill, tested, then under aronia dev with the same checks for all three: the seeded front page with
#      its photos and numbered pages, a post with its box, a category, a tag, search, the feed, the 404 page and preview, with no error in
#      the log. The built TanStack Start and Astro servers then run in production: a cached category that publishing a post purges, a
#      feed no forged host gets into, and a 404 page from a CMS with nothing published.
#  11. In 5 and 8 to 10, every front end in headless Chromium (scripts/site-browser.mjs): its pages, a missing one and the preview framed
#      from the CMS's origin, under aronia dev (with hot reload) and built for production, where the policy is strict: anything the
#      Content-Security-Policy blocks fails, a script nobody allowed must be blocked, and no other origin may frame the preview. A built
#      JavaScript front end doesn't start without ARONIA_URL.
#  12. Tear everything down: the AppHost (which stops its containers and processes), the data volume, user secrets.
#
# Parts. ARONIA_E2E_TPL_ONLY runs one part of this (PARTS below): tanstack (2 to 7, with the dotted name and the skills),
# astro (8), razor (9), blog-razor, blog-tanstack, blog-astro or blog-none (10), package (11, a packed content package's
# labels in a running model), and blog all four of those. Parts run at the
# same time as each other and as e2e-efcore.sh: each has its own work folder (artifacts/e2e-template-parts/<part>), ports,
# volumes, containers and NuGet package folder. Without it everything runs, one pass after the other, in
# artifacts/e2e-template. ARONIA_E2E_PACKED=<folder> takes the packages scripts/e2e-pack.sh made there (from the same
# commit and tree) instead of packing; ARONIA_E2E_PREBUILT=1 says dotnet build, pnpm install and pnpm build are done, and
# then nothing is written into the tree's bin/, obj/ and dist/.
#
# Needs: podman (or docker), dotnet, node, npm, pnpm, curl, flock. The ports the template uses (5180, 5181, 15180, 19180,
# 20180), the production servers' (5182, and 5183 for a stand-in CMS) and aronia dev's Postgres servers' (25432 to 25435, the dashboard's port
# and 10252 to 10255: below 32768, where Linux takes the ports of outgoing connections from) must be free; ARONIA_E2E_TPL_{CMS,WEB,DASHBOARD,ASTRO}_PORT move them, and
# ARONIA_E2E_TPL_{VOLUME,ASTRO_VOLUME,RAZOR_VOLUME,DEV_CONTAINER,ASTRO_CONTAINER,RAZOR_CONTAINER,BLOG_CONTAINER} name its volumes and containers. A part's
# default ports are its own (from 6180 and 15180, a block of 10 each; on SQLite 100 higher). One run of a part at a time
# runs on a machine, a single part on SQLite beside the one on Postgres (it waits for another on a flock in ARONIA_E2E_TPL_LOCK_DIR, default
# ${XDG_RUNTIME_DIR:-${TMPDIR:-/tmp}}/aronia-e2e-template).
# ARONIA_E2E_SKIP_TESTS=1 skips the project's
# tests. ARONIA_E2E_TPL_PLAYWRIGHT is the folder playwright-core and headless Chromium are installed into once (default
# ${XDG_CACHE_HOME:-~/.cache}/aronia/playwright, shared with the other scripts). ARONIA_E2E_STORAGE=sqlite makes the projects with `--storage sqlite` and lets nothing start a container (podman and
# docker on the PATH are stand-ins that refuse). ARONIA_E2E_UPDATE=1 writes the starters' skills, and the blog's manifest, back into the template when they changed. ARONIA_E2E_ASPIRE names
# an Aspire CLI (`dotnet tool install Aspire.Cli --tool-path …`): the AppHost then starts with `aspire run --detach` and
# stops with `aspire stop`; without it, the built AppHost runs directly (what `aspire run` and `dotnet run` start).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
STORAGE="${ARONIA_E2E_STORAGE:-postgres}"
ONLY="${ARONIA_E2E_TPL_ONLY:-}"
# The parts, in the order a whole run does them: the part's name, its block of ports, and the passes it runs.
PARTS=(
  "tanstack      0 pass_tanstack"
  "astro         1 pass_astro"
  "razor         2 pass_razor"
  "blog-razor    3 pass_blog:razor"
  "blog-tanstack 4 pass_blog:tanstack"
  "blog-astro    5 pass_blog:astro"
  "blog-none     6 pass_blog:none"
  "package       7 pass_package"
)
SELECTED=() SELECTED_PARTS=() BLOCK=8
for row in "${PARTS[@]}"; do
  read -r part block pass <<<"$row"
  if [[ -z "$ONLY" || "$ONLY" == "$part" || ( "$ONLY" == blog && "$part" == blog-* ) ]]; then SELECTED+=("$pass"); SELECTED_PARTS+=("$part"); fi
  if [[ "$ONLY" == "$part" ]]; then BLOCK="$block"; fi
done
[[ ${#SELECTED[@]} -gt 0 ]] || { echo "ARONIA_E2E_TPL_ONLY is '$ONLY': blog or one of $(for row in "${PARTS[@]}"; do read -r part _ <<<"$row"; printf '%s ' "$part"; done)" >&2; exit 2; }
# uses PATTERN: whether a pass this run selected matches it.
uses() { local pass; for pass in "${SELECTED[@]}"; do [[ "$pass" == $1 ]] && return 0; done; return 1; }
# One run of a part at a time over the whole machine: two worktrees' runs of the same part share its
# containers, volumes and ports. A background holder keeps the lock descriptors until this script exits,
# so the script closes them before starting any child, and no child (an Aspire helper, say) can keep the
# lock after the run ends or is killed. The lock file stays (removing it could let a waiter and a new run
# hold different files). The holder ignores the signals that stop a run, because a stopped gate signals the whole
# process group, and the lock has to last until this script has cleaned up. A single part on SQLite has its own ports
# and folder and no containers, so it has its own lock: the gate runs the razor part on both databases at once. A whole
# run has the same ports and folder on both.
LOCK_DIR="${ARONIA_E2E_TPL_LOCK_DIR:-${XDG_RUNTIME_DIR:-${TMPDIR:-/tmp}}/aronia-e2e-template}"
mkdir -p "$LOCK_DIR"
LOCK_FDS=()
for part in "${SELECTED_PARTS[@]}"; do
  if [[ -n "$ONLY" && "$STORAGE" == sqlite ]]; then part+="-sqlite"; fi
  exec {lock_fd}>"$LOCK_DIR/$part.lock"
  if ! flock -n "$lock_fd"; then
    echo "Waiting for another run of the $part part..."
    flock "$lock_fd"
  fi
  LOCK_FDS+=("$lock_fd")
done
(trap '' HUP INT TERM; exec tail -f --pid=$$ /dev/null) </dev/null >/dev/null 2>&1 &
for lock_fd in "${LOCK_FDS[@]}"; do
  eval "exec $lock_fd>&-"
done
unset lock_fd
if [[ -z "$ONLY" ]]; then
  WORK="$ROOT/artifacts/e2e-template" PORT_BASE=5180 DASHBOARD_BASE=15180
else
  WORK="$ROOT/artifacts/e2e-template-parts/$ONLY" PORT_BASE=$((6180 + 10 * BLOCK)) DASHBOARD_BASE=$((15180 + 10 * BLOCK))
  if [[ "$STORAGE" == sqlite ]]; then WORK="$WORK-sqlite" PORT_BASE=$((PORT_BASE + 100)) DASHBOARD_BASE=$((DASHBOARD_BASE + 100)); fi
fi
# The blog's project folder names aronia dev's container, so a blog part of its own has its own folder.
BLOG_DIR="Acme.Blog"
[[ "$ONLY" != blog-* ]] || BLOG_DIR="Acme.Blog-${ONLY#blog-}"
blog_container="aronia-dev-${BLOG_DIR,,}"
blog_container="${blog_container//./-}"
PLAYWRIGHT="${ARONIA_E2E_TPL_PLAYWRIGHT:-${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright}"
PLAYWRIGHT_VERSION="1.65.0"
CMS_PORT="${ARONIA_E2E_TPL_CMS_PORT:-$PORT_BASE}"
WEB_PORT="${ARONIA_E2E_TPL_WEB_PORT:-$((PORT_BASE + 1))}"
ASTRO_PROD_PORT="${ARONIA_E2E_TPL_ASTRO_PORT:-$((PORT_BASE + 2))}"
DASHBOARD_PORT="${ARONIA_E2E_TPL_DASHBOARD_PORT:-$DASHBOARD_BASE}"
CMS="http://localhost:$CMS_PORT"
WEB="http://localhost:$WEB_PORT"
PROJECT="$WORK/Example"
SECRETS_ID="aronia-e2e-$$-$(date +%s)"
VOLUME="${ARONIA_E2E_TPL_VOLUME:-example-apphost-cms-pgdata}"
no_containers() { [[ "$1" == rm || "${2:-}" == rm ]]; }
if [[ "$STORAGE" == sqlite ]]; then CONTAINER_CLI=no_containers; else CONTAINER_CLI="$(command -v podman || command -v docker)"; fi
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export NUGET_PACKAGES="$WORK/nuget-packages" ARONIA_CONFIG_DIR="$WORK/aronia-config" ARONIA_DEV_LOCK_DIR="$WORK/aronia-dev-locks" ARONIA_AGENT=0
[[ "$CONTAINER_CLI" == *podman ]] && export ASPIRE_CONTAINER_RUNTIME=podman

APPHOST_PID=""
ASPIRE="${ARONIA_E2E_ASPIRE:-}"
DEV_PID=""
DEV_CONTAINER="${ARONIA_E2E_TPL_DEV_CONTAINER:-aronia-dev-example}"
ASTRO_CONTAINER="${ARONIA_E2E_TPL_ASTRO_CONTAINER:-aronia-dev-astrosite}"
RAZOR_CONTAINER="${ARONIA_E2E_TPL_RAZOR_CONTAINER:-aronia-dev-acme-web}"
BLOG_CONTAINER="${ARONIA_E2E_TPL_BLOG_CONTAINER:-$blog_container}" # without a blog part of its own, one front end after the other
VOLUME_MADE=0 ASTRO_VOLUME_MADE=0 RAZOR_VOLUME_MADE=0
DEV_CONTAINER_MADE=0 ASTRO_CONTAINER_MADE=0 RAZOR_CONTAINER_MADE=0 BLOG_CONTAINER_MADE=0
APPHOST_STARTED=0 APPHOST_VOLUME=""
PUBLISHED_PID=""
ASTRO_PROD_PID=""
PACKED="${ARONIA_E2E_PACKED:-}"
[[ -z "$PACKED" ]] || PACKED="$(realpath -m "$PACKED")"
[[ "$PACKED/" != "$WORK/"* ]] || { echo "ARONIA_E2E_PACKED is inside $WORK, which this run empties." >&2; exit 2; }
STANDARD_SKILLS_CHECKED=""
BLOG_SKILLS_CHECKED=""
export ASTRO_TELEMETRY_DISABLED=1
STARTER_PAGES='{"/":"Welcome","/about":"About","/no-such-page":"Page not found"}'

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
# curl ...: every request has a time limit, so a server that keeps its port but never answers fails instead of waiting.
curl() {
  local arg has_limit=0
  for arg in "$@"; do
    if [[ "$arg" == --max-time || "$arg" == --max-time=* ]]; then has_limit=1; fi
  done
  if [[ $has_limit == 1 ]]; then
    command curl "$@"
  else
    command curl --max-time "${ARONIA_E2E_TPL_CURL_MAX_TIME:-30}" "$@"
  fi
}
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$@"; }
expect_contains() {
  grep -qF -- "$2" "$1" || { echo "--- $1:" >&2; head -c 3000 "$1" >&2; echo >&2; fail "$3: expected to find $2"; }
  ok "$3"
}
aronia() { (cd "$PROJECT" && dotnet aronia "$@"); }
# build_in DIR LOG ARGS…: dotnet build through the shared retry helper (only an Internal CLR error is tried again).
build_in() {
  local dir="$1" log="$2"; shift 2
  build_retry "$dir" "$log" dotnet build "$@"
}

# read_stream URL TOKEN FILE: the preview's event stream into FILE, until its first event (three seconds at most).
read_stream() {
  command curl -sS -N --max-time 3 -H "Cookie: aronia_preview=$2" "$1" >"$3" 2>/dev/null &
  local pid=$!
  while kill -0 "$pid" 2>/dev/null && ! grep -q "event: ready" "$3" 2>/dev/null; do sleep 0.1; done
  kill "$pid" 2>/dev/null || true
  wait "$pid" 2>/dev/null || true
}
# in_browser JSON: what the site answers in headless Chromium (scripts/site-browser.mjs has the options).
in_browser() { PLAYWRIGHT_BROWSERS_PATH="$PLAYWRIGHT/browsers" node "$ROOT/scripts/site-browser.mjs" "$PLAYWRIGHT" "$1" || fail "a site's pages in a browser"; }
# listens PORT: whether anything has the port on this machine, by either address (Astro's dev server may have only the IPv6 one).
listens() { (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null || (exec 3<>"/dev/tcp/::1/$1") 2>/dev/null; }
# stop_pid NAME PID: stops a server this run started; one that ignores SIGTERM is killed, then failure names it.
stop_pid() {
  local name="$1" pid="$2"
  if [[ -z "$pid" ]]; then return 0; fi
  kill -TERM "$pid" 2>/dev/null || true
  for _ in $(seq 1 300); do kill -0 "$pid" 2>/dev/null || break; sleep 0.2; done
  if kill -0 "$pid" 2>/dev/null; then
    kill -KILL "$pid" 2>/dev/null || true
    for _ in $(seq 1 10); do kill -0 "$pid" 2>/dev/null || break; sleep 0.5; done
    wait "$pid" 2>/dev/null || true
    fail "$name didn't stop (pid $pid)"
  fi
  wait "$pid" 2>/dev/null || true
  return 0
}
# free_after NAME PORT…: the server that just stopped left its ports free again (Vite can trail its AppHost by a moment).
free_after() {
  local name="$1" port freed
  shift
  for port in "$@"; do
    freed=0
    for _ in $(seq 1 60); do
      if ! listens "$port"; then freed=1; break; fi
      sleep 0.5
    done
    [[ $freed == 1 ]] || fail "$name still listens on port $port after it stopped"
  done
  return 0
}
# sqlite_closed DIR: waits until no process has the host's SQLite file open (DIR is the host's project). A host that stops frees
# its port before it writes the last of its database, and a reset's confirm token is for the file as the dry run saw it.
sqlite_closed() {
  [[ "$STORAGE" == sqlite ]] || return 0
  for _ in $(seq 1 300); do
    [[ -n "$(find /proc/[0-9]*/fd -lname "$1/data/aronia.db*" -print -quit 2>/dev/null)" ]] || return 0
    sleep 0.2
  done
  fail "a process still has $1/data/aronia.db open"
}
# refuses_without_url NAME DIR COMMAND…: a built front end ends at once, and says which variable it misses.
refuses_without_url() {
  local name="$1" dir="$2" status=0; shift 2
  (cd "$dir" && env -u ARONIA_URL NODE_ENV=production HOST=localhost PORT="$ASTRO_PROD_PORT" timeout 30 "$@") >"$WORK/without-url.log" 2>&1 || status=$?
  [[ "$status" != 0 && "$status" != 124 ]] || { cat "$WORK/without-url.log" >&2; fail "$name starts without ARONIA_URL ($status)"; }
  expect_contains "$WORK/without-url.log" "ARONIA_URL isn't set" "$name doesn't start without ARONIA_URL, and says so"
}
TANSTACK_SERVER=(node ./node_modules/srvx/bin/srvx.mjs serve --prod --entry ./dist/server/server.js --static ../client)

# The AppHost running now: the project's folder and the AppHost's name (the TanStack project's, then the Astro one's).
APPHOST_PROJECT="$PROJECT"
APPHOST_NAME="Example.AppHost"
ASTRO_VOLUME="${ARONIA_E2E_TPL_ASTRO_VOLUME:-astrosite-apphost-cms-pgdata}"
RAZOR_VOLUME="${ARONIA_E2E_TPL_RAZOR_VOLUME:-acme-web-apphost-cms-pgdata}"

# start_apphost: what `aspire run` starts (aspire run --detach with ARONIA_E2E_ASPIRE, else the built AppHost directly).
start_apphost() {
  # Mark ownership before starting: a failed start may already have made its container/volume.
  APPHOST_STARTED=1
  if [[ -n "$ASPIRE" ]]; then
    (cd "$APPHOST_PROJECT" && "$ASPIRE" run --apphost "$APPHOST_NAME" --non-interactive --detach --format Json --nologo) >"$WORK/aspire-$APPHOST_NAME.log" 2>&1 \
      || { cat "$WORK/aspire-$APPHOST_NAME.log" >&2; fail "aspire run failed ($APPHOST_NAME)"; }
    APPHOST_PID="$(sed -n '/^{/,$p' "$WORK/aspire-$APPHOST_NAME.log" | json '$.appHostPid')"
    ok "aspire run --detach started the AppHost $APPHOST_NAME (pid $APPHOST_PID)"
  else
    (
      cd "$APPHOST_PROJECT/$APPHOST_NAME"
      ASPNETCORE_ENVIRONMENT=Development DOTNET_ENVIRONMENT=Development ASPNETCORE_URLS="http://localhost:$DASHBOARD_PORT" \
      ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL="http://localhost:$((DASHBOARD_PORT + 4000))" \
      ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL="http://localhost:$((DASHBOARD_PORT + 5000))" ASPIRE_ALLOW_UNSECURED_TRANSPORT=true \
      exec dotnet "bin/Debug/net10.0/$APPHOST_NAME.dll"
    ) >"$WORK/apphost-$APPHOST_NAME.log" 2>&1 &
    APPHOST_PID=$!
  fi
}

stop_apphost() {
  if [[ -n "$ASPIRE" ]]; then
    (cd "$APPHOST_PROJECT" && "$ASPIRE" stop --apphost "$APPHOST_NAME" --non-interactive --nologo) >>"$WORK/aspire-$APPHOST_NAME.log" 2>&1 || kill -TERM "$APPHOST_PID"
  else
    kill -TERM "$APPHOST_PID"
  fi
}
# stop_apphost_and_wait NAME: stops this run's AppHost; one that ignores SIGTERM is killed, then failure names it.
stop_apphost_and_wait() {
  local name="$1"
  stop_apphost
  for _ in $(seq 1 450); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 0.2; done
  if kill -0 "$APPHOST_PID" 2>/dev/null; then
    kill -KILL "$APPHOST_PID" 2>/dev/null || true
    for _ in $(seq 1 10); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 0.5; done
    wait "$APPHOST_PID" 2>/dev/null || true
    fail "$name didn't stop"
  fi
  wait "$APPHOST_PID" 2>/dev/null || true
  APPHOST_PID=""
  return 0
}

# apphost_containers VOLUME: only the container(s) of this run's AppHost, selected by its volume (never by name).
apphost_containers() {
  local volume="$1"
  [[ -n "$volume" ]] || return 0
  "$CONTAINER_CLI" ps -a --filter "volume=$volume" --format '{{.Names}}'
}
# require_free_container NAME: refuse before starting a dev server whose container or volume exists.
require_free_container() {
  local name="$1"
  "$CONTAINER_CLI" container exists "$name" 2>/dev/null && fail "the container $name exists already"
  "$CONTAINER_CLI" volume exists "$name-pgdata" 2>/dev/null && fail "the volume $name-pgdata exists already"
  return 0
}
# require_free_volume VOLUME: refuse before starting an AppHost whose volume or containers on it exist.
require_free_volume() {
  local volume="$1" c
  "$CONTAINER_CLI" volume exists "$volume" 2>/dev/null && fail "the volume $volume exists already"
  for c in $(apphost_containers "$volume"); do
    fail "the container $c uses the volume $volume already"
  done
  return 0
}

cleanup() {
  local status=$?
  set +e
  trap '' INT TERM
  if [[ -n "$DEV_PID" ]] && kill -0 "$DEV_PID" 2>/dev/null; then
    kill -TERM "$DEV_PID"
    for _ in $(seq 1 300); do kill -0 "$DEV_PID" 2>/dev/null || break; sleep 0.2; done
    kill -0 "$DEV_PID" 2>/dev/null && kill -KILL "$DEV_PID"
  fi
  [[ -n "$PUBLISHED_PID" ]] && kill "$PUBLISHED_PID" 2>/dev/null && wait "$PUBLISHED_PID" 2>/dev/null
  [[ -n "$ASTRO_PROD_PID" ]] && kill "$ASTRO_PROD_PID" 2>/dev/null && wait "$ASTRO_PROD_PID" 2>/dev/null
  if [[ $DEV_CONTAINER_MADE == 1 ]]; then
    "$CONTAINER_CLI" rm -f "$DEV_CONTAINER" >/dev/null 2>&1
    "$CONTAINER_CLI" volume rm -f "$DEV_CONTAINER-pgdata" >/dev/null 2>&1
  fi
  if [[ $ASTRO_CONTAINER_MADE == 1 ]]; then
    "$CONTAINER_CLI" rm -f "$ASTRO_CONTAINER" >/dev/null 2>&1
    "$CONTAINER_CLI" volume rm -f "$ASTRO_CONTAINER-pgdata" >/dev/null 2>&1
  fi
  if [[ $RAZOR_CONTAINER_MADE == 1 ]]; then
    "$CONTAINER_CLI" rm -f "$RAZOR_CONTAINER" >/dev/null 2>&1
    "$CONTAINER_CLI" volume rm -f "$RAZOR_CONTAINER-pgdata" >/dev/null 2>&1
  fi
  if [[ $BLOG_CONTAINER_MADE == 1 ]]; then
    "$CONTAINER_CLI" rm -f "$BLOG_CONTAINER" >/dev/null 2>&1
    "$CONTAINER_CLI" volume rm -f "$BLOG_CONTAINER-pgdata" >/dev/null 2>&1
  fi
  if [[ -n "$APPHOST_PID" ]] && kill -0 "$APPHOST_PID" 2>/dev/null; then
    # A graceful stop: the AppHost tells DCP to stop every resource it started (containers and processes).
    stop_apphost
    for _ in $(seq 1 450); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 0.2; done
    kill -0 "$APPHOST_PID" 2>/dev/null && kill -KILL "$APPHOST_PID"
    wait "$APPHOST_PID" 2>/dev/null
  fi
  if [[ $APPHOST_STARTED == 1 ]]; then
    for _ in $(seq 1 150); do [[ -z "$(apphost_containers "$APPHOST_VOLUME")" ]] && break; sleep 0.2; done
    # DCP and the processes it ran finish on their own once the AppHost is gone; anything still running is stopped.
    for _ in $(seq 1 150); do pgrep -f "$WORK/nuget-packages/aspire" >/dev/null || break; sleep 0.2; done
    for pid in $(pgrep -f "$WORK/nuget-packages/aspire"); do kill "$pid" 2>/dev/null; done
    for c in $(apphost_containers "$APPHOST_VOLUME"); do "$CONTAINER_CLI" rm -f "$c" >/dev/null 2>&1; done
  fi
  [[ $VOLUME_MADE == 1 ]] && "$CONTAINER_CLI" volume rm -f "$VOLUME" >/dev/null 2>&1
  [[ $ASTRO_VOLUME_MADE == 1 ]] && "$CONTAINER_CLI" volume rm -f "$ASTRO_VOLUME" >/dev/null 2>&1
  [[ $RAZOR_VOLUME_MADE == 1 ]] && "$CONTAINER_CLI" volume rm -f "$RAZOR_VOLUME" >/dev/null 2>&1
  rm -rf "$HOME/.microsoft/usersecrets/$SECRETS_ID" "$HOME/.microsoft/usersecrets/$SECRETS_ID-astro" "$HOME/.microsoft/usersecrets/$SECRETS_ID-razor"
  [[ $APPHOST_STARTED == 1 && -n "$(apphost_containers "$APPHOST_VOLUME")" ]] && echo "warning: containers left: $(apphost_containers "$APPHOST_VOLUME")" >&2
  [[ $VOLUME_MADE == 1 ]] && "$CONTAINER_CLI" volume exists "$VOLUME" 2>/dev/null && echo "warning: volume $VOLUME left" >&2
  if [[ $status -ne 0 ]]; then echo "Logs are in $WORK (apphost-*.log, aspire-*.log, build.log, …)." >&2; fi
  exit $status
}

for port in "$CMS_PORT" "$WEB_PORT" "$ASTRO_PROD_PORT" "$((ASTRO_PROD_PORT + 1))" "$DASHBOARD_PORT" $((DASHBOARD_PORT + 4000)) $((DASHBOARD_PORT + 5000)); do
  if listens "$port"; then fail "port $port is in use (see ARONIA_E2E_TPL_*_PORT)"; fi
done
# The volumes and containers this run uses or was given names for: another part has its own.
VOLUMES=() CONTAINERS=()
claim_volume() { if uses "$1" || [[ -n "$2" ]]; then VOLUMES+=("$3"); fi; }
claim_container() { if uses "$1" || [[ -n "$2" ]]; then CONTAINERS+=("$3"); VOLUMES+=("$3-pgdata"); fi; }
claim_volume pass_tanstack "${ARONIA_E2E_TPL_VOLUME:-}" "$VOLUME"
claim_volume pass_astro "${ARONIA_E2E_TPL_ASTRO_VOLUME:-}" "$ASTRO_VOLUME"
claim_volume pass_razor "${ARONIA_E2E_TPL_RAZOR_VOLUME:-}" "$RAZOR_VOLUME"
claim_container pass_tanstack "${ARONIA_E2E_TPL_DEV_CONTAINER:-}" "$DEV_CONTAINER"
claim_container pass_astro "${ARONIA_E2E_TPL_ASTRO_CONTAINER:-}" "$ASTRO_CONTAINER"
claim_container pass_razor "${ARONIA_E2E_TPL_RAZOR_CONTAINER:-}" "$RAZOR_CONTAINER"
claim_container 'pass_blog:[!n]*' "${ARONIA_E2E_TPL_BLOG_CONTAINER:-}" "$BLOG_CONTAINER"
for volume in "${VOLUMES[@]}"; do
  "$CONTAINER_CLI" volume exists "$volume" 2>/dev/null && fail "the volume $volume exists already"
done
for container in "${CONTAINERS[@]}"; do
  "$CONTAINER_CLI" container exists "$container" 2>/dev/null && fail "the container $container exists already"
done
trap cleanup EXIT
trap "exit 130" INT
trap "exit 143" TERM

rm -rf "$WORK"
mkdir -p "$WORK/hive"
cd "$ROOT"
if [[ "$STORAGE" == sqlite ]]; then
  mkdir -p "$WORK/no-containers"
  for name in podman docker; do
    printf '#!/bin/sh\necho "%s $*" >>"%s"\nexit 1\n' "$name" "$WORK/container-calls.log" >"$WORK/no-containers/$name"
    chmod +x "$WORK/no-containers/$name"
  done
  touch "$WORK/container-calls.log"
  export PATH="$WORK/no-containers:$PATH" DOCKER_HOST="unix://$WORK/no-containers/docker.sock"
fi
# With SQLite storage: nothing asked for a container, and the content is in the project's own file.
only_a_file() {
  [[ "$STORAGE" == sqlite ]] || return 0
  ! grep -E "^(podman|docker) (container )?(run|create|start|pull)" "$WORK/container-calls.log" >&2 || fail "something tried to start a container"
  [[ -f "$1/data/aronia.db" ]] || fail "$1 has no data/aronia.db"
  (cd "$1/.." && git init -q --initial-branch=main . 2>/dev/null; git -C "$1" check-ignore -q data/aronia.db) || fail "git would take data/aronia.db"
  ok "the content is in data/aronia.db, ignored by git, and nothing started a container"
}

# What every part starts from: the browser, the packages, the template and the test's own NuGet configuration.
prepare() {
  step "Playwright and headless Chromium ($PLAYWRIGHT)"
  e2e_playwright "$PLAYWRIGHT" "$PLAYWRIGHT_VERSION" >"$WORK/playwright-install.log" 2>&1 || { cat "$WORK/playwright-install.log" >&2; fail "installing Playwright failed"; }
  ok "playwright-core $PLAYWRIGHT_VERSION with headless Chromium"

  step "The NuGet packages and the npm packages (scripts/e2e-pack.sh)"
  npm_needed=(--npm) no_npm=()
  [[ "$ONLY" != razor && "$ONLY" != blog-razor && "$ONLY" != package ]] || npm_needed=() no_npm=(--no-npm)
  if [[ -z "$PACKED" ]]; then
    PACKED="$WORK/packed"
    "$ROOT/scripts/e2e-pack.sh" "${no_npm[@]}" "$PACKED" >"$WORK/pack.log" 2>&1 || { cat "$WORK/pack.log" >&2; fail "packing failed"; }
  fi
  VERSION="$("$ROOT/scripts/e2e-pack.sh" --check "${npm_needed[@]}" "$PACKED")"
  FEED="$PACKED/feed" NPM="$PACKED/npm"
  ok "$(find "$FEED" -name '*.nupkg' | wc -l) NuGet packages and $(find "$NPM" -name '*.tgz' 2>/dev/null | wc -l) npm tarballs, all at $VERSION"
  # The generated project has no lock files yet (its first restore writes them), so CI's locked restore is for this repo only.
  unset ContinuousIntegrationBuild
  # The .NET CLI remembers where a tool's packages are, per user: kept here, so that runs at once don't share it.
  export DOTNET_CLI_HOME="$WORK/dotnet-home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false
  mkdir -p "$DOTNET_CLI_HOME"

  step "Installing Aronia.Templates"
  dotnet new install "$FEED/Aronia.Templates.$VERSION.nupkg" --debug:custom-hive "$WORK/hive" >"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "installing the template failed"; }

  step "The template's Program.cs for every storage, front end and starter"
  local storage frontend starter project
  mkdir -p "$WORK/program-check"
  for storage in postgres sqlite; do
    for frontend in tanstack astro razor none; do
      for starter in minimal blog; do
        project="$WORK/program-check/$starter-$frontend-$storage"
        dotnet new aronia -n Check --frontend "$frontend" --storage "$storage" --starter "$starter" -o "$project" --debug:custom-hive "$WORK/hive" >"$WORK/new-program.log" 2>&1 \
          || { cat "$WORK/new-program.log" >&2; fail "dotnet new aronia failed ($starter, $frontend, $storage)"; }
        grep -q "the seed runs only when the database is empty" "$project/Check.Cms/Program.cs" \
          || { cat "$project/Check.Cms/Program.cs" >&2; fail "Program.cs for $starter/$frontend/$storage doesn't state the empty-database seed rule"; }
        if [[ "$storage" == sqlite ]]; then
          ! grep -q "Postgres" "$project/Check.Cms/Program.cs" \
            || { cat "$project/Check.Cms/Program.cs" >&2; fail "Program.cs for the SQLite $starter/$frontend project mentions Postgres"; }
        else
          grep -q "starts it with Postgres" "$project/Check.Cms/Program.cs" \
            || { cat "$project/Check.Cms/Program.cs" >&2; fail "Program.cs for the PostgreSQL $starter/$frontend project doesn't say it starts Postgres"; }
        fi
      done
    done
  done
  ok "Program.cs names the right storage and the empty-database seed rule for both starters, four front ends and two storages"

  # The test's own wiring, not the template's: the local feed (Aronia.* only) with nuget.org, and the user's package cache
  # as a read-only fallback.
  cat >"$WORK/nuget.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="aronia-local" value="$FEED" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="aronia-local"><package pattern="Aronia" /><package pattern="Aronia.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
  <fallbackPackageFolders>
    <add key="user" value="$HOME/.nuget/packages" />
  </fallbackPackageFolders>
</configuration>
XML
}

# The PATH without Node: folders that have it are stood in for by links to everything else in them.
path_without_node() {
  local out="" dir n=0
  local -a dirs
  IFS=: read -ra dirs <<<"$PATH"
  for dir in "${dirs[@]}"; do
    [[ -d "$dir" ]] || continue
    if [[ -e "$dir/node" || -e "$dir/npm" || -e "$dir/npx" || -e "$dir/pnpm" || -e "$dir/corepack" ]]; then
      n=$((n + 1))
      mkdir -p "$WORK/path/$n"
      find -L "$dir" -maxdepth 1 -mindepth 1 -type f ! -name node ! -name npm ! -name npx ! -name pnpm ! -name pnpx ! -name corepack -exec ln -sf -t "$WORK/path/$n" {} + 2>/dev/null || true
      dir="$WORK/path/$n"
    fi
    out="$out${out:+:}$dir"
  done
  printf '%s' "$out"
}

pass_package() {
  step "dotnet new aronia: two packed content packages' labels in the model (the first through the second package), one replaced by the site, then only the first included"
  local project="$WORK/Acme.Package" schema
  dotnet new aronia -n Acme.Package --frontend none --storage sqlite --cms-port "$CMS_PORT" -o "$project" --debug:custom-hive "$WORK/hive" >"$WORK/new-package.log" 2>&1 \
    || { cat "$WORK/new-package.log" >&2; fail "dotnet new aronia for the content package failed"; }
  cp "$WORK/nuget.config" "$project/nuget.config"
  sed -i 's|<PackageVersion Include="Aronia.Testing" |<PackageVersion Include="Aronia.TestPackage.Dependent" Version="$(AroniaVersion)" />\n    <PackageVersion Include="Aronia.Testing" |' "$project/Directory.Packages.props"
  sed -i 's|<PackageReference Include="Aronia.Abstractions" />|<PackageReference Include="Aronia.Abstractions" />\n    <PackageReference Include="Aronia.TestPackage.Dependent" />|' "$project/Acme.Package.Model/Acme.Package.Model.csproj"
  python3 - "$project/Acme.Package.Model/StarterModel.cs" <<'PY'
import sys
from pathlib import Path
path = Path(sys.argv[1])
text = path.read_text()
text = text.replace("using Aronia;\n", "using Aronia;\nusing Aronia.TestPackage;\nusing Aronia.TestPackage.Dependent;\n", 1)
text = text.replace("public sealed partial class StarterModel : IContentModel;", "[ContentModel(Include = typeof(SurveyForm))]\n[ContentModel(Include = typeof(ExtraNotice))]\npublic sealed partial class StarterModel : IContentModel;", 1)
path.write_text(text)
PY
  cat > "$project/Acme.Package.Model/Labels.en.resx" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<root>
  <data name="surveyForm"><value>Site survey</value></data>
  <data name="page.heading:placeholder"><value>Give it a heading</value></data>
  <data name="page.summary:placeholder"><value>Say what it is about in a sentence or two</value></data>
  <data name="page.body:placeholder"><value>Start writing, or type / for headings, lists and quotes</value></data>
</root>
XML
  build_in "$project" "$WORK/build-package-model.log" Acme.Package.Model -nologo -p:AroniaVerifyManifest=false || { tail -60 "$WORK/build-package-model.log" >&2; fail "the model with the packed content package didn't build"; }
  build_in "$project" "$WORK/build-package.log" Acme.Package.slnx -nologo -p:AroniaVerifyManifest=true || { tail -60 "$WORK/build-package.log" >&2; fail "the project with the packed content package didn't build"; }
  grep -q " 0 Warning(s)" "$WORK/build-package.log" || { grep -i "warning" "$WORK/build-package.log" | sort -u >&2; fail "the packed content package's build has warnings"; }
  grep -q '"surveyForm": "Site survey"' "$project/Acme.Package.Model/aronia.schema.json" || fail "the site's own label didn't replace the package's in the manifest"
  grep -q '"surveyForm.name": "Name"' "$project/Acme.Package.Model/aronia.schema.json" || fail "the package's English label isn't in the manifest"
  grep -q '"surveyForm.name": "Navn"' "$project/Acme.Package.Model/aronia.schema.json" || fail "the package's Norwegian label isn't in the manifest"
  grep -q '"extraNotice": "Extra notice"' "$project/Acme.Package.Model/aronia.schema.json" || fail "the dependent package's English label isn't in the manifest despite its assembly name differing from its package id"
  grep -q '"extraNotice": "Ekstra varsel"' "$project/Acme.Package.Model/aronia.schema.json" || fail "the dependent package's Norwegian label isn't in the manifest"
  ok "both packed content packages' labels reach the site's manifest, including the dependency's labels and the site's replacement of the survey's English name"

  (cd "$project/Acme.Package.Cms" && exec env ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="http://localhost:$CMS_PORT" dotnet bin/Debug/net10.0/Acme.Package.Cms.dll) >"$WORK/package-host.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    curl -fsS --max-time 3 -o /dev/null "$CMS/health/ready" 2>/dev/null && break
    kill -0 "$DEV_PID" 2>/dev/null || { tail -40 "$WORK/package-host.log" >&2; fail "the content package host exited"; }
    sleep 0.2
  done
  curl -fsS -o /dev/null "$CMS/health/ready" || fail "the content package host didn't become ready"
  curl -fsS "$CMS/api/query/v1/schema" -o "$WORK/package-schema.json" || fail "the running admin's model wasn't served"
  schema="$WORK/package-schema.json"
  [[ "$(json '$.labels.en.surveyForm' <"$schema")" == "Site survey" ]] || fail "the running admin's model doesn't show the site's label"
  [[ "$(json '$.labels.en["surveyForm.name"]' <"$schema")" == "Name" ]] || fail "the running admin's model doesn't show the package's English label"
  [[ "$(json '$.labels.nb["surveyForm.name"]' <"$schema")" == "Navn" ]] || fail "the running admin's model doesn't show the package's Norwegian label"
  [[ "$(json '$.labels.nb.surveyForm' <"$schema")" == "Skjema" ]] || fail "the running admin's model doesn't show the package's Norwegian type label"
  [[ "$(json '$.labels.en.extraNotice' <"$schema")" == "Extra notice" ]] || fail "the running admin's model doesn't show the dependent package's label"
  [[ "$(json '$.labels.nb.extraNotice' <"$schema")" == "Ekstra varsel" ]] || fail "the running admin's model doesn't show the dependent package's Norwegian label"
  [[ "$(json '$.types.some(t => t.key === "surveyForm")' <"$schema")" == "true" ]] || fail "the package's type isn't in the running admin's model"
  [[ "$(json '$.types.some(t => t.key === "extraNotice")' <"$schema")" == "true" ]] || fail "the dependent package's type isn't in the running admin's model"
  curl -fsS "$CMS/admin/" | grep -q '<div id="root">' || fail "the admin isn't served beside the content package"
  ok "the running admin's model has both packages' English and Norwegian labels, one replaced by the site"
  stop_pid "the content package host" "$DEV_PID"
  DEV_PID=""
  free_after "the content package host" "$CMS_PORT"
  ! grep -qE "(^| )(fail|crit): " "$WORK/package-host.log" || { grep -E -A4 "(^| )(fail|crit): " "$WORK/package-host.log" | head -40 >&2; fail "the content package host logged errors"; }

  step "dotnet build: a site that includes only the first package ignores the dependent package's labels"
  sed -i '/\[ContentModel(Include = typeof(ExtraNotice))\]/d; /using Aronia.TestPackage.Dependent;/d' "$project/Acme.Package.Model/StarterModel.cs"
  build_in "$project" "$WORK/build-package-model.log" Acme.Package.Model -nologo -p:AroniaVerifyManifest=false || { tail -60 "$WORK/build-package-model.log" >&2; fail "the model including only the first package didn't build"; }
  build_in "$project" "$WORK/build-package-only.log" Acme.Package.slnx -nologo -p:AroniaVerifyManifest=true || { tail -60 "$WORK/build-package-only.log" >&2; fail "the project including only the first package didn't build"; }
  grep -q " 0 Warning(s)" "$WORK/build-package-only.log" || { grep -i "warning" "$WORK/build-package-only.log" | sort -u >&2; fail "the project including only the first package has warnings"; }
  grep -q '"surveyForm": "Site survey"' "$project/Acme.Package.Model/aronia.schema.json" || fail "the first package's labels are missing when only it is included"
  ! grep -q 'extraNotice' "$project/Acme.Package.Model/aronia.schema.json" || fail "the dependent package's type or labels leaked into a model that includes only the first package"
  ok "the site including only the first package builds with its labels and none of the dependent package's"
}

pass_razor() {
  step "dotnet new aronia -n Acme.Web --frontend razor --skill: the Razor starter, without Node"
  local project="$WORK/Acme.Web" nodeless status cookie home changeset token confirm file
  nodeless="$(path_without_node)"
  for file in node npm npx pnpm; do env PATH="$nodeless" bash -c "command -v $file" >/dev/null && fail "the PATH without Node still has $file"; done
  env PATH="$nodeless" bash -c 'command -v dotnet' >/dev/null || fail "the PATH without Node has no dotnet"
  aronia_razor() { (cd "$project" && PATH="$nodeless" dotnet aronia "$@"); }
  dotnet new aronia -n Acme.Web --frontend razor --storage "$STORAGE" --skill --cms-port "$CMS_PORT" -o "$project" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia --frontend razor failed"; }
  for file in Acme.Web.Cms/App.razor Acme.Web.Cms/Layouts/MainLayout.razor Acme.Web.Cms/Templates/StandardPage.razor Acme.Web.Cms/Templates/NotFoundPage.razor \
    Acme.Web.Cms/Templates/ErrorPage.razor Acme.Web.Cms/wwwroot/site.css .claude/skills/aronia/SKILL.md; do
    [[ -f "$project/$file" ]] || fail "the Razor project has no $file"
  done
  [[ ! -e "$project/web" && ! -e "$project/web-astro" && -z "$(find "$project" -name package.json)" ]] || fail "--frontend razor wrote a Node front end"
  ! grep -q '"Sites"' "$project/Acme.Web.Cms/appsettings.Development.json" || fail "the Razor starter's development configuration names a site, so renaming the site breaks startup"
  json '[$.codegen, $.dev.web, $.dev.webPort].every(v => v === undefined) && $.dev.host === "Acme.Web.Cms" && $.preview === undefined' "$CMS_PORT" <"$project/aronia.json" \
    | grep -qx true || { cat "$project/aronia.json" >&2; fail "aronia.json for --frontend razor is wrong"; }
  cp "$WORK/nuget.config" "$project/nuget.config"
  # Code in Data/ is not Aronia's data/ folder: it must build before and after the host makes data/.
  mkdir -p "$project/Acme.Web.Cms/Data"
  printf 'namespace Acme.Web.Cms.Data; public sealed class ShopDb;\n' > "$project/Acme.Web.Cms/Data/ShopDb.cs"
  sed -i '1i using Acme.Web.Cms.Data;' "$project/Acme.Web.Cms/Program.cs"
  sed -i 's|^var app = builder.Build();|_ = typeof(ShopDb);\nvar app = builder.Build();|' "$project/Acme.Web.Cms/Program.cs"
  sed -i "s|<UserSecretsId>[^<]*</UserSecretsId>|<UserSecretsId>$SECRETS_ID-razor</UserSecretsId>|" "$project/Acme.Web.AppHost/Acme.Web.AppHost.csproj"
  sed -i "s|localhost:15180|localhost:$DASHBOARD_PORT|; s|localhost:19180|localhost:$((DASHBOARD_PORT + 4000))|; s|localhost:20180|localhost:$((DASHBOARD_PORT + 5000))|" \
    "$project/Acme.Web.AppHost/Properties/launchSettings.json"
  (cd "$project" && PATH="$nodeless" dotnet tool restore) >>"$WORK/tool.log" 2>&1 || { cat "$WORK/tool.log" >&2; fail "dotnet tool restore failed (Razor project)"; }
  PATH="$nodeless" build_in "$project" "$WORK/build-razor.log" Acme.Web.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build-razor.log" >&2; fail "the Razor project didn't build"; }
  grep -q " 0 Warning(s)" "$WORK/build-razor.log" || { grep -i "warning" "$WORK/build-razor.log" | sort -u >&2; fail "the Razor project's build has warnings"; }
  ! grep -qi "App.Internal.Assets" "$project/Acme.Web.Cms/packages.lock.json" || fail "the SDK added Blazor's script package (RequiresAspNetWebAssets)"
  ok "Acme.Web builds with zero warnings, with no Node on the PATH, no web folder and no Blazor script package"
  mv "$project/Acme.Web.Cms/Templates/StandardPage.razor" "$WORK/StandardPage.razor"
  PATH="$nodeless" build_in "$project" "$WORK/build-razor-missing.log" Acme.Web.Cms -nologo && fail "a content type without a template builds without a word"
  mv "$WORK/StandardPage.razor" "$project/Acme.Web.Cms/Templates/StandardPage.razor"
  grep -q "ARN0034" "$WORK/build-razor-missing.log" || { tail -20 "$WORK/build-razor-missing.log" >&2; fail "the build doesn't report ARN0034"; }
  ok "a content type without a template is ARN0034 (the analyzer in the package, an error under the template's warnings as errors)"
  if [[ "${ARONIA_E2E_SKIP_TESTS:-}" != "1" ]]; then
    build_retry "$project" "$WORK/test-razor.log" env PATH="$nodeless" dotnet test Acme.Web.Tests \
      || { tail -40 "$WORK/test-razor.log" >&2; fail "the Razor project's tests failed"; }
    ok "Acme.Web.Tests passes (the page through its template among them)"
  fi

  step "The Razor starter under aronia dev, without Node: the seeded page, 404, preview and a publish"
  require_free_container "$RAZOR_CONTAINER"
  RAZOR_CONTAINER_MADE=1
  (export PATH="$nodeless"; cd "$project" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10254)) --text) >"$WORK/dev-razor.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    curl -fsS --max-time 3 -o "$WORK/razor.html" "$CMS/" 2>/dev/null && grep -q "<h1>Welcome</h1>" "$WORK/razor.html" && break
    kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev-razor.log" >&2; fail "aronia dev exited (Razor project)"; }
    sleep 0.2
  done
  expect_contains "$WORK/razor.html" "<h1>Welcome</h1>" "the host renders the seeded front page through its template"
  expect_contains "$WORK/razor.html" "<link rel=\"canonical\" href=\"$CMS/\"" "the page head has its canonical link, absolute on the site's origin (SiteHead)"
  expect_contains "$WORK/razor.html" "\"@type\":\"WebPage\",\"@id\":\"$CMS/\"" "the page head has its structured data"
  grep -qE '<meta name="robots" content="noindex" ?/?>' "$WORK/razor.html" || fail "the page head doesn't ask not to be indexed (development)"
  ! grep -qi "blazor\|aronia-preview\|data-aronia" "$WORK/razor.html" || fail "a visitor's page has Blazor's script or preview markup"
  file="$(grep -oE '[^"]*site[^"]*\.css' "$WORK/razor.html" | head -1)"
  curl -fsS -o /dev/null "$CMS/${file#/}" || fail "the page's stylesheet ($file) isn't served"
  ok "the page is plain HTML with its stylesheet, and asks not to be indexed (development)"
  check_standard_skills
  curl -fsS -o "$WORK/razor-about.html" "$CMS/about"
  expect_contains "$WORK/razor-about.html" "<h1>About</h1>" "a page under the front page renders through the same template"
  status="$(curl -sS -o "$WORK/razor-missing.html" -w '%{http_code}' "$CMS/no-such-page")"
  [[ "$status" == "404" ]] && grep -q "<h1>Page not found</h1>" "$WORK/razor-missing.html" || fail "a missing page answered $status without NotFoundPage"
  ok "a missing path is a 404 rendered by NotFoundPage"
  curl -fsS -o "$WORK/razor-admin.html" "$CMS/admin/" && grep -q '<div id="root">' "$WORK/razor-admin.html" || fail "the admin isn't served beside the site"
  ok "the admin is at /admin on the same host"
  aronia_razor login >"$WORK/login-razor.json"
  home="$(curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/" | json '$.entry.id')"
  changeset="$(aronia_razor cs new "Razor preview" | json '$.data.id ?? $.data.changeset.id')"
  aronia_razor set "$home" heading="Draft welcome" --changeset "$changeset" >/dev/null
  aronia_razor cs preview "$changeset" >"$WORK/preview-razor.json"
  token="$(json '$.data.token' <"$WORK/preview-razor.json")"
  [[ "$(json '$.data.url' <"$WORK/preview-razor.json")" == "$CMS/__aronia/preview?path=/#token=$token" ]] || fail "the preview link isn't the site's"
  status="$(curl -sS -o /dev/null -D "$WORK/razor-enter.headers" -w '%{http_code}' -H "Origin: $CMS" --data-urlencode "token=$token" --data-urlencode "path=/" "$CMS/__aronia/preview")"
  [[ "$status" == "303" ]] || fail "entering preview (Razor) answered $status"
  cookie="$(grep -i '^set-cookie:' "$WORK/razor-enter.headers" | tr 'A-Z' 'a-z')"
  for file in "aronia_preview=$(tr 'A-Z' 'a-z' <<<"$token")" httponly secure samesite=none partitioned; do
    [[ "$cookie" == *"$file"* ]] || fail "the Razor preview cookie lacks $file: $cookie"
  done
  ok "the handshake checks the token and sets the HttpOnly, Secure, SameSite=None, Partitioned cookie"
  curl -fsS -D "$WORK/razor-preview.headers" -o "$WORK/razor-preview.html" -H "Cookie: aronia_preview=$token" "$CMS/"
  grep -qE "<h1 data-aronia=\"$home:en:heading\"[^>]*>Draft welcome" "$WORK/razor-preview.html" || { grep -o "<h1[^<]*</h1>" "$WORK/razor-preview.html" >&2; fail "in preview the Razor page doesn't show the draft with editable attributes"; }
  grep -qiE "^cache-control: (private, no-store|no-store, private)" "$WORK/razor-preview.headers" || fail "a Razor preview page isn't private, no-store"
  curl -fsS -o "$WORK/razor-public.html" "$CMS/"
  expect_contains "$WORK/razor-public.html" "<h1>Welcome</h1>" "in preview the page shows the draft (private, no-store), outside it published content"
  read_stream "$CMS/__aronia/preview/stream" "$token" "$WORK/razor-stream.txt"
  expect_contains "$WORK/razor-stream.txt" "event: ready" "the bridge's event stream answers with the cookie's token"
  curl -sS -o /dev/null -D "$WORK/razor-exit.headers" "$CMS/__aronia/preview/exit?path=/"
  grep -qi "^set-cookie: aronia_preview=;" "$WORK/razor-exit.headers" || fail "exiting preview (Razor) doesn't clear the cookie"
  ok "exit clears the cookie"
  in_browser '{"label":"the Razor starter under aronia dev","site":"'"$CMS"'","strict":false,"pages":{"/":"Welcome","/about":"About","/no-such-page":"Page not found"},"preview":{"cms":"'"$CMS"'","token":"'"$token"'","path":"/","h1":"Draft welcome"}}'
  confirm="$(aronia_razor cs publish "$changeset" 2>/dev/null | json '$.error.details.confirmToken')" || true
  aronia_razor cs publish "$changeset" --confirm "$confirm" >/dev/null
  curl -fsS -o "$WORK/razor-after.html" "$CMS/"
  expect_contains "$WORK/razor-after.html" "<h1>Draft welcome</h1>" "the next request after the publish has the new content"
  sed -i 's|<article>|<article class="page">|' "$project/Acme.Web.Cms/Templates/StandardPage.razor"
  for _ in $(seq 1 60); do curl -fsS --max-time 3 -o "$WORK/razor-edited.html" "$CMS/" 2>/dev/null && grep -q '<article class="page">' "$WORK/razor-edited.html" && break; sleep 0.5; done
  expect_contains "$WORK/razor-edited.html" '<article class="page">' "a change to a template shows while aronia dev runs"
  stop_pid "the Razor dev server" "$DEV_PID"
  DEV_PID=""
  free_after "the Razor dev server" "$CMS_PORT"

  step "The Razor starter's Data/ folder still builds once data/ exists"
  [[ -d "$project/Acme.Web.Cms/data" ]] || fail "the host didn't make data/"
  build_in "$project" "$WORK/build-razor-data.log" Acme.Web.Cms -nologo || { tail -40 "$WORK/build-razor-data.log" >&2; fail "the Razor project didn't build with both Data/ and data/"; }
  grep -q " 0 Warning(s)" "$WORK/build-razor-data.log" || { grep -i "warning" "$WORK/build-razor-data.log" | sort -u >&2; fail "the build with Data/ and data/ has warnings"; }
  (cd "$project" && git init -q --initial-branch=main . 2>/dev/null; true)
  git -C "$project" -c core.ignorecase=true check-ignore -q Acme.Web.Cms/Data/ShopDb.cs && fail "git would ignore Acme.Web.Cms/Data/ShopDb.cs" || true
  for file in Acme.Web.Cms/data/aronia.db Acme.Web.Cms/data/aronia.db-wal Acme.Web.Cms/data/aronia.db-shm Acme.Web.Cms/data/aronia.db-lock \
    Acme.Web.Cms/data/aronia.db-wal-replaced Acme.Web.Cms/data/aronia.db-before-upgrade-3-to-5 \
    Acme.Web.Cms/data/blobs/ab/cd/blob Acme.Web.Cms/data/backups/aronia-20260101T000000Z.db; do
    git -C "$project" -c core.ignorecase=true check-ignore -q "$file" || fail "git would take $file"
  done
  ok "Acme.Web builds with Data/ShopDb.cs whether or not data/ exists, and git keeps the code and ignores the data"

  step "The Razor starter's dotnet publish output in Production"
  build_retry "$project" "$WORK/publish-razor.log" env PATH="$nodeless" dotnet publish Acme.Web.Cms -c Release -o "$WORK/razor-publish" -nologo \
    || { tail -40 "$WORK/publish-razor.log" >&2; fail "dotnet publish failed (Razor project)"; }
  [[ -z "$(cd "$WORK/razor-publish" && find . -ipath '*/data/*' -print -quit)" ]] || fail "the Razor publish output has files from data/"
  local -a database=("ConnectionStrings__aronia=Host=127.0.0.1;Port=$((DASHBOARD_PORT + 10254));Username=postgres;Password=postgres;Database=aronia" "Blobs__Root=$WORK/razor-blobs")
  if [[ "$STORAGE" == sqlite ]]; then
    only_a_file "$project/Acme.Web.Cms"
    cp -r "$project/Acme.Web.Cms/data" "$WORK/razor-data"
    database=("Data__Root=$WORK/razor-data")
  else
    "$CONTAINER_CLI" start "$RAZOR_CONTAINER" >/dev/null
  fi
  (
    cd "$WORK/razor-publish"
    exec env PATH="$nodeless" ASPNETCORE_ENVIRONMENT=Production "ASPNETCORE_URLS=$CMS" "Aronia__Identity__Issuer=$CMS" "Aronia__Sites__main__Origin=$CMS" Aronia__Sites__main__Indexable=true \
      "${database[@]}" \
      dotnet Acme.Web.Cms.dll
  ) >"$WORK/production-razor.log" 2>&1 &
  PUBLISHED_PID=$!
  for _ in $(seq 1 600); do curl -fsS --max-time 3 -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$PUBLISHED_PID" 2>/dev/null || { tail -30 "$WORK/production-razor.log" >&2; fail "the published host exited"; }; sleep 0.2; done
  curl -fsS -D "$WORK/production-razor.headers" -o "$WORK/production-razor.html" "$CMS/" || { tail -30 "$WORK/production-razor.log" >&2; fail "the published host doesn't serve the site"; }
  expect_contains "$WORK/production-razor.html" "<h1>Draft welcome</h1>" "the published output serves the site"
  grep -qi "^cache-tag:" "$WORK/production-razor.headers" && ! grep -q 'content="noindex"' "$WORK/production-razor.html" || { cat "$WORK/production-razor.headers" >&2; fail "the production page isn't cacheable by tag, or isn't indexable"; }
  file="$(grep -oE '[^"]*site[^"]*\.css' "$WORK/production-razor.html" | head -1)"
  curl -fsS -D "$WORK/production-css.headers" -o /dev/null "$CMS/${file#/}" || fail "the published stylesheet ($file) isn't served"
  grep -qi "^cache-control:.*immutable" "$WORK/production-css.headers" || { cat "$WORK/production-css.headers" >&2; fail "the stylesheet isn't fingerprinted ($file)"; }
  ok "its pages carry cache tags and may be indexed, and its stylesheet is fingerprinted and immutable"
  in_browser '{"label":"the published Razor starter","site":"'"$CMS"'","pages":{"/":"Draft welcome","/about":"About","/no-such-page":"Page not found"}}'
  stop_pid "the published Razor host" "$PUBLISHED_PID"
  PUBLISHED_PID=""
  free_after "the published Razor host" "$CMS_PORT"
  "$CONTAINER_CLI" rm -f "$RAZOR_CONTAINER" >/dev/null 2>&1
  "$CONTAINER_CLI" volume rm -f "$RAZOR_CONTAINER-pgdata" >/dev/null 2>&1
  RAZOR_CONTAINER_MADE=0

  step "The Razor starter under its AppHost: the host and the seed"
  local apphost_heading="Welcome" apphost_label="the AppHost's host renders the seeded front page"
  if [[ "$STORAGE" == sqlite ]]; then
    apphost_heading="Draft welcome"
    apphost_label="the AppHost skips the seed and keeps the edited page"
  fi
  APPHOST_PROJECT="$project"
  APPHOST_NAME="Acme.Web.AppHost"
  require_free_volume "$RAZOR_VOLUME"
  APPHOST_VOLUME="$RAZOR_VOLUME"
  RAZOR_VOLUME_MADE=1
  start_apphost
  for _ in $(seq 1 1200); do
    curl -fsS --max-time 3 -o "$WORK/razor-apphost.html" "$CMS/" 2>/dev/null && grep -q "<h1>$apphost_heading</h1>" "$WORK/razor-apphost.html" && break
    kill -0 "$APPHOST_PID" 2>/dev/null || fail "the Razor AppHost exited"
    sleep 0.2
  done
  expect_contains "$WORK/razor-apphost.html" "<h1>$apphost_heading</h1>" "$apphost_label"
  stop_apphost_and_wait "the Razor AppHost"
  for _ in $(seq 1 150); do [[ -z "$(apphost_containers "$APPHOST_VOLUME")" ]] && break; sleep 0.2; done
  [[ -z "$(apphost_containers "$APPHOST_VOLUME")" ]] || fail "the Razor AppHost left containers: $(apphost_containers "$APPHOST_VOLUME")"
  free_after "the Razor AppHost" "$CMS_PORT" "$DASHBOARD_PORT" "$((DASHBOARD_PORT + 4000))" "$((DASHBOARD_PORT + 5000))"
  "$CONTAINER_CLI" volume rm -f "$RAZOR_VOLUME" >/dev/null 2>&1
  RAZOR_VOLUME_MADE=0
  APPHOST_STARTED=0
  ok "the AppHost stopped its containers and processes"

  step "The Razor starter after renaming its site: aronia dev --reset"
  sed -i 's/\[Site("main", "en")\]/[Site("shop", "en")]/' "$project/Acme.Web.Model/StarterModel.cs"
  sed -i 's/site: main/site: shop/g' "$project/seed/plan.yaml"
  sed -i 's|sites/main/resolve|sites/shop/resolve|g' "$project/Acme.Web.Tests/SiteTests.cs"
  sqlite_closed "$project/Acme.Web.Cms"
  reset_token="$( (cd "$project" && export PATH="$nodeless" && dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10254)) --reset --dry-run --json) | json '$.meta.confirmToken')"
  [[ -n "$reset_token" && "$reset_token" != "null" ]] || fail "aronia dev --reset --dry-run returned no confirm token (Razor project)"
  require_free_container "$RAZOR_CONTAINER"
  RAZOR_CONTAINER_MADE=1
  (export PATH="$nodeless"; cd "$project" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10254)) --reset --confirm "$reset_token" --text) >"$WORK/dev-razor-reset.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    curl -fsS --max-time 3 -o "$WORK/razor-reset.html" "$CMS/" 2>/dev/null && grep -q "<h1>Welcome</h1>" "$WORK/razor-reset.html" && break
    kill -0 "$DEV_PID" 2>/dev/null || { tail -40 "$WORK/dev-razor-reset.log" >&2; fail "aronia dev --reset exited (renamed Razor site)"; }
    sleep 0.2
  done
  expect_contains "$WORK/razor-reset.html" "<h1>Welcome</h1>" "aronia dev --reset starts the renamed Razor site"
  expect_contains "$WORK/razor-reset.html" "<link rel=\"canonical\" href=\"$CMS/\"" "the renamed Razor site's origin is the host's own address"
  curl -fsS "$CMS/api/query/v1/sites/shop/resolve?path=/" -o "$WORK/razor-shop-home.json"
  [[ "$(json '$.entry.fields.heading' <"$WORK/razor-shop-home.json")" == "Welcome" ]] || fail "the renamed Razor site doesn't serve the seeded page after --reset"
  grep -q "Reset: starting from an empty database" "$WORK/dev-razor-reset.log" || fail "aronia dev --reset didn't say what it loses (Razor project)"
  aronia_razor login >/dev/null
  reset_home="$(json '$.entry.id' <"$WORK/razor-shop-home.json")"
  reset_changeset="$(aronia_razor cs new "Razor reset preview" | json '$.data.id ?? $.data.changeset.id')"
  aronia_razor set "$reset_home" heading="Draft welcome" --changeset "$reset_changeset" >/dev/null
  reset_preview="$(aronia_razor cs preview "$reset_changeset")"
  reset_token="$(json '$.data.token' <<<"$reset_preview")"
  [[ "$(json '$.data.url' <<<"$reset_preview")" == "$CMS/__aronia/preview?path=/#token=$reset_token" ]] || fail "the renamed Razor site's preview link isn't the host's preview route"
  curl -fsS -o "$WORK/razor-reset-admin.html" "$CMS/admin/" && grep -q '<div id="root">' "$WORK/razor-reset-admin.html" || fail "the renamed Razor site's admin isn't served"
  ok "aronia dev --reset serves the renamed Razor site with its own origin, preview link and admin"
  stop_pid "the Razor dev server (reset)" "$DEV_PID"
  DEV_PID=""
  free_after "the Razor dev server (reset)" "$CMS_PORT"
  "$CONTAINER_CLI" rm -f "$RAZOR_CONTAINER" >/dev/null 2>&1
  "$CONTAINER_CLI" volume rm -f "$RAZOR_CONTAINER-pgdata" >/dev/null 2>&1
  RAZOR_CONTAINER_MADE=0
}

# The front end on the npm tarballs.
wire_npm() {
  (cd "$1" && node -e '
const fs = require("fs"); const dir = process.argv[1];
const p = JSON.parse(fs.readFileSync("package.json", "utf8")); const map = {};
for (const f of fs.readdirSync(dir)) { const m = /^aronia-cms-(.+)-\d+\.\d+\.\d+.*\.tgz$/.exec(f); if (m) map["@aronia-cms/" + m[1]] = "file:" + dir + "/" + f; }
for (const k of Object.keys(p.dependencies)) if (map[k]) p.dependencies[k] = map[k];
p.overrides = map; fs.writeFileSync("package.json", JSON.stringify(p, null, 2) + "\n");' "$NPM")
}

# update_skill_template FILE FRONTEND GENERATED: refresh the common skill text and this frontend's branch from GENERATED.
update_skill_template() {
  node - "$1" "$2" "$3" <<'NODE'
const fs = require("fs");
const [file, frontend, generatedFile] = process.argv.slice(2);
const template = fs.readFileSync(file, "utf8");
const generated = fs.readFileSync(generatedFile, "utf8");
const hashBlock = /^<!--#if \(tanstack\) -->\n([\s\S]*?)<!--#elseif \(astro\) -->\n([\s\S]*?)<!--#elseif \(razor\) -->\n([\s\S]*?)<!--#else -->\n([\s\S]*?)<!--#endif -->\n/;
const exampleBlock = /^<!--#if \(tanstack\) -->\n([\s\S]*?)<!--#elseif \(astro\) -->\n([\s\S]*?)<!--#elseif \(razor\) -->\n([\s\S]*?)<!--#endif -->\n/;
const hashAt = template.indexOf("<!--#if (tanstack) -->");
const exampleAt = template.indexOf("<!--#if (tanstack) -->", hashAt + 1);
if (hashAt < 0 || exampleAt < 0) throw new Error(`${file} has no template skill branches`);
const hashMatch = hashBlock.exec(template.slice(hashAt, exampleAt));
if (!hashMatch) throw new Error(`${file} has no template skill hash branches`);
const exampleMatch = exampleBlock.exec(template.slice(exampleAt));
if (!exampleMatch) throw new Error(`${file} has no template skill example branches`);
const hashLine = /^aronia-skill-hash: .*\n/m.exec(generated);
if (!hashLine) throw new Error("the generated skill has no hash");
const head = generated.slice(0, hashLine.index);
const rest = generated.slice(hashLine.index + hashLine[0].length);
const anchor = "selecting its fields.\n\n";
const afterAnchor = rest.indexOf(anchor);
const suffixAt = rest.indexOf("See `", afterAnchor);
if (afterAnchor < 0 || suffixAt < afterAnchor) throw new Error("the generated skill has no front-end section");
const tailhead = rest.slice(0, afterAnchor + anchor.length);
const example = rest.slice(afterAnchor + anchor.length, suffixAt);
const suffix = rest.slice(suffixAt);
const hashes = { tanstack: hashMatch[1], astro: hashMatch[2], razor: hashMatch[3], none: hashMatch[4] };
const examples = { tanstack: exampleMatch[1], astro: exampleMatch[2], razor: exampleMatch[3] };
if (frontend === "none") hashes.none = hashLine[0];
else {
  hashes[frontend] = hashLine[0];
  examples[frontend] = example;
}
const out = head
  + "<!--#if (tanstack) -->\n" + hashes.tanstack
  + "<!--#elseif (astro) -->\n" + hashes.astro
  + "<!--#elseif (razor) -->\n" + hashes.razor
  + "<!--#else -->\n" + hashes.none
  + "<!--#endif -->\n"
  + tailhead
  + "<!--#if (tanstack) -->\n" + examples.tanstack
  + "<!--#elseif (astro) -->\n" + examples.astro
  + "<!--#elseif (razor) -->\n" + examples.razor
  + "<!--#endif -->\n"
  + suffix;
fs.writeFileSync(file, out);
NODE
}

# update_agents_template FILE GENERATED_BLOCK: replace the aronia block in FILE (keeping the handwritten part) with
# GENERATED_BLOCK, with the version placeholder the template stamps.
update_agents_template() {
  node - "$1" "$2" <<'NODE'
const fs = require("fs");
const [file, generatedFile] = process.argv.slice(2);
const original = fs.readFileSync(file, "utf8");
const generated = fs.readFileSync(generatedFile, "utf8").replace(/^<!-- aronia:begin version=[^ ]*/, "<!-- aronia:begin version=0.0.0-aronia");
const begin = original.indexOf("<!-- aronia:begin");
const endMarker = "<!-- aronia:end -->";
const end = original.indexOf(endMarker, begin);
if (begin < 0 || end < 0) throw new Error(`${file} has no aronia block markers`);
fs.writeFileSync(file, original.slice(0, begin) + generated + original.slice(end + endMarker.length));
NODE
}

# block_of FILE: the aronia block between its markers.
block_of() {
  node - "$1" <<'NODE'
const fs = require("fs");
const text = fs.readFileSync(process.argv[2], "utf8");
const begin = text.indexOf("<!-- aronia:begin");
const endMarker = "<!-- aronia:end -->";
const end = text.indexOf(endMarker, begin);
if (begin < 0 || end < 0) throw new Error("no aronia block in " + process.argv[2]);
process.stdout.write(text.slice(begin, end + endMarker.length));
NODE
}

# check_skills STARTER PROJECT_NAME TEMPLATE_DIR HOST: for all four front ends, generate a project with --skill,
# copy its AGENTS.md block and both skill copies right after dotnet new, and compare them with aronia skill print
# against HOST. ARONIA_E2E_UPDATE=1 refreshes all four branches, both reference.md files and the template's block.
check_skills() {
  local starter="$1" name="$2" target="$ROOT/templates/Aronia.Templates/content/aronia/$3" host="$4" frontend dir copy file key folder
  local agents_template="$ROOT/templates/Aronia.Templates/content/aronia/AGENTS.md"
  for frontend in tanstack astro razor none; do
    dir="$WORK/skill-$starter-$frontend"
    copy="$WORK/skill-$starter-$frontend-copied"
    rm -rf "$dir" "$copy"
    mkdir -p "$copy"
    local -a args=(-n "$name" --frontend "$frontend" --skill --cms-port "$CMS_PORT" -o "$dir" --debug:custom-hive "$WORK/hive")
    [[ "$frontend" != razor && "$frontend" != none ]] && args+=(--web-port "$WEB_PORT")
    [[ "$starter" == blog ]] && args+=(--starter blog)
    dotnet new aronia "${args[@]}" >"$WORK/new-skill.log" 2>&1 || { cat "$WORK/new-skill.log" >&2; fail "dotnet new aronia --frontend $frontend --skill failed"; }
    for folder in .claude .agents; do
      for file in SKILL.md reference.md; do
        [[ -f "$dir/$folder/skills/aronia/$file" ]] || fail "the template wrote no $folder/skills/aronia/$file ($starter, $frontend)"
      done
    done
    [[ -f "$dir/AGENTS.md" ]] || fail "the template wrote no AGENTS.md ($starter, $frontend)"
    [[ "$(cat "$dir/CLAUDE.md" 2>/dev/null)" == "@AGENTS.md" ]] || fail "the template's CLAUDE.md doesn't import AGENTS.md ($starter, $frontend)"
    cp "$dir/.claude/skills/aronia/SKILL.md" "$dir/.claude/skills/aronia/reference.md" "$copy/"
    cp "$WORK/nuget.config" "$dir/nuget.config"
    (cd "$dir" && dotnet tool restore) >"$WORK/tool-skill.log" 2>&1 || { cat "$WORK/tool-skill.log" >&2; fail "dotnet tool restore failed ($starter, $frontend)"; }
    (cd "$dir" && dotnet aronia skill print --env "$host") >"$WORK/skill.json" || fail "aronia skill print failed ($starter, $frontend)"
    for file in SKILL.md reference.md; do
      key="$( [[ $file == SKILL.md ]] && echo skill || echo reference )"
      node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>process.stdout.write(JSON.parse(s).data[process.argv[1]]))' "$key" <"$WORK/skill.json" \
        | sed 's/^aronia-skill-version: .*/aronia-skill-version: 0.0.0-aronia/' >"$WORK/$file"
      for folder in .claude .agents; do
        sed 's/^aronia-skill-version: .*/aronia-skill-version: 0.0.0-aronia/' "$dir/$folder/skills/aronia/$file" >"$WORK/installed-$file"
        if ! diff -q "$WORK/installed-$file" "$WORK/$file" >/dev/null; then
          if [[ "${ARONIA_E2E_UPDATE:-}" == "1" ]]; then
            if [[ "$file" == SKILL.md ]]; then
              update_skill_template "$target/$file" "$frontend" "$WORK/$file"
            else
              cp "$WORK/$file" "$target/$file"
            fi
            ok "wrote $3/$file ($frontend) into the template (it was stale)"
          else
            diff "$WORK/installed-$file" "$WORK/$file" | head -20 >&2
            fail "the template's $folder/skills/aronia/$file for $frontend is stale (ARONIA_E2E_UPDATE=1 rewrites it)"
          fi
        fi
      done
    done
    node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>process.stdout.write(JSON.parse(s).data.agents))' <"$WORK/skill.json" >"$WORK/AGENTS.block"
    block_of "$dir/AGENTS.md" >"$WORK/AGENTS.project"
    if ! diff -q "$WORK/AGENTS.project" "$WORK/AGENTS.block" >/dev/null; then
      diff "$WORK/AGENTS.project" "$WORK/AGENTS.block" | head -20 >&2
      fail "the template's AGENTS.md block for $frontend doesn't match aronia skill print ($starter)"
    fi
    block_of "$agents_template" | sed 's/^<!-- aronia:begin version=[^ ]*/<!-- aronia:begin version=0.0.0-aronia/' >"$WORK/AGENTS.template"
    sed 's/^<!-- aronia:begin version=[^ ]*/<!-- aronia:begin version=0.0.0-aronia/' "$WORK/AGENTS.project" >"$WORK/AGENTS.expected"
    if ! diff -q "$WORK/AGENTS.template" "$WORK/AGENTS.expected" >/dev/null; then
      if [[ "${ARONIA_E2E_UPDATE:-}" == "1" ]]; then
        update_agents_template "$agents_template" "$WORK/AGENTS.project"
        ok "wrote the AGENTS.md block ($frontend) into the template (it was stale)"
      else
        diff "$WORK/AGENTS.template" "$WORK/AGENTS.expected" | head -20 >&2
        fail "the template's AGENTS.md block for $frontend is stale (ARONIA_E2E_UPDATE=1 rewrites it)"
      fi
    fi
    ok "the template's skill, AGENTS.md block and both skill copies for $frontend are current"
  done
}

# check_standard_skills / check_blog_skills: check all four front ends once, while a host of that starter is running.
check_standard_skills() {
  if [[ "$STANDARD_SKILLS_CHECKED" != "1" ]]; then
    step "The skill (--skill) for all four front ends of the standard starter"
    check_skills standard AroniaStarter .claude/skills/aronia "$CMS"
    STANDARD_SKILLS_CHECKED=1
  fi
}

check_blog_skills() {
  if [[ "$BLOG_SKILLS_CHECKED" != "1" ]]; then
    step "The skill (--skill) for all four front ends of the blog starter"
    check_skills blog AroniaStarter starters/blog/.claude/skills/aronia "$CMS"
    BLOG_SKILLS_CHECKED=1
  fi
}

# expect_status STATUS URL FILE [HEADERS]: the page at URL, saved to FILE (and its headers to HEADERS).
expect_status() {
  local status
  if [[ -n "${4:-}" ]]; then
    status="$(curl -sS --max-time 5 -D "$4" -o "$3" -w '%{http_code}' "$2")"
  else
    status="$(curl -sS --max-time 5 -o "$3" -w '%{http_code}' "$2")"
  fi
  [[ "$status" == "$1" ]] || { head -c 2000 "$3" >&2; fail "$2 answered $status, not $1"; }
  # Astro's dev server names each element's source, which a build doesn't.
  sed -i -E 's/ data-astro-source-(file|loc)="[^"]*"//g' "$3"
}

# pager_of FILE: the blog's pager in a page, reduced to its texts, addresses and current page, so every front end is held
# to one literal string. A page without a pager prints "none".
pager_of() {
  node -e '
const fs = require("fs");
const html = fs.readFileSync(process.argv[1], "utf8");
const nav = /<nav[^>]*aria-label="Pages"[^>]*>([\s\S]*?)<\/nav>/.exec(html);
if (!nav) { console.log("none"); process.exit(0); }
const items = [];
const re = /<a\b([^>]*)>([\s\S]*?)<\/a>|<span\b([^>]*)>([\s\S]*?)<\/span>|>([^<]+)</g;
let match;
while ((match = re.exec(nav[1])) !== null) {
  if (match[1] !== undefined) {
    const href = /href="([^"]*)"/.exec(match[1])?.[1];
    const text = match[2].replace(/<[^>]*>/g, "").trim();
    items.push(text + " -> " + href);
  } else if (match[3] !== undefined) {
    const text = match[4].replace(/<[^>]*>/g, "").trim();
    items.push(/aria-current="page"/.test(match[3]) ? "[" + text + "]" : text);
  } else {
    const text = match[5].trim();
    if (text) items.push(text);
  }
}
console.log(items.join(" | "));
' "$1"
}

# expect_pager FILE EXPECTED: the page's pager is the expected reduced string, inside the exact nav.
expect_pager() {
  grep -qF '<nav class="wrap pager" aria-label="Pages">' "$1" || { grep -oE '<nav[^>]*>' "$1" >&2; fail "$1 has no <nav class=\"wrap pager\" aria-label=\"Pages\">"; }
  local got
  got="$(pager_of "$1")"
  [[ "$got" == "$2" ]] || { echo "  pager of $1: $got" >&2; fail "the pager isn't $2"; }
}

# add_second_language PROJECT FRONTEND PLAN: give the generated blog the locales en, nb, de and fr, an nb block of
# words, a de block with its own search word and no de front page, a page at /sok in English, and a plan with two posts in
# nb. The run then checks that a second language's words show, that a language without a front page has no search link,
# and that a locale without a block gets English.
add_second_language() {
  local project="$1" frontend="$2" plan="$3"
  node - "$project" "$frontend" "$plan" <<'NODE'
const fs = require("fs");
const path = require("path");
const [project, frontend, plan] = process.argv.slice(2);
function replace(file, before, after) {
  const full = path.join(project, file);
  const text = fs.readFileSync(full, "utf8");
  if (!text.includes(before)) throw new Error(`${file} does not contain ${JSON.stringify(before)}`);
  fs.writeFileSync(full, text.replace(before, after));
}
replace(
  "Acme.Blog.Model/StarterModel.cs",
  '[Site("main", "en")]',
  '[Site("main", "en", "nb", "de", "fr", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault)]',
);
if (frontend === "razor") {
  replace(
    "Acme.Blog.Cms/Words.cs",
    '        ["en"] = English,\n',
    '        ["en"] = English,\n' +
      '        ["nb"] = English with\n' +
      '        {\n' +
      '            PageNotFound = "Fant ikke siden",\n' +
      '            NotFoundLead = "Ingenting er publisert på denne adressen. Prøv ",\n' +
      '            NewestPosts = "de nyeste innleggene",\n' +
      '            NotFoundOr = " eller et ",\n' +
      '            SearchPath = "sok",\n' +
      '            SearchLink = "søk",\n' +
      '            SearchPosts = "Søk i innlegg",\n' +
      '            Minutes = count => $"{count} min lesetid",\n' +
      '            ReadNext = "Les videre",\n' +
      '            Tagged = "Merket",\n' +
      '            Tags = "Emneord",\n' +
      '            MadeWith = name => $"{name} er laget med Aronia.",\n' +
      '            Main = "Hovedmeny",\n' +
      '            Search = "Søk",\n' +
      '            Feed = "Straum",\n' +
      '            SearchFound = count => count == 1 ? "1 treff." : $"{count} treff.",\n' +
      '        },\n' +
      '        ["de"] = English with\n' +
      '        {\n' +
      '            PageNotFound = "Seite nicht gefunden",\n' +
      '            NotFoundLead = "Unter dieser Adresse ist nichts veröffentlicht. Versuchen Sie ",\n' +
      '            NewestPosts = "die neuesten Beiträge",\n' +
      '            NotFoundOr = " oder die ",\n' +
      '            SearchPath = "suche",\n' +
      '            SearchLink = "Suche",\n' +
      '            SearchPosts = "Beiträge durchsuchen",\n' +
      '            Search = "Suche",\n' +
      '        },\n',
  );
} else {
  replace(
    "web/src/words.ts",
    'const languages: Record<string, Words> = {\n  en,\n};\n',
    'const languages: Record<string, Words> = {\n' +
      '  en,\n' +
      '  nb: {\n' +
      '    ...en,\n' +
      '    pageNotFound: "Fant ikke siden",\n' +
      '    notFoundLead: "Ingenting er publisert på denne adressen. Prøv ",\n' +
      '    newestPosts: "de nyeste innleggene",\n' +
      '    notFoundOr: " eller et ",\n' +
      '    searchPath: "sok",\n' +
      '    searchLink: "søk",\n' +
      '    searchPosts: "Søk i innlegg",\n' +
      '    minutes: (count) => `${count} min lesetid`,\n' +
      '    readNext: "Les videre",\n' +
      '    tagged: "Merket",\n' +
      '    tags: "Emneord",\n' +
      '    madeWith: (name) => `${name} er laget med Aronia.`,\n' +
      '    main: "Hovedmeny",\n' +
      '    search: "Søk",\n' +
      '    feed: "Straum",\n' +
      '    searchFound: (count) => (count === 1 ? "1 treff." : `${count} treff.`),\n' +
      '  },\n' +
      '  de: {\n' +
      '    ...en,\n' +
      '    pageNotFound: "Seite nicht gefunden",\n' +
      '    notFoundLead: "Unter dieser Adresse ist nichts veröffentlicht. Versuchen Sie ",\n' +
      '    newestPosts: "die neuesten Beiträge",\n' +
      '    notFoundOr: " oder die ",\n' +
      '    searchPath: "suche",\n' +
      '    searchLink: "Suche",\n' +
      '    searchPosts: "Beiträge durchsuchen",\n' +
      '    search: "Suche",\n' +
      '  },\n' +
      '};\n',
  );
}
fs.writeFileSync(
  plan,
  'version: 1\n' +
    'namespace: 5d0f7a3e-2c81-4b6a-9e47-8b1f6c3d2a95\n' +
    'changeset:\n' +
    '  title: Second language for the blog\n' +
    'publish: true\n' +
    'steps:\n' +
    '  - create: page\n' +
    '    key: sok\n' +
    '    site: main\n' +
    '    locale: en\n' +
    '    parent: { $key: home }\n' +
    '    fields:\n' +
    '      slug: sok\n' +
    '      heading: Search landing\n' +
    '  - set: { $key: home }\n' +
    '    locale: nb\n' +
    '    fields:\n' +
    '      slug: home\n' +
    '      name: Loose Ends\n' +
    '      heading: Helgeprosjekter, ferdige eller ikke\n' +
    '      intro: Helst brød, hagebed, gamle stoler og lange turer.\n' +
    '  - set: { $key: kitchen }\n' +
    '    locale: nb\n' +
    '    fields:\n' +
    '      slug: kitchen\n' +
    '      heading: Kjøkken\n' +
    '      intro: Brød, suppe og ting som holder seg.\n' +
    '  - set: { $key: bread }\n' +
    '    locale: nb\n' +
    '    fields: { slug: bread, label: Brød }\n' +
    '  - set: { $key: winter }\n' +
    '    locale: nb\n' +
    '    fields: { slug: winter, label: Vinter }\n' +
    '  - set: { $key: beginners }\n' +
    '    locale: nb\n' +
    '    fields: { slug: beginners, label: Nybegynner }\n' +
    '  - set: { $key: autumn }\n' +
    '    locale: nb\n' +
    '    fields: { slug: autumn, label: Høst }\n' +
    '  - set: { $key: batch-cooking }\n' +
    '    locale: nb\n' +
    '    fields: { slug: batch-cooking, label: Matslaging }\n' +
    '  - set: { $key: loaf }\n' +
    '    locale: nb\n' +
    '    fields:\n' +
    '      slug: the-loaf-that-survives-a-busy-week\n' +
    '      heading: Loafen som holder en travel uke\n' +
    '      summary: En surdeig som venter på deg.\n' +
    '      body: { $markdown: "@texts/loaf.md" }\n' +
    '  - set: { $key: pumpkin }\n' +
    '    locale: nb\n' +
    '    fields:\n' +
    '      slug: three-soups-from-one-pumpkin\n' +
    '      heading: Tre supper av ett gresskar\n' +
    '      summary: Stek det én gang, og bruk det hele uken.\n' +
    '      body: { $markdown: "@texts/pumpkin.md" }\n',
);
NODE
}

pass_blog() {
  local frontend="$1" site="$WEB"
  [[ "$frontend" == razor ]] && site="$CMS"
  step "dotnet new aronia -n Acme.Blog --starter blog --frontend $frontend --skill: the blog starter"
  rm -rf "$WORK/$BLOG_DIR"
  local project="$WORK/$BLOG_DIR" file next image changeset token code blog="$ROOT/templates/Aronia.Templates/content/aronia/starters/blog"
  front_end_log_clean() {
    ! grep -qE '^\[web\].*("level":"error"|Error)' "$WORK/dev-blog.log" || { grep -E -A4 '^\[web\].*("level":"error"|Error)' "$WORK/dev-blog.log" | head -40 >&2; fail "the $frontend front end logged errors (blog) $1"; }
  }
  dotnet new aronia -n Acme.Blog --starter blog --frontend "$frontend" --storage "$STORAGE" --skill --cms-port "$CMS_PORT" --web-port "$WEB_PORT" -o "$project" --debug:custom-hive "$WORK/hive" >"$WORK/new-blog.log" 2>&1 || { cat "$WORK/new-blog.log" >&2; fail "dotnet new aronia --starter blog failed"; }
  for file in Acme.Blog.Model/Post.cs seed/files/loaf.jpg seed/texts/loaf.md .claude/skills/aronia/SKILL.md; do
    [[ -f "$project/$file" ]] || fail "the blog has no $file"
  done
  [[ ! -e "$project/starters" && ! -e "$project/web-astro" && ! -e "$project/web-shared" ]] || fail "the blog has the template's other folders"
  if [[ "$frontend" == razor ]]; then
    [[ -f "$project/Acme.Blog.Cms/Templates/PostTemplate.razor" && -f "$project/Acme.Blog.Cms/wwwroot/site.css" && ! -e "$project/web" ]] || fail "the Razor blog has the wrong files"
  elif [[ "$frontend" == none ]]; then
    [[ ! -e "$project/web" && ! -e "$project/Acme.Blog.Cms/App.razor" && ! -e "$project/Acme.Blog.Cms/wwwroot" ]] || fail "the blog without a front end has one"
  else
    [[ -f "$project/web/src/styles/site.css" && -f "$project/web/src/templates/index.ts" && ! -e "$project/Acme.Blog.Cms/App.razor" && ! -e "$project/Acme.Blog.Cms/wwwroot" ]] || fail "the $frontend blog has the wrong files"
    wire_npm "$project/web"
  fi
  ! grep -rq "BLOG_TEMPLATES" "$project/seed" || fail "the about page has a placeholder"
  cp "$WORK/nuget.config" "$project/nuget.config"
  (cd "$project" && dotnet tool restore) >>"$WORK/tool.log" 2>&1 || { cat "$WORK/tool.log" >&2; fail "dotnet tool restore failed (blog)"; }
  if [[ "${ARONIA_E2E_UPDATE:-}" == "1" ]]; then
    build_in "$project" "$WORK/build-blog-model.log" Acme.Blog.Model -nologo || { tail -40 "$WORK/build-blog-model.log" >&2; fail "the blog's model didn't build"; }
    for file in aronia.schema.json aronia.graphql; do sed 's/Acme\.Blog/AroniaStarter/g' "$project/Acme.Blog.Model/$file" >"$blog/AroniaStarter.Model/$file"; done
    build_retry "$ROOT" "$WORK/codegen-blog-update.log" dotnet run ${ARONIA_E2E_PREBUILT:+--no-build} --project src/Aronia.Cli -- codegen --manifest "$blog/AroniaStarter.Model/aronia.schema.json" --out "$blog/web-shared/src/aronia.gen.ts" \
      || { tail -40 "$WORK/codegen-blog-update.log" >&2; fail "codegen failed (blog)"; }
    ok "wrote the blog's aronia.schema.json, aronia.graphql and aronia.gen.ts into the template"
  fi
  build_in "$project" "$WORK/build-blog.log" Acme.Blog.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build-blog.log" >&2; fail "the blog didn't build"; }
  grep -q " 0 Warning(s)" "$WORK/build-blog.log" || { grep -i "warning" "$WORK/build-blog.log" | sort -u >&2; fail "the blog's build has warnings"; }
  ok "Acme.Blog builds with zero warnings, and the committed manifest is current"
  if [[ "$frontend" != razor && "$frontend" != none ]]; then
    if [[ "${ARONIA_E2E_UPDATE:-}" == "1" ]]; then cp "$blog/web-shared/src/aronia.gen.ts" "$project/web/src/"; fi
    (cd "$project" && dotnet aronia codegen --check) >"$WORK/codegen-blog.log" 2>&1 || { cat "$WORK/codegen-blog.log" >&2; fail "the blog's web/src/aronia.gen.ts isn't current"; }
    # The Astro production server trusts the Host header only for its allowed domains (astro.config.mjs): allow the
    # configured site origin and the production server's own port.
    (cd "$project/web" && npm install --no-audit --no-fund && npm run typecheck && ARONIA_ALLOWED_HOSTS="localhost:$WEB_PORT,localhost:$ASTRO_PROD_PORT" npm run build) >"$WORK/web-blog.log" 2>&1 || { tail -40 "$WORK/web-blog.log" >&2; fail "the $frontend blog didn't typecheck and build"; }
    ok "the $frontend front end typechecks and builds, with current types"
  fi
  if [[ "${ARONIA_E2E_SKIP_TESTS:-}" != "1" ]]; then
    build_retry "$project" "$WORK/test-blog.log" dotnet test Acme.Blog.Tests \
      || { tail -40 "$WORK/test-blog.log" >&2; fail "the blog's tests failed"; }
    ok "Acme.Blog.Tests passes"
  fi
  [[ "$frontend" != none ]] || return 0

  step "The blog ($frontend) under aronia dev: lists, a post, search, the feed"
  require_free_container "$BLOG_CONTAINER"
  BLOG_CONTAINER_MADE=1
  (cd "$project" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10255)) --text) >"$WORK/dev-blog.log" 2>&1 &
  DEV_PID=$!
  # Vite compiles on the first request. A poll that gives up on it is an aborted request, which the front end logs as an error.
  for _ in $(seq 1 1500); do
    code=0
    curl -fsS --max-time 60 -o "$WORK/blog.html" "$site/" 2>/dev/null || code=$?
    [[ $code != 28 ]] || fail "the $frontend blog's front page took more than a minute"
    if [[ $code == 0 ]] && grep -q "The loaf that survives" "$WORK/blog.html"; then break; fi
    kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev-blog.log" >&2; fail "aronia dev exited (blog)"; }
    sleep 0.2
  done
  expect_status 200 "$site/" "$WORK/blog.html"
  expect_contains "$WORK/blog.html" "<h1>Weekend projects, finished or not</h1>" "the front page is seeded"
  front_end_log_clean "after the front page was ready"
  grep -qE '<a [^>]*href="/about"[^>]*>About</a>' "$WORK/blog.html" || fail "the menu isn't the site's tree"
  ok "the menu is the site's tree"
  [[ "$(grep -o '<article class="post' "$WORK/blog.html" | wc -l)" == 7 && "$(grep -o 'class="post lead"' "$WORK/blog.html" | wc -l)" == 1 ]] || fail "the front page doesn't have seven posts, one of them the lead"
  grep -oE '<a [^>]*href="/tags/beginners"[^>]*>' "$WORK/blog.html" | grep 'class="s4"' | grep -q 'title="5 posts"' || { grep -o '<a class="s[^>]*>' "$WORK/blog.html" >&2; fail "the tag cloud doesn't count Beginners' posts"; }
  ok "the front page has a lead post, six more and the tag cloud with its counts"
  image="$(grep -oE "$CMS/[^\" ]*preset=photo[^\" ]*" "$WORK/blog.html" | sed -n 1p | sed 's/&amp;/\&/g')"
  [[ -n "$image" ]] && curl -fsS -o "$WORK/blog-image" -w '%{content_type}' "$image" | grep -q '^image/' || fail "a seeded photo isn't served ($image)"
  ok "the seeded photos are served in the preset's crop"
  expect_status 200 "$site/?page=2" "$WORK/blog-page2.html"
  [[ "$(grep -o '<article class="post' "$WORK/blog-page2.html" | wc -l)" == 3 ]] || fail "the front page's second page isn't the other three posts"
  expect_contains "$WORK/blog-page2.html" "/posts/a-bench-from-one-plank" "the second page has a post without a photo"
  grep -oE '<link [^>]*rel="canonical"[^>]*>' "$WORK/blog-page2.html" | grep -qF "href=\"$site/?page=2\"" || { grep -oE '<link [^>]*rel="canonical"[^>]*>' "$WORK/blog-page2.html" >&2; fail "page 2's canonical URL isn't its own"; }
  expect_contains "$WORK/blog-page2.html" "<title>Loose Ends, page 2</title>" "page 2's title names its page"
  grep -qF '?page=1' "$WORK/blog-page2.html" && fail "page 2 links to ?page=1"
  expect_status 200 "$site/?page=1" "$WORK/blog-page1.html"
  grep -oE '<link [^>]*rel="canonical"[^>]*>' "$WORK/blog-page1.html" | grep -qF "href=\"$site/\"" || { grep -oE '<link [^>]*rel="canonical"[^>]*>' "$WORK/blog-page1.html" >&2; fail "?page=1's canonical URL isn't the page's own"; }
  expect_contains "$WORK/blog-page1.html" "<title>Loose Ends</title>" "?page=1 has the page's own title"
  expect_pager "$WORK/blog.html" '[1] | 2 -> /?page=2 | Next -> /?page=2'
  expect_pager "$WORK/blog-page2.html" 'Previous -> / | 1 -> / | [2]'
  expect_status 200 "$site/?page=3&page=2" "$WORK/blog-repeat.html"
  [[ "$(grep -o '<article class="post' "$WORK/blog-repeat.html" | wc -l)" == 3 ]] || fail "a repeated ?page= doesn't use the last value"
  for bad in 0 -1 abc '' 02 +2 2.0 3 99999999999 1112 1113; do
    expect_status 404 "$site/?page=$bad" "$WORK/blog-bad-page.html"
  done
  expect_status 404 "$site/?page=2&page=abc" "$WORK/blog-repeat-bad.html"
  expect_status 200 "$site/about?page=abc" "$WORK/blog-about.html"
  ok "numbered pages: 7 and 3 posts, canonical and title per page, and bad pages are 404s"
  expect_status 200 "$site/posts/the-loaf-that-survives-a-busy-week" "$WORK/blog-post.html"
  # Without scripts (TanStack Start sends what it loaded in one too) and React's comments between texts: what is rendered.
  perl -0pe 's/<script\b.*?<\/script>//gs; s/<!-- -->//g' "$WORK/blog-post.html" >"$WORK/blog-post-text.html"
  expect_contains "$WORK/blog-post-text.html" "500 g strong flour" "a post renders, with the box in its text"
  expect_contains "$WORK/blog-post-text.html" "alt=\"Flour-dusted loaves in a basket\"" "its photo has its text alternative"
  expect_contains "$WORK/blog-post-text.html" "<figcaption>Photo: Markus Spiske, StockSnap</figcaption>" "and its credit"
  expect_contains "$WORK/blog-post.html" "\"@type\":\"BlogPosting\"" "its head has its structured data"
  for tag in 'property="og:image" content="http[^"]*preset=photo' 'property="og:image:alt" content="Flour-dusted loaves in a basket"' 'property="og:image:width" content="[1-9]' 'property="og:image:height" content="[1-9]' 'name="twitter:card" content="summary_large_image"'; do
    grep -qE "<meta $tag" "$WORK/blog-post.html" || { grep -oE '<meta [^>]*>' "$WORK/blog-post.html" >&2; fail "the post's photo isn't its share image ($tag)"; }
  done
  expect_contains "$WORK/blog-post-text.html" "/posts/three-soups-from-one-pumpkin" "its category's other post is under Read next"
  expect_status 200 "$site/kitchen" "$WORK/blog-category.html"
  [[ "$(grep -o '<article class="post' "$WORK/blog-category.html" | wc -l)" == 2 ]] || fail "the category doesn't list its two posts"
  ! grep -qF 'aria-label="Pages"' "$WORK/blog-category.html" || fail "a category that fits on one page has a pager"
  expect_status 200 "$site/tags/walks" "$WORK/blog-tag.html"
  [[ "$(grep -o '<article class="post' "$WORK/blog-tag.html" | wc -l)" == 3 ]] || fail "the tag doesn't list its three posts"
  ok "a category and a tag list their own posts"
  for _ in $(seq 1 300); do expect_status 200 "$site/search?q=sourdough" "$WORK/blog-search.html"; grep -q "1 post found" "$WORK/blog-search.html" && break; sleep 0.2; done
  expect_contains "$WORK/blog-search.html" "/posts/the-loaf-that-survives-a-busy-week" "search finds a post by its text"
  expect_status 200 "$site/search" "$WORK/blog-search-empty.html"
  expect_status 200 "$site/search?q=%00" "$WORK/blog-search-nul.html"
  expect_status 200 "$site/search?q=$(printf 'a%.0s' $(seq 1 99))%F0%9F%8D%9E" "$WORK/blog-search-long.html"
  expect_contains "$WORK/blog-search-long.html" "Nothing matches that" "a search no form sends finds nothing, and doesn't fail"
  expect_status 200 "$site/about" "$WORK/blog-about.html"
  expect_status 404 "$site/no-such-page" "$WORK/blog-missing.html"
  expect_contains "$WORK/blog-missing.html" "<h1>Page not found</h1>" "a missing path is a 404 rendered by NotFoundPage"
  expect_status 200 "$site/feed.xml" "$WORK/blog-feed.xml"
  [[ "$(grep -o "<item>" "$WORK/blog-feed.xml" | wc -l)" == 10 ]] || fail "the feed doesn't have the ten posts"
  expect_contains "$WORK/blog-feed.xml" "<link>$site/posts/the-loaf-that-survives-a-busy-week</link>" "the feed has the posts, with absolute links"
  (cd "$project" && dotnet aronia login) >"$WORK/login-blog.json" || fail "aronia login failed (blog)"
  file="$(curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/posts/a-bench-from-one-plank" | json '$.entry.id')"
  changeset="$(cd "$project" && dotnet aronia cs new "Blog preview" | json '$.data.id ?? $.data.changeset.id')"
  (cd "$project" && dotnet aronia set "$file" summary="A drafted summary." --changeset "$changeset") >/dev/null
  token="$(cd "$project" && dotnet aronia cs preview "$changeset" | json '$.data.token')"
  curl -fsS -o "$WORK/blog-preview.html" -H "Cookie: aronia_preview=$token" "$site/workshop"
  grep -qE "data-aronia=\"$file:en:summary\"[^>]*>A drafted summary\." "$WORK/blog-preview.html" || { grep -o '<p class="no-image.*' "$WORK/blog-preview.html" | head -2 >&2; fail "in preview a list doesn't show the draft with editable attributes"; }
  curl -fsS -o "$WORK/blog-preview-post.html" -H "Cookie: aronia_preview=$token" "$site/posts/a-bench-from-one-plank"
  grep -qE "<h2 [^>]*data-aronia=[^>]*>What you need" "$WORK/blog-preview-post.html" || fail "in preview the box in a post's text has no editable attributes"
  ok "in preview a list shows the draft, and a post's box can be edited on the page"
  local react=false
  [[ "$frontend" == tanstack ]] && react=true
  local blog_pages='{"/":"Weekend projects, finished or not","/posts/the-loaf-that-survives-a-busy-week":"The loaf that survives a busy week","/kitchen":"Kitchen","/search?q=sourdough":"Search","/no-such-page":"Page not found"}'
  local blog_preview='{"cms":"'"$CMS"'","token":"'"$token"'","path":"/posts/a-bench-from-one-plank","h1":"A bench from one plank"}'
  in_browser '{"label":"the '"$frontend"' blog under aronia dev","site":"'"$site"'","strict":false,"react":'"$react"',"pages":'"$blog_pages"',"pager":"/","preview":'"$blog_preview"'}'
  front_end_log_clean "after the browser check"
  check_blog_skills
  step "The blog ($frontend) with 79 posts: nine numbered pages"
  local garden plan confirm
  garden="$(curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/garden" | json '$.entry.id')"
  [[ -n "$garden" ]] || fail "the garden category has no id"
  plan="$WORK/blog-garden-posts.yaml"
  node -e '
const fs = require("fs");
const [id, out] = process.argv.slice(1);
let yaml = "version: 1\nnamespace: 8c2f6a1d-3b4e-4f5a-9c7d-2e1f0a3b4c5d\nchangeset:\n  title: More posts for the blog\x27s pages\npublish: true\nsteps:\n";
for (let n = 1; n <= 69; n++) {
  const day = new Date(Date.UTC(2025, 0, n)).toISOString().slice(0, 10);
  yaml += "  - create: post\n    key: garden-" + n + "\n    site: main\n    locale: en\n    fields:\n      slug: garden-notes-" + n + "\n      heading: Garden notes " + n + "\n      summary: A note from the garden, number " + n + ".\n      publishedOn: \"" + day + "\"\n      category: { id: \"" + id + "\" }\n";
}
fs.writeFileSync(out, yaml);
' "$garden" "$plan"
  if ! (cd "$project" && dotnet aronia apply "$plan") >"$WORK/blog-garden-apply.json" 2>"$WORK/blog-garden-apply.log"; then
    confirm="$(json '$.error.details.confirmToken' <"$WORK/blog-garden-apply.json")" || true
    [[ -n "$confirm" && "$confirm" != "null" && "$confirm" != "undefined" ]] || { cat "$WORK/blog-garden-apply.json" "$WORK/blog-garden-apply.log" >&2; fail "the garden posts weren't applied, and no confirm token was given"; }
    (cd "$project" && dotnet aronia apply "$plan" --confirm "$confirm") >"$WORK/blog-garden-apply.json" 2>"$WORK/blog-garden-apply.log" || { cat "$WORK/blog-garden-apply.json" "$WORK/blog-garden-apply.log" >&2; fail "the garden posts weren't applied"; }
  fi
  ok "69 more posts were applied in Garden"

  # The front page has 79 posts: 7 on page 1 and 8 pages of 9, nine pages in all.
  local page1='[1] | 2 -> /?page=2 | … | 9 -> /?page=9 | Next -> /?page=2'
  local page5='Previous -> /?page=4 | 1 -> / | … | 4 -> /?page=4 | [5] | 6 -> /?page=6 | … | 9 -> /?page=9 | Next -> /?page=6'
  local page9='Previous -> /?page=8 | 1 -> / | … | 8 -> /?page=8 | [9]'
  expect_status 200 "$site/" "$WORK/blog-page1.html" "$WORK/blog-page1.headers"
  expect_status 200 "$site/?page=2" "$WORK/blog-page2-all.html"
  expect_status 200 "$site/?page=5" "$WORK/blog-page5.html"
  expect_status 200 "$site/?page=9" "$WORK/blog-page9.html" "$WORK/blog-page9.headers"
  expect_status 404 "$site/?page=10" "$WORK/blog-page10.html" "$WORK/blog-page10.headers"
  expect_status 404 "$site/?page=2000" "$WORK/blog-too-far.html"
  expect_status 404 "$site/?page=1112" "$WORK/blog-page1112.html" "$WORK/blog-page1112.headers"
  expect_status 404 "$site/?page=1113" "$WORK/blog-page1113.html" "$WORK/blog-page1113.headers"
  [[ "$(grep -o '<article class="post' "$WORK/blog-page1.html" | wc -l)" == 7 && "$(grep -o 'class="post lead"' "$WORK/blog-page1.html" | wc -l)" == 1 ]] || fail "the front page's first page doesn't have seven posts, one of them the lead"
  [[ "$(grep -o '<article class="post' "$WORK/blog-page2-all.html" | wc -l)" == 9 ]] || fail "the front page's second page isn't nine posts"
  [[ "$(grep -o '<article class="post' "$WORK/blog-page5.html" | wc -l)" == 9 ]] || fail "the front page's fifth page isn't nine posts"
  [[ "$(grep -o '<article class="post' "$WORK/blog-page9.html" | wc -l)" == 9 ]] || fail "the front page's ninth page isn't nine posts"
  expect_contains "$WORK/blog-page9.html" "<title>Loose Ends, page 9</title>" "page 9's title names its page"
  expect_pager "$WORK/blog-page1.html" "$page1"
  expect_pager "$WORK/blog-page5.html" "$page5"
  expect_pager "$WORK/blog-page9.html" "$page9"
  grep -qi '^cache-tag:.*l:main:post:en' "$WORK/blog-page9.headers" || { cat "$WORK/blog-page9.headers" >&2; fail "page 9's answer doesn't carry the list's cache tag"; }
  grep -qi '^cache-tag:.*l:main:post:en' "$WORK/blog-page10.headers" || { cat "$WORK/blog-page10.headers" >&2; fail "the 404 for a page past the end doesn't carry the list's cache tag"; }
  grep -qi '^cache-tag:.*l:main:post:en' "$WORK/blog-page1112.headers" || { cat "$WORK/blog-page1112.headers" >&2; fail "page 1112, within the offset limit, doesn't carry the list's cache tag"; }
  ok "the front page's 79 posts make nine pages, and the 404 keeps the list's cache tag at the offset boundary"
  # Garden has 71 posts (2 seeded and 69 applied): 9 on page 1 without a lead, 8 on page 8, and page 9 is 404.
  expect_status 200 "$site/garden" "$WORK/blog-garden.html"
  expect_status 200 "$site/garden?page=8" "$WORK/blog-garden8.html"
  expect_status 404 "$site/garden?page=9" "$WORK/blog-garden9.html"
  [[ "$(grep -o '<article class="post' "$WORK/blog-garden.html" | wc -l)" == 9 ]] || fail "Garden's first page isn't nine posts"
  ! grep -qF 'class="post lead"' "$WORK/blog-garden.html" || fail "Garden's first page has a lead post"
  [[ "$(grep -o '<article class="post' "$WORK/blog-garden8.html" | wc -l)" == 8 ]] || fail "Garden's last page isn't eight posts"
  expect_pager "$WORK/blog-garden8.html" 'Previous -> /garden?page=7 | 1 -> /garden | … | 7 -> /garden?page=7 | [8]'
  ok "Garden's 71 posts make eight pages without a lead"
  if [[ "$frontend" != razor ]]; then
    # The built server (npm start) keeps a page cache, which a publish purges for the lists a post is in.
    local prod="http://localhost:$ASTRO_PROD_PORT" secret server stub
    (cd "$project" && dotnet aronia webhooks create production --url "$prod/__aronia/revalidate" --kind revalidate) >"$WORK/blog-webhook.json"
    secret="$(json '$.data.secret' <"$WORK/blog-webhook.json")"
    server=(node ./dist/server/entry.mjs)
    [[ "$frontend" == tanstack ]] && server=("${TANSTACK_SERVER[@]}")
    refuses_without_url "the built $frontend blog" "$project/web" "${server[@]}"
    (cd "$project/web" && exec env NODE_ENV=production HOST=localhost PORT="$ASTRO_PROD_PORT" ARONIA_URL="$CMS" ARONIA_REVALIDATE_SECRET="$secret" "${server[@]}") >"$WORK/blog-production.log" 2>&1 &
    ASTRO_PROD_PID=$!
    for _ in $(seq 1 60); do curl -fsS --max-time 3 -o /dev/null "$prod/workshop" 2>/dev/null && break; kill -0 "$ASTRO_PROD_PID" 2>/dev/null || { tail -30 "$WORK/blog-production.log" >&2; fail "the blog's production server exited"; }; sleep 0.5; done
    curl -fsS -D "$WORK/blog-prod.headers" -o "$WORK/blog-prod.html" "$prod/workshop" || { tail -30 "$WORK/blog-production.log" >&2; fail "the blog's production server doesn't answer"; }
    grep -qi "^x-aronia-cache: hit" "$WORK/blog-prod.headers" || { cat "$WORK/blog-prod.headers" >&2; fail "the blog's production server doesn't cache a category"; }
    curl -fsS -D "$WORK/blog-prod-feed-forged.headers" -o "$WORK/blog-prod-feed-forged.xml" -H "Host: other.example" "$prod/feed.xml?z=1"
    grep -qi '^cache-control:.*no-store' "$WORK/blog-prod-feed-forged.headers" || { cat "$WORK/blog-prod-feed-forged.headers" >&2; fail "the feed on a host outside the site's origins isn't no-store"; }
    ! grep -q "other.example" "$WORK/blog-prod-feed-forged.xml" || fail "the feed on another host links that host"
    ok "the feed on a host outside the site's origins is no-store"
    # The built server listens on its own port while the site's configured origin is the dev front end's: name the
    # configured origin in Host, as a reverse proxy would, so this is a request to a known origin.
    curl -fsS -D "$WORK/blog-prod-feed.headers" -o "$WORK/blog-prod-feed.xml" -H "Host: localhost:$WEB_PORT" "$prod/feed.xml?z=2"
    grep -qi '^cache-control:.*public.*max-age' "$WORK/blog-prod-feed.headers" || { cat "$WORK/blog-prod-feed.headers" >&2; fail "the feed on the site's configured origin isn't cacheable"; }
    ! grep -q "other.example" "$WORK/blog-prod-feed.xml" || fail "the feed was cached with another request's host in its links"
    ok "the feed on the site's configured origin is cacheable"
    in_browser '{"label":"the built '"$frontend"' blog","site":"'"$prod"'","react":'"$react"',"pages":'"$blog_pages"',"pager":"/","preview":'"$blog_preview"',"click":{"href":"/about","h1":"About","soft":'"$react"'}}'
    file="$(cd "$project" && dotnet aronia cs publish "$changeset" 2>/dev/null | json '$.error.details.confirmToken')" || true
    (cd "$project" && dotnet aronia cs publish "$changeset" --confirm "$file") >/dev/null
    for _ in $(seq 1 60); do curl -fsS --max-time 3 -o "$WORK/blog-prod.html" "$prod/workshop" && grep -q ">A drafted summary.<" "$WORK/blog-prod.html" && break; sleep 0.5; done
    expect_contains "$WORK/blog-prod.html" ">A drafted summary.<" "the production server caches a category, and publishing a post purges it"
    stop_pid "the blog's production server" "$ASTRO_PROD_PID"
    # Before anything is published there is no tree, which every page's menu is read from: a CMS that has nothing yet.
    ASTRO_PROD_PID=""
    free_after "the blog's production server" "$ASTRO_PROD_PORT"
    node -e 'require("http").createServer((q, r) => { r.writeHead(404, { "content-type": "application/problem+json" }); r.end(JSON.stringify({ title: "Not found", status: 404, code: "not_found" })); }).listen(+process.argv[1], "localhost"); setTimeout(() => process.exit(), 60000)' "$((ASTRO_PROD_PORT + 1))" &
    stub=$!
    (cd "$project/web" && exec env NODE_ENV=production HOST=localhost PORT="$ASTRO_PROD_PORT" ARONIA_URL="http://localhost:$((ASTRO_PROD_PORT + 1))" "${server[@]}") >"$WORK/blog-production.log" 2>&1 &
    ASTRO_PROD_PID=$!
    for _ in $(seq 1 60); do curl -sS --max-time 3 -o /dev/null "$prod/" 2>/dev/null && break; sleep 0.5; done
    expect_status 404 "$prod/" "$WORK/blog-empty.html"
    expect_contains "$WORK/blog-empty.html" "<h1>Page not found</h1>" "before anything is published the front page is the 404 page"
    # And then a CMS that can't be reached: the error page reads nothing, so it still has its words.
    stop_pid "the blog's empty-CMS stub" "$stub"
    expect_status 500 "$prod/about" "$WORK/blog-unreachable.html"
    expect_contains "$WORK/blog-unreachable.html" "Something went wrong" "with the CMS out of reach the blog shows its error page"
    stop_pid "the blog's production server" "$ASTRO_PROD_PID"
    ASTRO_PROD_PID=""
    free_after "the blog's servers" "$ASTRO_PROD_PORT" "$((ASTRO_PROD_PORT + 1))"
  fi
  # A second language: add the locales, an nb block of words and two nb posts, then run the blog again and check
  # that its pages use the new words and that a locale without a block falls back to English.
  step "The blog ($frontend) with a second language"
  stop_pid "the blog's dev server" "$DEV_PID"
  DEV_PID=""
  free_after "the blog's dev server" "$CMS_PORT" "$WEB_PORT"
  local second_language="$project/seed/second-language.yaml"
  add_second_language "$project" "$frontend" "$second_language"
  build_in "$project" "$WORK/build-blog-model-nb.log" Acme.Blog.Model -nologo || { tail -40 "$WORK/build-blog-model-nb.log" >&2; fail "the blog's model with a second language didn't build"; }
  if [[ "$frontend" != razor ]]; then
    (cd "$project" && dotnet aronia codegen) >"$WORK/codegen-blog-nb.log" 2>&1 || { cat "$WORK/codegen-blog-nb.log" >&2; fail "codegen failed for the blog with a second language"; }
  fi
  build_in "$project" "$WORK/build-blog-nb.log" Acme.Blog.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build-blog-nb.log" >&2; fail "the blog with a second language didn't build"; }
  (cd "$project" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10255)) --text) >"$WORK/dev-blog-nb.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    code=0
    curl -fsS --max-time 60 -o "$WORK/blog-nb.html" "$site/" 2>/dev/null || code=$?
    [[ $code != 28 ]] || fail "the $frontend blog's second-language host took more than a minute"
    if [[ $code == 0 ]] && grep -q "The loaf that survives" "$WORK/blog-nb.html"; then break; fi
    kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev-blog-nb.log" >&2; fail "aronia dev exited (blog, second language)"; }
    sleep 0.2
  done
  expect_status 200 "$site/" "$WORK/blog-nb.html"
  if ! (cd "$project" && dotnet aronia apply "$second_language") >"$WORK/blog-second-language-apply.json" 2>"$WORK/blog-second-language-apply.log"; then
    confirm="$(json '$.error.details.confirmToken' <"$WORK/blog-second-language-apply.json")" || true
    [[ -n "$confirm" && "$confirm" != "null" && "$confirm" != "undefined" ]] || { cat "$WORK/blog-second-language-apply.json" "$WORK/blog-second-language-apply.log" >&2; fail "the second language's posts weren't applied, and no confirm token was given"; }
    (cd "$project" && dotnet aronia apply "$second_language" --confirm "$confirm") >"$WORK/blog-second-language-apply.json" 2>"$WORK/blog-second-language-apply.log" || { cat "$WORK/blog-second-language-apply.json" "$WORK/blog-second-language-apply.log" >&2; fail "the second language's posts weren't applied"; }
  fi
  expect_status 404 "$site/nb/no-such-page" "$WORK/blog-missing-nb.html"
  expect_contains "$WORK/blog-missing-nb.html" 'lang="nb"' "the 404 page's document is in the address's language"
  expect_contains "$WORK/blog-missing-nb.html" "<h1>Fant ikke siden</h1>" "the 404 page has the second language's words"
  expect_contains "$WORK/blog-missing-nb.html" '<a href="/nb">de nyeste innleggene</a>' "the 404 page links to the language's front page"
  expect_contains "$WORK/blog-missing-nb.html" '<a href="/nb/sok">søk</a>' "the 404 page links to the language's search page"
  expect_contains "$WORK/blog-missing-nb.html" 'href="/nb/sok"' "the 404 page header links to the language's search page"
  expect_status 404 "$site/nb/search" "$WORK/blog-missing-nb-search.html"
  expect_status 404 "$site/en/sok" "$WORK/blog-missing-en-sok.html"
  expect_status 404 "$site/de/no-such-page" "$WORK/blog-missing-de.html"
  expect_contains "$WORK/blog-missing-de.html" "<h1>Seite nicht gefunden</h1>" "the 404 page has the German words"
  ! grep -qF 'href="/suche"' "$WORK/blog-missing-de.html" || fail "a language without a front page links to its search page"
  ! grep -qF '>Suche</a>' "$WORK/blog-missing-de.html" || fail "a language without a front page has a search link"
  ok "a language without a front page has no search link"
  expect_status 404 "$site/fr/no-such-page" "$WORK/blog-missing-fr.html"
  expect_contains "$WORK/blog-missing-fr.html" "<h1>Page not found</h1>" "a language without a words block falls back to English"
  expect_status 200 "$site/nb/posts/the-loaf-that-survives-a-busy-week" "$WORK/blog-post-nb.html"
  expect_contains "$WORK/blog-post-nb.html" 'lang="nb"' "a post's document is in the page's language"
  expect_contains "$WORK/blog-post-nb.html" 'href="/nb/sok"' "the post's header links to the language's search page"
  grep -qE '<link[^>]*href="/nb/feed\.xml"' "$WORK/blog-post-nb.html" || fail "a Norwegian page's head doesn't link to its feed"
  expect_contains "$WORK/blog-post-nb.html" '<a href="/nb/feed.xml">Straum</a>' "a Norwegian page's footer links to its feed"
  perl -0pe 's/<script\b.*?<\/script>//gs; s/<!-- -->//g' "$WORK/blog-post-nb.html" >"$WORK/blog-post-nb-text.html"
  expect_contains "$WORK/blog-post-nb-text.html" "min lesetid" "a post's minutes are in the page's language"
  expect_contains "$WORK/blog-post-nb-text.html" "Les videre" "its next posts are in the page's language"
  expect_contains "$WORK/blog-post-nb-text.html" "Merket" "its tags are in the page's language"
  expect_contains "$WORK/blog-post-nb-text.html" "Hovedmeny" "the menu's label is in the page's language"
  expect_contains "$WORK/blog-post-nb-text.html" "er laget med Aronia." "the footer is in the page's language"
  expect_status 200 "$site/nb" "$WORK/blog-front-nb.html"
  expect_contains "$WORK/blog-front-nb.html" "<h1>Helgeprosjekter, ferdige eller ikke</h1>" "the Norwegian front page has its heading"
  expect_contains "$WORK/blog-front-nb.html" 'href="/nb/posts/the-loaf-that-survives-a-busy-week"' "the Norwegian front page links its post"
  expect_contains "$WORK/blog-front-nb.html" "Loafen som holder en travel uke" "the Norwegian front page titles its post"
  expect_status 200 "$site/nb/kitchen" "$WORK/blog-category-nb.html"
  expect_contains "$WORK/blog-category-nb.html" "<h1>Kjøkken</h1>" "the Norwegian category has its heading"
  expect_contains "$WORK/blog-category-nb.html" 'href="/nb/posts/the-loaf-that-survives-a-busy-week"' "the Norwegian category links its post"
  expect_status 200 "$site/nb/tags/bread" "$WORK/blog-tag-nb.html"
  expect_contains "$WORK/blog-tag-nb.html" "<h1>Brød</h1>" "the Norwegian tag has its heading"
  expect_contains "$WORK/blog-tag-nb.html" 'href="/nb/posts/the-loaf-that-survives-a-busy-week"' "the Norwegian tag links its post"
  for _ in $(seq 1 300); do expect_status 200 "$site/nb/sok?q=sourdough" "$WORK/blog-search-nb.html" "$WORK/blog-search-nb.headers"; grep -qF 'href="/nb/posts/the-loaf-that-survives-a-busy-week"' "$WORK/blog-search-nb.html" && break; sleep 0.2; done
  expect_contains "$WORK/blog-search-nb.html" 'lang="nb"' "the search page's document is in its language"
  expect_contains "$WORK/blog-search-nb.html" "<h1>Søk</h1>" "the search page has the second language's words"
  expect_contains "$WORK/blog-search-nb.html" 'action="/nb/sok"' "the search form points to itself"
  expect_contains "$WORK/blog-search-nb.html" 'aria-label="Søk i innlegg"' "the search field has the second language's label"
  expect_contains "$WORK/blog-search-nb.html" 'href="/nb/posts/the-loaf-that-survives-a-busy-week"' "the second language's search finds its post"
  expect_contains "$WORK/blog-search-nb.html" "<p role=\"status\">1 treff.</p>" "the search page counts in the second language"
  grep -qE '<meta[^>]*name="robots"[^>]*content="noindex"' "$WORK/blog-search-nb.html" || fail "the second language's search is not noindex"
  ok "the second language's search page is noindex"
  ! grep -qF 'hreflang=' "$WORK/blog-search-nb.html" || fail "the search page has hreflang alternates"
  ! grep -qF 'rel="canonical"' "$WORK/blog-search-nb.html" || fail "the search page has a canonical link"
  ok "the search page has no alternates or canonical link"
  grep -qi '^cache-control:.*no-store' "$WORK/blog-search-nb.headers" || { cat "$WORK/blog-search-nb.headers" >&2; fail "the second language's search page is cacheable"; }
  ok "the second language's search page is no-store"
  [[ "$(curl -sS --max-time 5 --head -o /dev/null -w '%{http_code}' "$site/nb/sok?q=sourdough")" == "200" ]] || fail "HEAD on the second language's search didn't answer 200"
  ok "HEAD on the second language's search answers 200"
  ! grep -qF 'href="/posts/the-loaf-that-survives-a-busy-week"' "$WORK/blog-search-nb.html" || fail "the second language's search links an English post"
  grep -qE '<link[^>]*href="/nb/feed\.xml"' "$WORK/blog-search-nb.html" || fail "the search page's head doesn't link to its feed"
  expect_status 200 "$site/search?q=sourdough" "$WORK/blog-search-en-multi.html" "$WORK/blog-search-en-multi.headers"
  expect_contains "$WORK/blog-search-en-multi.html" 'action="/search"' "the default language's search keeps its address"
  expect_contains "$WORK/blog-search-en-multi.html" 'href="/posts/the-loaf-that-survives-a-busy-week"' "the default language's search finds its post"
  grep -qi '^cache-control:.*no-store' "$WORK/blog-search-en-multi.headers" || { cat "$WORK/blog-search-en-multi.headers" >&2; fail "the default language's search page is cacheable"; }
  ok "the default language's search page is no-store"
  expect_status 404 "$site/de/search?q=sourdough" "$WORK/blog-search-de.html"
  ok "a language with its own search word has no search at /de/search"
  expect_status 200 "$site/nb/feed.xml" "$WORK/blog-feed-nb.xml"
  expect_contains "$WORK/blog-feed-nb.xml" "<title>Loafen som holder en travel uke</title>" "the second language's feed has its post"
  expect_contains "$WORK/blog-feed-nb.xml" "<link>$site/nb/posts/the-loaf-that-survives-a-busy-week</link>" "the second language's feed links its post"
  expect_contains "$WORK/blog-feed-nb.xml" "<description>Helst brød, hagebed, gamle stoler og lange turer.</description>" "the second language's feed has its description"
  ! grep -qF "<link>$site/posts/the-loaf-that-survives-a-busy-week</link>" "$WORK/blog-feed-nb.xml" || fail "the second language's feed has an English post"
  expect_status 200 "$site/feed.xml" "$WORK/blog-feed-en-multi.xml"
  expect_contains "$WORK/blog-feed-en-multi.xml" "<link>$site/posts/the-loaf-that-survives-a-busy-week</link>" "the default language's feed keeps its address"
  ok "a second language's words and search show on its pages, its feed has its posts, and a language without a block falls back to English"
  if [[ "$frontend" == tanstack ]]; then
    in_browser '{"label":"the tanstack blog moving between languages","site":"'"$site"'","strict":false,"react":true,"pages":{"/nb":"Helgeprosjekter, ferdige eller ikke"},"move":{"from":"/nb","to":"/","h1":"Weekend projects, finished or not","before":{"lang":"nb","brand":"/nb","search":"/nb/sok","feed":"/nb/feed.xml","headFeed":"/nb/feed.xml"},"expect":{"lang":"en","brand":"/","search":"/search","feed":"/feed.xml","headFeed":"/feed.xml"}}}'
  fi
  # A host for each language: each language's search answers only on its own host, so /sok on the English host reaches
  # the page there. de has words of its own and no front page: its search still answers, at /search on the web front
  # ends (which don't redirect when there is no front page to put the search under) and at /suche on Razor.
  step "The blog ($frontend) with a host for each language"
  local hosts_port="$CMS_PORT"
  [[ "$frontend" == razor ]] || hosts_port="$WEB_PORT"
  stop_pid "the blog's dev server" "$DEV_PID"
  DEV_PID=""
  free_after "the blog's dev server" "$CMS_PORT" "$WEB_PORT"
  sed -i 's/UrlStrategy = UrlStrategy.LocalePrefixExceptDefault/UrlStrategy = UrlStrategy.HostPerLocale/' "$project/Acme.Blog.Model/StarterModel.cs"
  build_in "$project" "$WORK/build-blog-model-hosts.log" Acme.Blog.Model -nologo || { tail -40 "$WORK/build-blog-model-hosts.log" >&2; fail "the blog's model with a host for each language didn't build"; }
  if [[ "$frontend" != razor ]]; then
    (cd "$project" && dotnet aronia codegen) >"$WORK/codegen-blog-hosts.log" 2>&1 || { cat "$WORK/codegen-blog-hosts.log" >&2; fail "codegen failed for the blog with a host for each language"; }
  fi
  build_in "$project" "$WORK/build-blog-hosts.log" Acme.Blog.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build-blog-hosts.log" >&2; fail "the blog with a host for each language didn't build"; }
  (cd "$project" && exec env "Aronia__Sites__main__Locales__nb__Origin=http://nb.localhost:$hosts_port" "Aronia__Sites__main__Locales__de__Origin=http://de.localhost:$hosts_port" dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10255)) --text) >"$WORK/dev-blog-hosts.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    code=0
    curl -fsS --max-time 60 -o "$WORK/blog-hosts.html" "$site/" 2>/dev/null || code=$?
    [[ $code != 28 ]] || fail "the $frontend blog's per-host front page took more than a minute"
    if [[ $code == 0 ]] && grep -q "The loaf that survives" "$WORK/blog-hosts.html"; then break; fi
    kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev-blog-hosts.log" >&2; fail "aronia dev exited (blog, host per language)"; }
    sleep 0.2
  done
  expect_status 200 "$site/" "$WORK/blog-hosts.html"
  expect_contains "$WORK/blog-hosts.html" "<h1>Weekend projects, finished or not</h1>" "the English front page answers on the English host"
  expect_status 200 "$site/search" "$WORK/blog-hosts-en-search.html"
  expect_contains "$WORK/blog-hosts-en-search.html" "<h1>Search</h1>" "the English search answers on the English host"
  expect_status 200 "$site/sok" "$WORK/blog-hosts-en-sok.html"
  expect_contains "$WORK/blog-hosts-en-sok.html" "<h1>Search landing</h1>" "a page at /sok is reachable on the English host"
  code="$(curl -sS --max-time 5 -H "Host: nb.localhost:$hosts_port" -o "$WORK/blog-hosts-nb-front.html" -w '%{http_code}' "$site/")"
  [[ "$code" == "200" ]] || { head -c 2000 "$WORK/blog-hosts-nb-front.html" >&2; fail "the Norwegian front page on the Norwegian host answered $code, not 200"; }
  sed -i -E 's/ data-astro-source-(file|loc)="[^"]*"//g' "$WORK/blog-hosts-nb-front.html"
  expect_contains "$WORK/blog-hosts-nb-front.html" "<h1>Helgeprosjekter, ferdige eller ikke</h1>" "the Norwegian front page answers on the Norwegian host"
  code="$(curl -sS --max-time 5 -H "Host: nb.localhost:$hosts_port" -o "$WORK/blog-hosts-nb-search.html" -w '%{http_code}' "$site/sok")"
  [[ "$code" == "200" ]] || { head -c 2000 "$WORK/blog-hosts-nb-search.html" >&2; fail "the Norwegian search on the Norwegian host answered $code, not 200"; }
  sed -i -E 's/ data-astro-source-(file|loc)="[^"]*"//g' "$WORK/blog-hosts-nb-search.html"
  expect_contains "$WORK/blog-hosts-nb-search.html" "<h1>Søk</h1>" "the Norwegian search answers on the Norwegian host"
  if [[ "$frontend" == razor ]]; then
    code="$(curl -sS --max-time 5 -H "Host: nb.localhost:$hosts_port" -o "$WORK/blog-hosts-nb-search-en.html" -w '%{http_code}' "$site/search")"
    [[ "$code" == "404" ]] || { head -c 2000 "$WORK/blog-hosts-nb-search-en.html" >&2; fail "the English search on the Norwegian host answered $code, not 404"; }
    ok "each language's search answers on its own host only"
  fi
  code="$(curl -sS --max-time 5 -H "Host: de.localhost:$hosts_port" -o "$WORK/blog-hosts-de-front.html" -w '%{http_code}' "$site/")"
  [[ "$code" == "404" ]] || { head -c 2000 "$WORK/blog-hosts-de-front.html" >&2; fail "the German front page on the German host answered $code, not 404"; }
  sed -i -E 's/ data-astro-source-(file|loc)="[^"]*"//g' "$WORK/blog-hosts-de-front.html"
  expect_contains "$WORK/blog-hosts-de-front.html" "<h1>Seite nicht gefunden</h1>" "the German host has no front page"
  local de_search="/search"
  [[ "$frontend" == razor ]] && de_search="/suche"
  code="$(curl -sS --max-time 5 -H "Host: de.localhost:$hosts_port" -D "$WORK/blog-hosts-de-search.headers" -o "$WORK/blog-hosts-de-search.html" -w '%{http_code}' "$site$de_search")"
  [[ "$code" == "200" ]] || { head -c 2000 "$WORK/blog-hosts-de-search.html" >&2; fail "the German search on the German host answered $code, not 200"; }
  sed -i -E 's/ data-astro-source-(file|loc)="[^"]*"//g' "$WORK/blog-hosts-de-search.html"
  expect_contains "$WORK/blog-hosts-de-search.html" "<h1>Suche</h1>" "a language with no front page still has its search page, without a redirect"
  if [[ -n "${ARONIA_E2E_TPL_HOLD:-}" ]]; then echo "  (holding the blog at $site until $ARONIA_E2E_TPL_HOLD is gone)"; while [[ -e "$ARONIA_E2E_TPL_HOLD" ]]; do sleep 1; done; fi
  stop_pid "the blog's dev server" "$DEV_PID"
  DEV_PID=""
  free_after "the blog's dev server" "$CMS_PORT" "$WEB_PORT"
  ! grep -qE "(^| )(fail|crit): " "$WORK/dev-blog.log" || { grep -E -A4 "(^| )(fail|crit): " "$WORK/dev-blog.log" | head -40 >&2; fail "the host logged errors (blog)"; }
  ! grep -qE "(^| )(fail|crit): " "$WORK/dev-blog-nb.log" || { grep -E -A4 "(^| )(fail|crit): " "$WORK/dev-blog-nb.log" | head -40 >&2; fail "the host logged errors (blog, second language)"; }
  ! grep -qE "(^| )(fail|crit): " "$WORK/dev-blog-hosts.log" || { grep -E -A4 "(^| )(fail|crit): " "$WORK/dev-blog-hosts.log" | head -40 >&2; fail "the host logged errors (blog, host per language)"; }
  front_end_log_clean "at the end"
  ok "nothing failed in the host's log or the front end's"
  only_a_file "$project/Acme.Blog.Cms"
  "$CONTAINER_CLI" rm -f "$BLOG_CONTAINER" >/dev/null 2>&1
  "$CONTAINER_CLI" volume rm -f "$BLOG_CONTAINER-pgdata" >/dev/null 2>&1 || true
  BLOG_CONTAINER_MADE=0
}

pass_tanstack() {
  step "dotnet new aronia -n Example --frontend tanstack --skill --cms-port $CMS_PORT --web-port $WEB_PORT"
  dotnet new aronia -n Example --frontend tanstack --storage "$STORAGE" --skill --cms-port "$CMS_PORT" --web-port "$WEB_PORT" -o "$PROJECT" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia failed"; }
  for path in aronia.json Example.slnx Example.AppHost/AppHost.cs Example.Cms/Program.cs Example.Model/aronia.schema.json Example.Tests/SiteTests.cs \
    web/src/aronia.gen.ts web/src/routes/\$.tsx web/src/server.ts seed/plan.yaml .claude/skills/aronia/SKILL.md .config/dotnet-tools.json .mcp.json; do
    [[ -f "$PROJECT/$path" ]] || fail "the project has no $path"
  done
  grep -q "<AroniaVersion>$VERSION</AroniaVersion>" "$PROJECT/Directory.Packages.props" || fail "the template doesn't pin its own version"
  json 'Object.entries($.dependencies).filter(([k]) => k.startsWith("@aronia-cms/")).every(([, v]) => v === process.argv[2])' "$VERSION" <"$PROJECT/web/package.json" \
    | grep -qx true || fail "the front end's @aronia-cms/* dependencies aren't pinned to $VERSION"
  ok "the layout of docs/spec/11-dx-testing.md#project-template, the NuGet and npm packages pinned to $VERSION"

  # The test's own wiring again: the feed, the npm tarballs, a unique user-secrets id, and the ports.
  cp "$WORK/nuget.config" "$PROJECT/nuget.config"
  wire_npm "$PROJECT/web"
  sed -i "s|<UserSecretsId>[^<]*</UserSecretsId>|<UserSecretsId>$SECRETS_ID</UserSecretsId>|" "$PROJECT/Example.AppHost/Example.AppHost.csproj"
  # The ports come from --cms-port and --web-port: aronia.json, the host's launch profile, .mcp.json and cms.ts; the AppHost
  # reads both from aronia.json. Only the dashboard's own ports are moved by hand.
  for file in Example.Cms/Properties/launchSettings.json aronia.json .mcp.json web/src/server/cms.ts; do
    grep -q "localhost:$CMS_PORT" "$PROJECT/$file" || fail "$file doesn't use --cms-port"
  done
  json '$.dev.webPort === Number(process.argv[2]) && $.preview === undefined' "$WEB_PORT" <"$PROJECT/aronia.json" \
    | grep -qx true || fail "aronia.json doesn't use --web-port"
  grep -q "endpoint.Port = aronia.WebPort" "$PROJECT/Example.AppHost/AppHost.cs" || fail "the AppHost doesn't take the front end's port from aronia.json"
  # The AppHost takes the host's port from aronia.json, not the launch profile: a different one there must not matter.
  sed -i "s|localhost:$CMS_PORT|localhost:$((CMS_PORT + 1))|" "$PROJECT/Example.Cms/Properties/launchSettings.json"
  sed -i "s|localhost:15180|localhost:$DASHBOARD_PORT|; s|localhost:19180|localhost:$((DASHBOARD_PORT + 4000))|; s|localhost:20180|localhost:$((DASHBOARD_PORT + 5000))|" \
    "$PROJECT/Example.AppHost/Properties/launchSettings.json"

  step "Restoring the CLI as a local tool, building, checking codegen, running the project's tests"
  (cd "$PROJECT" && dotnet tool restore) >"$WORK/tool.log" 2>&1 || { cat "$WORK/tool.log" >&2; fail "dotnet tool restore failed"; }
  build_in "$PROJECT" "$WORK/build.log" Example.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build.log" >&2; fail "the project didn't build"; }
  grep -q " 0 Warning(s)" "$WORK/build.log" || { grep -i "warning" "$WORK/build.log" | sort -u >&2; fail "the build has warnings"; }
  ok "builds with zero warnings, and the committed manifest is current"
  aronia codegen --check >"$WORK/codegen.log" 2>&1 || { cat "$WORK/codegen.log" >&2; fail "web/src/aronia.gen.ts isn't current"; }
  ok "web/src/aronia.gen.ts is generated from the manifest"
  if [[ "${ARONIA_E2E_SKIP_TESTS:-}" != "1" ]]; then
    (cd "$PROJECT" && dotnet test Example.Tests --no-build) >"$WORK/test.log" 2>&1 || { tail -40 "$WORK/test.log" >&2; fail "the project's tests failed"; }
    ok "Example.Tests passes (Aronia.Testing on $STORAGE)"
  fi

  step "dotnet new aronia -n Acme.Site --frontend none: a dotted name, no front end"
  DOTTED="$WORK/Acme.Site"
  dotnet new aronia -n Acme.Site --frontend none --storage "$STORAGE" -o "$DOTTED" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia -n Acme.Site failed"; }
  [[ ! -e "$DOTTED/web" ]] || fail "--frontend none wrote a web folder"
  json '[$.codegen, $.preview, $.dev.web, $.dev.webPort].every(v => v === undefined) && $.dev.host === "Acme.Site.Cms" && $.model === "Acme.Site.Model"' <"$DOTTED/aronia.json" \
    | grep -qx true || { cat "$DOTTED/aronia.json" >&2; fail "aronia.json for --frontend none names a front end"; }
  grep -q "Projects.Acme_Site_Cms" "$DOTTED/Acme.Site.AppHost/AppHost.cs" || fail "the AppHost doesn't name Aspire's Projects.Acme_Site_Cms"
  cp "$WORK/nuget.config" "$DOTTED/nuget.config"
  sed -i "s|<UserSecretsId>[^<]*</UserSecretsId>|<UserSecretsId>$SECRETS_ID-dotted</UserSecretsId>|" "$DOTTED/Acme.Site.AppHost/Acme.Site.AppHost.csproj"
  build_in "$DOTTED" "$WORK/build-dotted.log" Acme.Site.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build-dotted.log" >&2; fail "the dotted, front-end-less project didn't build"; }
  grep -q " 0 Warning(s)" "$WORK/build-dotted.log" || { grep -i "warning" "$WORK/build-dotted.log" | sort -u >&2; fail "the dotted project's build has warnings"; }
  ok "Acme.Site builds with zero warnings, with no front end and no dangling codegen, preview or dev.web settings"

  step "Starting the AppHost ($STORAGE): the host, the seed, codegen and the front end"
  require_free_volume "$VOLUME"
  APPHOST_VOLUME="$VOLUME"
  VOLUME_MADE=1
  start_apphost
  for _ in $(seq 1 900); do curl -fsS --max-time 3 -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$APPHOST_PID" || fail "the AppHost exited"; sleep 0.2; done
  curl -fsS -o /dev/null "$CMS/health/ready" || fail "the host didn't become ready"
  ok "the host is ready (/health/ready)"
  MCP_URL="$(json '$.mcpServers.aronia.url' <"$PROJECT/.mcp.json")"
  [[ "$MCP_URL" == "$CMS/mcp" ]] || fail ".mcp.json doesn't point at the host's MCP server ($MCP_URL)"
  curl -sS -o /dev/null -D "$WORK/mcp.headers" -X POST -H 'Content-Type: application/json' --data '{}' "$MCP_URL"
  grep -qi "^www-authenticate: Bearer resource_metadata=\"$CMS/.well-known/oauth-protected-resource/mcp\"" "$WORK/mcp.headers" || { cat "$WORK/mcp.headers" >&2; fail "/mcp doesn't challenge with its protected resource metadata"; }
  [[ "$(curl -fsS "$CMS/.well-known/oauth-protected-resource/mcp" | json '$.authorization_servers[0]')" == "$CMS" ]] || fail "the protected resource metadata doesn't name the host as its authorization server"
  [[ "$(curl -fsS "$CMS/.well-known/oauth-authorization-server" | json '$.client_id_metadata_document_supported')" == "true" ]] || fail "the authorization server doesn't support Client ID Metadata Documents"
  ok ".mcp.json points at /mcp, which asks for OAuth sign-in (protected resource and authorization server metadata, CIMD)"
  curl -fsS -D "$WORK/admin.headers" -o "$WORK/admin.html" "$CMS/admin/changesets/00000000-0000-0000-0000-000000000000" || fail "the host doesn't serve the review UI at /admin"
  grep -q '<div id="root">' "$WORK/admin.html" && grep -qi "^content-security-policy: default-src 'none'; script-src 'self'" "$WORK/admin.headers" \
    || { cat "$WORK/admin.headers" >&2; fail "/admin isn't the review UI with its CSP"; }
  ok "the host serves the review and approval UI at /admin (AddAdmin())"
  for _ in $(seq 1 600); do
    curl -fsS --max-time 3 "$CMS/api/query/v1/sites/main/resolve?path=/" -o "$WORK/home.json" 2>/dev/null && break
    sleep 0.2
  done
  [[ "$(json '$.entry.fields.heading' <"$WORK/home.json")" == "Welcome" ]] || fail "the seed wasn't applied"
  HOME_ID="$(json '$.entry.id' <"$WORK/home.json")"
  ok "the seed plan was applied on first run (the front page is published)"
  for _ in $(seq 1 900); do
    curl -fsS --max-time 3 -o "$WORK/page.html" "$WEB/" 2>/dev/null && grep -q "<h1>Welcome</h1>" "$WORK/page.html" && break
    sleep 0.2
  done
  expect_contains "$WORK/page.html" "<h1>Welcome</h1>" "the front end renders the seeded front page"
  # The AppHost makes the front end the site's origin (Aronia:Sites:main:Origin), so the head's links are absolute, and a
  # development host's site isn't indexable.
  expect_contains "$WORK/page.html" "<link rel=\"canonical\" href=\"$WEB/\"/>" "the page head has its canonical link, absolute on the site's origin"
  expect_contains "$WORK/page.html" "\"@type\":\"WebPage\",\"@id\":\"$WEB/\"" "the page head has its structured data"
  expect_contains "$WORK/page.html" '<meta name="robots" content="noindex"/>' "the page head asks not to be indexed (development)"
  curl -fsS -o "$WORK/about.html" "$WEB/about"
  expect_contains "$WORK/about.html" "<h1>About</h1>" "a page under the front page renders through the catch-all route"

  check_standard_skills

  step "Preview: a draft in a changeset, seen only through the front end's preview"
  CHANGESET="$(aronia cs new "Preview check" | json '$.data.id ?? $.data.changeset.id')"
  aronia set "$HOME_ID" heading="Draft welcome" --changeset "$CHANGESET" >/dev/null
  aronia cs preview "$CHANGESET" >"$WORK/preview.json"
  PREVIEW_TOKEN="$(json '$.data.token' <"$WORK/preview.json")"
  [[ "$(json '$.data.url' <"$WORK/preview.json")" == "$WEB/__aronia/preview?path=/#token=$PREVIEW_TOKEN" ]] || fail "the preview link isn't the front end's (Aronia:Sites:main:PreviewUrl, which aronia dev sets)"
  ok "aronia cs preview gives the front end's link, with the token in the fragment"
  curl -fsS -o "$WORK/bootstrap.html" "$WEB/__aronia/preview?path=/"
  expect_contains "$WORK/bootstrap.html" "location.hash" "the bootstrap page posts the fragment's token"
  status="$(curl -sS -o /dev/null -D "$WORK/enter.headers" -w '%{http_code}' --data-urlencode "token=$PREVIEW_TOKEN" --data-urlencode "path=/" "$WEB/__aronia/preview")"
  [[ "$status" == "303" ]] || fail "entering preview answered $status"
  grep -qi "^location: /" "$WORK/enter.headers" || fail "entering preview doesn't redirect to the path"
  cookie="$(grep -i '^set-cookie:' "$WORK/enter.headers")"
  for flag in "aronia_preview=$PREVIEW_TOKEN" HttpOnly Secure SameSite=None Partitioned Expires=; do
    [[ "$cookie" == *"$flag"* ]] || fail "the preview cookie lacks $flag: $cookie"
  done
  ok "the handshake checks the token and swaps it for an HttpOnly, Secure, SameSite=None, Partitioned cookie"
  curl -fsS -D "$WORK/preview.headers" -o "$WORK/preview.html" -H "Cookie: aronia_preview=$PREVIEW_TOKEN" "$WEB/"
  expect_contains "$WORK/preview.html" "data-aronia=\"$HOME_ID:en:heading\">Draft welcome</h1>" "in preview the page shows the draft, with editable attributes"
  grep -qi "^cache-control: private, no-store" "$WORK/preview.headers" || fail "a preview page isn't private, no-store"
  ok "a preview page is private, no-store"
  curl -fsS -o "$WORK/public.html" "$WEB/"
  expect_contains "$WORK/public.html" "<h1>Welcome</h1>" "outside preview the page shows published content"
  read_stream "$WEB/__aronia/preview/stream" "$PREVIEW_TOKEN" "$WORK/stream.txt"
  expect_contains "$WORK/stream.txt" "event: ready" "the bridge's event stream is proxied with the cookie's token"
  curl -sS -o /dev/null -D "$WORK/exit.headers" "$WEB/__aronia/preview/exit?path=/"
  grep -qi "^set-cookie: aronia_preview=;.*Max-Age=0" "$WORK/exit.headers" || fail "exiting preview doesn't clear the cookie"
  ok "exit clears the cookie"

  step "The TanStack Start starter in a browser: the dev server with hot reload, and the build in production"
  STARTER_PREVIEW='{"cms":"'"$CMS"'","token":"'"$PREVIEW_TOKEN"'","path":"/","h1":"Draft welcome"}'
  in_browser '{"label":"the TanStack starter under its dev server","site":"'"$WEB"'","strict":false,"pages":'"$STARTER_PAGES"',"preview":'"$STARTER_PREVIEW"',"react":true,"edit":{"file":"'"$PROJECT"'/web/src/templates/PageTemplate.tsx","from":"<article>","to":"<article className=\"edited\">","selector":"article.edited"}}'
  (cd "$PROJECT/web" && env -u ARONIA_URL npm run build) >"$WORK/web-build.log" 2>&1 || { tail -40 "$WORK/web-build.log" >&2; fail "the TanStack starter doesn't build without ARONIA_URL"; }
  ok "it builds without ARONIA_URL"
  refuses_without_url "the built TanStack starter" "$PROJECT/web" "${TANSTACK_SERVER[@]}"
  (cd "$PROJECT/web" && exec env NODE_ENV=production HOST=localhost PORT="$ASTRO_PROD_PORT" ARONIA_URL="$CMS" "${TANSTACK_SERVER[@]}") >"$WORK/web-production.log" 2>&1 &
  ASTRO_PROD_PID=$!
  for _ in $(seq 1 60); do curl -fsS --max-time 3 -o /dev/null "http://localhost:$ASTRO_PROD_PORT/" 2>/dev/null && break; kill -0 "$ASTRO_PROD_PID" 2>/dev/null || { tail -30 "$WORK/web-production.log" >&2; fail "the built TanStack starter exited"; }; sleep 0.5; done
  in_browser '{"label":"the built TanStack starter","site":"http://localhost:'"$ASTRO_PROD_PORT"'","pages":'"$STARTER_PAGES"',"preview":'"$STARTER_PREVIEW"',"react":true}'
  stop_pid "the built TanStack starter" "$ASTRO_PROD_PID"
  ASTRO_PROD_PID=""
  free_after "the built TanStack starter" "$ASTRO_PROD_PORT"

  step "Revalidation: the dev server renders every request, and publishing sends the signed webhook"
  curl -fsS -o /dev/null "$WEB/"
  curl -fsS -D "$WORK/cached.headers" -o "$WORK/cached.html" "$WEB/"
  grep -qi "^x-aronia-cache:" "$WORK/cached.headers" && fail "the dev server keeps a page cache (a changed template wouldn't show)"
  expect_contains "$WORK/cached.html" "<h1>Welcome</h1>" "the dev server renders the page again, without a page cache"
  confirm="$(aronia cs publish "$CHANGESET" 2>/dev/null | json '$.error.details.confirmToken')" || true
  aronia cs publish "$CHANGESET" --confirm "$confirm" >"$WORK/publish.json"
  [[ "$(json '$.data.changeset.state' <"$WORK/publish.json")" == "published" ]] || fail "the changeset wasn't published"
  for _ in $(seq 1 60); do
    curl -fsS --max-time 3 -o "$WORK/after.html" "$WEB/" && grep -q "<h1>Draft welcome</h1>" "$WORK/after.html" && break
    sleep 0.5
  done
  expect_contains "$WORK/after.html" "<h1>Draft welcome</h1>" "after the publish the front end serves the new content"
  aronia webhooks ls >"$WORK/webhooks.json"
  [[ "$(json '$.data.items.find(w => w.kind === "revalidate").source' <"$WORK/webhooks.json")" == "config" ]] || fail "the revalidate webhook isn't the one Aspire configured"
  WEBHOOK="$(json '$.data.items.find(w => w.kind === "revalidate").id' <"$WORK/webhooks.json")"
  aronia webhooks deliveries "$WEBHOOK" >"$WORK/deliveries.json"
  [[ "$(json '$.data.items.some(d => d.type === "aronia.revalidate" && d.state === "succeeded")' <"$WORK/deliveries.json")" == "true" ]] || fail "no revalidate delivery succeeded"
  ok "the host's revalidate webhook (from configuration, wired by the AppHost) delivered aronia.revalidate"

  step "Stopping the AppHost and removing what it made"
  stop_apphost_and_wait "the AppHost"
  for _ in $(seq 1 150); do [[ -z "$(apphost_containers "$APPHOST_VOLUME")" ]] && break; sleep 0.2; done
  [[ -z "$(apphost_containers "$APPHOST_VOLUME")" ]] || fail "the AppHost left containers: $(apphost_containers "$APPHOST_VOLUME")"
  free_after "the AppHost" "$CMS_PORT" "$WEB_PORT" "$DASHBOARD_PORT" "$((DASHBOARD_PORT + 4000))" "$((DASHBOARD_PORT + 5000))"
  APPHOST_STARTED=0
  ok "the AppHost stopped its containers and processes"
  if [[ "$STORAGE" == sqlite ]]; then
    only_a_file "$PROJECT/Example.Cms"
  else
    "$CONTAINER_CLI" volume exists "$VOLUME" || fail "the data volume $VOLUME wasn't persistent"
    ok "the data volume persisted (removed now)"
  fi

  step "aronia dev: the same loop without Aspire"
  local dev_heading="Welcome" dev_label="aronia dev starts the database, the host (dotnet watch), the seed and the front end"
  if [[ "$STORAGE" == sqlite ]]; then
    dev_heading="Draft welcome"
    dev_label="aronia dev keeps the edited page and does not seed again"
  fi
  # The AppHost's Vite can outlive it by a moment, and Vite refuses to start beside another one of the same project.
  for _ in $(seq 1 150); do pgrep -f "$PROJECT/web/node_modules" >/dev/null || break; sleep 0.2; done
  require_free_container "$DEV_CONTAINER"
  DEV_CONTAINER_MADE=1
  (cd "$PROJECT" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10252)) --text) >"$WORK/dev.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    curl -fsS --max-time 3 -o "$WORK/dev.html" "$WEB/" 2>/dev/null && grep -q "<h1>$dev_heading</h1>" "$WORK/dev.html" && break
    kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev.log" >&2; fail "aronia dev exited"; }
    sleep 0.2
  done
  expect_contains "$WORK/dev.html" "<h1>$dev_heading</h1>" "$dev_label"
  stop_pid "aronia dev" "$DEV_PID"
  DEV_PID=""
  free_after "aronia dev" "$CMS_PORT" "$WEB_PORT"
  [[ "$STORAGE" == sqlite || "$("$CONTAINER_CLI" container inspect -f '{{.State.Running}}' "$DEV_CONTAINER")" == "false" ]] || fail "aronia dev left Postgres running"
  ok "Ctrl+C (or SIGTERM) stops the processes and the container, and keeps the volume"

  step "aronia dev --reset after renaming the starter's site and page type"
  # The first real model change: replace the starter's site and page type (the old database still has live entries of both).
  sed -i 's/\[Site("main", "en")\]/[Site("shop", "en")]/' "$PROJECT/Example.Model/StarterModel.cs"
  sed -i 's/\[Page("page")/[Page("article")/' "$PROJECT/Example.Model/StarterModel.cs"
  sed -i 's/site: main/site: shop/g; s/create: page/create: article/g' "$PROJECT/seed/plan.yaml"
  sed -i 's/Types = \["page"\]/Types = ["article"]/' "$PROJECT/Example.Cms/Reactions/PagePublished.cs"
  sed -i 's/^  page: PageTemplate,/  article: PageTemplate,/' "$PROJECT/web/src/templates/index.ts"
  sed -i 's/TemplateProps<Schema, "page">/TemplateProps<Schema, "article">/' "$PROJECT/web/src/templates/PageTemplate.tsx"
  for _ in $(seq 1 150); do pgrep -f "$PROJECT/web/node_modules" >/dev/null || break; sleep 0.2; done
  sqlite_closed "$PROJECT/Example.Cms"
  reset_token="$( (cd "$PROJECT" && dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10252)) --reset --dry-run --json) | json '$.meta.confirmToken')"
  [[ -n "$reset_token" && "$reset_token" != "null" ]] || fail "aronia dev --reset --dry-run returned no confirm token"
  (cd "$PROJECT" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10252)) --reset --confirm "$reset_token" --text) >"$WORK/dev-reset.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    curl -fsS --max-time 3 -o "$WORK/dev-reset.html" "$WEB/" 2>/dev/null && grep -q "<h1>Welcome</h1>" "$WORK/dev-reset.html" && break
    kill -0 "$DEV_PID" 2>/dev/null || { tail -40 "$WORK/dev-reset.log" >&2; fail "aronia dev --reset exited"; }
    sleep 0.2
  done
  expect_contains "$WORK/dev-reset.html" "<h1>Welcome</h1>" "aronia dev --reset empties the database, reseeds the renamed model and serves the page"
  curl -fsS "$CMS/api/query/v1/sites/shop/resolve?path=/" -o "$WORK/shop-home.json"
  [[ "$(json '$.entry.fields.heading' <"$WORK/shop-home.json")" == "Welcome" ]] || fail "the renamed site doesn't serve the seeded page after --reset"
  grep -q "Reset: starting from an empty database" "$WORK/dev-reset.log" || fail "aronia dev --reset didn't say what it loses"
  ok "aronia dev --reset starts over on the renamed site and page type"
  stop_pid "aronia dev --reset" "$DEV_PID"
  DEV_PID=""
  free_after "aronia dev --reset" "$CMS_PORT" "$WEB_PORT"
  "$CONTAINER_CLI" rm -f "$DEV_CONTAINER" >/dev/null 2>&1
  "$CONTAINER_CLI" volume rm -f "$DEV_CONTAINER-pgdata" >/dev/null 2>&1
  DEV_CONTAINER_MADE=0
}

pass_astro() {
  step "dotnet new aronia -n AstroSite --frontend astro: the Astro starter"
  ASTRO_PROJECT="$WORK/AstroSite"
  dotnet new aronia -n AstroSite --frontend astro --storage "$STORAGE" --cms-port "$CMS_PORT" --web-port "$WEB_PORT" -o "$ASTRO_PROJECT" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia --frontend astro failed"; }
  for path in web/astro.config.mjs "web/src/pages/[...path].astro" web/src/pages/404.astro web/src/pages/500.astro web/src/middleware.ts web/src/aronia.gen.ts web/src/templates/PageTemplate.astro; do
    [[ -f "$ASTRO_PROJECT/$path" ]] || fail "the Astro project has no $path"
  done
  [[ ! -e "$ASTRO_PROJECT/web/vite.config.ts" && ! -e "$ASTRO_PROJECT/web-astro" ]] || fail "the Astro project has the TanStack front end's files"
  json '$.codegen.output === "web/src/aronia.gen.ts" && $.dev.web === "web" && $.dev.webPort === Number(process.argv[2]) && $.preview === undefined' "$WEB_PORT" <"$ASTRO_PROJECT/aronia.json" \
    | grep -qx true || { cat "$ASTRO_PROJECT/aronia.json" >&2; fail "aronia.json for --frontend astro doesn't name its front end"; }
  grep -q 'AddJavaScriptApp("web", "../web")' "$ASTRO_PROJECT/AstroSite.AppHost/AppHost.cs" || fail "the AppHost doesn't run the Astro front end"
  json 'Object.entries($.dependencies).filter(([k]) => k.startsWith("@aronia-cms/")).every(([, v]) => v === process.argv[2])' "$VERSION" <"$ASTRO_PROJECT/web/package.json" \
    | grep -qx true || fail "the Astro front end's @aronia-cms/* dependencies aren't pinned to $VERSION"
  cp "$WORK/nuget.config" "$ASTRO_PROJECT/nuget.config"
  wire_npm "$ASTRO_PROJECT/web"
  sed -i "s|<UserSecretsId>[^<]*</UserSecretsId>|<UserSecretsId>$SECRETS_ID-astro</UserSecretsId>|" "$ASTRO_PROJECT/AstroSite.AppHost/AstroSite.AppHost.csproj"
  sed -i "s|localhost:15180|localhost:$DASHBOARD_PORT|; s|localhost:19180|localhost:$((DASHBOARD_PORT + 4000))|; s|localhost:20180|localhost:$((DASHBOARD_PORT + 5000))|" \
    "$ASTRO_PROJECT/AstroSite.AppHost/Properties/launchSettings.json"
  grep -q "port: aronia.WebPort" "$ASTRO_PROJECT/AstroSite.AppHost/AppHost.cs" || fail "the Astro AppHost doesn't take the front end's port from aronia.json"
  (cd "$ASTRO_PROJECT" && dotnet tool restore) >>"$WORK/tool.log" 2>&1 || { cat "$WORK/tool.log" >&2; fail "dotnet tool restore failed (Astro project)"; }
  build_in "$ASTRO_PROJECT" "$WORK/build-astro.log" AstroSite.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build-astro.log" >&2; fail "the Astro project didn't build"; }
  grep -q " 0 Warning(s)" "$WORK/build-astro.log" || { grep -i "warning" "$WORK/build-astro.log" | sort -u >&2; fail "the Astro project's build has warnings"; }
  (cd "$ASTRO_PROJECT" && dotnet aronia codegen --check) >"$WORK/codegen-astro.log" 2>&1 || { cat "$WORK/codegen-astro.log" >&2; fail "the Astro project's web/src/aronia.gen.ts isn't current"; }
  ok "the Astro project builds with zero warnings, its AppHost runs the front end, and web/src/aronia.gen.ts is current"
  (cd "$ASTRO_PROJECT/web" && npm install --no-audit --no-fund && npm run typecheck && npm run build) >"$WORK/astro-web.log" 2>&1 || { tail -40 "$WORK/astro-web.log" >&2; fail "the Astro front end didn't install, type-check or build"; }
  grep -q "0 errors" "$WORK/astro-web.log" || { tail -20 "$WORK/astro-web.log" >&2; fail "astro check reported errors"; }
  ok "astro check passes and astro build builds the server (the Node adapter)"

  step "The Astro starter under aronia dev: the seeded page, preview and revalidation"
  # A host name the host knows as an alias of main, to check a production build's redirect by the request's Host header.
  ASTRO_ALIAS="alias.example.test"
  require_free_container "$ASTRO_CONTAINER"
  ASTRO_CONTAINER_MADE=1
  (cd "$ASTRO_PROJECT" && exec env "Aronia__Sites__main__Aliases__0=$ASTRO_ALIAS" dotnet aronia dev --pg-port $((DASHBOARD_PORT + 10253)) --text) >"$WORK/dev-astro.log" 2>&1 &
  DEV_PID=$!
  for _ in $(seq 1 1500); do
    curl -fsS --max-time 3 -o "$WORK/astro.html" "$WEB/" 2>/dev/null && grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro.html" && break
    kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev-astro.log" >&2; fail "aronia dev exited (Astro project)"; }
    sleep 0.2
  done
  grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro.html" || { tail -30 "$WORK/dev-astro.log" >&2; head -c 2000 "$WORK/astro.html" >&2; fail "the Astro front end doesn't render the seeded front page"; }
  ok "the Astro front end renders the seeded front page (the catch-all page over resolve)"
  # The tanstack part checks them when this one runs alone.
  [[ "$ONLY" == astro ]] || check_standard_skills
  # aronia dev makes the front end the only site's origin, so SeoHead's links are absolute, and noindex in development.
  expect_contains "$WORK/astro.html" "<link rel=\"canonical\" href=\"$WEB/\">" "the page head has its canonical link, absolute on the site's origin (SeoHead)"
  expect_contains "$WORK/astro.html" "\"@type\":\"WebPage\",\"@id\":\"$WEB/\"" "the page head has its structured data (SeoHead)"
  expect_contains "$WORK/astro.html" '<meta name="robots" content="noindex">' "the page head asks not to be indexed (development)"
  curl -fsS -o "$WORK/astro-about.html" "$WEB/about"
  grep -qE "<h1( [^>]*)?>About</h1>" "$WORK/astro-about.html" || fail "a page under the front page doesn't render through the catch-all page"
  ok "a page under the front page renders through the catch-all page"
  status="$(curl -sS -o "$WORK/astro-missing.html" -w '%{http_code}' "$WEB/no-such-page")"
  [[ "$status" == "404" ]] && grep -q "Page not found" "$WORK/astro-missing.html" || fail "a missing page answered $status without the 404 page"
  ok "a missing path is a 404 rendered by src/pages/404.astro"
  aronia_astro() { (cd "$ASTRO_PROJECT" && dotnet aronia "$@"); }
  aronia_astro login >"$WORK/login-astro.json"
  ASTRO_HOME="$(curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/" | json '$.entry.id')"
  CHANGESET="$(aronia_astro cs new "Astro preview" | json '$.data.id ?? $.data.changeset.id')"
  aronia_astro set "$ASTRO_HOME" heading="Draft welcome" --changeset "$CHANGESET" >/dev/null
  PREVIEW_TOKEN="$(aronia_astro cs preview "$CHANGESET" | json '$.data.token')"
  status="$(curl -sS -o /dev/null -D "$WORK/astro-enter.headers" -w '%{http_code}' -H "Origin: $WEB" --data-urlencode "token=$PREVIEW_TOKEN" --data-urlencode "path=/" "$WEB/__aronia/preview")"
  [[ "$status" == "303" ]] || fail "entering preview (Astro) answered $status"
  cookie="$(grep -i '^set-cookie:' "$WORK/astro-enter.headers")"
  for flag in "aronia_preview=$PREVIEW_TOKEN" HttpOnly Secure SameSite=None Partitioned; do
    [[ "$cookie" == *"$flag"* ]] || fail "the Astro preview cookie lacks $flag: $cookie"
  done
  ok "the middleware's handshake checks the token and sets the HttpOnly, Secure, SameSite=None, Partitioned cookie"
  curl -fsS -D "$WORK/astro-preview.headers" -o "$WORK/astro-preview.html" -H "Cookie: aronia_preview=$PREVIEW_TOKEN" "$WEB/"
  grep -qE "<h1 data-aronia=\"$ASTRO_HOME:en:heading\"[^>]*>Draft welcome</h1>" "$WORK/astro-preview.html" || { grep -o "<h1[^<]*</h1>" "$WORK/astro-preview.html" >&2; fail "in preview the Astro page doesn't show the draft with editable attributes"; }
  grep -qi "^cache-control: private, no-store" "$WORK/astro-preview.headers" || fail "an Astro preview page isn't private, no-store"
  grep -q "<aronia-preview" "$WORK/astro-preview.html" || fail "the Astro preview page doesn't mount AroniaPreview"
  ok "in preview the page shows the draft with editable attributes and the preview element, private, no-store"
  curl -fsS -o "$WORK/astro-public.html" "$WEB/"
  grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro-public.html" || fail "outside preview the Astro page doesn't show published content"
  read_stream "$WEB/__aronia/preview/stream" "$PREVIEW_TOKEN" "$WORK/astro-stream.txt"
  expect_contains "$WORK/astro-stream.txt" "event: ready" "the bridge's event stream is proxied by the middleware"
  curl -sS -o /dev/null -D "$WORK/astro-exit.headers" "$WEB/__aronia/preview/exit?path=/"
  grep -qi "^set-cookie: aronia_preview=;.*Max-Age=0" "$WORK/astro-exit.headers" || fail "exiting preview (Astro) doesn't clear the cookie"
  ok "outside preview the page is published content; exit clears the cookie"
  STARTER_PREVIEW='{"cms":"'"$CMS"'","token":"'"$PREVIEW_TOKEN"'","path":"/","h1":"Draft welcome"}'
  in_browser '{"label":"the Astro starter under its dev server","site":"'"$WEB"'","strict":false,"pages":'"$STARTER_PAGES"',"preview":'"$STARTER_PREVIEW"',"edit":{"file":"'"$ASTRO_PROJECT"'/web/src/templates/PageTemplate.astro","from":"<article>","to":"<article class=\"edited\">","selector":"article.edited"}}'
  refuses_without_url "the built Astro starter" "$ASTRO_PROJECT/web" node ./dist/server/entry.mjs
  # The built server (what npm start runs) in production keeps a page cache, purged by a revalidate webhook of its own.
  ASTRO_PROD="http://localhost:$ASTRO_PROD_PORT"
  aronia_astro webhooks create astro-production --url "$ASTRO_PROD/__aronia/revalidate" --kind revalidate >"$WORK/astro-webhook.json"
  ASTRO_SECRET="$(json '$.data.secret' <"$WORK/astro-webhook.json")"
  [[ "$ASTRO_SECRET" == whsec_* ]] || { cat "$WORK/astro-webhook.json" >&2; fail "webhooks create didn't print the revalidate webhook's secret"; }
  (cd "$ASTRO_PROJECT/web" && exec env NODE_ENV=production HOST=localhost PORT="$ASTRO_PROD_PORT" ARONIA_URL="$CMS" ARONIA_REVALIDATE_SECRET="$ASTRO_SECRET" node ./dist/server/entry.mjs) >"$WORK/astro-production.log" 2>&1 &
  ASTRO_PROD_PID=$!
  for _ in $(seq 1 60); do
    curl -fsS --max-time 3 -o /dev/null "$ASTRO_PROD/" 2>/dev/null && break
    kill -0 "$ASTRO_PROD_PID" 2>/dev/null || { tail -30 "$WORK/astro-production.log" >&2; fail "the Astro production server exited"; }
    sleep 0.5
  done
  curl -fsS -D "$WORK/astro-prod-cached.headers" -o "$WORK/astro-prod-cached.html" "$ASTRO_PROD/" || { tail -30 "$WORK/astro-production.log" >&2; fail "the Astro production server doesn't answer"; }
  grep -qi "^x-aronia-cache: hit" "$WORK/astro-prod-cached.headers" || { cat "$WORK/astro-prod-cached.headers" >&2; fail "the Astro production server doesn't cache the page"; }
  grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro-prod-cached.html" || fail "the Astro production server's cached page isn't the published one"
  ok "the Astro production server keeps the page in its page cache (a revalidate secret, not development)"
  status="$(curl -sS -o /dev/null -D "$WORK/astro-prod-alias.headers" -w '%{http_code}' -H "Host: $ASTRO_ALIAS" "$ASTRO_PROD/about")"
  [[ "$status" == "308" ]] && grep -qi "^location: $WEB/about" "$WORK/astro-prod-alias.headers" || { cat "$WORK/astro-prod-alias.headers" >&2; fail "the Astro production server answered $status for an alias, without redirecting to the site's origin"; }
  ok "the Astro production server redirects an alias named by the Host header to the site's origin"
  in_browser '{"label":"the built Astro starter","site":"'"$ASTRO_PROD"'","pages":'"$STARTER_PAGES"',"preview":'"$STARTER_PREVIEW"'}'
  curl -fsS -o /dev/null "$WEB/"
  curl -fsS -D "$WORK/astro-cached.headers" -o /dev/null "$WEB/"
  grep -qi "^x-aronia-cache:" "$WORK/astro-cached.headers" && { cat "$WORK/astro-cached.headers" >&2; fail "the Astro dev server keeps a page cache (a changed template wouldn't show)"; }
  confirm="$(aronia_astro cs publish "$CHANGESET" 2>/dev/null | json '$.error.details.confirmToken')" || true
  aronia_astro cs publish "$CHANGESET" --confirm "$confirm" >/dev/null
  for _ in $(seq 1 60); do
    curl -fsS --max-time 3 -o "$WORK/astro-after.html" "$WEB/" && grep -qE "<h1( [^>]*)?>Draft welcome</h1>" "$WORK/astro-after.html" && break
    sleep 0.5
  done
  grep -qE "<h1( [^>]*)?>Draft welcome</h1>" "$WORK/astro-after.html" || fail "after the publish the Astro front end still serves the old page"
  ok "the dev server keeps no page cache, and the published page shows on the next request"
  for _ in $(seq 1 60); do
    curl -fsS --max-time 3 -o "$WORK/astro-prod-after.html" "$ASTRO_PROD/" && grep -qE "<h1( [^>]*)?>Draft welcome</h1>" "$WORK/astro-prod-after.html" && break
    sleep 0.5
  done
  grep -qE "<h1( [^>]*)?>Draft welcome</h1>" "$WORK/astro-prod-after.html" || { tail -30 "$WORK/astro-production.log" >&2; fail "after the publish the Astro production server still serves its cached page (the revalidate webhook didn't purge it)"; }
  ok "the publish's signed revalidate webhook purged the Astro production server's page cache"
  stop_pid "the Astro production server" "$ASTRO_PROD_PID"
  ASTRO_PROD_PID=""
  free_after "the Astro production server" "$ASTRO_PROD_PORT"
  # The CMS out of reach: the built starter answers 500 with its error page, no-store and the security headers, and
  # nothing of the CMS's address in the body.
  (cd "$ASTRO_PROJECT/web" && exec env NODE_ENV=production HOST=localhost PORT="$ASTRO_PROD_PORT" ARONIA_URL="http://127.0.0.1:$((ASTRO_PROD_PORT + 1))" node ./dist/server/entry.mjs) >"$WORK/astro-production.log" 2>&1 &
  ASTRO_PROD_PID=$!
  status=""
  for _ in $(seq 1 60); do
    status="$(curl -sS --max-time 10 -o "$WORK/astro-error.html" -D "$WORK/astro-error.headers" -w '%{http_code}' "$ASTRO_PROD/" 2>/dev/null)" || status=""
    [[ "$status" == "500" ]] && break
    kill -0 "$ASTRO_PROD_PID" 2>/dev/null || { tail -30 "$WORK/astro-production.log" >&2; fail "the Astro production server exited with the CMS out of reach"; }
    sleep 0.5
  done
  [[ "$status" == "500" ]] || { cat "$WORK/astro-error.headers" >&2; fail "with the CMS out of reach the Astro starter answered $status, not a 500"; }
  expect_contains "$WORK/astro-error.html" "Something went wrong" "with the CMS out of reach the Astro starter shows its 500 page"
  grep -qi "^cache-control: no-store" "$WORK/astro-error.headers" || { cat "$WORK/astro-error.headers" >&2; fail "the Astro starter's 500 page isn't no-store"; }
  grep -qi "^content-security-policy:" "$WORK/astro-error.headers" || { cat "$WORK/astro-error.headers" >&2; fail "the Astro starter's 500 page has no Content-Security-Policy header"; }
  grep -q "$((ASTRO_PROD_PORT + 1))" "$WORK/astro-error.html" && fail "the Astro starter's 500 page names the CMS's address"
  ok "with the CMS out of reach the built Astro starter answers 500 with its error page, no-store and the security headers"
  stop_pid "the Astro production server" "$ASTRO_PROD_PID"
  ASTRO_PROD_PID=""
  free_after "the Astro production server" "$ASTRO_PROD_PORT"
  stop_pid "the Astro dev server" "$DEV_PID"
  DEV_PID=""
  free_after "the Astro dev server" "$CMS_PORT" "$WEB_PORT"
  ok "aronia dev stops the Astro dev server with the rest"
  "$CONTAINER_CLI" rm -f "$ASTRO_CONTAINER" >/dev/null 2>&1
  "$CONTAINER_CLI" volume rm -f "$ASTRO_CONTAINER-pgdata" >/dev/null 2>&1
  ASTRO_CONTAINER_MADE=0

  step "The Astro starter under its AppHost (what aspire run starts): the host, the seed and the Astro front end"
  local apphost_heading="Welcome" apphost_label="the Astro AppHost's front end renders the seeded front page"
  if [[ "$STORAGE" == sqlite ]]; then
    apphost_heading="Draft welcome"
    apphost_label="the Astro AppHost skips the seed and renders the edited page"
  fi
  APPHOST_PROJECT="$ASTRO_PROJECT"
  APPHOST_NAME="AstroSite.AppHost"
  require_free_volume "$ASTRO_VOLUME"
  APPHOST_VOLUME="$ASTRO_VOLUME"
  ASTRO_VOLUME_MADE=1
  start_apphost
  for _ in $(seq 1 900); do curl -fsS --max-time 3 -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$APPHOST_PID" || fail "the Astro AppHost exited"; sleep 0.2; done
  curl -fsS -o /dev/null "$CMS/health/ready" || fail "the host didn't become ready (Astro AppHost)"
  for _ in $(seq 1 1200); do
    curl -fsS --max-time 3 -o "$WORK/astro-apphost.html" "$WEB/" 2>/dev/null && grep -qE "<h1( [^>]*)?>$apphost_heading</h1>" "$WORK/astro-apphost.html" && break
    kill -0 "$APPHOST_PID" 2>/dev/null || fail "the Astro AppHost exited"
    sleep 0.2
  done
  grep -qE "<h1( [^>]*)?>$apphost_heading</h1>" "$WORK/astro-apphost.html" || { head -c 2000 "$WORK/astro-apphost.html" >&2; fail "$apphost_label"; }
  ok "the AppHost runs the Astro front end (AddJavaScriptApp) beside the host"
  stop_apphost_and_wait "the Astro AppHost"
  for _ in $(seq 1 150); do [[ -z "$(apphost_containers "$APPHOST_VOLUME")" ]] && break; sleep 0.2; done
  [[ -z "$(apphost_containers "$APPHOST_VOLUME")" ]] || fail "the Astro AppHost left containers: $(apphost_containers "$APPHOST_VOLUME")"
  free_after "the Astro AppHost" "$CMS_PORT" "$WEB_PORT" "$DASHBOARD_PORT" "$((DASHBOARD_PORT + 4000))" "$((DASHBOARD_PORT + 5000))"
  "$CONTAINER_CLI" volume rm -f "$ASTRO_VOLUME" >/dev/null 2>&1
  ASTRO_VOLUME_MADE=0
  APPHOST_STARTED=0
  ok "the Astro AppHost stopped its containers and processes"
}

# A pass that is in no part would be skipped without a word; so would a front end of the template's without a blog.
every_pass_is_in_a_part() {
  local listed=" " row pass blogs
  for row in "${PARTS[@]}"; do read -r _ _ pass <<<"$row"; listed+="$pass "; done
  blogs="$(json '$.symbols.frontend.choices.map(c => "pass_blog:" + c.choice).join(" ")' <"$ROOT/templates/Aronia.Templates/content/aronia/.template.config/template.json")" \
    && [[ -n "$blogs" ]] || fail "the template's front ends can't be read from its template.json"
  for pass in $(compgen -A function pass_ | grep -vx pass_blog) $blogs; do
    [[ "$listed" == *" $pass "* ]] || fail "$pass is in no part (PARTS)"
  done
  for pass in $listed; do declare -F "${pass%%:*}" >/dev/null || fail "PARTS names $pass, which there is no function for"; done
}

every_pass_is_in_a_part
prepare
for pass in "${SELECTED[@]}"; do
  case "$pass" in
    pass_blog:*) pass_blog "${pass#*:}" ;;
    *) "$pass" ;;
  esac
done

if [[ -n "$ONLY" ]]; then
  printf '\n\033[32mThe %s part of the template E2E passed (the other parts were skipped).\033[0m\n' "$ONLY"
else
  printf '\n\033[32mThe template E2E passed (%s): dotnet new aronia gives a working, previewable site that revalidates on publish, with TanStack Start, Astro or Razor, and a blog.\033[0m\n' "$STORAGE"
fi
