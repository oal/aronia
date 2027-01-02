#!/usr/bin/env bash
# Measures releases on benchy, a small old machine kept for nothing else, so that numbers can be compared from release to release:
# builds here, runs scripts/perf/perf.sh there over SSH, and brings the results back. How to use it for a release, and how to read
# what it says: .claude/skills/benchy/SKILL.md.
#
#   scripts/perf/release.sh 0.1.0-preview.17                   # the release to come: this checkout's HEAD, before it is published
#   scripts/perf/release.sh 0.1.0-preview.4 0.1.0-preview.5    # releases that are out: their tags (v0.1.0-preview.4)
#   scripts/perf/release.sh --try my-branch                    # any commit, against the latest release; nothing is saved in docs/
#   scripts/perf/release.sh --try v0.1.0-preview.4 --local     # build and run a tag here, not on benchy
#
# Options: --profiles "small vps vps-large" (perf.sh's; small is left out for a release without SQLite), --rounds 3, --again (measure a
# release that has results), --local (run here instead of on benchy). Environment: BENCHY (the machine, as ssh takes it:
# 192.168.50.21), BENCHY_DIR (its folder there, aronia-perf), RELEASE_SKIP_BUILD=1 reuses what an earlier run built for the same commit.
#
# Results go to docs/perf/releases/<version>/<profile>.json, and docs/perf/releases.md is written again; each is compared with the
# latest release of the same pinned site version and profile. Commit both. nuget.yml publishes no version without them. A release
# is measured by today's harness and today's benchmark site, in the actions it has.
#
# Here it needs what building Aronia needs, and rsync; there Linux, docker the user may run, curl and a key for ssh. It puts Node and
# the .NET runtime in its own folder there and changes nothing else. Exit code: 0 done, 1 an action failed, 2 it couldn't measure.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
BENCHY="${BENCHY:-192.168.50.21}" DIR="${BENCHY_DIR:-aronia-perf}" NODE_VERSION=v26.7.0
OUT="$ROOT/artifacts/perf/releases" ASPNET=mcr.microsoft.com/dotnet/aspnet:10.0 POSTGRES=docker.io/library/postgres:18
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
PROFILES="small vps vps-large" ROUNDS=3 TRY="" AGAIN=0 LOCAL=0 VERSIONS=()
stop() { echo "$*" >&2; exit 2; }
while (($#)); do
  case "$1" in
    --profiles) PROFILES="${2:?}"; shift ;;
    --rounds) ROUNDS="${2:?}"; shift ;;
    --try) TRY="${2:?}"; shift ;;
    --again) AGAIN=1 ;;
    --local) LOCAL=1 ;;
    -*) stop "There is no option $1." ;;
    *) VERSIONS+=("${1#v}") ;;
  esac
  shift
