# The gate, CI and the end-to-end scripts

- **The local gate is `scripts/gate.sh`** ([11](../docs/spec/11-dx-testing.md#the-local-gate) has how it works). Gates of unreviewed branches are what made every branch wait an hour, and
  were run again after the review, so only approved work gets one:
  - **One branch, before its review: no gate.** Run the tests you touch (`dotnet test tests/X --filter …`, one Vitest file), and build the solution. Say in the pull
    request which tests ran. Never run `scripts/gate.sh`, a whole suite by hand or every E2E script. A change to one flow runs that flow
    (`E2E_ONLY=… scripts/e2e-admin.sh`).
  - **A review** relies on those tests and runs only its own probing tests.
  - **Approved branches: one gate together.** Whoever coordinates (never an implementer or a reviewer) merges the approved branches, 4–8 if there are
    as many, on `origin/main` into `gate/<name>` and runs `scripts/gate.sh` there: the suites on both storages, `pnpm test`, the generated-file checks, and the E2E
    scripts of the changed paths, side by side. The script refuses any other branch than `main`, `gate/*` and `release/*`, and lets one run at
    a time in this clone. A batch of one is fine when nothing else is approved or it can't wait; that is the coordinator's
    choice, after the review. An implementer never renames a branch to `gate/…` to run a gate on it.
  - **When the batch fails:** find the branch it comes from. Fix it in the batch if it's small, else take that branch out. Then run the steps that
    failed (`--only a,b`), with those the fix can have changed; not everything again. A batch is ready to merge when each step of its gate has passed.
  - **Nightly's steps** (`NIGHTLY_STEPS` in `scripts/gate-lib.mjs`: the starters, EF Core, AOT, packaging, the property suite on Postgres, the demonstration's
    screenshots, and the timing tests, which wait for a release) run in a batch only when a path row names them, for a change to what they test. A failed nightly is fixed before the next batch merges.
  - Nothing goes to `main` before its batch's gate. The last line names what a gate left out, and what runs it (`PASSED (left to nightly: …; left to a release: …)`): say so in the pull request. A new E2E script,
    `src/` or `packages/` folder gets a row in `scripts/gate-lib.mjs`; a path no row knows runs everything but nightly's steps.
  - `scripts/gate.sh --nightly` runs every step, with longer property runs and the load, upgrade and crash scripts (not `large.sh`, `security.sh`,
    `sqlite.sh` or `rehearsal.sh`). A release needs `--all` and benchy.
  - **E2E scripts run side by side in a gate**, so they share nothing they write. The gate sets `ARONIA_E2E_PREBUILT=1`: the script then skips the builds the
    gate has done and writes only under its own `artifacts/` folders (a publish goes to `artifacts/e2e-build/<name>`). `scripts/prebuilt.sh` holds the contract;
    by hand, without the variable, a script builds for itself. A new or changed script follows it: one that doesn't read the variable runs alone.
    A step that needs what only one can use takes a `nameLocks` entry in its row (`e2eRow` in `scripts/gate-lib.mjs`). `e2e-aot`'s admin browser run is nightly
    only, so a release's `--all` goes without it on purpose; `scripts/e2e-aot.sh` by hand runs it too.
  - **Never write a gate script or a lock of your own.** If someone stopped your gate, ask whoever coordinates before you start another. The queue is what keeps the worktrees of this clone from
    overloading the machine.
  - **A test with a tight time bound is a timing test**: `[Trait("Timing", "true")]`, or `[timing]` first in a Vitest name. A release's `--all` runs those one at a time, outside the suites, since a
    busy machine fails them for nothing. Prefer counting (statements, steps, allocations) to measuring time, and give a time that only stops a hang 15 seconds or more.
  - A test the gate calls flaky (it failed, then passed three times alone) gets an issue.
- **Nightly runs on GitHub** (`.github/workflows/ci.yml`, 01:30 UTC on `main`), in jobs side by side: `scripts/gate.sh --nightly --only <steps>` for each of `NIGHTLY_JOBS` in
  `scripts/gate-lib.mjs`, where a new step gets its job. The timing tests and `stress-load` need a quiet machine of a known speed, so they stay out (`NOT_ON_ACTIONS`): a release's
  `--all` runs the first, `--nightly` by hand both. Before a batch merges, look at the last one: `gh run list --workflow ci.yml --event schedule --limit 1`. By hand, say after a
  fix: `gh workflow run CI --ref <branch> -f jobs=admin-1,blog` (the run's name has the jobs).
- **`scripts/coverage.sh` lists the .NET code no test runs**: the suites on both storages under `dotnet-coverage`, in the gate's queue, into
  `artifacts/coverage/report.md` (`--html` adds pages, about 600 MB). It is for finding gaps, by hand and never part of a gate or a target. `--area src/Aronia.Core/Query` prints every gap
  under a path from the last run. A gap is a question: test a behaviour that would break unnoticed, delete code nothing needs, or leave it.
- `scripts/e2e-m1.sh` covers the path from the model to the page: references, components and a second locale,
  redirects, tokens, confirm tokens and runs, listings, preview, batch and search, a
  hero image uploaded through the seed's `$asset`, a WebP preset and a signed revalidation webhook, and
  `GET /resolve?url=` by the site's origin, an alias's redirect and `GET /sites`. It seeds the site with `aronia login` and `aronia seed` in its own `ARONIA_CONFIG_DIR`. It runs Postgres in Podman, the sample host, content over HTTP, codegen,
  the built front end over HTTP, and a C# model change flowing into the TS types. It stops and removes everything it
  starts (only by PID, in a uniquely named container; `ARONIA_E2E_*` variables override ports and the name) and
  changes no tracked file. The batch's gate runs it; run it by itself on a branch only for a change to the path from the model to the page.
- `scripts/e2e-m1.sh`'s GraphQL step (M9) starts a second sample host in `Production` over the same database
  (`ARONIA_E2E_PROD_PORT`, default 5186) and a second front end against it (`ARONIA_E2E_PROD_WEB_PORT`, 3186): the
  article page's GraphQL author card renders there only through the registered trusted document. The front ends run
  with `NODE_ENV=production`, so the client sends ids.
  The same pair proves the statistics (issue 254): the front end sends counts with a service token the CLI made as a user (`bootstrap-token`), headless Chromium
  (playwright-core in `ARONIA_E2E_PLAYWRIGHT`, default `~/.cache/aronia/playwright`) reads a page and searches, and GPTBot fetches it twice.
- `scripts/e2e-mcp.sh` is the M7 proof: Postgres in Podman, a fake OIDC provider and a Node "Claude"
  (`scripts/mcp-claude.mjs`), and the sample host with `AddMcp()`; Claude signs in over OAuth (CIMD on loopback, PKCE,
  the consent page), edits through `/mcp` into its per-client changeset, and the user publishes. Ports 55433, 5183 and
  3290 (`ARONIA_E2E_MCP_*`); `ARONIA_E2E_MCP_KEEP=1` leaves it running for a real MCP host. Its in-process twin is
  `RemoteMcpTests` (on `FakeOidcProvider` and the official C# MCP client).
- `scripts/e2e-admin.sh` is the M8-C proof: the review UI in headless Chromium (`playwright-core` and its headless
  shell installed once into `ARONIA_E2E_ADMIN_PLAYWRIGHT`, default `~/.cache/aronia/playwright`, never into the repo or
  globally), driven by `scripts/admin-e2e.mjs` with the virtual WebAuthn authenticator: passkey sign-in from an
  invitation, the approval URL from `request_review`, the rendered diff, step-up, approve, publish, the drop after an
  edit, connections, passkeys, sign-out. The host runs on `http://localhost` (WebAuthn takes no IP address). Ports
  55434, 5184 and 3291 (`ARONIA_E2E_ADMIN_*`); screenshots in `artifacts/e2e-admin/shots`. It restarts the
  host after the main pass with its preview site on `http://127.0.0.1` (another site) for `crossSiteFlow`;
  `ARONIA_E2E_ADMIN_SHARD=<part>` runs one of six parts (`node scripts/admin-shots.mjs --parts`), each with its own host,
  database and `artifacts/e2e-admin/<part>/`, side by side when each gets its own `ARONIA_E2E_ADMIN_*_PORT`s;
  `ARONIA_E2E_PREBUILT=1` skips the builds. The table is `E2E_FLOWS`/`E2E_PARTS` in `admin-shots.mjs`: a new flow goes in
  exactly one part (the run fails otherwise), with what it needs from earlier flows (its comment says how).
  `E2E_ONLY=m14a` (or `m14b`, M14-B's media library, focal point, where used, Find and delete warning
  into `artifacts/admin-shots/m14-b/`, `m15b`, or `m17a`/`m17b`/`m17c`: stega marks, the page following the form and editing on the page, into `artifacts/admin-shots/m17-*/`, `m18c`: the System section into `artifacts/admin-shots/m18-c/`, or `m22a`/`m22b`/`m22`: the page on the stage, the assistant's panel and pointing on the scripted model on port 3293, into `artifacts/admin-shots/m22-*/`, or `m23`: fields opened over the page, on a desktop and an emulated phone, into `artifacts/admin-shots/m23/`, or `stage`: links, bold, undo and pasting in rich text with a mouse, keys and touch, into `artifacts/admin-shots/stage/`, or `kept`: a new picture going live with its article and an entry taken out of a schedule keeping its text, on a desktop and a phone, or `multisite`: the sample's two sites (the switcher, types and previews by site, the Changesets list by site, a guide published in Docs, whose preview address is `127.0.0.1`), into `artifacts/admin-shots/multisite/`, or `forms`: the Forms section and its inbox on a desktop and a phone, into `artifacts/admin-shots/forms/`) skips the other milestones' flows while iterating (never as the gate).
  The host runs with the sample's demonstration reactions (`Example__Reactions__Enabled=true`: the `demo.published` handler,
  which fails while `Example:Reactions:FailWhile`'s file exists, and the `demo.report` job with input); `m18cFlow` starts
  its own webhook receiver on loopback.
  A later phase restarts the host with `Aronia:Approvals:FourEyes` (`E2E_PHASE=four-eyes`,
  `fourEyesFlow`, reusing Ola's and Nora's passkeys saved under the run's work folder), and `m15bFlow` covers People,
  an editor invited in Norwegian going the whole way, a keyboard-only pass (`tabStops`: every stop must show a ring),
  reflow at 320 and 640 px (`noSidewaysScroll`) and reduced motion; new flows build on `flowKit` (`open` with
  passkeys, `check` with axe's `target-size`, a failure only with `strict`, `approve`, `publish`). The fake OIDC
  "Claude" signs in as kari@example.com, so Kari is already a user there. The run lands on
  `/admin`, which goes on to the first page (a flow that wants a neutral page opens `/admin/settings`), seeds realistic content and runs `scripts/admin-shots.mjs` (axe in Chromium, failing on serious and critical
  violations, and any CSP violation, on every page in English and Norwegian, light and dark, desktop and phone; the
  tour's screenshots in `artifacts/admin-shots/m16/`, with the host's sign-in, invitation and step-up
  pages and an invitation email); `ARONIA_E2E_ADMIN_KEEP=1` keeps the host for running the tour
  alone. Admin strings go in `src/i18n/en.ts` and `nb.ts` (the types make a missing key a build error). The script
  also builds the sample front end and serves it on `http://localhost:3292` (`ARONIA_E2E_ADMIN_WEB_PORT`) as the
  host's preview site, so the editor's preview pane shows at desktop width in every flow (run `pnpm build` first).
- `scripts/e2e-sync.sh` is the M10-B proof: Postgres in Podman with three databases and three sample hosts (prod,
  dev with prod as its sync source, staging stamped by a development start): `aronia sync pull --scrub`, a conflict and
  `--theirs`, blob fall-through, restored mode (`aronia env status`, doctor, `aronia env adopt`) and `aronia sync push`
  waiting for approval. Ports 55441, 5191, 5192 and 5193 (`ARONIA_E2E_SYNC_*`).
- `scripts/e2e-cli-dist.sh` is the M10-C2 proof of the CLI's distribution on Linux x64: the native AOT publish, an
  archive with its SHA-256, `npx aronia-cms` from the packed wrapper and platform package, and the Homebrew and winget
  manifests (`scripts/packaging.mjs`). The other RIDs build only in `.github/workflows/release.yml` (manual; a draft
  release, nothing published). It writes under `artifacts/e2e-cli-dist` only.
- `scripts/e2e-pack.sh` packs what `e2e-template.sh` and `e2e-efcore.sh` test (the NuGet packages and npm tarballs, at one
  `0.1.0-e2e.*` version) into a folder; `ARONIA_E2E_PACKED=<folder>` makes them use it instead of packing, and refuses one from
  another commit or tree, a half-finished one or a changed one (`--check`). It packs a copy of the tree in one parallel
  `dotnet pack` (`artifacts/e2e-pack` by default), so nothing lands in the tree's `bin/` and `obj/`. `ARONIA_E2E_PREBUILT=1`
  (the tree is built) also leaves out `pnpm install` and `pnpm build`. A new project under `src/` is packed with no change here.
- `scripts/e2e-template.sh` is the M6 proof: it takes the packages from `e2e-pack.sh` (packing them into its work folder
  unless `ARONIA_E2E_PACKED` names one), runs `dotnet new aronia` from the packed template (a
  private template hive), wires the project to the feed and tarballs (a `nuget.config` with the user's package cache as
  a read-only fallback, npm `overrides`; packages land in `artifacts/e2e-template/nuget-packages`), builds and tests it,
  starts the AppHost (`aspire run --detach` with `ARONIA_E2E_ASPIRE=<aspire CLI>`; install one into a scratch path with
  `dotnet tool install Aspire.Cli --version 13.6.5 --tool-path <dir>`, never globally), and checks the seeded page,
  preview, revalidation and `aronia dev`. It needs ports 5180, 5181, 15180, 19180, 20180 and 25432 to 25435
  (`aronia dev`'s Postgres servers; below 32768, so no outgoing connection takes one) free (`ARONIA_E2E_TPL_*` move them) and removes its containers, the data volume and its user secrets at the end. Aspire itself writes
  `~/.aspire` (dashboard runs, CLI state).
- The template E2E's parts: `ARONIA_E2E_TPL_ONLY` is `tanstack` (with the dotted name and the skills), `astro`, `razor`,
  `package`, `blog-razor`, `blog-tanstack`, `blog-astro`, `blog-none` or `blog` (the four). Parts run at the same time as each other and as
  the EF Core runs, each with its own work folder (`artifacts/e2e-template-parts/<part>`), ports (blocks of 10 from 6180 and
  15180, 100 higher on SQLite), volumes and containers; two runs of the same part on the same database wait for each other on a per-part `flock`
  (`ARONIA_E2E_TPL_LOCK_DIR`). `PARTS` in the script is the table: a `pass_*` function, or a front end
  of the template's, that is in no part fails the script. A readiness poll of a front end whose log is checked must outwait the first render.
- `scripts/e2e-efcore.sh` is the EF Core bridge's proof, on Postgres and, with `ARONIA_E2E_STORAGE=sqlite`, on SQLite
  (`artifacts/e2e-efcore-sqlite`, no container, port 5261 by `ARONIA_E2E_EF_SQLITE_CMS_PORT`; the app differs only in
  `Storage.Postgres.cs`/`Storage.Sqlite.cs`, and the two can run at once, and beside the template's parts): it takes the packages
  from `e2e-pack.sh`, runs `dotnet new aronia --frontend none` and writes the app in
  `scripts/e2e-efcore/` over the starter (a model with localized articles, a shared author and a product allowed in one
  of two sites; the host with `ShopDb` and a pooled `ReadDb`; the app's endpoints; the seed), then `dotnet ef migrations
  add` and `database update` (the migration holds the app's table only; the snapshot lists the published-document types
  mapped to no table), seeds with the CLI, and checks the app's endpoints over HTTP: joins, the fallback chain, fields,
  JSON nulls, `Entry` after its context, decimals, `[AllowedIn]`, a sorted `[Sortable]` text field, the refusals, an edit, a changeset and an unpublish
  under the running app, a field rename plus a new content type (no pending EF model changes), and `dotnet ef dbcontext
  optimize`. It needs nuget.org (dotnet-ef, EF Core's design package) and ports 55496 and 5260 (`ARONIA_E2E_EF_*`). A
  change to the bridge's surface changes the app's endpoints there. Both runs also publish while the app writes; the SQLite
  one checks that `dotnet ef` neither makes nor takes Aronia's file.
