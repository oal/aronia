#!/usr/bin/env bash
# The local production rehearsal: a v1 deployment configured the way a real site would be, on this machine, with
# nothing faked inside the host, checked end to end (scripts/stress/rehearsal.mjs runs the checks).
#
#   1. Publishes samples/Example.Cms (Release) and builds the CLI (Release); installs playwright-core and its headless
#      Chromium into ARONIA_REHEARSAL_PLAYWRIGHT (default ~/.cache/aronia/playwright, as scripts/e2e-admin.sh does).
#   2. Starts, in rootless Podman on the host's network, each capped with --memory and named
#      aronia-rehearsal-<role>-<pid>: Postgres 18, MinIO (S3 blobs), Mailpit (SMTP, read over its HTTP API), Dex (the
#      OIDC provider, a static password user with a verified email) and Caddy terminating TLS with its internal CA for
#      https://aronia.localhost:8443 (the host), https://dex.localhost:8443 (Dex) and https://hooks.localhost:8443 (the
#      webhook receiver the driver runs).
#   3. The driver starts the host in Production with web,worker roles and environment variables only (the issuer is
#      the https origin, the proxy is the one known proxy, S3, SMTP, Dex, webhooks, four-eyes approvals for articles),
#      bootstraps the first admin with `Example.Cms bootstrap-token`, and runs the checks: startup and doctor, an
#      invitation by email and a passkey in Chromium, a Dex sign-in, the CLI over TLS (device flow, seed), approvals,
#      blobs on S3, webhooks, a restart, rate limits behind the proxy, backup and restore into a staging host (restored
#      mode, adopt), and security headers. The .NET processes trust Caddy's root through SSL_CERT_FILE (theirs only).
#
# Results: artifacts/rehearsal/<time>/summary.md (PASS/FAIL per check, with evidence), results.json, and the logs
# (cms*.log, containers' logs, shots/). Everything it starts (containers, their volumes, processes by PID) is stopped
# and removed on exit; it changes no tracked file.
#
# Ports (ARONIA_REHEARSAL_*_PORT): PG 55490, CMS 5240, STAGING 5241, MINIO 5242 (+1 console), SMTP 5244, MAILPIT 5245,
# DEX 5246, RECEIVER 5247, CADDY_HTTP 5248, HTTPS 8443. ARONIA_REHEARSAL_SKIP_BUILD=1 reuses the last publish;
# ARONIA_REHEARSAL_CHECKS=1,2,... runs only some checks (startup always runs).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source "$ROOT/scripts/build-retry.sh"
PG_PORT="${ARONIA_REHEARSAL_PG_PORT:-55490}"
CMS_PORT="${ARONIA_REHEARSAL_CMS_PORT:-5240}"
STAGING_PORT="${ARONIA_REHEARSAL_STAGING_PORT:-5241}"
MINIO_PORT="${ARONIA_REHEARSAL_MINIO_PORT:-5242}"
SMTP_PORT="${ARONIA_REHEARSAL_SMTP_PORT:-5244}"
MAILPIT_PORT="${ARONIA_REHEARSAL_MAILPIT_PORT:-5245}"
DEX_PORT="${ARONIA_REHEARSAL_DEX_PORT:-5246}"
RECEIVER_PORT="${ARONIA_REHEARSAL_RECEIVER_PORT:-5247}"
CADDY_HTTP_PORT="${ARONIA_REHEARSAL_CADDY_HTTP_PORT:-5248}"
HTTPS_PORT="${ARONIA_REHEARSAL_HTTPS_PORT:-8443}"
PLAYWRIGHT="${ARONIA_REHEARSAL_PLAYWRIGHT:-${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright}"
PLAYWRIGHT_VERSION="1.65.0"
STAMP="$(date +%Y%m%d-%H%M%S)"
WORK="$ROOT/artifacts/rehearsal/$STAMP"
PUBLISH="$ROOT/artifacts/rehearsal/host"
CLI_DLL="$ROOT/src/Aronia.Cli/bin/Release/net10.0/aronia.dll"
CONTAINER_CLI="$(command -v podman || command -v docker)"
PREFIX="aronia-rehearsal"
PG_IMAGE="docker.io/library/postgres:18"
MINIO_IMAGE="${ARONIA_REHEARSAL_MINIO_IMAGE:-docker.io/coollabsio/minio:RELEASE.2025-10-15T17-29-55Z}"
MAILPIT_IMAGE="${ARONIA_REHEARSAL_MAILPIT_IMAGE:-docker.io/axllent/mailpit:v1.33}"
DEX_IMAGE="${ARONIA_REHEARSAL_DEX_IMAGE:-ghcr.io/dexidp/dex:v2.44.0}"
CADDY_IMAGE="${ARONIA_REHEARSAL_CADDY_IMAGE:-docker.io/library/caddy:2}"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 DOTNET_NOLOGO=1

