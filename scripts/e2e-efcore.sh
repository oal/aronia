#!/usr/bin/env bash
# The end-to-end proof of Aronia.EntityFrameworkCore (docs/spec/10-platform.md, "EF Core beside Aronia"): an app made
# from the packed template adds the packed bridge, migrates its own tables with dotnet ef, and reads published content
# in the same statements while the content changes under it.
#
#   1. Pack the NuGet packages the app uses (one shared version) into a local feed; `dotnet new aronia --frontend none`
#      from it; write the app over the starter (scripts/e2e-efcore/: the content model, the host with its DbContext and
#      a pooled one, the app's endpoints, the seed); add Aronia.EntityFrameworkCore and Microsoft.EntityFrameworkCore.Design.
#   2. Build with zero warnings; `dotnet ef migrations add` holds the app's table only (nothing of Aronia's), and
#      `dotnet ef database update` makes it, before Aronia's schema exists.
#   3. Start the host (Postgres in Podman), seed it with the CLI, and over the app's HTTP endpoints: reviews joined to
#      published articles and left-joined to their shared authors; the Norwegian variant and the fallback chain; filters
#      and sorts on fields on a pooled context, including a direct sort on a [Sortable] text field by its language
#      key; JSON-null summaries; the entry as its C# type after its context is gone;
#      decimals by equality; a type not allowed in a site; the refusals.
#   4. Change content under the running app: an edit published, a changeset published, an article unpublished.
#   5. Rename a content field ([RenamedFrom]), add a content type, and restart: the plan applies, the app's EF model has no pending changes,
#      and filters and entries read the renamed field.
#   6. `dotnet ef dbcontext optimize`: the same reads on the compiled model.
#
# Everything it starts is stopped and removed on exit; it writes under artifacts/e2e-efcore only. Needs: podman (or
# docker), dotnet, node, curl, and nuget.org (dotnet-ef and EF Core's design package). Ports: ARONIA_E2E_EF_PG_PORT
# (55496) and ARONIA_E2E_EF_CMS_PORT (5260).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK="$ROOT/artifacts/e2e-efcore"
VERSION="0.1.0-e2e.$(date +%s)"
EF_VERSION="10.0.15"
PG_PORT="${ARONIA_E2E_EF_PG_PORT:-55496}"
CMS_PORT="${ARONIA_E2E_EF_CMS_PORT:-5260}"
CMS="http://localhost:$CMS_PORT"
PROJECT="$WORK/Shop"
CONTAINER="aronia-e2e-efcore-pg-$$"
CONTAINER_CLI="$(command -v podman || command -v docker)"
CONNECTION="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=postgres;Database=shop"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export NUGET_PACKAGES="$WORK/nuget-packages" ARONIA_CONFIG_DIR="$WORK/aronia-config" ARONIA_AGENT=0
export ConnectionStrings__aronia="$CONNECTION"
unset ContinuousIntegrationBuild

CMS_PID=""

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 1; }
ok() { printf '  ok: %s\n' "$*"; }
# json EXPR [ARGS…]: reads JSON on stdin and prints EXPR evaluated with it as $ (strings unquoted).
json() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const $=JSON.parse(s);const v=eval(process.argv[1]);console.log(typeof v==="string"?v:JSON.stringify(v));})' "$@"; }
# expect NAME EXPR FILE [ARGS…]: EXPR over FILE's JSON must be true.
expect() {
  local name="$1" expr="$2" file="$3"; shift 3
  [[ "$(json "$expr" "$@" <"$file")" == "true" ]] || { echo "--- $file:" >&2; head -c 3000 "$file" >&2; echo >&2; fail "$name"; }
  ok "$name"
}
aronia() { (cd "$PROJECT" && dotnet aronia "$@"); }
ef() { (cd "$PROJECT" && dotnet ef "$@" --project Shop.Cms --context ShopDb); }
psql() { "$CONTAINER_CLI" exec "$CONTAINER" psql -U postgres -d shop -tAc "$1"; }
# get PATH OUT: GET from the app; fails on an HTTP error.
get() {
  local status
  status="$(curl -sS -o "$2" -w '%{http_code}' "$CMS$1")"
  [[ "$status" == 2* ]] || { cat "$2" >&2; fail "GET $1 answered $status"; }
}
# confirmed ARGS…: a CLI command that needs a confirm token (publishing, unpublishing), confirmed with its own.
confirmed() {
  local token
  token="$(aronia "$@" 2>/dev/null | json '$.error.details.confirmToken')" || true
  [[ -n "$token" && "$token" != "undefined" ]] || fail "aronia $* gave no confirm token"
  aronia "$@" --confirm "$token" >/dev/null
}

