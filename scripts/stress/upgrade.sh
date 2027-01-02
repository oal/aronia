#!/usr/bin/env bash
# The upgrade-path harness (v1 stress test 4): a database filled by an older version, then HEAD started over it, then
# schema expand/contract under a steady read load.
#
# Note: the system migrations up to 0.1.0-preview.19 were squashed into baselines, and later versions refuse an older
# database, so no commit before that release works as UPGRADE_FROM. It is the default.
#
# How to run (from anywhere; everything lands in artifacts/upgrade/<from>-<time>/):
#
#   scripts/stress/upgrade.sh                          # from v0.1.0-preview.19
#   UPGRADE_FROM=<commit> scripts/stress/upgrade.sh    # from another commit after that release, or a later one's tag
#   UPGRADE_SKIP_EXPAND=1 scripts/stress/upgrade.sh    # without phase 4 (expand/contract)
#
#   1. Checks out $UPGRADE_FROM into artifacts/upgrade/src-<commit> (a detached git worktree, removed at the end unless
#      UPGRADE_KEEP_WORKTREE=1) and builds its sample host and CLI; builds HEAD's sample host (Release), CLI, and the
#      scratch copies of the sample model for phase 4 (artifacts/upgrade/expand-v{2,3,4}).
#   2. Starts Postgres 18 in Podman on the host's network (127.0.0.1:$UPGRADE_PG_PORT, capped at 3 GB) and the old
#      sample host over it (Development, web and worker roles); seeds it with the old CLI (`aronia login`, `aronia
#      seed`), then upgrade.mjs makes content of its own (it knows no key of the seed, which changes between versions)
#      and fills in what a real site has (shared drafts, an open changeset, a changeset scheduled
#      soon and one scheduled far ahead, published versions, a moved page and its redirect, tokens of each kind, a
#      preview token, checkpoints, two image uploads nobody titled, an invitation where the version has users) and records every published read
#      (routes, resolve, entries, tree, singletons) and the drafts and changesets (Authoring API) in before.json.
#   3. Stops it and starts HEAD's host (Development) over the same database: migrations and the schema plan apply at
#      startup. upgrade.mjs compares every recorded read: a value that changed or went fails unless upgrade.mjs names
#      it with the commit that changed it (CHANGED), a key an answer gained is allowed and listed by name (ADDED), a
#      field of the content only when the model gained it, empty. It checks drafts, old tokens,
#      the open changeset's publish, the scheduled changeset publishing when due (by HEAD's worker), the far one still
#      scheduled, the redirect and the asset. Then HEAD in Production over the same database (a granted user's token
#      from `bootstrap-token`): the local developer's old tokens are refused, its scheduled changeset fails when due
#      (made due in SQL), and the reads still match.
#   4. Expand/contract under reads: upgrade.mjs runs a read load (~40 requests/s) while the host restarts over the
#      database three times, with scratch models: v2 adds Article.kicker (with a default) and renames
#      LandingPage.summary to teaser ([RenamedFrom]); v3 drops the [RenamedFrom] (the alias goes); v4 removes
#      Author.bio (a prune: destructive, so the host starts with the schema pending until `schema.apply` with
#      allowDestructive and the dry run's confirm token). Published values must stay the same apart from those fields,
#      and no read may fail other than while the host is down.
#   Every host's log is checked for errors. Prints PASS/FAIL per check; summary in <work>/summary.md.
#
# Environment: UPGRADE_FROM (v0.1.0-preview.19)  UPGRADE_PG_PORT (55470)  UPGRADE_PORT (5220)  UPGRADE_SCHEDULE_DELAY (150 s:
# how far ahead the soon-scheduled changeset is; long enough for the old host to stop and HEAD to start)
# UPGRADE_SKIP_BUILD=1 (reuse the builds)  UPGRADE_KEEP_WORKTREE=1  UPGRADE_SKIP_EXPAND=1.
# Exit code: 0 when every check passed, 1 when one failed, 2 when the harness failed. Everything it starts (hosts by
# PID, the Postgres container and its volume) is stopped and removed on exit.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
FROM="${UPGRADE_FROM:-v0.1.0-preview.19}"
PG_PORT="${UPGRADE_PG_PORT:-55470}"
PORT="${UPGRADE_PORT:-5220}"
CMS="http://127.0.0.1:$PORT"
CONTAINER="aronia-upgrade-pg-$$"
CONTAINER_CLI="$(command -v podman || command -v docker)"
FROM_SHA="$(git -C "$ROOT" rev-parse --short "$FROM")"
OLD="$ROOT/artifacts/upgrade/src-$FROM_SHA"
WORK="$ROOT/artifacts/upgrade/$FROM_SHA-$(date +%Y%m%d-%H%M%S)"
HEAD_DLL="$ROOT/samples/Example.Cms/bin/Release/net10.0/Example.Cms.dll"
HEAD_CLI="$ROOT/src/Aronia.Cli/bin/Debug/net10.0/aronia.dll"
OLD_DLL="$OLD/samples/Example.Cms/bin/Debug/net10.0/Example.Cms.dll"
OLD_CLI="$OLD/src/Aronia.Cli/bin/Debug/net10.0/aronia.dll"
CONN="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=aronia"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
# The CLI acts as an agent under Claude Code (CLAUDECODE); the harness signs in as a person.
export ARONIA_AGENT=0 ARONIA_CONFIG_DIR="$WORK/aronia-config"