CONTAINERS=()
step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*" >&2; exit 2; }

cleanup() {
  local status=$?
  set +e
  # The driver records the host processes it starts; stop any it left (only those PIDs).
  if [[ -f "$WORK/pids" ]]; then
    while read -r pid; do [[ -n "$pid" ]] && kill "$pid" 2>/dev/null; done <"$WORK/pids"
    sleep 1
    while read -r pid; do [[ -n "$pid" ]] && kill -9 "$pid" 2>/dev/null; done <"$WORK/pids"
  fi
  for c in "${CONTAINERS[@]}"; do
    "$CONTAINER_CLI" logs "$c" >"$WORK/${c%-$$}.log" 2>&1
    "$CONTAINER_CLI" rm -f -v "$c" >/dev/null 2>&1
  done
  echo "Artifacts: $WORK (summary.md, results.json, logs)" >&2
  exit $status
}
trap cleanup EXIT INT TERM

mkdir -p "$WORK"/{caddy-data,caddy-config,shots,cli-config,staging}
cd "$ROOT"

if [[ "${ARONIA_REHEARSAL_SKIP_BUILD:-0}" != "1" ]]; then
  step "Publishing samples/Example.Cms (Release) and building the CLI (Release)"
  rm -rf "$PUBLISH"
  build_retry "$ROOT" "$WORK/publish.log" dotnet publish samples/Example.Cms -c Release -o "$PUBLISH" -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/publish.log" >&2; fail "the sample host didn't publish"; }
  build_retry "$ROOT" "$WORK/cli-build.log" dotnet build src/Aronia.Cli -c Release -nologo -v q -clp:ErrorsOnly \
    || { cat "$WORK/cli-build.log" >&2; fail "the CLI didn't build"; }
  dotnet build-server shutdown >/dev/null 2>&1 || true
fi
[[ -f "$PUBLISH/Example.Cms.dll" ]] || fail "$PUBLISH/Example.Cms.dll is missing"
[[ -f "$CLI_DLL" ]] || fail "$CLI_DLL is missing"

step "Playwright and headless Chromium ($PLAYWRIGHT)"
if [[ ! -f "$PLAYWRIGHT/node_modules/playwright-core/package.json" ]] || ! grep -q "\"version\": \"$PLAYWRIGHT_VERSION\"" "$PLAYWRIGHT/node_modules/playwright-core/package.json"; then
  mkdir -p "$PLAYWRIGHT"
  [[ -f "$PLAYWRIGHT/package.json" ]] || echo '{"private":true}' >"$PLAYWRIGHT/package.json"
  (cd "$PLAYWRIGHT" && npm install --no-audit --no-fund --no-save "playwright-core@$PLAYWRIGHT_VERSION" >"$WORK/playwright-install.log" 2>&1) || fail "installing playwright-core failed"
fi
export PLAYWRIGHT_BROWSERS_PATH="$PLAYWRIGHT/browsers"
node "$PLAYWRIGHT/node_modules/playwright-core/cli.js" install chromium-headless-shell >"$WORK/playwright-browser.log" 2>&1 || fail "installing headless Chromium failed"

