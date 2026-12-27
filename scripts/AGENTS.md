# The gate, CI and the end-to-end scripts

- **The local gate is `scripts/gate.sh`** ([11](../docs/spec/11-dx-testing.md#the-local-gate) has how it works). Full gates are what made every branch wait an hour, so
  there are two, and who runs which is a rule:
  - **One branch: the quick check.** While working, run the tests you touch (`dotnet test tests/X --filter …`, one Vitest file). Then commit and run
    `scripts/gate.sh` once: build, unit tests, the suites on SQLite, `pnpm test`, by the changed paths. That is all a branch needs before its review; never
    run a full gate, a whole suite by hand or every E2E script for one. A change to one flow runs that flow (`E2E_ONLY=… scripts/e2e-admin.sh`).
  - **A review** starts on the quick check's result (`scripts/gate.sh --plan` in any worktree with the same content) and runs only its own probing tests.
  - **Approved branches: one full gate together.** Whoever coordinates (never an implementer or a reviewer) merges the approved branches, 4–8 if there are
    as many, on `origin/main` into `gate/<name>` and runs `scripts/gate.sh --full` there: every suite on both storages, the timing tests one at a time, and the E2E
    scripts of the changed paths, side by side. The script refuses `--full`, `--all` and `--nightly` on any other branch than `main`, `gate/*` and `release/*`, and lets one run at
    a time in this clone. A batch of one is fine when nothing else is approved or it can't wait; that is the coordinator's
    choice, after the review. An implementer never renames a branch to `gate/…` to run a full gate on it.
  - **When the batch fails:** find the branch it comes from. Fix it in the batch if it's small, else take that branch out. Then run the quick check and the steps that
    failed (`--only a,b`), with those the fix can have changed; not everything again. A batch is ready to merge when each step of its full gate has passed.
  - Nothing goes to `main` before its batch's full gate. The last line names what a gate left out (`PASSED (left to nightly: …)`): say so in the pull request. A new E2E script,
    `src/` or `packages/` folder gets a row in `scripts/gate-lib.mjs`; a path no row knows runs every E2E script in the full gate.
  - `scripts/gate.sh --nightly` runs every step on `main`, with longer property runs and the load, upgrade and crash scripts (not `large.sh`, `security.sh`,
    `sqlite.sh` or `rehearsal.sh`). A release needs `--all` and benchy.
  - **E2E scripts run side by side in a gate**, so they share nothing they write. The gate sets `ARONIA_E2E_PREBUILT=1`: the script then skips the builds the
    gate has done and writes only under its own `artifacts/` folders (a publish goes to `artifacts/e2e-build/<name>`). `scripts/prebuilt.sh` holds the contract;
    by hand, without the variable, a script builds for itself. A new or changed script follows it: one that doesn't read the variable runs alone.
    A step that needs what only one can use takes a `nameLocks` entry in its row (`e2eRow` in `scripts/gate-lib.mjs`). `e2e-aot`'s admin browser run is nightly
    only, so a release's `--all` goes without it on purpose; `scripts/e2e-aot.sh` by hand runs it too.
  - **Never write a gate script or a lock of your own.** If someone stopped your full gate, ask whoever coordinates before you start another; an interrupted quick
    check may simply be run again. The queue is what keeps the worktrees of this clone from
    overloading the machine.
  - **A test with a tight time bound is a timing test**: `[Trait("Timing", "true")]`, or `[timing]` first in a Vitest name. The full gate runs those one at a time, outside the suites, since a
    busy machine fails them for nothing. Prefer counting (statements, steps, allocations) to measuring time, and give a time that only stops a hang 15 seconds or more.
  - A test the gate calls flaky (it failed, then passed three times alone) gets an issue.
- CI (`.github/workflows/ci.yml`) runs exactly this with `ContinuousIntegrationBuild=true`: locked restore, build,
  test, `aronia codegen --check` in `samples/`, `pnpm install --frozen-lockfile`, `pnpm build`, `pnpm test`, the admin's
  `build-storybook`, the admin demonstration's screenshots, in a job of its own the
  suites and the template's E2E on SQLite with `e2e-sqlite.sh`, and the E2E scripts (`e2e-m1.sh`, `e2e-mcp.sh`, `e2e-admin.sh`, `e2e-sync.sh`, `e2e-testing.sh`, `e2e-razor.sh`, `e2e-cli-dist.sh`, `e2e-template.sh`, `e2e-efcore.sh`, `e2e-aot.sh`).
  It runs only when started by hand (`workflow_dispatch`; Actions minutes are limited).
- `scripts/e2e-m1.sh` is the M1 end-to-end proof (extended with M2-A's references, components and a second locale,
  M2-D's redirects, M3's tokens, confirm tokens and runs, M4-A's listings, M4-B's preview, batch and search, and M6-A's
  hero image uploaded through the seed's `$asset`, a WebP preset and a signed revalidation webhook, and G-A's
  `GET /resolve?url=` by the site's origin, an alias's redirect and `GET /sites`; since M5-B it seeds the site with `aronia login` and `aronia seed` in its own `ARONIA_CONFIG_DIR`): Postgres in Podman, the sample host, content over HTTP, codegen,
  the built front end over HTTP, and a C# model change flowing into the TS types. It stops and removes everything it
  starts (only by PID, in a uniquely named container; `ARONIA_E2E_*` variables override ports and the name) and
  changes no tracked file. The batch's full gate runs it; run it by itself on a branch only for a change to the path from the model to the page.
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
  55434, 5184 and 3291 (`ARONIA_E2E_ADMIN_*`); screenshots in `artifacts/e2e-admin/shots`. Since M14-A it restarts the
  host after the main pass with its preview site on `http://127.0.0.1` (another site) for `crossSiteFlow`;
  `ARONIA_E2E_ADMIN_SHARD=<part>` runs one of six parts (`node scripts/admin-shots.mjs --parts`), each with its own host,
  database and `artifacts/e2e-admin/<part>/`, side by side when each gets its own `ARONIA_E2E_ADMIN_*_PORT`s;
  `ARONIA_E2E_PREBUILT=1` skips the builds. The table is `E2E_FLOWS`/`E2E_PARTS` in `admin-shots.mjs`: a new flow goes in
  exactly one part (the run fails otherwise), with what it needs from earlier flows (its comment says how).
  `E2E_ONLY=m14a` (or `m14b`, M14-B's media library, focal point, where used, palette and delete warning
  into `artifacts/admin-shots/m14-b/`, `m15b`, or `m17a`/`m17b`/`m17c`: stega marks, the page following the form and editing on the page, into `artifacts/admin-shots/m17-*/`, `m18c`: the System section into `artifacts/admin-shots/m18-c/`, or `m22a`/`m22b`/`m22`: the full screen, the assistant's panel and the assistant in full screen on the scripted model on port 3293, into `artifacts/admin-shots/m22-*/`, or `m23`: fields opened over the full screen, on a desktop and an emulated phone, into `artifacts/admin-shots/m23/`, or `multisite`: the sample's two sites (the switcher, types and previews by site, the Changesets list by site, a guide published in Docs, whose preview address is `127.0.0.1`), into `artifacts/admin-shots/multisite/`) skips the other milestones' flows while iterating (never as the gate).
  The host runs with the sample's demonstration reactions (`Example__Reactions__Enabled=true`: the `demo.published` handler,
  which fails while `Example:Reactions:FailWhile`'s file exists, and the `demo.report` job with input); `m18cFlow` starts
  its own webhook receiver on loopback.
  Since M15-B its last phase restarts the host with `Aronia:Approvals:FourEyes` (`E2E_PHASE=four-eyes`,
  `fourEyesFlow`, reusing Ola's and Nora's passkeys saved under the run's work folder), and `m15bFlow` covers People,
  an editor invited in Norwegian going the whole way, a keyboard-only pass (`tabStops`: every stop must show a ring),
  reflow at 320 and 640 px (`noSidewaysScroll`) and reduced motion; new flows build on `flowKit` (`open` with
  passkeys, `check` with axe's `target-size`, a failure only with `strict`, `approve`, `publish`). The fake OIDC
  "Claude" signs in as kari@example.com, so Kari is already a user there. Since M11-B it lands on
  Home, seeds realistic content and runs `scripts/admin-shots.mjs` (axe in Chromium, failing on serious and critical
  violations, and any CSP violation, on every page in English and Norwegian, light and dark, desktop and phone; the
  tour's screenshots in `artifacts/admin-shots/m11-c/`, and since M11-D the host's sign-in, invitation and step-up
  pages and an invitation email in `artifacts/admin-shots/m11-d/`); `ARONIA_E2E_ADMIN_KEEP=1` keeps the host for running the tour
  alone. Admin strings go in `src/i18n/en.ts` and `nb.ts` (the types make a missing key a build error). Since M13-B
  it also builds the sample front end and serves it on `http://localhost:3292` (`ARONIA_E2E_ADMIN_WEB_PORT`) as the
  host's preview site, so the editor's preview pane shows at desktop width in every flow (run `pnpm build` first). The
  preview protocol (`aronia:ready`/`focus`/`highlight`/`patch`, version 2 since M17-B; `aronia:fields`/`edit` since M17-C, the
  editing in place in `edit.ts`; `aronia:opened`/`region` since M23) is in `@aronia-cms/preview`'s `bridge.ts` and the admin's
  `editor/preview/link.ts`: a change to one is a change to both and to 07. An edit from the page goes through the form's
  `set` (`editFromPage` in `EntryEditor.tsx`), never a write of its own; the fields it may take are `onPage` editors in
  `builtins.ts` (`onPageFields`). A rich-text block's stega mark is written before its text (`Stega.MarkBefore`), a plain
  value's after it: the overlay tells them apart by that (`opensWithMark`). The overlay trusts only the admin origin the
  host confirms (`IPreviewAdminOrigin`, `Aronia:Admin:Origin`); never fall back to the referrer. Every request a preview frame makes
  names its slot (M14-A2: `aronia-preview-slot` on fetches, `aronia_slot` on full-page loads, `?slot=` on the stream;
  `installSlotTransport`, `requestedPreviewSlot`); an adapter reads the session with `previewSessionOfRequest` (or
  passes the slot to `previewSessionOf`), never from the selector cookie alone, which is only the fallback.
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
  `blog-razor`, `blog-tanstack`, `blog-astro`, `blog-none` or `blog` (the four). Parts run at the same time as each other and as
  the EF Core runs, each with its own work folder (`artifacts/e2e-template-parts/<part>`), ports (blocks of 10 from 6180 and
  15180, 100 higher on SQLite), volumes and containers. `PARTS` in the script is the table: a `pass_*` function, or a front end
  of the template's, that is in no part fails the script.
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
