#!/usr/bin/env bash
# The M10-C2 proof of the CLI's native distribution on this machine (docs/spec/08-agents.md#install-and-connect): the
# linux-x64 native AOT publish (warning-free, locked against packages.aot.lock.json), archived as the release workflow
# archives it with its SHA-256; the npm wrapper `aronia-cms` and the `@aronia-cms/cli-linux-x64` platform package packed at one
# version and installed from their tarballs into a scratch project, where `npx aronia-cms --version` runs the native binary;
# and the Homebrew formula and winget manifests filled from the checksums. Writes only under artifacts/e2e-cli-dist.
#
# Needs: dotnet, clang (native AOT on Linux), node, npm, pnpm. Linux x64 only (the other RIDs build in the release
# workflow, each on its own OS).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
source "$ROOT/scripts/prebuilt.sh"
WORK="$ROOT/artifacts/e2e-cli-dist"
VERSION="0.1.0-e2e.$(date +%s)"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export ARONIA_CONFIG_DIR="$WORK/aronia-config"

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }

[[ "$(uname -s)-$(uname -m)" == "Linux-x86_64" ]] || fail "this proof runs on Linux x64 (the release workflow builds the others)"
rm -rf "$WORK"
mkdir -p "$WORK/bin/linux-x64" "$WORK/dist" "$WORK/npm" "$WORK/project"
cd "$ROOT"

step "Native AOT publish for linux-x64 ($VERSION)"
publish_args cli-dist
NATIVE=src/Aronia.Cli/obj/Release/net10.0/linux-x64/native
if prebuilt; then NATIVE=artifacts/e2e-build/cli-dist/obj/Aronia.Cli/release_linux-x64/native; fi
build_retry "$ROOT" "$WORK/publish.log" bash -c 'rm -rf "$1" && exec dotnet publish src/Aronia.Cli -c Release -r linux-x64 -p:PublishAot=true -warnaserror -p:Version="$2" -o "$3" "${@:4}"' _ "$NATIVE" "$VERSION" "$WORK/publish" "${PUBLISH_ARGS[@]}" \
  || { tail -30 "$WORK/publish.log" >&2; fail "the native AOT publish failed"; }
[[ -d "$NATIVE" ]] || fail "the native compiler's output isn't at $NATIVE, so an old one wasn't removed and its warnings may be missing"
git diff --quiet -- src/Aronia.Cli/packages.lock.json src/Aronia.Cli/packages.aot.lock.json || fail "the publish changed a lock file"
[[ "$("$WORK/publish/aronia" --version)" == "$VERSION"* ]] || fail "the binary doesn't report $VERSION"
file "$WORK/publish/aronia" | grep -q "ELF 64-bit" || fail "the binary isn't a native executable"
ok "one native executable ($(du -h "$WORK/publish/aronia" | cut -f1)), reporting $VERSION"
cp "$WORK/publish/aronia" "$WORK/bin/linux-x64/aronia"
cp LICENSE "$WORK/publish/LICENSE"
cp src/Aronia.Cli/Docs/LICENSE.md "$WORK/publish/LICENSE-docs.md"
tar -C "$WORK/publish" -czf "$WORK/dist/aronia-$VERSION-linux-x64.tar.gz" aronia LICENSE LICENSE-docs.md
(cd "$WORK/dist" && sha256sum aronia-* > SHA256SUMS && sha256sum -c SHA256SUMS >/dev/null) || fail "the checksum doesn't verify"
tar -xzOf "$WORK/dist/aronia-$VERSION-linux-x64.tar.gz" LICENSE-docs.md | grep -q "CC BY-SA 4.0" || fail "the archive has no LICENSE-docs.md"
ok "archived with LICENSE, LICENSE-docs.md and its SHA-256"

step "npm: the aronia-cms wrapper and @aronia-cms/cli-linux-x64, installed from tarballs; npx aronia-cms"
# pack-npm.mjs stamps the version into packages/*/package.json and restores them afterwards. Other steps read those files
# (and the gate fails a run that sees the tree change), so beside them it packs a copy of the workspace.
PACK_ROOT="$ROOT"
if prebuilt; then
  require_built packages/aronia-cms/dist/platform.js
  PACK_ROOT="$WORK/workspace"
  mkdir -p "$PACK_ROOT/scripts"
  cp scripts/pack-npm.mjs "$PACK_ROOT/scripts/"
  # Not what other steps write under packages/ meanwhile. pnpm's links in node_modules are relative, so they hold in the copy.
  tar --exclude='packages/*/test' --exclude='.astro*' --exclude=storybook-static --exclude=.vite --exclude=.vite-temp --exclude=test-results -cf - package.json pnpm-workspace.yaml pnpm-lock.yaml LICENSE packages \
    | tar -xf - -C "$PACK_ROOT"
  ln -s "$ROOT/node_modules" "$PACK_ROOT/node_modules"
else
  pnpm install --frozen-lockfile >"$WORK/pnpm.log" 2>&1 && pnpm --filter aronia-cms build >>"$WORK/pnpm.log" 2>&1 || { tail -20 "$WORK/pnpm.log" >&2; fail "building the wrapper failed"; }