HOST_PID=""
CREATED_WORKTREE=0
step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 2; }

cleanup() {
  local status=$?
  set +e
  [[ -n "${LOAD_PID:-}" ]] && kill "$LOAD_PID" 2>/dev/null && wait "$LOAD_PID" 2>/dev/null
  stop_host
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  if [[ "$CREATED_WORKTREE" == 1 && "${UPGRADE_KEEP_WORKTREE:-0}" != 1 ]]; then
    git -C "$ROOT" worktree remove --force "$OLD" >/dev/null 2>&1
  fi
  echo "Artifacts: $WORK" >&2
  exit $status
}
trap cleanup EXIT INT TERM

stop_host() {
  if [[ -n "$HOST_PID" ]]; then
    kill "$HOST_PID" 2>/dev/null || true
    for _ in $(seq 1 100); do kill -0 "$HOST_PID" 2>/dev/null || break; sleep 0.1; done
    kill -9 "$HOST_PID" 2>/dev/null || true
    wait "$HOST_PID" 2>/dev/null || true
    HOST_PID=""
  fi
}

# start_host <dll> <log> <env...>: starts a sample host on $CMS and waits until it is ready.
start_host() {
  local dll="$1" log="$2"
  shift 2
  ( cd "$(dirname "$dll")" && exec env "$@" dotnet "$dll" --urls "$CMS" ) >>"$log" 2>&1 &
  HOST_PID=$!
  for _ in $(seq 1 240); do
    curl -fsS -o /dev/null "$CMS/api/query/v1/health" 2>/dev/null && return 0
    kill -0 "$HOST_PID" 2>/dev/null || { tail -40 "$log" >&2; fail "the host ($dll) exited"; }
    sleep 0.25
  done
  tail -40 "$log" >&2
  fail "the host ($dll) didn't become ready"
}

DEV_ENV=(
  "ASPNETCORE_ENVIRONMENT=Development"
  "ConnectionStrings__aronia=$CONN"
  "Aronia__Authoring__DevelopmentToken=aru_dev_local_example_token"
  "Aronia__Roles=web,worker"
  "Blobs__Root=$WORK/blobs"
  "Aronia__Media__StagingDirectory=$WORK/staging"
  "Logging__LogLevel__Default=Warning"
  "Logging__LogLevel__Microsoft.Hosting.Lifetime=Information"
  "Logging__LogLevel__Aronia=Information"
)
PROD_ENV=(
  "ASPNETCORE_ENVIRONMENT=Production"
  "ConnectionStrings__aronia=$CONN"
  "Aronia__Roles=web,worker"
  "Aronia__Identity__Issuer=$CMS"
  "Aronia__RateLimits__Enabled=false"
  "Aronia__Access__Grants__upgrade__User=upgrade@example.com" "Aronia__Access__Grants__upgrade__Roles__0=admin"
  "Blobs__Root=$WORK/blobs"
  "Aronia__Media__StagingDirectory=$WORK/staging"
  "Logging__LogLevel__Default=Warning"
  "Logging__LogLevel__Microsoft.Hosting.Lifetime=Information"
  "Logging__LogLevel__Aronia=Information"
)

mkdir -p "$WORK"
cd "$ROOT"

