#!/usr/bin/env bash
# The website's docs figures from the admin demonstration (scripts/admin-demo-shots.mjs): installs playwright-core and
# its headless Chromium once, then captures into artifacts/admin-demo/shots. The demonstration must be built first
# (`pnpm --filter @aronia-cms/admin build:demo`); `dotnet pack src/Aronia.Admin.Demo -p:AdminDemoShots=true` runs both.
#
# Playwright goes into ARONIA_ADMIN_DEMO_SHOTS_PLAYWRIGHT (default ${XDG_CACHE_HOME:-~/.cache}/aronia/playwright, the
# end-to-end scripts' too), never into the repository or globally.
set -euo pipefail
cd "$(dirname "$0")/.."

PLAYWRIGHT="${ARONIA_ADMIN_DEMO_SHOTS_PLAYWRIGHT:-${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright}"
PLAYWRIGHT_VERSION="1.65.0"
DEMO="artifacts/admin-demo"

[[ -f "$DEMO/index.html" ]] || { echo "admin-demo-shots: $DEMO isn't built (pnpm --filter @aronia-cms/admin build:demo)" >&2; exit 1; }

installed="$(node -p "try { require('$PLAYWRIGHT/node_modules/playwright-core/package.json').version } catch { '' }")"
if [[ "$installed" != "$PLAYWRIGHT_VERSION" ]]; then
  mkdir -p "$PLAYWRIGHT"
  [[ -f "$PLAYWRIGHT/package.json" ]] || echo '{"private":true}' >"$PLAYWRIGHT/package.json"
  (cd "$PLAYWRIGHT" && npm install --no-audit --no-fund --no-save "playwright-core@$PLAYWRIGHT_VERSION" >/dev/null)
fi
export PLAYWRIGHT_BROWSERS_PATH="$PLAYWRIGHT/browsers"
node "$PLAYWRIGHT/node_modules/playwright-core/cli.js" install chromium-headless-shell >/dev/null

node scripts/admin-demo-shots.mjs "$PLAYWRIGHT" "$DEMO"