start_host() {
  (cd "$PROJECT" && ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="$CMS" Aronia__Worker__RunInterval=00:00:00.500 \
    dotnet run --no-build --no-launch-profile --project Shop.Cms) >>"$WORK/cms.log" 2>&1 &
  CMS_PID=$!
  for _ in $(seq 1 120); do
    curl -fsS -o /dev/null "$CMS/health/ready" 2>/dev/null && return 0
    kill -0 "$CMS_PID" 2>/dev/null || { tail -40 "$WORK/cms.log" >&2; fail "the host exited"; }
    sleep 0.5
  done
  tail -40 "$WORK/cms.log" >&2
  fail "the host didn't become ready"
}
stop_host() {
  [[ -n "$CMS_PID" ]] || return 0
  kill "$CMS_PID" 2>/dev/null || true
  wait "$CMS_PID" 2>/dev/null || true
  # dotnet run starts the host as a child: stop it by its port's owner if it outlived the parent.
  for pid in $(pgrep -f "$PROJECT/Shop.Cms/bin" || true); do kill "$pid" 2>/dev/null || true; done
  CMS_PID=""
}
build() {
  for attempt in 1 2 3; do
    (cd "$PROJECT" && dotnet build Shop.Cms -nologo) >"$WORK/build.log" 2>&1 && break
    grep -q "Internal CLR error" "$WORK/build.log" || { tail -40 "$WORK/build.log" >&2; fail "the app didn't build"; }
    echo "  (the build crashed with an internal CLR error; attempt $attempt, retrying)"
  done
  grep -q " 0 Warning(s)" "$WORK/build.log" || { grep -i "warning" "$WORK/build.log" | sort -u >&2; fail "the build has warnings"; }
}

cleanup() {
  local status=$?
  set +e
  stop_host
  (cd "$ROOT" && dotnet build-server shutdown >/dev/null 2>&1)
  "$CONTAINER_CLI" rm -f -v "$CONTAINER" >/dev/null 2>&1
  [[ $status -ne 0 ]] && echo "Logs are in $WORK (cms.log, build.log, ef-*.log)." >&2
  exit $status
}
trap cleanup EXIT INT TERM

rm -rf "$WORK"
mkdir -p "$WORK/feed" "$WORK/hive"
cd "$ROOT"

step "Packing the NuGet packages ($VERSION)"
for project in src/Aronia src/Aronia.Abstractions src/Aronia.Core src/Aronia.Postgres src/Aronia.Sqlite src/Aronia.GraphQL src/Aronia.AspNetCore src/Aronia.Identity \
  src/Aronia.Mcp src/Aronia.Admin src/Aronia.Statistics src/Aronia.EntityFrameworkCore src/Aronia.Cli templates/Aronia.Templates; do
  env -u NUGET_PACKAGES dotnet pack "$project" -nologo -v q -o "$WORK/feed" -p:Version="$VERSION" >>"$WORK/pack.log" 2>&1 || { cat "$WORK/pack.log" >&2; fail "packing $project failed"; }
done
[[ -f "$WORK/feed/Aronia.EntityFrameworkCore.$VERSION.nupkg" ]] || fail "no Aronia.EntityFrameworkCore package"
ok "$(ls "$WORK/feed" | wc -l) packages"