free -g | awk '/Mem:/ { if ($7 < 8) { print "Only " $7 " GB available: the rehearsal needs about 6 GB." > "/dev/stderr"; exit 1 } }' || fail "not enough memory"

run() { # run <role> <memory> <image> [args…]: a capped container on the host's network
  local role="$1" memory="$2" image="$3" name="$PREFIX-$1-$$"
  shift 3
  "$CONTAINER_CLI" run -d --name "$name" --network host --memory "$memory" "$@" "$image" >/dev/null
  CONTAINERS+=("$name")
}

step "Postgres 18, MinIO, Mailpit, Dex and Caddy (host network)"
"$CONTAINER_CLI" run -d --name "$PREFIX-pg-$$" --network host --memory 2g --shm-size 512m \
  -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia "$PG_IMAGE" \
  -c port="$PG_PORT" -c listen_addresses=127.0.0.1 -c shared_buffers=256MB >/dev/null
CONTAINERS+=("$PREFIX-pg-$$")

"$CONTAINER_CLI" run -d --name "$PREFIX-minio-$$" --network host --memory 512m \
  -e MINIO_ROOT_USER=rehearsal -e MINIO_ROOT_PASSWORD=rehearsal-secret-key "$MINIO_IMAGE" \
  server /data --address "127.0.0.1:$MINIO_PORT" --console-address "127.0.0.1:$((MINIO_PORT + 1))" >/dev/null
CONTAINERS+=("$PREFIX-minio-$$")

"$CONTAINER_CLI" run -d --name "$PREFIX-mailpit-$$" --network host --memory 256m "$MAILPIT_IMAGE" \
  --smtp "127.0.0.1:$SMTP_PORT" --listen "127.0.0.1:$MAILPIT_PORT" >/dev/null
CONTAINERS+=("$PREFIX-mailpit-$$")

ORIGIN="https://aronia.localhost:$HTTPS_PORT"
DEX_ISSUER="https://dex.localhost:$HTTPS_PORT/dex"
cat >"$WORK/dex.yaml" <<EOF
issuer: $DEX_ISSUER
storage:
  type: memory
web:
  http: 127.0.0.1:$DEX_PORT
oauth2:
  skipApprovalScreen: true
staticClients:
  - id: aronia
    name: Aronia
    secret: rehearsal-dex-client-secret
    redirectURIs: ['$ORIGIN/oauth/callback']
enablePasswordDB: true
staticPasswords:
  # The password is "password" (Dex's documented example hash).
  - email: dana@example.com
    hash: "\$2a\$10\$2b2cU8CPhOTaGrs1HRQuAueS7JTT5ZHsHSzYiFPm1leZck7Mc8T4W"
    username: dana
    userID: 7d1c3f9e-2a4b-4c5d-8e6f-0a1b2c3d4e5f
  - email: ola@example.com
    hash: "\$2a\$10\$2b2cU8CPhOTaGrs1HRQuAueS7JTT5ZHsHSzYiFPm1leZck7Mc8T4W"
    username: ola
    userID: 0f9e8d7c-6b5a-4c3d-9e2f-1a0b9c8d7e6f
EOF
"$CONTAINER_CLI" run -d --name "$PREFIX-dex-$$" --network host --memory 256m -v "$WORK/dex.yaml:/etc/dex/config.yaml:ro,Z" \
  "$DEX_IMAGE" dex serve /etc/dex/config.yaml >/dev/null
CONTAINERS+=("$PREFIX-dex-$$")

cat >"$WORK/Caddyfile" <<EOF
{
	admin off
	http_port $CADDY_HTTP_PORT
	https_port $HTTPS_PORT
	skip_install_trust
	auto_https disable_redirects
}
aronia.localhost:$HTTPS_PORT {
	tls internal
	reverse_proxy 127.0.0.1:$CMS_PORT
}
dex.localhost:$HTTPS_PORT {
	tls internal
	reverse_proxy 127.0.0.1:$DEX_PORT
}
hooks.localhost:$HTTPS_PORT {
	tls internal
	reverse_proxy 127.0.0.1:$RECEIVER_PORT
}
EOF
"$CONTAINER_CLI" run -d --name "$PREFIX-caddy-$$" --network host --memory 256m \
  -v "$WORK/Caddyfile:/etc/caddy/Caddyfile:ro,Z" -v "$WORK/caddy-data:/data:Z" -v "$WORK/caddy-config:/config:Z" "$CADDY_IMAGE" >/dev/null
