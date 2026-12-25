#!/usr/bin/env bash
# The packages the E2E scripts test: every Aronia NuGet package they use and every npm tarball, at one 0.1.0-e2e.* version.
# e2e-template.sh and e2e-efcore.sh run it for themselves, or use a folder it made before (ARONIA_E2E_PACKED=<folder>), so
# that runs at the same time pack once.
#
#   scripts/e2e-pack.sh [--no-npm] [<folder>]   pack into <folder> (default artifacts/e2e-pack), which is emptied first
#   scripts/e2e-pack.sh --check [--npm] <folder>  print the folder's version, or say why it can't be used
#
# The folder has feed/ (NuGet), npm/ (tarballs, unless --no-npm), VERSION, SOURCE (the commit and a hash of every file of the
# working tree that isn't ignored) and SHA256SUMS, written last: a folder without it is half-finished. --check refuses a
# folder made from another commit or tree, a half-finished one, one whose files changed or gained one, and with --npm one
# packed without tarballs.
#
# NuGet packages are packed from a copy of the tree (with the built packages/*/dist), in one parallel dotnet pack: nothing
# is written into the tree's bin/ and obj/, and two packs don't disturb each other. Before the copy, pnpm install and the
# packages' build run in the tree, under a lock; ARONIA_E2E_PREBUILT=1 says that is done already (with dotnet build), and
# then nothing in the tree is written at all. Needs: dotnet, node, pnpm, git, flock.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"

fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }

# The files of the tree that git doesn't ignore and that are there, NUL-separated.
tree_files() {
  (cd "$ROOT" && git ls-files -z --cached --others --exclude-standard | LC_ALL=C sort -z \
    | while IFS= read -r -d '' file; do [[ -e "$file" || -L "$file" ]] && printf '%s\0' "$file"; done)
}
source_id() {
  local head hash
  head="$(git -C "$ROOT" rev-parse HEAD)"
  hash="$(tree_files | (cd "$ROOT" && tar --null --no-recursion -T - --mtime=@0 --owner=0 --group=0 --numeric-owner -cf -) | sha256sum | cut -d' ' -f1)"
  printf '%s %s\n' "$head" "$hash"
}
# The packed files of a folder, relative to it.
packed_files() { (cd "$1" && find feed npm -type f 2>/dev/null | LC_ALL=C sort); }

check() {
  local folder="$1" needs_npm="$2" now
  [[ -d "$folder" ]] || fail "$folder is no folder of packed packages (scripts/e2e-pack.sh $folder makes one)"
  [[ -f "$folder/SHA256SUMS" && -f "$folder/VERSION" && -f "$folder/SOURCE" ]] || fail "$folder is half-finished (no SHA256SUMS, VERSION or SOURCE): pack it again"
  now="$(source_id)"
  [[ "$(<"$folder/SOURCE")" == "$now" ]] || fail "$folder was packed from another commit or tree ($(<"$folder/SOURCE"), now $now): pack it again"
  (cd "$folder" && sha256sum --check --status SHA256SUMS) || fail "$folder's files changed after they were packed: pack it again"
  [[ "$(packed_files "$folder")" == "$(sed 's/^[0-9a-f]*  //' "$folder/SHA256SUMS" | LC_ALL=C sort)" ]] || fail "$folder has files that weren't packed with it: pack it again"
  [[ "$needs_npm" == 0 || -n "$(find "$folder/npm" -name '*.tgz' -print -quit 2>/dev/null)" ]] || fail "$folder was packed without the npm tarballs (--no-npm)"
  cat "$folder/VERSION"
}

# With ARONIA_E2E_PREBUILT nothing is built here, and git doesn't know the dist folders: one older than what it is built from
# (src/EmbeddedUi.targets has the same list) would be packed as this tree's. The admin and the Razor script bundle the others.
refuse_old_dist() {
  local package built inputs newer
  for package in "$ROOT"/packages/*/; do
    built="$(find "$package/dist" -type f -printf '%T@ %p\n' 2>/dev/null | sort -n | tail -1 | cut -d' ' -f2-)"
    [[ -n "$built" ]] || fail "${package#"$ROOT/"} has no dist (run pnpm build, or leave out ARONIA_E2E_PREBUILT)"
    inputs=("$package")
    case "$package" in */admin/ | */razor/) inputs=("$ROOT"/packages/*/) ;; esac
    newer="$(find "${inputs[@]}" "$ROOT/tsconfig.base.json" "$ROOT/pnpm-lock.yaml" "$ROOT/pnpm-workspace.yaml" \
      \( -name node_modules -o -name dist \) -prune -o -type f -newer "$built" \
      \( -path '*/packages/*/src/*' ! -name '*.stories.tsx' ! -name '*.mdx' -o -regex '.*/packages/[^/]*/\(package\.json\|tsconfig[^/]*\.json\|index\.html\|vite\.config\.ts\)' \
        -o -path "$ROOT/tsconfig.base.json" -o -path "$ROOT/pnpm-lock.yaml" -o -path "$ROOT/pnpm-workspace.yaml" \) -print | head -1)"
    [[ -z "$newer" ]] || fail "${package#"$ROOT/"}dist is older than ${newer#"$ROOT/"} (run pnpm build, or leave out ARONIA_E2E_PREBUILT)"
  done
}

