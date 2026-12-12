#!/usr/bin/env bash
# The M6 proof (docs/spec/12-roadmap.md): `dotnet new aronia && aspire run` gives a working, previewable site that
# revalidates on publish.
#
#   1. Pack every Aronia NuGet package (one shared version) into a local feed, and the npm packages as tarballs.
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
#   6. Revalidation: the page is served from the front end's cache; publish the change, and the front end serves it
#      as soon as the signed revalidate webhook purges the page (the cache keeps pages for an hour otherwise).
#   7. aronia dev: the same loop without Aspire.
#   8. The Astro starter (`--frontend astro`, M10-C1): built and type-checked (astro check, astro build), then run
#      under aronia dev: the seeded page through the catch-all page, preview (the handshake, the HttpOnly cookie, the
#      draft with editable attributes, the bridge's stream, exit) and revalidation (the middleware's page cache purged
#      by the signed webhook); then under its own AppHost (M10-C2): the seeded page through AddJavaScriptApp.
#   9. Tear everything down: the AppHost (which stops its containers and processes), the data volume, user secrets.
#
# Needs: podman (or docker), dotnet, node, npm, pnpm, curl. The ports the template uses (5180, 5181, 15180, 19180,
# 20180) must be free; ARONIA_E2E_TPL_{CMS,WEB,DASHBOARD}_PORT move them. ARONIA_E2E_SKIP_TESTS=1 skips the project's
# tests. ARONIA_E2E_UPDATE=1 writes the starter's skill back into the template when it changed. ARONIA_E2E_ASPIRE names
# an Aspire CLI (`dotnet tool install Aspire.Cli --tool-path …`): the AppHost then starts with `aspire run --detach` and
# stops with `aspire stop`; without it, the built AppHost runs directly (what `aspire run` and `dotnet run` start).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK="$ROOT/artifacts/e2e-template"
VERSION="0.1.0-e2e.$(date +%s)"
CMS_PORT="${ARONIA_E2E_TPL_CMS_PORT:-5180}"
WEB_PORT="${ARONIA_E2E_TPL_WEB_PORT:-5181}"
DASHBOARD_PORT="${ARONIA_E2E_TPL_DASHBOARD_PORT:-15180}"
CMS="http://localhost:$CMS_PORT"
WEB="http://localhost:$WEB_PORT"
PROJECT="$WORK/Example"
SECRETS_ID="aronia-e2e-$$-$(date +%s)"
VOLUME="example-apphost-cms-pgdata"
CONTAINER_CLI="$(command -v podman || command -v docker)"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export NUGET_PACKAGES="$WORK/nuget-packages" ARONIA_CONFIG_DIR="$WORK/aronia-config" ARONIA_AGENT=0
[[ "$CONTAINER_CLI" == *podman ]] && export ASPIRE_CONTAINER_RUNTIME=podman

APPHOST_PID=""
ASPIRE="${ARONIA_E2E_ASPIRE:-}"
DEV_PID=""
DEV_CONTAINER="aronia-dev-example"
ASTRO_CONTAINER="aronia-dev-astrosite"
export ASTRO_TELEMETRY_DISABLED=1

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$@"; }
expect_contains() {
  grep -qF -- "$2" "$1" || { echo "--- $1:" >&2; head -c 3000 "$1" >&2; echo >&2; fail "$3: expected to find $2"; }
  ok "$3"
}
aronia() { (cd "$PROJECT" && dotnet aronia "$@"); }
# build_in DIR LOG ARGS…: dotnet build, once more (twice at most) when the runtime itself crashed ("Internal CLR error",
# which this machine's SDK hits under load); any other failure fails at once.
build_in() {
  local dir="$1" log="$2"; shift 2
  for attempt in 1 2 3; do
    (cd "$dir" && dotnet build "$@") >"$log" 2>&1 && return 0
    grep -q "Internal CLR error" "$log" || return 1
    echo "  (the build crashed with an internal CLR error; attempt $attempt, retrying)"
  done
  return 1
}

# The AppHost running now: the project's folder and the AppHost's name (the TanStack project's, then the Astro one's).
APPHOST_PROJECT="$PROJECT"
APPHOST_NAME="Example.AppHost"
ASTRO_VOLUME="astrosite-apphost-cms-pgdata"