done
[[ -n "$TRY" || ${#VERSIONS[@]} -gt 0 ]] || stop "usage: scripts/perf/release.sh <version>... | --try <commit>"
[[ -z "$TRY" || ${#VERSIONS[@]} -eq 0 ]] || stop "--try measures one commit, and no versions beside it."
[[ "$PROFILES $ROUNDS" =~ ^[a-z\ -]+\ [0-9]+$ ]] || stop "--profiles are names, --rounds is a number."
for v in "${VERSIONS[@]}"; do [[ "$v" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || stop "'$v' isn't a version."; done

there() { ssh -o BatchMode=yes -o ConnectTimeout=10 -o ServerAliveInterval=30 "$BENCHY" "$@"; }

prepare() {
  there true || stop "No answer from $BENCHY over ssh (BENCHY names another machine)."
  there bash -s -- "$DIR" "$NODE_VERSION" "$ASPNET" "$POSTGRES" <<'EOF' || stop "$BENCHY isn't ready."
set -euo pipefail
dir="$HOME/$1" node="$2" aspnet="$3" postgres="$4"
docker info >/dev/null 2>&1 || { echo "docker doesn't answer: the user must be in its group." >&2; exit 1; }
[[ -z "$(docker ps -q)" ]] || { echo "containers are running there: another run, or something that would disturb this one." >&2; exit 1; }
mkdir -p "$dir/tools"
cd "$dir/tools"
for image in "$aspnet" "$postgres"; do docker image inspect "$image" >/dev/null 2>&1 || docker pull -q "$image"; done
if [[ ! -x "$node/bin/node" ]]; then
  file="node-$node-linux-x64.tar.xz"
  curl -fsSLO "https://nodejs.org/dist/$node/$file"
  curl -fsSL "https://nodejs.org/dist/$node/SHASUMS256.txt" | grep " $file\$" | sha256sum -c --quiet
  mkdir -p "$node" && tar -xJf "$file" -C "$node" --strip-components=1 && rm "$file"
fi
# The runtime of the image the host runs in, for the CLI beside it.
id="$(docker image inspect -f '{{.Id}}' "$aspnet")"
if [[ "$(cat dotnet.image 2>/dev/null)" != "$id" ]]; then
  rm -rf dotnet
  made="$(docker create "$aspnet")"
  docker cp -q "$made:/usr/share/dotnet" dotnet
  docker rm "$made" >/dev/null
  echo "$id" > dotnet.image
fi
for ((i = 0; i < 60; i++)); do
  awk '{ exit !($1 < 0.3) }' /proc/loadavg && exit 0
  sleep 5
done
echo "it has been busy for five minutes (load $(cut -d' ' -f1 /proc/loadavg))." >&2
exit 1
EOF
}

publish() { # <source> <project> <folder>
  # Without the audit: an old release's packages may have known vulnerabilities by now, and it is only measured.
  build_retry "$1" "$(dirname "$3")/build-$(basename "$2").log" dotnet publish "$2" -c Release -o "$3" -p:NuGetLockFilePath=obj/perf.packages.lock.json -p:NuGetAudit=false -nologo -v q -clp:ErrorsOnly \
    || { tail -30 "$(dirname "$3")/build-$(basename "$2").log" >&2; stop "$2 didn't build."; }
}

build() { # <commit>
  local commit="$1" source="$OUT/source" built="$OUT/built"
  if [[ "${RELEASE_SKIP_BUILD:-0}" == 1 && "$(cat "$built/commit" 2>/dev/null)" == "$commit" ]]; then return; fi
  echo "Building ${commit:0:8}"
  rm -rf "$source" "$built"
  mkdir -p "$built"
  git clone -q --shared --no-checkout "$ROOT" "$source"
  git -C "$source" checkout -q --detach "$commit"
  # Today's benchmark site on the release's checkout, so one pinned site measures every release.
  rm -rf "$source/scripts/perf/site"
  mkdir -p "$source/scripts/perf/site"
  rsync -a --exclude bin --exclude obj "$ROOT/scripts/perf/site/" "$source/scripts/perf/site/"
  (cd "$source" && pnpm install --frozen-lockfile --silent) || stop "pnpm install failed."
  publish "$ROOT" scripts/perf/probe "$built/probe"
  publish "$source" src/Aronia.Cli "$built/cli"
  publish "$source" scripts/perf/site/Bench.Site "$built/host"
  echo "$commit" > "$built/commit"
  # SQLite is in the published host when the release has it (Aronia.Sqlite.dll).
  [[ -e "$built/host/Aronia.Sqlite.dll" ]] && touch "$built/sqlite"
  rm -rf "$source"
}

measure() { # <name> <commit> <version or nothing> <1 for an earlier release>
  local name="$1" commit="$2" version="$3" earlier="$4" profiles="" p status=0 work set
  build "$commit"
  for p in $PROFILES; do
    if [[ "$p" =~ ^(tiny|small) && ! -e "$OUT/built/sqlite" ]]; then echo "$name has no SQLite: without $p."; else profiles+=" $p"; fi
  done
  [[ -n "$profiles" ]] || { echo "$name has none of these profiles."; return 0; }
  local run="$OUT/run"
  if [[ "$LOCAL" == 1 ]]; then
    rm -rf "$run"
    mkdir -p "$run/scripts/perf" "$run/artifacts/perf"
    rsync -a --delete --exclude bin --exclude obj "$ROOT/scripts/perf/" "$run/scripts/perf/"
    cp "$ROOT/scripts/build-retry.sh" "$run/scripts/build-retry.sh"
    for d in host cli probe; do cp -a "$OUT/built/$d" "$run/artifacts/perf/"; done
  else
    prepare
    there "mkdir -p '$DIR/run/scripts' '$DIR/run/artifacts/perf'"
    rsync -a --delete --exclude bin --exclude obj "$ROOT/scripts/perf" "$BENCHY:$DIR/run/scripts/"
    rsync -a "$ROOT/scripts/build-retry.sh" "$BENCHY:$DIR/run/scripts/build-retry.sh"
    rsync -a --delete "$OUT"/built/{host,cli,probe} "$BENCHY:$DIR/run/artifacts/perf/"
  fi
  set="PERF_SKIP_BUILD=1 PERF_COMMIT=${commit:0:8}"
  if [[ "$LOCAL" == 0 ]]; then
    set+=" DOTNET_ROOT=\$HOME/$DIR/tools/dotnet PATH=\$HOME/$DIR/tools/$NODE_VERSION/bin:\$HOME/$DIR/tools/dotnet:\$PATH"
  fi
  [[ -z "$version" ]] || set+=" PERF_RELEASE=$version"
  [[ "$earlier" == 0 ]] || set+=" PERF_EARLIER=1"
  rm -rf "${OUT:?}/results/$name"
  mkdir -p "$OUT/results/$name"
  echo "Measuring $name (${commit:0:8}) on $([[ "$LOCAL" == 1 ]] && echo this machine || echo "$BENCHY"):$profiles, $ROUNDS round(s)"
  if [[ "$LOCAL" == 1 ]]; then
    (cd "$run" && env $set scripts/perf/perf.sh run$profiles --rounds "$ROUNDS") 2>&1 | tee "$OUT/results/$name/output.log" || status=$?
  else
    there "cd '$DIR/run' && env $set scripts/perf/perf.sh run$profiles --rounds $ROUNDS" | tee "$OUT/results/$name/output.log" || status=$?
  fi
  work="$(tail -n 1 "$OUT/results/$name/output.log")"
  [[ "$work" == */artifacts/perf/* ]] || stop "perf.sh ended early."
  if [[ "$LOCAL" == 1 ]]; then rsync -a --exclude 'data-*' --exclude cli "$work/" "$OUT/results/$name/"; else rsync -a --exclude 'data-*' --exclude cli "$BENCHY:$work/" "$OUT/results/$name/"; fi
  return "$status"
}

STATUS=0
if [[ -n "$TRY" ]]; then
  commit="$(git -C "$ROOT" rev-parse --verify -q "$TRY^{commit}")" || stop "There is no commit $TRY."
  # A commit HEAD is built on may be from before some of the actions, as a release is.
  earlier=0; [[ "$commit" != "$(git -C "$ROOT" rev-parse HEAD)" ]] && git -C "$ROOT" merge-base --is-ancestor "$commit" HEAD && earlier=1
  measure try "$commit" "" "$earlier" || STATUS=$?
  PERF_ROOT="$ROOT" node "$ROOT/scripts/perf/report.mjs" release "$OUT/results/try"
  exit "$STATUS"
fi
for version in "${VERSIONS[@]}"; do
  if [[ -d "$ROOT/docs/perf/releases/$version" && "$AGAIN" == 0 ]]; then echo "$version has been measured (--again measures it again)."; continue; fi
  if commit="$(git -C "$ROOT" rev-parse --verify -q "v$version^{commit}")"; then
    # HEAD's own tag is a release being made, not an earlier one.
    earlier=1; [[ "$commit" == "$(git -C "$ROOT" rev-parse HEAD)" ]] && earlier=0
  else
    commit="$(git -C "$ROOT" rev-parse HEAD)" earlier=0
    [[ -z "$(git -C "$ROOT" status --porcelain --untracked-files=no)" ]] || stop "$version isn't tagged, so it is this checkout's HEAD, and there are uncommitted changes."
  fi
  one=0
  measure "$version" "$commit" "$version" "$earlier" || one=$?
  ((one <= STATUS)) || STATUS=$one
  if ((one > 1)); then echo "$version wasn't measured; nothing is saved." >&2; continue; fi
  PERF_ROOT="$ROOT" node "$ROOT/scripts/perf/report.mjs" release "$OUT/results/$version" "$version"
done
exit "$STATUS"