CONTAINERS+=("$PREFIX-caddy-$$")

for _ in $(seq 1 120); do
  "$CONTAINER_CLI" exec "$PREFIX-pg-$$" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1 && break
  sleep 0.5
done
# The image's entrypoint restarts the server once after initdb: wait until a query succeeds twice in a row.
for _ in $(seq 1 60); do
  if "$CONTAINER_CLI" exec "$PREFIX-pg-$$" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1; then
    sleep 1
    "$CONTAINER_CLI" exec "$PREFIX-pg-$$" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d aronia -Atqc 'SELECT 1' >/dev/null 2>&1 && break
  fi
  sleep 0.5
done
ROOT_CA="$WORK/caddy-data/caddy/pki/authorities/local/root.crt"
for _ in $(seq 1 60); do [[ -s "$ROOT_CA" ]] && break; sleep 0.5; done
[[ -s "$ROOT_CA" ]] || fail "Caddy didn't make its internal CA"
# The bundle the .NET processes trust (theirs only): the system's roots and Caddy's.
SYSTEM_BUNDLE="$(for f in /etc/pki/tls/certs/ca-bundle.crt /etc/ssl/certs/ca-certificates.crt; do [[ -f "$f" ]] && echo "$f" && break; done)"
cat ${SYSTEM_BUNDLE:+"$SYSTEM_BUNDLE"} "$ROOT_CA" >"$WORK/ca-bundle.pem"
for _ in $(seq 1 60); do
  curl -fsS -o /dev/null --cacert "$ROOT_CA" "$DEX_ISSUER/.well-known/openid-configuration" 2>/dev/null && break
  sleep 0.5
done
curl -fsS -o /dev/null --cacert "$ROOT_CA" "$DEX_ISSUER/.well-known/openid-configuration" || fail "Dex isn't reachable through Caddy at $DEX_ISSUER"
curl -fsS -o /dev/null "http://127.0.0.1:$MAILPIT_PORT/api/v1/messages" || fail "Mailpit's API isn't up"
curl -fsS -o /dev/null "http://127.0.0.1:$MINIO_PORT/minio/health/live" || fail "MinIO isn't up"

step "The checks (scripts/stress/rehearsal.mjs)"
export REHEARSAL_WORK="$WORK" REHEARSAL_ROOT="$ROOT" REHEARSAL_HOST_DIR="$PUBLISH" REHEARSAL_CLI_DLL="$CLI_DLL" \
  REHEARSAL_ROOT_CA="$ROOT_CA" REHEARSAL_CA_BUNDLE="$WORK/ca-bundle.pem" REHEARSAL_ORIGIN="$ORIGIN" REHEARSAL_DEX_ISSUER="$DEX_ISSUER" \
  REHEARSAL_PG_PORT="$PG_PORT" REHEARSAL_PG_CONTAINER="$PREFIX-pg-$$" REHEARSAL_CONTAINER_CLI="$CONTAINER_CLI" \
  REHEARSAL_CMS_PORT="$CMS_PORT" REHEARSAL_STAGING_PORT="$STAGING_PORT" REHEARSAL_MINIO_PORT="$MINIO_PORT" \
  REHEARSAL_SMTP_PORT="$SMTP_PORT" REHEARSAL_MAILPIT_PORT="$MAILPIT_PORT" REHEARSAL_RECEIVER_PORT="$RECEIVER_PORT" \
  REHEARSAL_HTTPS_PORT="$HTTPS_PORT" REHEARSAL_PLAYWRIGHT="$PLAYWRIGHT" REHEARSAL_CHECKS="${ARONIA_REHEARSAL_CHECKS:-}"
node "$ROOT/scripts/stress/rehearsal.mjs"