# start_apphost: what `aspire run` starts (aspire run --detach with ARONIA_E2E_ASPIRE, else the built AppHost directly).
start_apphost() {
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

containers() { "$CONTAINER_CLI" ps -a --format '{{.Names}}' | grep -E '^cms-postgres-' || true; }

cleanup() {
  local status=$?
  set +e
  if [[ -n "$DEV_PID" ]] && kill -0 "$DEV_PID" 2>/dev/null; then
    kill -TERM "$DEV_PID"
    for _ in $(seq 1 60); do kill -0 "$DEV_PID" 2>/dev/null || break; sleep 1; done
    kill -0 "$DEV_PID" 2>/dev/null && kill -KILL "$DEV_PID"
  fi
  for c in "$DEV_CONTAINER" "$ASTRO_CONTAINER"; do
    "$CONTAINER_CLI" rm -f "$c" >/dev/null 2>&1
    "$CONTAINER_CLI" volume rm -f "$c-pgdata" >/dev/null 2>&1
  done
  if [[ -n "$APPHOST_PID" ]] && kill -0 "$APPHOST_PID" 2>/dev/null; then
    # A graceful stop: the AppHost tells DCP to stop every resource it started (containers and processes).
    stop_apphost
    for _ in $(seq 1 90); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 1; done
    kill -0 "$APPHOST_PID" 2>/dev/null && kill -KILL "$APPHOST_PID"
    wait "$APPHOST_PID" 2>/dev/null
  fi
  for _ in $(seq 1 30); do [[ -z "$(containers)" ]] && break; sleep 1; done
  # DCP and the processes it ran finish on their own once the AppHost is gone; anything still running is stopped.
  for _ in $(seq 1 30); do pgrep -f "$WORK/nuget-packages/aspire" >/dev/null || break; sleep 1; done
  for pid in $(pgrep -f "$WORK/nuget-packages/aspire"); do kill "$pid" 2>/dev/null; done
  for c in $(containers); do "$CONTAINER_CLI" rm -f "$c" >/dev/null 2>&1; done
  "$CONTAINER_CLI" volume rm -f "$VOLUME" >/dev/null 2>&1
  "$CONTAINER_CLI" volume rm -f "$ASTRO_VOLUME" >/dev/null 2>&1
  rm -rf "$HOME/.microsoft/usersecrets/$SECRETS_ID" "$HOME/.microsoft/usersecrets/$SECRETS_ID-astro"
  [[ -n "$(containers)" ]] && echo "warning: containers left: $(containers)" >&2
  "$CONTAINER_CLI" volume exists "$VOLUME" 2>/dev/null && echo "warning: volume $VOLUME left" >&2
  if [[ $status -ne 0 ]]; then echo "Logs are in $WORK (apphost-*.log, aspire-*.log, build.log, …)." >&2; fi
  exit $status
}
trap cleanup EXIT INT TERM

for port in "$CMS_PORT" "$WEB_PORT" "$DASHBOARD_PORT" $((DASHBOARD_PORT + 4000)) $((DASHBOARD_PORT + 5000)); do
  if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then fail "port $port is in use (see ARONIA_E2E_TPL_*_PORT)"; fi
done
[[ -z "$(containers)" ]] || fail "containers named cms-postgres-* exist already: $(containers)"
"$CONTAINER_CLI" volume exists "$VOLUME" 2>/dev/null && fail "the volume $VOLUME exists already"
"$CONTAINER_CLI" volume exists "$ASTRO_VOLUME" 2>/dev/null && fail "the volume $ASTRO_VOLUME exists already"
"$CONTAINER_CLI" container exists "$DEV_CONTAINER" 2>/dev/null && fail "the container $DEV_CONTAINER exists already"
"$CONTAINER_CLI" container exists "$ASTRO_CONTAINER" 2>/dev/null && fail "the container $ASTRO_CONTAINER exists already"

rm -rf "$WORK"
mkdir -p "$WORK/feed" "$WORK/npm" "$WORK/hive"
cd "$ROOT"

step "Packing the NuGet packages ($VERSION) and the npm packages"
for project in src/Aronia src/Aronia.Abstractions src/Aronia.Core src/Aronia.Postgres src/Aronia.GraphQL src/Aronia.AspNetCore src/Aronia.Identity src/Aronia.Mcp src/Aronia.Admin src/Aronia.Media.NetVips src/Aronia.Blobs.S3 src/Aronia.Blobs.Azure src/Aronia.Search.Vector src/Aronia.Razor src/Aronia.Testing \
  src/Aronia.Aspire.Hosting src/Aronia.Cli templates/Aronia.Templates; do
  env -u NUGET_PACKAGES dotnet pack "$project" -nologo -v q -o "$WORK/feed" -p:Version="$VERSION" >>"$WORK/pack.log" 2>&1 || { cat "$WORK/pack.log" >&2; fail "packing $project failed"; }
done
pnpm install --frozen-lockfile --silent
pnpm --filter "./packages/*" build >/dev/null
node scripts/pack-npm.mjs "$VERSION" "$WORK/npm" || fail "packing the npm packages failed"
for package in client richtext preview react tanstack-start astro; do
  tarball="$WORK/npm/aronia-cms-$package-$VERSION.tgz"
  [[ -f "$tarball" ]] || fail "no $tarball: the npm packages aren't stamped with the NuGet version"
  tar -xzOf "$tarball" package/package.json | json '[$.version, ...Object.entries($.dependencies ?? {}).filter(([k]) => k.startsWith("@aronia-cms/")).map(([, v]) => v)].every(v => v === process.argv[2])' "$VERSION" \
    | grep -qx true || fail "@aronia-cms/$package's package.json isn't at $VERSION throughout"
done
[[ -z "$(git status --porcelain -- packages)" ]] || fail "packing changed tracked files under packages/"
ok "$(ls "$WORK/feed" | wc -l) NuGet packages and $(ls "$WORK/npm" | wc -l) npm tarballs, all at $VERSION"
# The generated project has no lock files yet (its first restore writes them), so CI's locked restore is for this repo only.
unset ContinuousIntegrationBuild

step "dotnet new aronia -n Example --frontend tanstack --skill --cms-port $CMS_PORT --web-port $WEB_PORT"
dotnet new install "$WORK/feed/Aronia.Templates.$VERSION.nupkg" --debug:custom-hive "$WORK/hive" >"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "installing the template failed"; }
dotnet new aronia -n Example --frontend tanstack --skill --cms-port "$CMS_PORT" --web-port "$WEB_PORT" -o "$PROJECT" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia failed"; }
for path in aronia.json Example.slnx Example.AppHost/AppHost.cs Example.Cms/Program.cs Example.Model/aronia.schema.json Example.Tests/SiteTests.cs \
  web/src/aronia.gen.ts web/src/routes/\$.tsx web/src/server.ts seed/plan.yaml .claude/skills/aronia/SKILL.md .config/dotnet-tools.json .mcp.json; do
  [[ -f "$PROJECT/$path" ]] || fail "the project has no $path"
done
grep -q "<AroniaVersion>$VERSION</AroniaVersion>" "$PROJECT/Directory.Packages.props" || fail "the template doesn't pin its own version"
json 'Object.entries($.dependencies).filter(([k]) => k.startsWith("@aronia-cms/")).every(([, v]) => v === process.argv[2])' "$VERSION" <"$PROJECT/web/package.json" \
  | grep -qx true || fail "the front end's @aronia-cms/* dependencies aren't pinned to $VERSION"
ok "the layout of docs/spec/11-dx-testing.md#project-template, the NuGet and npm packages pinned to $VERSION"

# The test's own wiring, not the template's: the local feed (Aronia.* only) with nuget.org, the user's package cache
# as a read-only fallback, the npm tarballs, a unique user-secrets id, and the ports.
cat >"$PROJECT/nuget.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="aronia-local" value="$WORK/feed" />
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
# The front end on the npm tarballs.
wire_npm() {
  (cd "$1" && node -e '
const fs = require("fs"); const dir = process.argv[1];
const p = JSON.parse(fs.readFileSync("package.json", "utf8")); const map = {};
for (const f of fs.readdirSync(dir)) { const m = /^aronia-cms-(.+)-\d+\.\d+\.\d+.*\.tgz$/.exec(f); if (m) map["@aronia-cms/" + m[1]] = "file:" + dir + "/" + f; }
for (const k of Object.keys(p.dependencies)) if (map[k]) p.dependencies[k] = map[k];
p.overrides = map; fs.writeFileSync("package.json", JSON.stringify(p, null, 2) + "\n");' "$WORK/npm")
}
wire_npm "$PROJECT/web"
sed -i "s|<UserSecretsId>[^<]*</UserSecretsId>|<UserSecretsId>$SECRETS_ID</UserSecretsId>|" "$PROJECT/Example.AppHost/Example.AppHost.csproj"
# The ports come from --cms-port and --web-port: aronia.json, the host's launch profile, .mcp.json and cms.ts; the AppHost
# reads both from aronia.json. Only the dashboard's own ports are moved by hand.
for file in Example.Cms/Properties/launchSettings.json aronia.json .mcp.json web/src/server/cms.ts; do
  grep -q "localhost:$CMS_PORT" "$PROJECT/$file" || fail "$file doesn't use --cms-port"
done
json '$.dev.webPort === Number(process.argv[2]) && $.preview.url.startsWith(`http://localhost:${process.argv[2]}/`)' "$WEB_PORT" <"$PROJECT/aronia.json" \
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
  ok "Example.Tests passes (Aronia.Testing on a real Postgres)"
fi

step "dotnet new aronia -n Acme.Site --frontend none: a dotted name, no front end"
DOTTED="$WORK/Acme.Site"
dotnet new aronia -n Acme.Site --frontend none -o "$DOTTED" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia -n Acme.Site failed"; }
[[ ! -e "$DOTTED/web" ]] || fail "--frontend none wrote a web folder"
json '[$.codegen, $.preview, $.dev.web, $.dev.webPort].every(v => v === undefined) && $.dev.host === "Acme.Site.Cms" && $.model === "Acme.Site.Model"' <"$DOTTED/aronia.json" \
  | grep -qx true || { cat "$DOTTED/aronia.json" >&2; fail "aronia.json for --frontend none names a front end"; }
grep -q "Projects.Acme_Site_Cms" "$DOTTED/Acme.Site.AppHost/AppHost.cs" || fail "the AppHost doesn't name Aspire's Projects.Acme_Site_Cms"
cp "$PROJECT/nuget.config" "$DOTTED/nuget.config"
sed -i "s|<UserSecretsId>[^<]*</UserSecretsId>|<UserSecretsId>$SECRETS_ID-dotted</UserSecretsId>|" "$DOTTED/Acme.Site.AppHost/Acme.Site.AppHost.csproj"
build_in "$DOTTED" "$WORK/build-dotted.log" Acme.Site.slnx -nologo -p:AroniaVerifyManifest=true || { tail -40 "$WORK/build-dotted.log" >&2; fail "the dotted, front-end-less project didn't build"; }
grep -q " 0 Warning(s)" "$WORK/build-dotted.log" || { grep -i "warning" "$WORK/build-dotted.log" | sort -u >&2; fail "the dotted project's build has warnings"; }
ok "Acme.Site builds with zero warnings, with no front end and no dangling codegen, preview or dev.web settings"

step "Starting the AppHost: Postgres, the host, the seed, codegen and the front end"
start_apphost
for _ in $(seq 1 180); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$APPHOST_PID" || fail "the AppHost exited"; sleep 1; done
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
for _ in $(seq 1 120); do
  curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/" -o "$WORK/home.json" 2>/dev/null && break
  sleep 1
done
[[ "$(json '$.entry.fields.heading' <"$WORK/home.json")" == "Welcome" ]] || fail "the seed wasn't applied"
HOME_ID="$(json '$.entry.id' <"$WORK/home.json")"
ok "the seed plan was applied on first run (the front page is published)"
for _ in $(seq 1 180); do
  curl -fsS -o "$WORK/page.html" "$WEB/" 2>/dev/null && grep -q "<h1>Welcome</h1>" "$WORK/page.html" && break
  sleep 1
done
expect_contains "$WORK/page.html" "<h1>Welcome</h1>" "the front end renders the seeded front page"
# The AppHost makes the front end the site's origin (Aronia:Sites:main:Origin), so the head's links are absolute, and a
# development host's site isn't indexable.
expect_contains "$WORK/page.html" "<link rel=\"canonical\" href=\"$WEB/\"/>" "the page head has its canonical link, absolute on the site's origin"
expect_contains "$WORK/page.html" "\"@type\":\"WebPage\",\"@id\":\"$WEB/\"" "the page head has its structured data"
expect_contains "$WORK/page.html" '<meta name="robots" content="noindex"/>' "the page head asks not to be indexed (development)"
curl -fsS -o "$WORK/about.html" "$WEB/about"
expect_contains "$WORK/about.html" "<h1>About</h1>" "a page under the front page renders through the catch-all route"

step "The skill (--skill) is the one aronia skill writes for this project"
aronia login >"$WORK/login.json"
aronia skill print >"$WORK/skill.json"
for file in SKILL.md reference.md; do
  key="$( [[ $file == SKILL.md ]] && echo skill || echo reference )"
  node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>process.stdout.write(JSON.parse(s).data[process.argv[1]]))' "$key" <"$WORK/skill.json" >"$WORK/$file"
  if ! diff -q <(cat "$PROJECT/.claude/skills/aronia/$file") "$WORK/$file" >/dev/null; then
    if [[ "${ARONIA_E2E_UPDATE:-}" == "1" ]]; then
      sed 's/Example/AroniaStarter/g; s/^aronia-skill-version: .*/aronia-skill-version: 0.0.0-aronia/' "$WORK/$file" \
        >"$ROOT/templates/Aronia.Templates/content/aronia/.claude/skills/aronia/$file"
      echo "  updated the template's $file"
    else
      diff <(cat "$PROJECT/.claude/skills/aronia/$file") "$WORK/$file" | head -20 >&2
      fail "the template's .claude/skills/aronia/$file is stale (ARONIA_E2E_UPDATE=1 rewrites it)"
    fi
  fi
done
ok "the template's skill is current"

step "Preview: a draft in a changeset, seen only through the front end's preview"
CHANGESET="$(aronia cs new "Preview check" | json '$.data.id ?? $.data.changeset.id')"
aronia set "$HOME_ID" heading="Draft welcome" --changeset "$CHANGESET" >/dev/null
aronia cs preview "$CHANGESET" >"$WORK/preview.json"
PREVIEW_TOKEN="$(json '$.data.token' <"$WORK/preview.json")"
[[ "$(json '$.data.url' <"$WORK/preview.json")" == "$WEB/__aronia/preview?path=/#token=$PREVIEW_TOKEN" ]] || fail "the preview link isn't the front end's (preview.url in aronia.json)"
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
curl -sS -N --max-time 3 -H "Cookie: aronia_preview=$PREVIEW_TOKEN" "$WEB/__aronia/preview/stream" >"$WORK/stream.txt" 2>/dev/null || true
expect_contains "$WORK/stream.txt" "event: ready" "the bridge's event stream is proxied with the cookie's token"
curl -sS -o /dev/null -D "$WORK/exit.headers" "$WEB/__aronia/preview/exit?path=/"
grep -qi "^set-cookie: aronia_preview=;.*Max-Age=0" "$WORK/exit.headers" || fail "exiting preview doesn't clear the cookie"
ok "exit clears the cookie"

step "Revalidation: publishing purges the front end's cached page through the signed webhook"
curl -fsS -o /dev/null "$WEB/"
curl -fsS -D "$WORK/cached.headers" -o "$WORK/cached.html" "$WEB/"
grep -qi "^x-aronia-cache: hit" "$WORK/cached.headers" || fail "the front end doesn't cache the page"
expect_contains "$WORK/cached.html" "<h1>Welcome</h1>" "the page is served from the front end's cache (kept an hour unless purged)"
confirm="$(aronia cs publish "$CHANGESET" 2>/dev/null | json '$.error.details.confirmToken')" || true
aronia cs publish "$CHANGESET" --confirm "$confirm" >"$WORK/publish.json"
[[ "$(json '$.data.changeset.state' <"$WORK/publish.json")" == "published" ]] || fail "the changeset wasn't published"
for _ in $(seq 1 60); do
  curl -fsS -o "$WORK/after.html" "$WEB/" && grep -q "<h1>Draft welcome</h1>" "$WORK/after.html" && break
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
stop_apphost
for _ in $(seq 1 90); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 1; done
kill -0 "$APPHOST_PID" 2>/dev/null && fail "the AppHost didn't stop"
APPHOST_PID=""
for _ in $(seq 1 30); do [[ -z "$(containers)" ]] && break; sleep 1; done
[[ -z "$(containers)" ]] || fail "the AppHost left containers: $(containers)"
ok "the AppHost stopped its containers and processes"
"$CONTAINER_CLI" volume exists "$VOLUME" || fail "the data volume $VOLUME wasn't persistent"
ok "the data volume persisted (removed now)"

step "aronia dev: the same loop without Aspire"
(cd "$PROJECT" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 40252)) --text) >"$WORK/dev.log" 2>&1 &
DEV_PID=$!
for _ in $(seq 1 300); do
  curl -fsS -o "$WORK/dev.html" "$WEB/" 2>/dev/null && grep -q "<h1>Welcome</h1>" "$WORK/dev.html" && break
  kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev.log" >&2; fail "aronia dev exited"; }
  sleep 1