pack() {
  local folder="$1" npm="$2" version source snapshot project dist package tarball
  mkdir -p "$folder"
  folder="$(cd "$folder" && pwd)"
  # Held until the end: a second pack into this folder waits instead of emptying it under the first.
  exec 8>"$folder/.lock"
  flock 8
  rm -rf "$folder/SHA256SUMS" "$folder/VERSION" "$folder/SOURCE" "$folder/feed" "$folder/npm" "$folder/source"
  mkdir -p "$folder/feed" "$folder/npm"
  snapshot="$folder/source"
  version="0.1.0-e2e.$(date +%s)"
  export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

  # pnpm writes into the tree, and the copy below reads what it built: one pack at a time does both.
  mkdir -p "$ROOT/artifacts"
  exec 9>"$ROOT/artifacts/e2e-pack.lock"
  flock 9
  source="$(source_id)"
  if [[ "${ARONIA_E2E_PREBUILT:-}" == 1 ]]; then
    refuse_old_dist
  else
    (cd "$ROOT" && pnpm install --frozen-lockfile --silent && pnpm --filter "./packages/*" build) >"$folder/pnpm.log" 2>&1 \
      || { tail -40 "$folder/pnpm.log" >&2; fail "building the npm packages failed"; }
  fi
  [[ "$source" == "$(source_id)" ]] || fail "installing or building the npm packages changed files that git tracks (git status shows them)"
  mkdir -p "$snapshot"
  tree_files | (cd "$ROOT" && tar --null --no-recursion -T - -cf -) | tar -xf - -C "$snapshot"
  # What the build made and git ignores: the packages' dist, which the admin and the Razor front end embed.
  for dist in "$ROOT"/packages/*/; do
    [[ -d "$dist/dist" ]] || fail "${dist#"$ROOT/"} has no dist"
    cp -a "$dist/dist" "$snapshot/${dist#"$ROOT/"}"
  done
  exec 9>&-

  # One solution of everything under src/ and the templates, so the packages build once and at once. The admin demonstration
  # is left out: no E2E script uses it, and it builds the demonstration.
  {
    echo '<Solution>'
    for project in "$snapshot"/src/*/*.csproj "$snapshot"/templates/*/*.csproj; do
      [[ "$project" == */Aronia.Admin.Demo.csproj ]] || echo "  <Project Path=\"${project#"$snapshot/"}\" />"
    done
    echo '</Solution>'
  } >"$snapshot/e2e-pack.slnx"
  # The copy has no repository of its own: the packages name the commit as a pack of the tree would.
  build_retry "$snapshot" "$folder/pack.log" env -u NUGET_PACKAGES dotnet pack e2e-pack.slnx -nologo -v q -o "$folder/feed" \
    -p:Version="$version" -p:BuildEmbeddedUi=false -p:EnableSourceControlManagerQueries=false -p:RepositoryCommit="${source%% *}" \
    || { cat "$folder/pack.log" >&2; fail "packing the NuGet packages failed"; }

  if [[ "$npm" == 1 ]]; then
    (cd "$snapshot" && node scripts/pack-npm.mjs "$version" "$folder/npm") || fail "packing the npm packages failed"
    # A release packs in the repository itself, so what the packing stamps it must put back.
    for package in "$ROOT"/packages/*/; do
      package="${package#"$ROOT/"}"
      cmp -s "$ROOT/${package}package.json" "$snapshot/${package}package.json" || fail "pack-npm.mjs didn't restore ${package}package.json"
      [[ -e "$ROOT/${package}LICENSE" || ! -e "$snapshot/${package}LICENSE" ]] || fail "pack-npm.mjs left ${package}LICENSE behind"
    done
    for package in client richtext preview react tanstack-start astro; do
      tarball="$folder/npm/aronia-cms-$package-$version.tgz"
      [[ -f "$tarball" ]] || fail "no $tarball: the npm packages aren't stamped with the NuGet version"
      tar -xzOf "$tarball" package/package.json | node -e '
        let s = ""; process.stdin.on("data", (d) => (s += d)).on("end", () => {
          const $ = JSON.parse(s), version = process.argv[1];
          const own = Object.entries($.dependencies ?? {}).filter(([k]) => k.startsWith("@aronia-cms/")).map(([, v]) => v);
          process.exit([$.version, ...own].every((v) => v === version) ? 0 : 1);
        });' "$version" || fail "@aronia-cms/$package's package.json isn't at $version throughout"
    done
  fi
  [[ "$source" == "$(source_id)" ]] || fail "the tree changed while it was packed"
  rm -rf "$snapshot"

  echo "$version" >"$folder/VERSION"
  echo "$source" >"$folder/SOURCE"
  packed_files "$folder" | (cd "$folder" && xargs -d '\n' sha256sum) >"$folder/SHA256SUMS.new"
  mv "$folder/SHA256SUMS.new" "$folder/SHA256SUMS"
  printf 'Packed %s NuGet packages and %s npm tarballs at %s into %s\n' \
    "$(find "$folder/feed" -name '*.nupkg' | wc -l)" "$(find "$folder/npm" -name '*.tgz' | wc -l)" "$version" "$folder"
}

mode=pack npm=1 needs_npm=0
while [[ "${1:-}" == --* ]]; do
  case "$1" in
    --check) mode=check ;;
    --npm) needs_npm=1 ;;
    --no-npm) npm=0 ;;
    *) echo "usage: scripts/e2e-pack.sh [--no-npm] [<folder>] | --check [--npm] <folder>" >&2; exit 2 ;;
  esac
  shift
done
if [[ "$mode" == check ]]; then check "${1:?a folder}" "$needs_npm"; else pack "${1:-$ROOT/artifacts/e2e-pack}" "$npm"; fi
