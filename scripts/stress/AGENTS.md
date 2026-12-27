# Stress harnesses

- `scripts/stress/stress.sh load|soak` is the load and soak harness: Postgres in Podman on the host's network (capped
  at `STRESS_PG_MEMORY`, 3g) and the Release sample host in Production (a user token from `bootstrap-token`, rate
  limits off, `web,worker`, events and revalidate webhooks to the driver), `STRESS_ENTRIES` pages seeded in bulk
  (`seed.sql`, as `LatencyBenchmark` does), then `driver.mjs` (Node, `node:http` only: Node's `fetch` stalls about
  500 ms per request after short gaps on some Linux setups) runs an open-model read mix, shared-draft writers and a
  500-change changeset publish per minute, samples every 10 s (RSS, `dotnet-counters` into `artifacts/stress/tools`,
  server time from ASP.NET Core's request duration, Postgres, consumer lag, deliveries) and prints PASS/FAIL per bar
  into `artifacts/stress/<mode>-<time>/summary.md`. Defaults: load 10 min at 200 reads/s on 100 000 pages, soak 30 min
  at 50 reads/s on 10 000; `STRESS_DURATION` and the rest are in the script's header. Ports 55450, 5200 and 5201
  (`STRESS_*_PORT`).
- `scripts/stress/upgrade.sh` is the upgrade-path harness: it checks out `UPGRADE_FROM` (default `v0.1.0-preview.19`, the last
  release before the migrations were squashed into the baselines, so no earlier commit works as a starting point; before a
  release, run it from the last release's tag too) into a git worktree under `artifacts/upgrade/`, fills a database with the old
  host and CLI (the seed, then content `upgrade.mjs` makes itself, since the seed's keys change between versions:
  `ownContent`; shared drafts, an open and two scheduled changesets, versions, an asset, two uploads
  nobody titled, a moved page's redirect, tokens, an invitation where the version has them), then starts HEAD over it
  in Development and in Production and compares reads, drafts, tokens, redirects, the asset, the untitled uploads'
  titles (published, `entries.find`, `entries.search`) and the scheduled publishes, and last runs expand/contract on
  scratch copies of the sample model (`artifacts/upgrade/expand-v2..v4`: add a field with a default, `[RenamedFrom]`,
  prune the old field) under a steady read load across restarts. A value that changed or went since the old version
  fails, unless `CHANGED` in `upgrade.mjs` names it with the commit that changed it on purpose (then only versions
  without that commit may differ): add one only for a change the spec describes, never for an upgrade bug. A key an
  answer gained fails too, unless `ADDED` names it with the value it must have. Trees are compared as pre-order
  lists and routes in path order. Results in `artifacts/upgrade/<from>-<time>/summary.md`. Ports 55470 and 5220.
- `scripts/stress/large.sh` is the large-content harness (`large.mjs`): 100 000 pages in bulk under 10 sections, then
  10 000 children (listings, deep pages, tree pages and the whole site's walk with a 15 ms bar per page, the routes
  listing, moves), a 5 000-change changeset (get, validate, diff, dry run,
  publish), one entry with thousands of versions and checkpoints (history pages, `id@version`, restore, `versions.prune`),
  rich text at and over each limit, overlapping preview stacks against publishing in order, and listings, cursors and
  batch at their maximum; every limit must be a typed problem, and it records host RSS per case. `LARGE_CASES=1,3`
  runs some cases; the sizes are in its header. Results in `artifacts/large/<time>/summary.md`. Ports 55470 and 5220
  (it and the upgrade harness don't run together).
- `scripts/stress/crash.sh` is the crash and failure injection harness (kill -9 during publish, runs, webhook deliveries,
  uploads and sync pull; Postgres restart and stop; a read-only blob store; a receiver outage; a scheduled publish coming
  due while the host is down): Postgres on 55460 (host network, 2 GB), hosts on 5210–5212, receiver on 5213
  (`ARONIA_CRASH_*`), artifacts in `artifacts/stress/crash`; `CrashFixTests` holds its fixes.
- `scripts/stress/security.sh` is the security fuzzing harness (Schemathesis on both OpenAPI documents with admin,
  `content:read`, read and preview credentials; ports 55480 and 5230; `artifacts/security/`). The other security checks
  are `AuthorizationMatrixTests`, `VisibilitySweepTests`, `ForwardedHeaderRateLimitTests`, `HostileImageTests` and
  `SecuritySweepFixTests`; extend the matrix's expectations when an operation's permissions change.
- `scripts/stress/rehearsal.sh` is the local production rehearsal (`rehearsal.mjs` runs the checks): the published
  sample host in Production with environment-only configuration behind Caddy's TLS (`https://aronia.localhost:8443`,
  the one known proxy through `Aronia:ForwardedHeaders:KnownProxies`), Dex as the OIDC provider (`dex.localhost`), MinIO for
  S3 blobs (`Aronia:Blobs:S3`), Mailpit as SMTP and passkeys in headless Chromium (Playwright in
  `ARONIA_REHEARSAL_PLAYWRIGHT`, default `~/.cache/aronia/playwright`): startup and doctor, an invitation by email,
  Dex sign-in rules, the CLI's device and browser sign-ins and seed over TLS, approvals with step-up and four-eyes, S3
  originals and transforms, signed webhooks, a restart with a publish due during the downtime, rate limits behind the
  proxy against spoofed `X-Forwarded-For`, `pg_dump` into a restored staging host and adopt, and security headers.
  Containers are `aronia-rehearsal-<role>-<pid>` on the host network, each capped; ports 55490 (Postgres), 5240/5241
  (host, staging), 5242–5248 (MinIO, Mailpit, Dex, receiver, Caddy's http) and 8443 (`ARONIA_REHEARSAL_*_PORT`);
  `ARONIA_REHEARSAL_CHECKS=2,5` runs some checks, `ARONIA_REHEARSAL_SKIP_BUILD=1` reuses the publish in
  `artifacts/rehearsal/host`. Results in `artifacts/rehearsal/<time>/summary.md`; `RehearsalFixTests` holds its fixes.