step "dotnet new aronia -n Shop --frontend none, with the app written over the starter"
dotnet new install "$WORK/feed/Aronia.Templates.$VERSION.nupkg" --debug:custom-hive "$WORK/hive" >"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "installing the template failed"; }
dotnet new aronia -n Shop --frontend none --cms-port "$CMS_PORT" -o "$PROJECT" --debug:custom-hive "$WORK/hive" >>"$WORK/new.log" 2>&1 || { cat "$WORK/new.log" >&2; fail "dotnet new aronia failed"; }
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
rm "$PROJECT/Shop.Model/StarterModel.cs"
cp scripts/e2e-efcore/ShopModel.cs "$PROJECT/Shop.Model/"
cp scripts/e2e-efcore/Program.cs scripts/e2e-efcore/ShopDb.cs scripts/e2e-efcore/ShopEndpoints.cs "$PROJECT/Shop.Cms/"
cp scripts/e2e-efcore/plan.yaml "$PROJECT/seed/plan.yaml"
# The packages a developer adds: the bridge (at the Aronia version) and EF Core's design-time package for dotnet ef.
sed -i 's|</ItemGroup>|  <PackageVersion Include="Aronia.EntityFrameworkCore" Version="$(AroniaVersion)" />\n    <PackageVersion Include="Microsoft.EntityFrameworkCore.Design" Version="'"$EF_VERSION"'" />\n  </ItemGroup>|' "$PROJECT/Directory.Packages.props"
sed -i 's|<PackageReference Include="Aronia.Media.NetVips" />|<PackageReference Include="Aronia.EntityFrameworkCore" />\n    <PackageReference Include="Microsoft.EntityFrameworkCore.Design" PrivateAssets="all" />|' "$PROJECT/Shop.Cms/Shop.Cms.csproj"
grep -q "Aronia.EntityFrameworkCore" "$PROJECT/Shop.Cms/Shop.Cms.csproj" || fail "the host project doesn't reference the bridge"
ok "Shop.Cms references Aronia and Aronia.EntityFrameworkCore $VERSION"

step "Restoring the tools (aronia, dotnet-ef) and building"
# The .NET CLI remembers where a tool's packages are, per user: kept here, so this run's folder isn't remembered after it is
# gone (which breaks dotnet ef for the next run in another checkout).
export DOTNET_CLI_HOME="$WORK/dotnet-home" DOTNET_NOLOGO=1
mkdir -p "$DOTNET_CLI_HOME"
(cd "$PROJECT" && dotnet tool restore && dotnet tool install dotnet-ef --version "$EF_VERSION") >"$WORK/tool.log" 2>&1 || { cat "$WORK/tool.log" >&2; fail "restoring the tools failed"; }
build
ok "the app builds with zero warnings"

step "Starting Postgres 18 ($CONTAINER on port $PG_PORT)"
"$CONTAINER_CLI" run -d --name "$CONTAINER" --memory 1g -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=shop \
  -p "127.0.0.1:$PG_PORT:5432" docker.io/library/postgres:18 >/dev/null
for _ in $(seq 1 60); do
  "$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d shop >/dev/null 2>&1 && break
  sleep 0.5
done
"$CONTAINER_CLI" exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -d shop >/dev/null || fail "Postgres didn't start"
ok "Postgres is ready"

step "dotnet ef: the app's migration holds its own table only"
ef migrations add Initial -o Migrations >"$WORK/ef-add.log" 2>&1 || { cat "$WORK/ef-add.log" >&2; fail "dotnet ef migrations add failed"; }
MIGRATION="$(ls "$PROJECT"/Shop.Cms/Migrations/*_Initial.cs)"
grep -q 'name: "reviews"' "$MIGRATION" && grep -q 'schema: "shop"' "$MIGRATION" || { cat "$MIGRATION" >&2; fail "the migration doesn't create shop.reviews"; }
grep -q 'type: "uuid"' "$MIGRATION" || { cat "$MIGRATION" >&2; fail "Ref<Article> isn't a uuid column"; }
if grep -qiE "published|aronia" "$MIGRATION"; then
  grep -niE "published|aronia" "$MIGRATION" | head >&2
  fail "the migration names Aronia's published documents"
