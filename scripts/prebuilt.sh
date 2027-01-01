# Sourced by the E2E scripts, after ROOT: what a script does when the gate has built the tree already.
# shellcheck shell=bash
#
# ARONIA_E2E_PREBUILT=1 (scripts/gate.sh sets it on its E2E steps) means the gate's prelude built this tree (`dotnet build
# Aronia.slnx`, `pnpm install`, `pnpm build`), and other steps read it while this script runs. The script then skips those
# builds and writes nothing into bin, obj, dist or node_modules; what it publishes goes to artifacts/e2e-build/<name>,
# which is its own. Without the variable a script builds everything itself, as it always has.
# The gate lets an E2E script run beside others only when it reads the variable (scripts/gate-lib.mjs, runsAlone).

prebuilt() { [[ "${ARONIA_E2E_PREBUILT:-}" == 1 ]]; }

# refuse_old_dist: fails when the dist of a package, of the sample front end or of the sample admin extension is missing or older than what it is built from
# (src/EmbeddedUi.targets has the same list): by hand, the variable can be set on a tree edited since its build. What bundles
# other packages is compared with all of them. A .NET assembly's age says nothing (a build leaves an unchanged one alone).
refuse_old_dist() {
  local package built inputs newer
  for package in "$ROOT"/packages/*/ "$ROOT/samples/web/" "$ROOT/samples/Example.OpeningHoursEditor/admin/"; do
    built="$(find "$package/dist" -type f -printf '%T@ %p\n' 2>/dev/null | sort -n | tail -1 | cut -d' ' -f2-)" || true
    [[ -n "$built" ]] || { printf 'FAIL: ARONIA_E2E_PREBUILT=1, but %s has no dist (pnpm build)\n' "${package#"$ROOT/"}" >&2; exit 1; }
    inputs=("$package")
    case "$package" in
      */packages/admin/ | */razor/) inputs=("$ROOT"/packages/*/) ;;
      */packages/forms-admin/) inputs+=("$ROOT/packages/admin-extensions/") ;;
      */web/) inputs+=("$ROOT"/packages/*/) ;;
      */Example.OpeningHoursEditor/admin/) inputs+=("$ROOT/packages/admin-extensions/" "$ROOT/packages/client/") ;;
    esac
    # Tests running beside this one make and remove files under test/.
    newer="$(find "${inputs[@]}" "$ROOT/tsconfig.base.json" "$ROOT/pnpm-lock.yaml" "$ROOT/pnpm-workspace.yaml" \
      \( -name node_modules -o -name dist -o -name test \) -prune -o -type f -newer "$built" \
      \( \( -path "$ROOT/packages/*/src/*" -o -path "$ROOT/samples/web/src/*" -o -path "$ROOT/samples/*/admin/src/*" \) ! -name '*.stories.tsx' ! -name '*.mdx' -o -regex '.*/\(packages/[^/]*\|samples/web\|samples/[^/]*/admin\)/\(package\.json\|tsconfig[^/]*\.json\|index\.html\|vite\.config\.ts\)' \
        -o -path "$ROOT/tsconfig.base.json" -o -path "$ROOT/pnpm-lock.yaml" -o -path "$ROOT/pnpm-workspace.yaml" \) -print 2>/dev/null | sed -n 1p)" || true
    [[ -z "$newer" ]] || { printf 'FAIL: ARONIA_E2E_PREBUILT=1, but %sdist is older than %s (pnpm build)\n' "${package#"$ROOT/"}" "${newer#"$ROOT/"}" >&2; exit 1; }
  done
}

# require_built FILE…: what a skipped build should have left, so that a missing or old one says so.
require_built() {
  local file
  refuse_old_dist
  for file in "$@"; do
    [[ -e "$ROOT/$file" ]] || { printf 'FAIL: ARONIA_E2E_PREBUILT=1, but %s is not built\n' "$file" >&2; exit 1; }
  done
}

# publish_args NAME: sets PUBLISH_ARGS, what `dotnet publish` takes to keep its bin and obj (Release, and the restore's
# files) in artifacts/e2e-build/NAME when the tree is shared. The folder stays between runs, so the next is incremental.
publish_args() {
  PUBLISH_ARGS=()
  if prebuilt; then PUBLISH_ARGS=(--artifacts-path "$ROOT/artifacts/e2e-build/$1"); fi
}

# e2e_playwright DIR VERSION: playwright-core at VERSION in DIR with its headless Chromium, installed by one script at a
# time: the folder is the user's, so every E2E script and every worktree installs into the same one.
e2e_playwright() {
  local dir="$1" version="$2"
  mkdir -p "$dir"
  (
    flock 9
    if [[ "$(node -p "try { require('$dir/node_modules/playwright-core/package.json').version } catch { '' }")" != "$version" ]]; then
      [[ -f "$dir/package.json" ]] || echo '{"private":true}' >"$dir/package.json"
      (cd "$dir" && npm install --no-audit --no-fund --no-save "playwright-core@$version") || exit 1 # a caller's `||` turns set -e off in here
    fi
    PLAYWRIGHT_BROWSERS_PATH="$dir/browsers" node "$dir/node_modules/playwright-core/cli.js" install chromium-headless-shell
  ) 9>"$dir/.install.lock"
}