# ---------- builds ----------
if [[ ! -d "$OLD" ]]; then
  step "Checking out $FROM ($FROM_SHA) into $OLD"
  git worktree add --detach "$OLD" "$FROM_SHA" >/dev/null
  CREATED_WORKTREE=1
fi
make_scratch() { # make_scratch <dir> <version>: a copy of the sample model and host with the phase-4 change
  local dir="$1" version="$2"
  rm -rf "$dir"
  mkdir -p "$dir"
  cp -r samples/Example.Model samples/Example.Cms "$dir/"
  rm -rf "$dir"/Example.*/bin "$dir"/Example.*/obj "$dir"/Example.*/packages.lock.json "$dir"/Example.Cms/data
  sed -i 's#"\.\./\.\./src/#"$(RepoRoot)src/#' "$dir/Example.Cms/Example.Cms.csproj" "$dir/Example.Model/Example.Model.csproj"
  # Its editor doesn't change with the model: the repository's own.
  sed -i 's#"\.\./Example\.OpeningHoursEditor/#"$(RepoRoot)samples/Example.OpeningHoursEditor/#' "$dir/Example.Cms/Example.Cms.csproj"
  node "$ROOT/scripts/stress/upgrade.mjs" model --file "$dir/Example.Model/Article.cs" --version "$version"
}
if [[ "${UPGRADE_SKIP_BUILD:-0}" != 1 ]]; then
  step "Building $FROM_SHA's sample host and CLI (Debug)"
  build_retry "$OLD" "$WORK/build-old.log" dotnet build samples/Example.Cms -nologo -v q -clp:ErrorsOnly -p:TreatWarningsAsErrors=false \
    || { tail -30 "$WORK/build-old.log"; fail "building $FROM_SHA failed"; }
  build_retry "$OLD" "$WORK/build-old-cli.log" dotnet build src/Aronia.Cli -nologo -v q -clp:ErrorsOnly -p:TreatWarningsAsErrors=false \
    || { tail -30 "$WORK/build-old-cli.log"; fail "building $FROM_SHA failed"; }
  step "Building HEAD's sample host (Release) and CLI"
  build_retry "$ROOT" "$WORK/build-head.log" dotnet build samples/Example.Cms -c Release -nologo -v q -clp:ErrorsOnly \
    || { tail -30 "$WORK/build-head.log"; fail "building HEAD failed"; }
  build_retry "$ROOT" "$WORK/build-head-cli.log" dotnet build src/Aronia.Cli -nologo -v q -clp:ErrorsOnly \
    || { tail -30 "$WORK/build-head-cli.log"; fail "building HEAD failed"; }
  if [[ "${UPGRADE_SKIP_EXPAND:-0}" != 1 ]]; then
    for v in 2 3 4; do
      step "Building the phase-4 scratch model v$v (artifacts/upgrade/expand-v$v)"
      make_scratch "$ROOT/artifacts/upgrade/expand-v$v" "$v"
      build_retry "$ROOT" "$WORK/build-v$v.log" env -u ContinuousIntegrationBuild dotnet build "$ROOT/artifacts/upgrade/expand-v$v/Example.Cms" -c Release -nologo -v q -clp:ErrorsOnly \
        || { tail -30 "$WORK/build-v$v.log"; fail "building scratch model v$v failed"; }
    done
  fi
  dotnet build-server shutdown >/dev/null 2>&1 || true
fi
for f in "$OLD_DLL" "$OLD_CLI" "$HEAD_DLL" "$HEAD_CLI"; do [[ -f "$f" ]] || fail "$f is missing (run without UPGRADE_SKIP_BUILD)"; done

# ---------- Postgres ----------
step "Starting Postgres 18 ($CONTAINER, host network, 127.0.0.1:$PG_PORT, 3 GB)"
"$CONTAINER_CLI" run -d --name "$CONTAINER" --network host --memory 3g --shm-size 512m \
  -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia docker.io/library/postgres:18 \
  -c port="$PG_PORT" -c listen_addresses=127.0.0.1 -c shared_buffers=512MB >/dev/null