done
expect_contains "$WORK/dev.html" "<h1>Welcome</h1>" "aronia dev starts Postgres, the host (dotnet watch), the seed and the front end"
kill -TERM "$DEV_PID"
for _ in $(seq 1 60); do kill -0 "$DEV_PID" 2>/dev/null || break; sleep 1; done
kill -0 "$DEV_PID" 2>/dev/null && fail "aronia dev didn't stop"
DEV_PID=""
[[ "$("$CONTAINER_CLI" container inspect -f '{{.State.Running}}' "$DEV_CONTAINER")" == "false" ]] || fail "aronia dev left Postgres running"
ok "Ctrl+C (or SIGTERM) stops the processes and the container, and keeps the volume"
"$CONTAINER_CLI" rm -f "$DEV_CONTAINER" >/dev/null 2>&1
"$CONTAINER_CLI" volume rm -f "$DEV_CONTAINER-pgdata" >/dev/null 2>&1

step "dotnet new aronia -n AstroSite --frontend astro: the Astro starter"
ASTRO_PROJECT="$WORK/AstroSite"
dotnet new aronia -n AstroSite --frontend astro --cms-port "$CMS_PORT" --web-port "$WEB_PORT" -o "$ASTRO_PROJECT" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia --frontend astro failed"; }
for path in web/astro.config.mjs "web/src/pages/[...path].astro" web/src/pages/404.astro web/src/middleware.ts web/src/aronia.gen.ts web/src/templates/PageTemplate.astro; do
  [[ -f "$ASTRO_PROJECT/$path" ]] || fail "the Astro project has no $path"