fi
# The snapshot lists the published documents as entity types mapped to no table or view (the model has them, so
# queries can use them, and so do compiled models); never with a table.
SNAPSHOT="$PROJECT/Shop.Cms/Migrations/ShopDbModelSnapshot.cs"
entities="$(grep -c 'modelBuilder.Entity("Aronia.EntityFrameworkCore.PublishedDocument<' "$SNAPSHOT")"
unmapped="$(node -e '
const s = require("fs").readFileSync(process.argv[1], "utf8");
const blocks = s.split("modelBuilder.Entity(").filter(b => b.startsWith("\"Aronia.EntityFrameworkCore.PublishedDocument<"));
console.log(blocks.filter(b => { const body = b.slice(0, b.indexOf("});")); return body.includes("b.ToTable((string)null);") && body.includes("b.ToView(null);"); }).length);' "$SNAPSHOT")"
[[ "$entities" -gt 0 && "$entities" == "$unmapped" ]] || { cat "$SNAPSHOT" >&2; fail "the snapshot maps a published document to a table or view ($unmapped of $entities unmapped)"; }
ok "the migration creates shop.reviews (Ref<Article> as uuid) and nothing of Aronia's; the snapshot's $entities published-document types map to no table"
ef database update >"$WORK/ef-update.log" 2>&1 || { cat "$WORK/ef-update.log" >&2; fail "dotnet ef database update failed"; }
[[ "$(psql "SELECT string_agg(table_schema || '.' || table_name, ',' ORDER BY table_name) FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema')")" == "public.__EFMigrationsHistory,shop.reviews" ]] \
  || fail "dotnet ef database update made more than the app's table: $(psql "SELECT string_agg(table_schema || '.' || table_name, ',') FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema')")"
ok "dotnet ef database update made shop.reviews (and its history), before Aronia's schema exists"
ef migrations has-pending-model-changes >"$WORK/ef-pending.log" 2>&1 || { cat "$WORK/ef-pending.log" >&2; fail "the app's model has pending changes right after its migration"; }
ok "no pending model changes"

step "Starting the host and seeding it"
start_host
aronia login >"$WORK/login.json" 2>&1 || { cat "$WORK/login.json" >&2; fail "aronia login failed"; }
aronia seed >"$WORK/seed.json" 2>&1 || { cat "$WORK/seed.json" >&2; fail "aronia seed failed"; }
id_of() { curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=$1" | json '$.entry.id'; }
HELLO="$(id_of /en/hello)"; PLANS="$(id_of /en/plans)"; OLDER="$(id_of /en/older)"
KARI="$(curl -fsS "$CMS/api/query/v1/sites/main/resolve?path=/en/hello" | json '$.entry.fields.author.id')"
[[ -n "$HELLO" && -n "$PLANS" && -n "$OLDER" && -n "$KARI" ]] || fail "the seeded entries don't resolve"
ok "seeded: three articles, an author, a product (Aronia's schema migrated beside shop.reviews)"
for review in "$HELLO 5" "$PLANS 4" "$OLDER 3" "$(cat /proc/sys/kernel/random/uuid) 5"; do
  set -- $review
  curl -fsS -o /dev/null -H 'Content-Type: application/json' --data "{\"article\":\"$1\",\"rating\":$2}" "$CMS/shop/reviews" || fail "POST /shop/reviews failed"
done
ok "four reviews written through the app's DbContext (one of an entry that isn't published)"

step "Reads: joins, the fallback chain, fields, JSON nulls, entries, decimals, sites"
get "/shop/reviews" "$WORK/reviews.json"
expect "reviews join published articles, newest first, and the shared author left-joins" \
  'JSON.stringify($.map(r => [r.heading, r.rating, r.author, r.locale])) === JSON.stringify([["Hello world",5,"Kari Nordmann","en"],["A guide to plans",4,"Kari Nordmann","en"],["An older one",3,null,"en"]])' "$WORK/reviews.json"
get "/shop/reviews?locale=nb" "$WORK/reviews-nb.json"
expect "in nb the Norwegian variant is read, the rest falls back to en" \
  'JSON.stringify($.map(r => [r.heading, r.locale])) === JSON.stringify([["Hei verden","nb"],["A guide to plans","en"],["An older one","en"]])' "$WORK/reviews-nb.json"
get "/shop/articles?since=2027-01-01" "$WORK/articles.json"
expect "a filter and a sort on a field (pooled context)" \
  'JSON.stringify($.map(a => [a.heading, a.publishedOn, a.summary])) === JSON.stringify([["Hello world","2027-03-02","A first article."],["A guide to plans","2027-02-20",null]])' "$WORK/articles.json"
get "/shop/articles/sorted?locale=en" "$WORK/sorted.json"
expect "a direct OrderBy on a [Sortable] text field uses the language key and puts missing text last" \
  'JSON.stringify($.map(a => [a.heading, a.lede])) === JSON.stringify([["Hello world","Chapter 2"],["A guide to plans","Chapter 10"],["An older one",null]])' "$WORK/sorted.json"
get "/shop/articles/without-summary" "$WORK/without.json"
expect "== null finds the summaries stored as JSON null" 'JSON.stringify($) === JSON.stringify([process.argv[2], process.argv[3]].sort())' "$WORK/without.json" "$PLANS" "$OLDER"
get "/shop/articles/$HELLO" "$WORK/entry.json"
expect "the entry as its C# type, read after its context was disposed" \
  '$.heading === "Hello world" && $.summary === "A first article." && $.publishedOn === "2027-03-02" && $.author === process.argv[2]' "$WORK/entry.json" "$KARI"
get "/shop/products?site=main" "$WORK/products.json"
expect "a product with its decimal price" 'JSON.stringify($) === JSON.stringify([{name: "Mug", price: 19.9}])' "$WORK/products.json"
get "/shop/products?site=main&price=19.9" "$WORK/price.json"
get "/shop/products?site=main&price=20" "$WORK/price20.json"
[[ "$(json '$.length' <"$WORK/price.json") $(json '$.length' <"$WORK/price20.json")" == "1 0" ]] || fail "decimal equality"
ok "decimals compare by equality"
[[ "$(curl -sS -o "$WORK/outlet.json" -w '%{http_code}' "$CMS/shop/products?site=outlet")" == "400" ]] || fail "products read in the outlet site"
expect "a type not allowed in a site is refused" '$.detail.includes("isn'"'"'t allowed in the site")' "$WORK/outlet.json"
for what in decimal-sort starts-with; do
  get "/shop/refused/$what" "$WORK/refused-$what.json"
  expect "refused: $what" '$.refused === true' "$WORK/refused-$what.json"
done

step "Content changing under the running app"
aronia set "$HELLO" heading="Hello again" --shared >/dev/null
confirmed publish "$HELLO"
get "/shop/reviews" "$WORK/after-edit.json"
expect "a published edit is read at once" '$[0].heading === "Hello again"' "$WORK/after-edit.json"
CHANGESET="$(aronia cs new "Summaries" | json '$.data.id ?? $.data.changeset.id')"
aronia set "$PLANS" summary="Now with a summary" --changeset "$CHANGESET" >/dev/null
get "/shop/articles/without-summary" "$WORK/before-cs.json"
expect "a changeset's draft isn't read before it publishes" '$.length === 2' "$WORK/before-cs.json"
confirmed cs publish "$CHANGESET"
get "/shop/articles/without-summary" "$WORK/after-cs.json"
expect "a published changeset is read" 'JSON.stringify($) === JSON.stringify([process.argv[2]])' "$WORK/after-cs.json" "$OLDER"
confirmed unpublish "$OLDER"
get "/shop/reviews" "$WORK/after-unpublish.json"
expect "an unpublished article no longer joins" 'JSON.stringify($.map(r => r.heading)) === JSON.stringify(["Hello again","A guide to plans"])' "$WORK/after-unpublish.json"
[[ "$(psql "SELECT count(*) FROM shop.reviews")" == "4" ]] || fail "the app's rows changed"
ok "the app's own rows are untouched (4 reviews)"

step "A content field renamed ([RenamedFrom]) and a content type added: the plan applies, the app's EF model doesn't change"
stop_host
sed -i 's|public string? Summary { get; init; }|[RenamedFrom("summary")]\n    public string? Teaser { get; init; }|' "$PROJECT/Shop.Model/ShopModel.cs"
sed -i 's|a => a\.Summary|a => a.Teaser|g; s|entry\.Summary|entry.Teaser|g' "$PROJECT/Shop.Cms/ShopEndpoints.cs"
grep -q 'RenamedFrom("summary")' "$PROJECT/Shop.Model/ShopModel.cs" || fail "the rename wasn't written"
cat >>"$PROJECT/Shop.Model/ShopModel.cs" <<'CS'

[Entry("tag"), Localized]
public sealed partial record Tag : IEntry
{
    [Title]
    public required string Label { get; init; }
}
CS
build
ef migrations has-pending-model-changes >"$WORK/ef-pending-rename.log" 2>&1 || { cat "$WORK/ef-pending-rename.log" >&2; fail "a content model change made the app's EF model change"; }
ok "the app's EF model has no pending changes after a content field was renamed and a content type added"
start_host
get "/shop/articles" "$WORK/renamed.json"
expect "Field() reads the renamed field" \
  'JSON.stringify($.map(a => [a.heading, a.summary])) === JSON.stringify([["Hello again","A first article."],["A guide to plans","Now with a summary"]])' "$WORK/renamed.json"
get "/shop/articles/without-summary" "$WORK/renamed-without.json"
expect "a filter on the renamed field" '$.length === 0' "$WORK/renamed-without.json"
get "/shop/articles/$HELLO" "$WORK/renamed-entry.json"
expect "the entry reads the renamed field" '$.summary === "A first article."' "$WORK/renamed-entry.json"

step "dotnet ef dbcontext optimize: the same reads on the compiled model"
stop_host
ef dbcontext optimize -o CompiledModels -n Shop.Cms.CompiledModels >"$WORK/ef-optimize.log" 2>&1 || { cat "$WORK/ef-optimize.log" >&2; fail "dotnet ef dbcontext optimize failed"; }
cat >"$PROJECT/Shop.Cms/CompiledModelSwitch.cs" <<'CS'
using Microsoft.EntityFrameworkCore;

namespace Shop.Cms;

public static partial class ModelSwitch
{
    static partial void UseCompiled(DbContextOptionsBuilder options) => options.UseModel(Shop.Cms.CompiledModels.ShopDbModel.Instance);
}
CS
build
start_host
get "/shop/reviews" "$WORK/compiled-reviews.json"
expect "joins on the compiled model" 'JSON.stringify($.map(r => [r.heading, r.author])) === JSON.stringify([["Hello again","Kari Nordmann"],["A guide to plans","Kari Nordmann"]])' "$WORK/compiled-reviews.json"
get "/shop/articles/$HELLO" "$WORK/compiled-entry.json"
expect "entries on the compiled model" '$.heading === "Hello again"' "$WORK/compiled-entry.json"
get "/shop/products?site=main&price=19.9" "$WORK/compiled-price.json"
expect "fields on the compiled model" '$.length === 1' "$WORK/compiled-price.json"
get "/shop/articles/sorted?locale=en" "$WORK/compiled-sorted.json"
expect "a sorted [Sortable] text field on the compiled model" \
  'JSON.stringify($.map(a => [a.heading, a.lede])) === JSON.stringify([["Hello again","Chapter 2"],["A guide to plans","Chapter 10"]])' "$WORK/compiled-sorted.json"

step "Done"
ok "Aronia.EntityFrameworkCore works end to end from the packed packages"