PG_READY=0
for _ in $(seq 1 120); do
  # An outgoing connection of something else can hold the port for a moment (it is in Linux' ephemeral range), and
  # Postgres stops when it can't have it: started again until it can.
  [[ "$("$CONTAINER_CLI" inspect -f '{{.State.Running}}' "$CONTAINER")" == true ]] || "$CONTAINER_CLI" start "$CONTAINER" >/dev/null
  if "$CONTAINER_CLI" exec "$CONTAINER" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1; then
    sleep 1
    "$CONTAINER_CLI" exec "$CONTAINER" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1 && { PG_READY=1; break; }
  fi
  sleep 0.5
done
[[ "$PG_READY" == 1 ]] || { "$CONTAINER_CLI" logs --tail 20 "$CONTAINER" >&2; fail "Postgres didn't become ready"; }
PSQL="$CONTAINER_CLI exec -i $CONTAINER psql -h 127.0.0.1 -p $PG_PORT -U postgres -d aronia -Atq -v ON_ERROR_STOP=1"

MJS=(node "$ROOT/scripts/stress/upgrade.mjs")
COMMON=(--base "$CMS" --work "$WORK" --psql "$PSQL")
STATUS=0
run_check() { "${MJS[@]}" "$@" "${COMMON[@]}" || STATUS=1; }

# ---------- phase 2: the old version ----------
step "Phase 2: $FROM_SHA's host over a fresh database (Development), seeded by its CLI"
start_host "$OLD_DLL" "$WORK/host-old.log" "${DEV_ENV[@]}"
old_cli() { (cd "$OLD/samples" && dotnet "$OLD_CLI" "$@"); }
old_cli login --env "$CMS" --json >"$WORK/login.json" || { cat "$WORK/login.json"; fail "the old CLI's login failed"; }
old_cli seed --env "$CMS" --json >"$WORK/seed.json" || { cat "$WORK/seed.json"; fail "the old CLI's seed failed"; }
"${MJS[@]}" fill "${COMMON[@]}" --from "$FROM_SHA" --schedule-delay "${UPGRADE_SCHEDULE_DELAY:-150}" --host-log "$WORK/host-old.log" \
  || fail "filling the old database failed"
stop_host

# ---------- phase 3: HEAD over it ----------
step "Phase 3a: HEAD's host (Development) over the same database"
start_host "$HEAD_DLL" "$WORK/host-head-dev.log" "${DEV_ENV[@]}"
run_check check-dev --host-log "$WORK/host-head-dev.log"
stop_host

step "Phase 3b: HEAD's host in Production over the same database"
TOKEN="$(cd "$(dirname "$HEAD_DLL")" && env "${PROD_ENV[@]}" dotnet "$HEAD_DLL" bootstrap-token upgrade@example.com "Upgrade harness" admin 2>"$WORK/bootstrap.log" | tail -1)"
[[ "$TOKEN" == aru_* ]] || { cat "$WORK/bootstrap.log" >&2; fail "bootstrap-token didn't print a token"; }
start_host "$HEAD_DLL" "$WORK/host-head-prod.log" "${PROD_ENV[@]}"
run_check check-prod --token "$TOKEN" --host-log "$WORK/host-head-prod.log"
stop_host

# ---------- phase 4: expand/contract under reads ----------
if [[ "${UPGRADE_SKIP_EXPAND:-0}" != 1 ]]; then
  step "Phase 4: expand/contract while reads run"
  start_host "$HEAD_DLL" "$WORK/host-expand.log" "${DEV_ENV[@]}"
  "${MJS[@]}" snapshot "${COMMON[@]}" --name expand-v1 || fail "snapshot failed"
  "${MJS[@]}" load "${COMMON[@]}" --out "$WORK/load.json" &
  LOAD_PID=$!
  sleep 5
  for v in 2 3 4; do
    step "Phase 4: restarting on scratch model v$v"
    stop_host
    start_host "$ROOT/artifacts/upgrade/expand-v$v/Example.Cms/bin/Release/net10.0/Example.Cms.dll" "$WORK/host-expand.log" "${DEV_ENV[@]}"
    sleep 3
    run_check expand --version "$v" --host-log "$WORK/host-expand.log"
  done
  sleep 3
  kill -INT "$LOAD_PID" 2>/dev/null
  wait "$LOAD_PID" 2>/dev/null || true
  LOAD_PID=""
  run_check expand-load --host-log "$WORK/host-expand.log"
  stop_host
fi

"${MJS[@]}" summary --work "$WORK" || true
exit "$STATUS"