done
[[ ! -e "$ASTRO_PROJECT/web/vite.config.ts" && ! -e "$ASTRO_PROJECT/web-astro" ]] || fail "the Astro project has the TanStack front end's files"
json '$.codegen.output === "web/src/aronia.gen.ts" && $.dev.web === "web" && $.dev.webPort === Number(process.argv[2]) && $.preview.url.startsWith(`http://localhost:${process.argv[2]}/__aronia/preview`)' "$WEB_PORT" <"$ASTRO_PROJECT/aronia.json" \
  | grep -qx true || { cat "$ASTRO_PROJECT/aronia.json" >&2; fail "aronia.json for --frontend astro doesn't name its front end"; }
grep -q 'AddJavaScriptApp("web", "../web")' "$ASTRO_PROJECT/AstroSite.AppHost/AppHost.cs" || fail "the AppHost doesn't run the Astro front end"
json 'Object.entries($.dependencies).filter(([k]) => k.startsWith("@aronia-cms/")).every(([, v]) => v === process.argv[2])' "$VERSION" <"$ASTRO_PROJECT/web/package.json" \
  | grep -qx true || fail "the Astro front end's @aronia-cms/* dependencies aren't pinned to $VERSION"
cp "$PROJECT/nuget.config" "$ASTRO_PROJECT/nuget.config"
wire_npm "$ASTRO_PROJECT/web"
sed -i "s|<UserSecretsId>[^<]*</UserSecretsId>|<UserSecretsId>$SECRETS_ID-astro</UserSecretsId>|" "$ASTRO_PROJECT/AstroSite.AppHost/AstroSite.AppHost.csproj"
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
(cd "$ASTRO_PROJECT" && exec dotnet aronia dev --pg-port $((DASHBOARD_PORT + 40253)) --text) >"$WORK/dev-astro.log" 2>&1 &
DEV_PID=$!
for _ in $(seq 1 300); do
  curl -fsS -o "$WORK/astro.html" "$WEB/" 2>/dev/null && grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro.html" && break
  kill -0 "$DEV_PID" 2>/dev/null || { tail -30 "$WORK/dev-astro.log" >&2; fail "aronia dev exited (Astro project)"; }
  sleep 1