fi
node scripts/pack-cli-npm.mjs "$VERSION" "$WORK/bin" "$WORK/npm" >"$WORK/pack.log" 2>&1 || { cat "$WORK/pack.log" >&2; fail "packing the platform package failed"; }
node "$PACK_ROOT/scripts/pack-npm.mjs" "$VERSION" "$WORK/npm-all" >>"$WORK/pack.log" 2>&1 || { cat "$WORK/pack.log" >&2; fail "packing the wrapper failed"; }
git diff --quiet -- packages || fail "packing changed a tracked package.json"
WRAPPER="$WORK/npm-all/aronia-cms-$VERSION.tgz"
PLATFORM="$WORK/npm/aronia-cms-cli-linux-x64-$VERSION.tgz"
[[ -f "$WRAPPER" && -f "$PLATFORM" ]] || fail "missing tarballs"
tar -xzOf "$WRAPPER" package/package.json | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const p=JSON.parse(s);const v=process.argv[1];if(p.optionalDependencies?.["@aronia-cms/cli-linux-x64"]!==v||p.optionalDependencies?.["@aronia-cms/cli-win32-x64"]!==v||p.bin?.aronia!=="./dist/bin.js")process.exit(1);})' "$VERSION" \
  || fail "the wrapper doesn't name its platform packages at $VERSION"
tar -xzOf "$PLATFORM" package/package.json | grep -q '"os": \[' || fail "the platform package has no os field"
for pkg in "$WRAPPER" "$PLATFORM"; do
  tar -xzOf "$pkg" package/package.json | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const p=JSON.parse(s);if(p.license!=="MPL-2.0"||!p.repository?.url)process.exit(1);})' \
    || fail "$(basename "$pkg") isn't MPL-2.0 with a repository"
  tar -xzOf "$pkg" package/LICENSE | sed -n 1p | grep -q "Mozilla Public License Version 2.0" || fail "$(basename "$pkg") has no LICENSE"
done
tar -xzOf "$PLATFORM" package/LICENSE-docs.md | grep -q "CC BY-SA 4.0" || fail "$(basename "$PLATFORM") has no LICENSE-docs.md"
for pkg in "$WORK"/npm-all/*.tgz; do
  tar -xzf "$pkg" -O package/LICENSE >/dev/null 2>&1 || fail "$(basename "$pkg") has no LICENSE"
done
# The other platforms' packages don't exist outside a release: overridden away, the linux-x64 one taken from its tarball.
cat >"$WORK/project/package.json" <<JSON
{ "name": "npx-check", "private": true,
  "overrides": { "@aronia-cms/cli-linux-x64": "file:$PLATFORM", "@aronia-cms/cli-linux-arm64": "-", "@aronia-cms/cli-darwin-arm64": "-", "@aronia-cms/cli-win32-x64": "-" } }
JSON
(cd "$WORK/project" && npm install --no-audit --no-fund "$WRAPPER") >"$WORK/npm-install.log" 2>&1 || { cat "$WORK/npm-install.log" >&2; fail "npm install failed"; }
out="$(cd "$WORK/project" && npx aronia-cms --version)"
[[ "$out" == "$VERSION"* ]] || fail "npx aronia-cms --version printed '$out'"
(cd "$WORK/project" && npx aronia-cms codegen --help) | grep -q "aronia codegen" || fail "npx aronia-cms doesn't pass arguments through"
set +e; (cd "$WORK/project" && npx aronia-cms no-such-command >/dev/null 2>&1); code=$?; set -e
[[ $code -ne 0 ]] || fail "npx aronia-cms doesn't pass the exit code through"
ok "npx aronia-cms runs the native binary ($out), with its arguments and exit code"

step "Homebrew formula and winget manifests from the checksums"
node scripts/packaging.mjs "$VERSION" "$WORK/dist/SHA256SUMS" "$WORK/packaging" --repo example/aronia >"$WORK/packaging.log" 2>&1 \
  && fail "the manifests were written without the other platforms' archives"
grep -q "needs" "$WORK/packaging.log" || { cat "$WORK/packaging.log" >&2; fail "a missing archive wasn't named"; }
for rid in linux-arm64 osx-arm64 win-x64; do echo "0000000000000000000000000000000000000000000000000000000000000000  aronia-$VERSION-$rid.tar.gz" >>"$WORK/dist/SHA256SUMS"; done
sed -i "s/aronia-$VERSION-win-x64.tar.gz/aronia-$VERSION-win-x64.zip/" "$WORK/dist/SHA256SUMS"
node scripts/packaging.mjs "$VERSION" "$WORK/dist/SHA256SUMS" "$WORK/packaging" --repo example/aronia >"$WORK/packaging.log" 2>&1 || { cat "$WORK/packaging.log" >&2; fail "filling the manifests failed"; }
grep -q "sha256 \"$(cut -d' ' -f1 <"$WORK/dist/SHA256SUMS" | head -1)\"" "$WORK/packaging/homebrew/aronia.rb" || fail "the formula doesn't carry the linux-x64 archive's checksum"
grep -q "InstallerUrl: https://github.com/example/aronia/releases/download/v$VERSION/aronia-$VERSION-win-x64.zip" "$WORK/packaging/winget/Aronia.Cli.installer.yaml" || fail "the winget installer manifest doesn't point at the release"
! grep -rq "{{" "$WORK/packaging" || fail "a placeholder was left in the manifests"
grep -q '^  license "MPL-2.0"$' "$WORK/packaging/homebrew/aronia.rb" && grep -q "^License: MPL-2.0$" "$WORK/packaging/winget/Aronia.Cli.locale.en-US.yaml" \
  || fail "the formula or the winget manifest doesn't say MPL-2.0"
ok "the formula and the winget manifests carry the release's URLs and checksums"

printf '\n\033[32mThe CLI distribution proof passed: a native linux-x64 binary, npx aronia-cms running it, and the package-manager manifests.\033[0m\n'