done
grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro.html" || { tail -30 "$WORK/dev-astro.log" >&2; head -c 2000 "$WORK/astro.html" >&2; fail "the Astro front end doesn't render the seeded front page"; }
ok "the Astro front end renders the seeded front page (the catch-all page over resolve)"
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
curl -sS -N --max-time 3 -H "Cookie: aronia_preview=$PREVIEW_TOKEN" "$WEB/__aronia/preview/stream" >"$WORK/astro-stream.txt" 2>/dev/null || true
expect_contains "$WORK/astro-stream.txt" "event: ready" "the bridge's event stream is proxied by the middleware"
curl -sS -o /dev/null -D "$WORK/astro-exit.headers" "$WEB/__aronia/preview/exit?path=/"
grep -qi "^set-cookie: aronia_preview=;.*Max-Age=0" "$WORK/astro-exit.headers" || fail "exiting preview (Astro) doesn't clear the cookie"
ok "outside preview the page is published content; exit clears the cookie"
curl -fsS -o /dev/null "$WEB/"
curl -fsS -D "$WORK/astro-cached.headers" -o /dev/null "$WEB/"
grep -qi "^x-aronia-cache: hit" "$WORK/astro-cached.headers" || { cat "$WORK/astro-cached.headers" >&2; fail "the Astro front end doesn't cache the page"; }
confirm="$(aronia_astro cs publish "$CHANGESET" 2>/dev/null | json '$.error.details.confirmToken')" || true
aronia_astro cs publish "$CHANGESET" --confirm "$confirm" >/dev/null
for _ in $(seq 1 60); do
  curl -fsS -o "$WORK/astro-after.html" "$WEB/" && grep -qE "<h1( [^>]*)?>Draft welcome</h1>" "$WORK/astro-after.html" && break
  sleep 0.5
done
grep -qE "<h1( [^>]*)?>Draft welcome</h1>" "$WORK/astro-after.html" || fail "after the publish the Astro front end still serves the old page"
ok "the page is cached until the publish's signed revalidate webhook purges it"
kill -TERM "$DEV_PID"
for _ in $(seq 1 60); do kill -0 "$DEV_PID" 2>/dev/null || break; sleep 1; done
kill -0 "$DEV_PID" 2>/dev/null && fail "aronia dev didn't stop (Astro project)"
DEV_PID=""
(exec 3<>"/dev/tcp/127.0.0.1/$WEB_PORT") 2>/dev/null && fail "the Astro dev server outlived aronia dev"
ok "aronia dev stops the Astro dev server with the rest"
"$CONTAINER_CLI" rm -f "$ASTRO_CONTAINER" >/dev/null 2>&1
"$CONTAINER_CLI" volume rm -f "$ASTRO_CONTAINER-pgdata" >/dev/null 2>&1

step "The Astro starter under its AppHost (what aspire run starts): Postgres, the host, the seed and the Astro front end"
APPHOST_PROJECT="$ASTRO_PROJECT"
APPHOST_NAME="AstroSite.AppHost"
start_apphost
for _ in $(seq 1 180); do curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && break; kill -0 "$APPHOST_PID" || fail "the Astro AppHost exited"; sleep 1; done
curl -fsS -o /dev/null "$CMS/health/ready" || fail "the host didn't become ready (Astro AppHost)"
for _ in $(seq 1 240); do
  curl -fsS -o "$WORK/astro-apphost.html" "$WEB/" 2>/dev/null && grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro-apphost.html" && break
  kill -0 "$APPHOST_PID" 2>/dev/null || fail "the Astro AppHost exited"
  sleep 1
done
grep -qE "<h1( [^>]*)?>Welcome</h1>" "$WORK/astro-apphost.html" || { head -c 2000 "$WORK/astro-apphost.html" >&2; fail "the Astro AppHost's front end doesn't render the seeded front page"; }
ok "the AppHost runs the Astro front end (AddJavaScriptApp) beside the host, which applied the seed"
stop_apphost
for _ in $(seq 1 90); do kill -0 "$APPHOST_PID" 2>/dev/null || break; sleep 1; done
kill -0 "$APPHOST_PID" 2>/dev/null && fail "the Astro AppHost didn't stop"
APPHOST_PID=""
for _ in $(seq 1 30); do [[ -z "$(containers)" ]] && break; sleep 1; done
[[ -z "$(containers)" ]] || fail "the Astro AppHost left containers: $(containers)"
"$CONTAINER_CLI" volume rm -f "$ASTRO_VOLUME" >/dev/null 2>&1
(exec 3<>"/dev/tcp/127.0.0.1/$WEB_PORT") 2>/dev/null && fail "the Astro front end outlived its AppHost"
ok "the Astro AppHost stopped its containers and processes"

printf '\n\033[32mThe template E2E passed: dotnet new aronia gives a working, previewable site that revalidates on publish, with TanStack Start or Astro.\033[0m\n'
