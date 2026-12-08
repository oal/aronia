# v1 readiness: stress tests

[v1.md](v1.md) checks the quality bars one at a time, on a quiet machine with one client. This report covers what
those checks leave out. Can the host take a steady mixed load and a long run? Does it survive crashes and outages?
Does it upgrade a database a v0 or M8 host wrote? Does it hold at the limits it promises? Does it stand up to hostile
input? Does it work deployed the way a real site would be? The tests ran on 2026-12-03, for a single replica, which is
how v1 is deployed ([02](../spec/02-architecture.md#processes-and-roles)). Each test is a harness under
`scripts/stress/` that anyone can run again. Each one found bugs. The small ones are fixed, each with a regression test
and the spec updated in the same commit; the rest were listed under [Open findings](#open-findings) for a decision,
and all but one were fixed or settled before v1 (2026-12-04, below).

Machine: the same as v1.md (Ryzen 9 9950X, 123 GB RAM, Fedora, rootless Podman on the host's network). Another workload
used about 78 GB of RAM throughout, so every container was capped (Postgres at 2–3 GB) and one host ran at a time.

## Summary

| Test | Harness | Result |
|---|---|---|
| Load (10 min, 100 000 pages, 200 reads/s with writers and a 500-change publish a minute) | `stress.sh load` | Every bar passes: resolve server time p95 2.28 ms, p99 2.64 ms; 10 publishes of 500 changes, the slowest 263 ms; no 5xx |
| Soak (30 min, 10 000 pages, 50 reads/s) | `stress.sh soak` | Every bar passes: RSS 228 → 250 MB (bar < 10 %), GC heap flat at about 25 MB; table growth steady per write; 15 publishes, the slowest 269 ms; no 5xx |
| Crash and failure injection (9 cases) | `crash.sh` | 9 of 9 pass after 4 fixes and the webhook rule you chose (case 8 rerun under the new rule) |
| Upgrade path from v0 (`b1cdf25`) and M8 (`65ded68`), with expand/contract under load | `upgrade.sh` | Every check passes after 1 fix |
| Large content (100 000 pages, 10 000 siblings, 5 000-change changesets, deep history, rich text at its limits) | `large.sh` | 70 of 73 bars; 4 fixes; 3 bars missed (open findings 1–3, since fixed: every bar passes) |
| Security (fuzzing, an authorization matrix, draft visibility, forwarded headers, hostile images) | `security.sh` and five test classes | All pass after 7 fixes |
| Local production rehearsal (TLS proxy, Dex, S3, SMTP, passkeys, restore) | `rehearsal.sh` | 11 of 11 pass after 2 fixes and 5 doc gaps |
| CLI on macOS and Windows | `release.yml` | Not run: it uses Actions minutes, so it waits for your go-ahead |

After all of them, a verifier reviewed every fix and found 2 important and 7 minor problems, all fixed. The full gate
passed after that: build, every test project, pnpm, and the seven E2E scripts (the e2e-sync script ran again on its own after the SDK crashed building it).

## Load and soak

`scripts/stress/stress.sh load|soak` runs the Release sample host in Production with the `web,worker` roles, rate
limits off and trusted GraphQL documents, against Postgres capped at 3 GB. The driver runs an open-model read mix
(resolve, listings, batch, search, GraphQL) plus shared-draft writers, each tenth edit publishing its entry. Every
minute it publishes a changeset of 500 edits. A single client measures the same requests unloaded first, then
throughout the load. Both runs were measured on a quiet machine (load average 0.8 and 2.1 at the start).

| Bar | Load: 100 000 pages, 200 reads/s, 15 writers, 10 min | Soak: 10 000 pages, 50 reads/s, 10 writers, 30 min |
|---|---|---|
| 5xx, unhandled errors, client timeouts, pool timeouts | 0 | 0 |
| Every changeset publish under 2 s | 10 publishes, slowest 263 ms | 15 publishes, slowest 269 ms |
| Resolve p95 / p99, server time (< 15 / < 50 ms) | 2.28 / 2.64 ms (worst 10 s window 2.37 / 2.85) | |
| Newest 20, p95 under load (within 2× unloaded, at least +2 ms) | 1.68 ms (unloaded 1.06) | 1.70 ms (unloaded 1.10) |
| Filtered and sorted, p95 under load | 1.73 ms (unloaded 1.06) | 1.71 ms (unloaded 1.12) |
| Children of a section, p95 under load | 18.2 ms (unloaded 16.5) | 5.1 ms (unloaded 2.8) |
| Search indexer, webhook dispatch and delivery lag (< 10 s) | at most 0.12 s | at most 0.21 s |
| Caught up after the load stops (≤ 60 s) | 0.1 s | 0.1 s |
| RSS growth from minute 5 (< 10 %) | | 228 → 250 MB (9.6 %); from minute 14 it moves between 236 and 254 MB, and the GC heap stays at 21–27 MB, so nothing leaks |
| Table growth per write (second half within 1.5× rows, 2× bytes) | | steady over 14 358 writes |
| Scheduled jobs | | `retention.expired`, `users.recovery`, `transforms.avif`: every run ok |

In the load run the shared-draft writers' edits took p95 5.4 ms and publishing an entry p95 8.8 ms, both on the
client side. The listing bar now has a floor: its limit is never under the unloaded p95 plus 2 ms, because 2× a
baseline of about 1 ms failed on 0.1 ms of noise in the smoke runs.

The harness also found two problems early on:

- Concurrent first callers for a system key could get null, which made the first listings after a fresh start 500s.
  This is fixed (`StressFixTests`).
- The two pools could reach Postgres's connection limit; see [Connection budget](#connection-budget).

## Crash and failure injection

`scripts/stress/crash.sh` (`CrashFixTests` holds its fixes). Postgres was capped at 2 GB; each host peaked at 263 MB.

| # | Case | Result |
|---|---|---|
| 1 | kill -9 during a 500-change publish, at 10 timings | Each kill left the state as it was before, or as it was after when the call had already answered 200; no locks left |
| 2 | kill -9 during a chunked run | Taken over in 31 s and finished once, killed between chunks or during the final publish (it was 303 s before the fix) |
| 3 | kill -9 during slow webhook deliveries | All 9 deliveries in flight were delivered within 39 s, none lost; 8 were sent twice (receivers dedupe on `webhook-id`) |
| 4 | kill -9 during an 80 MB upload | No stray blob rows; the half-written upload (239 MB) is now removed at the next start |
| 5 | kill -9 during sync pull (4 mid-page, 1 in its publish) | No lost or extra entries; the sync position stayed consistent |
| 6 | Postgres restarted, then stopped | Every request answers 503 `databaseUnavailable` (it was about 190 untyped 500s) and `/health/ready` reports 503; it recovers within 10 s with no restart |
| 7 | Blob directory made read-only | Uploads answer 503 `blobStoreUnavailable` (they were 500s); new renders are served without being kept |
| 8 | Webhook receiver gone, then back | After you chose the rule: 50 s with the receiver gone used 1.8 % CPU and logged nothing; when it came back every delivery succeeded within 49 s (the next backoff attempt); a burst of 25 publishes during a short outage left the webhook enabled, and it caught up. It used to disable the webhook within a minute and leave its deliveries pending |
| 9 | A scheduled changeset falls due while the host is down | Published once, 0.1 s after the host was ready |

Fixes: typed 503s while Postgres is out of reach; a blob store that refuses writes; a 30 s run lease with a
heartbeat; staged uploads swept at start; after the verifier, a run the database broke off stays running so its lease
can hand it to the next worker, rather than failing it; and, as decided, a webhook is disabled only after 20
failures in a row that also span 24 h.

## Upgrade path

`scripts/stress/upgrade.sh`, from `b1cdf25` (the last v0 commit) and from `65ded68` (the end of M8). The old host and
CLI fill a database: the seed plus shared drafts, an open changeset, two scheduled changesets, versions, an asset, a
moved page's redirect, tokens and an invitation. Then HEAD starts over it, in Development and in Production.

Both upgrades pass every check:

- 57 published reads are identical.
- Drafts, changesets and history are intact.
- Old tokens still work in Development.
- The redirect and the asset are the same.
- The open changeset publishes, the scheduled one that falls due publishes 2 s after it is due, and the far one stays
  scheduled.
- In Production, the local developer's tokens are refused, its scheduled changeset fails with `tokenRevoked`, and
  restored mode is reported.

Expand/contract on copies of the sample model also passes: add a field with a default, `[RenamedFrom]`, then prune the
old field (pruning needs `allowDestructive` and the dry run's confirm token). It ran under a steady read load across
restarts: 805 reads, 80 refused while the host was down, and no other errors.

Fix: a preview document took the time it was read as its `updatedAt`. It came from the v0 run, where an old preview
token showed a different `updatedAt` on every read.

## Large content

`scripts/stress/large.sh`, 100 000 pages, Postgres capped at 3 GB. There were no 5xx answers, and no request took over
1 s except the large writes. All 13 limits that were hit came back as typed problems. Host RSS peaked at 3.0 GB, in
the rich text case.

| Case | Numbers |
|---|---|
| Children of a 10 000-child section | first and deep pages: p95 21 / 17 ms; moves 35–46 ms |
| Tree of that section, depth 1 | 118–132 ms against a 100 ms bar, returning 1 999 children with `treeLimited` (**missed**, finding 3). The paged tree since (2026-12-04, `LARGE_CASES=1`, bars of 15 ms a page): its first page of 50 p95 4.1 ms, of 500 11.2 ms, every page of its walk (21 pages of 500) 10.8 ms; the root at depth 1 3.1 ms; the whole site's walk, 100 011 pages in 201 pages of 500, 1.8 s (p95 9.9 ms, the slowest 15.5 ms); the routes listing's 201 pages p95 3.7 ms (79 ms before, finding 19). Every walk holds each page once, in sort-key order; every bar passes |
| 5 000 creates in one changeset | fill 8.8 s, get 591 ms, validate 1.7 s, diff 373 ms, dry run 7.0 s, publish 5.5 s |
| 5 000 edits in one changeset | get 196 ms, validate 1.4 s, dry run 3.3 s, publish 3.3 s |
| 4 502 versions of one entry | history pages, `id@version` and restore all under 10 ms; `versions.prune` 3 000 → 1 500 checkpoints in 4.9 s |
| Rich text | 25 MB document: write 856 ms, publish 638 ms; 300 000 nodes: write 2.9 s and 3 GB RSS (finding 1); a `$markdown` table just under its budget: 2.1 s and 2.5 GB (**missed**, finding 2) |
| Preview stacks of 2 and 4 layers | p95 49–131 ms; matches publishing in order up to the overlay limit |
| Listings at their maximum | limit 500: 27 ms; `count=exact`: 16 ms; a cursor 212 pages deep: 24 ms; a batch of 10 × 500: 174 ms |

Fixes:

- A document projected again kept the projection's time as its publish time.
- A body over Kestrel's limit was a 500.
- A tree cut at its node limit said nothing; it now carries a `treeLimited` warning.

## Security

`scripts/stress/security.sh` runs Schemathesis on both OpenAPI documents, with admin, `content:read`, read and preview
credentials: about 380 000 cases, then 133 000 more after the fixes. There were no 5xx answers except a typed 503, no
errors in the host log, and no token appeared in a log or a problem. The test classes:

- `AuthorizationMatrixTests`: every operation, called with every kind of credential. 210 allowed and 862 refused calls,
  all matching the spec.
- `VisibilitySweepTests`: no draft leaks through any Query API surface. Each preview token sees only its own stack.
- `ForwardedHeaderRateLimitTests`: spoofed forwarding headers don't escape the rate limits.
- `HostileImageTests`: 23 crafted files, each refused with a typed reason or served safely.

Fixes:

- `system.reset` needs `settings.manage` and `content.delete`; it used to need only the admin scope.
- `?dryRun=` with an unexpected value used to run the write for real. It is now `badInput`, and since the verifier both
  MCP servers do the same.
- A NUL character anywhere in an operation's input, or in a sign-in or OAuth parameter, was a 500. After the verifier,
  identity JSON bodies and fetched client metadata documents are covered too.
- An empty plan was a 500.
- The Query API document described list items wrongly.

## Production rehearsal

`scripts/stress/rehearsal.sh` runs the published sample host in Production, configured by environment variables only:

- behind Caddy's TLS at `https://aronia.localhost:8443`, as the one known proxy;
- Dex as the OIDC provider;
- MinIO for S3 blobs;
- Mailpit as SMTP;
- passkeys in headless Chromium.

Nothing inside the host is faked. All 11 checks pass:

1. Startup and `aronia doctor`.
2. An invitation by email, with every link on the public origin, then a passkey and `/admin`.
3. Dex sign-in, provisioning and linking.
4. The CLI's device and browser sign-ins, and the seed, over TLS.
5. Approvals with step-up and four-eyes.
6. S3 originals and transforms.
7. Signed webhooks through the proxy.
8. A restart: sessions and tokens survive, and a publish that fell due during the downtime goes out.
9. Rate limits behind the proxy, which a direct spoofer can't dodge.
10. `pg_dump` and restore into a staging host: restored mode, nothing outbound, `env adopt`.
11. Security headers and cookies.

Fixes:

- Authoring API answers now carry the headers 09 promises.
- A plan refused for want of an approval no longer names the changeset it rolled back. After the verifier, a plan into
  a changeset that was there before keeps the publish's own refusal.

Docs (09, 10, 11): don't use `ASPNETCORE_FORWARDEDHEADERS_ENABLED`, which lets a spoofer past every rate limit; the
known-proxy keys; HSTS is the proxy's job; email-keyed grants as environment variables on Kubernetes; a restored copy
accepts the source's credentials; the sample host's S3 switch.

## Connection budget

The load harness's first runs had the host's two Npgsql pools, of 100 connections each, reaching 96 of Postgres's 100.
As decided, both pools now share one budget, 65 by default: 50 for reads and 15 for operations. Startup warns, and
`aronia doctor` reports it, when the budget exceeds the server's limit. After the verifier, a budget under 3 stops the
host whatever sets it, and vector search's own pool is capped at 2.

## The paged tree

Findings 3 and 19 were settled (2026-12-04) by a navigation redesign: the tree became a paged depth-first walk over a
tree index of its own, and the routes listing a sitemap feed (06, [trees](../spec/06-api.md#trees); 07,
[navigation](../spec/07-frontend.md#navigation)). A spike on a branch of its own (`spike/paged-tree`) chose the
design and measured it; `TreeBenchmark` (`ARONIA_PERF=1`) measures the built walk on the spike's shapes. The
statement is the walk's own (`EXPLAIN ANALYZE`, JIT off, best of five); the engine is a whole page in process in a
Debug test host (the walk, the documents, shaping with `select=heading`; p50 of 15). Pages of 500 unless named;
Postgres 18 in Podman, uncapped, on the machine above.

| Case | Spike: statement | Built: statement | Built: engine p50 |
|---|---|---|---|
| 100 000 pages (100 × 1 000): first / middle / last page | 2.5 / 2.7 / 1.1 ms | 1.5 / 1.5 / 0.5 ms | 14.6 / 14.3 / 4.9 ms |
| 960 000 pages (1 200 × 800), first page at depth 1 / 2 / 3 | 6.3 / 3.4 / 2.6 ms | 3.6 / 2.9 / 1.7 ms | 15.9 / 15.3 / 15.1 ms |
| 960 000 pages, depth 2, page 900 | – | 2.8 ms | – |
| Partly translated (100 × 3 000, one section's children live): first page / after the section | 2.7 / 0.7 ms | 1.2 / 0.5 ms | the whole walk, 7 pages: 162 ms |
| Budget worst case (2 100 sections, none of their children live) | 2.7 ms (the cut tree: 108 ms) | 2.1 ms | 17.7 ms |
| Resuming at depth 40 (a chain of 60 with 5 leaves a level) | 1.2 ms | 2.3 ms (319 items) | 8.9 ms |
| Ternary tree, 7 levels (3 280 pages), first page | 6.5 ms | 4.5 ms | 16.3 ms |
| The whole 100 000-page site | 221 pages, 0.67 s (statements) | – | 201 pages, 3.2 s |
| The whole 960 000-page tree at depth 2 | 1 923 pages, 8.3 s (statements) | – | 1 923 pages, 29.3 s |
| Routes, a page of 500 on 100 000 (in a locale / all locales) | 0.4–0.7 ms (the old listing: 23–41 / 115–128 ms) | – | 2.2 / 2.2 ms; the whole listing 201 pages in 0.52 s |
| A preview stack with 310 pages of its own over 100 000, first page of 50 / 500 | 9–10 ms (published 1.4) | store 8.6 / 17.8 ms (published 3.0 / 5.0) | over HTTP 12.9 / 39.2 ms (published 4.2 / 14.9) |
| A preview stack of 0 / 300 / 2 000 / 5 000 rows over 10 000 pages (100 × 100), first page of 500 | – | 1.7 / 6 / 27.7 / 66 ms before (the review's); since 2.1 / 2.3 / 2.5 / 2.5 ms, plus 3.0 ms planning and 0.9 / 1.5 / 4.3 / 8.5 ms loading the rows | – |

- **The statement holds or beats the spike** on every shape but resuming at depth 40, where the built page was 319
  items (the spike's page size there isn't recorded). The engine's time is mostly the 500 documents read and shaped:
  a section's first 50 children (root and depth 1, a menu that opens on click) take 4.1 ms, the root and its 100
  sections 5.0 ms.
- **Cursors** are binary, deflated above 160 bytes, with a 16-byte HMAC tag: 138 characters one level down, 708 at
  depth 40 (the spike estimated about 300 characters at depth 3 and 1.5 KB binary at depth 41).
- **The budget** is 2 000: the worst shape the spike found (a level of sections none of whose children are live, each
  probed for `hasChildren`) takes 2.1 ms of statement for a full page.
- **Preview** costs a fixed part per page (reading the stack's own rows: 310 here) plus documents read through the
  stack's relation, about 3× published. Preview is per editor and uncached. The walk itself read the stack's rows from
  a CTE without an index and left out the ids they override with `<> ALL`, so each step cost the stack's size (66 ms
  of statement for 5 000 rows). Since 2026-12-05, a page loads the rows into temporary tables of
  its transaction (`ON COMMIT DROP`), indexed by (parent, sort key, id) and by id, and the walk reads them in index
  order: the statement stays at 2.1–2.5 ms whatever the stack's size, and loading costs about 1.6 ms per 1 000 rows
  (`TreeBenchmark`'s stack case; planning is 3.0 ms, as the statement isn't prepared over temporary tables). The
  routes feed's stack stream was already one indexed range per page and is unchanged.
- `large.sh` case 1 measures it in a Release host over HTTP, with a 15 ms bar per page, and every bar passes: a
  section's pages of 500 p95 10.8 ms, the whole 100 000-page site's walk 1.8 s, routes pages 3.7 ms
  ([Large content](#large-content)).

## Open findings

These needed a decision. With your decisions made, the fixes before v1 (2026-12-04) built them; each fix has a
regression test (`PreV1FixTests` where no better home exists) and its spec page changed in the same commit. Only #11's
dry run stays open (its diff is paged since 2026-12-05) (#19, #20 and #21, found then and later, were fixed with the paged tree and after it). A verifier then reviewed those fixes and found four gaps, fixed since (`PreV1VerifierFixTests` where no
better home exists): the rich-text limit was per value (#1), each tree level could still read parents × children (#3),
adopting left unused invitation and recovery links working (#5), and `StepUpAnySignIn` doesn't help Dex, which sends
no `auth_time` (#14, documented).

| # | Severity | Finding | Now |
|---|---|---|---|
| 1 | Medium | Rich text has no node-count limit: 300 000 nodes (9.8 MB) take 2.9 s to write and the host reaches 3 GB, and any editor token can send that | **Fixed.** A part (a variant, or the invariant part) holds at most `Aronia:RichText:MaxNodes` rich-text nodes (50 000 by default) across all its rich-text values, components', objects' and directive bodies' included: `validation`/`fieldInvalid` at the value that runs out. A write's values are counted against what is left once the values it keeps are counted, while measuring their depth and before they are copied; publishing checks a merge's result. (The first fix gave each value its own limit, so components multiplied it and successive patches could grow a part without bound; the verifier found it, and the limit has been the part's since.) `large.sh` case 4: the 300 000-node write is refused in 435 ms (host RSS peak 594 MB, most of it parsing the 9.8 MB body), every bar passes |
| 2 | Medium | A `$markdown` table can blow up inside its budget: 4 250 characters become a 6.7 MB document, using 2 s of CPU and 2.5 GB | **Fixed.** Both Markdown parsers count the nodes they make and stop at the same limit (`MarkdownTooLargeException` → `fieldInvalid` at `/fields/…/$markdown`; `fromMarkdown(…, { maxNodes })`), with fixtures at, under and over the limit in the shared adversarial set. The 4 250-character table is refused in 31 ms; the largest table under the limit (1 000 × 23) converts in about 310 ms |
| 3 | Medium | A tree's cost follows the subtree, not the answer: 125 ms for a 10 000-child section, and 75 ms for the root at depth 1 on 100 000 pages | **Fixed by the paged tree (breaking).** The tree is a paged depth-first walk ([06](../spec/06-api.md#trees)): `{ items: [{ …entry, depth, hasChildren }], next, meta: { treeVersion } }`, at most `limit` items a page (50 by default, 500 at most), depth unlimited by default (at most 64). Each page is one recursive statement over a tree index of its own (`published_documents`' `parent_id` and `sort_key`, live documents only), bounded by the page's limit and a work budget (`Aronia:Query:TreeBudget`, 2 000 hidden pages stepped over or probed), so its cost follows the page, never the tree: on 100 000 pages 1.5 ms of statement for a page of 500 at the start, the middle or the end, and 1.6–3.7 ms on 960 000 pages at any depth ([The paged tree](#the-paged-tree)). `hasChildren` is exact (the cut tree's `moreChildren`, its probes' bound of 32 and `treeLimited` are gone), cursors are signed positions that resume after a page that moved or went, and `meta.treeVersion` lets `cms.tree()` restart once when the tree changes under it. `@aronia-cms/client`'s `tree()` returns `{ root, truncated }` (at most `maxNodes`, 10 000 by default), `nestTree` nests pages read by hand, and `routeTree` is gone with the routes listing's `parent` and `order`. A preview stack's tree walks the same way, its own rows merged with the published index (it computed sort keys over the whole site before). Before this, the fix cut the tree at 2 000 nodes before reading documents and marked where it cut (`moreChildren`), with the routes listing carrying each page's parent and order for whole trees; the 1 200 × 800 shape took 66–72 ms over HTTP at depth 2 and the bounded probes' worst case 77 ms of statement. The design came from a spike on a branch of its own (`spike/paged-tree`), whose numbers the built walk matches or beats |
| 4 | Medium | A plan with `publish: true` can't run where publishing needs approval, and the CLI has no `--no-publish` | **Fixed.** `aronia apply --no-publish` and `aronia seed --no-publish` keep the plan's changeset open; the `approvalRequired` hint names them |
| 5 | Medium | A restored staging copy accepts production's tokens, sessions and passkeys, and `env adopt` revokes none (now documented) | **Fixed.** Outside production, `environment.adopt` revokes the copy's API and OAuth tokens, ends its sessions and connections, clears service clients' secrets, expires invitation and recovery links not yet used (since the verifier: they sign a person in too) and voids approvals given with what it revoked (`VoidRevokedAsync`, in ADR 0022's lock order, nothing purged); `keepCredentials` (`--keep-credentials`) keeps them. Passkeys and passwords stay (they prove a person, and the copy can't be reached with them unless someone signs in there). The caller's own token, its parent, connection and session stay so the adopting session keeps working; the result names it (`keptToken`) |
| 6 | Medium | Email-keyed grants can't be set through environment variables on Kubernetes (workaround documented) | **Fixed, breaking.** Grants are named: `Aronia:Access:Grants:{name}:User` (the user, else the name) and `:Roles:{i}`, so `Aronia__Access__Grants__ops__User=ops@example.com` works anywhere. A map, not the suggested list: lists merge by index across configuration sources, so a grant in one file and another in the environment would mix users and roles. The old form (`Grants:{user}:0`) and two grants of one user stop startup with a message |
| 7 | Low | Proxy trust is host code; the template has it only as a comment | **Fixed.** `Aronia:ForwardedHeaders:KnownProxies` (addresses) and `:KnownNetworks` (CIDR): `AddAronia` puts the forwarded headers middleware first (a startup filter); a bad entry stops startup. The sample host, the template and `rehearsal.sh` use it |
| 8 | Low | The rate limiter's "no forwarded headers middleware" warning also fires for a spoofer when the middleware is set up | **Fixed.** It now says the sender isn't a known proxy (or the header is `Forwarded`, which isn't read), names the configuration key, and says a client sending the header itself was rightly ignored |
| 9 | Low | 405, unknown `/api/*` paths and Kestrel's 414 answer with an empty body, not problem+json | **Fixed for 404 and 405:** under both APIs, routing's empty answers are `not_found`/`endpoint` and `usage`/`methodNotAllowed` (405, `Allow` kept). Not a fallback route, which would have turned every wrong method into a 404; a startup filter's middleware writes only where no endpoint did. **414 stays empty:** Kestrel refuses an over-long request line before the app runs and has no hook (documented in 06) |
| 10 | Low | The Authoring OpenAPI document is looser than the server (path parameters in bodies, no `required`, no min/max) | **Fixed.** Required members were already listed; a body is now the input without the path's parameters (`{Name}Body`), required when it has required members; every `limit` has its `minimum`/`maximum` (`[Range]`), which binding now checks, so an out-of-range page size is `badInput` instead of clamped. The typed client is unchanged (it sends the full input) |
| 11 | Low | A changeset's publish dry run is slower than the publish (7.0 s against 5.5 s for 5 000 creates); its diff isn't paged | **The diff is paged (2026-12-05); the dry run stays open.** `changesets.diff` takes `limit` (1–500, 50 by default) and `cursor` and returns `total` and `next`, entries in id order; a page loads only its own entries' plans, and `contentHash` stays the whole changeset's on every page (06). The review UI reads every page before it offers Approve, `aronia cs diff --all` follows the cursors, and `get_changeset` with `diff` takes a `diffCursor`. `large.sh` case 2 (`LARGE_CASES=2`, 5 000 changes; 2 000 seeded pages): the first page of 50 took 165 ms for 5 000 creates (the host's first diff) and 23 ms for 5 000 edits; a page of 500 p95 256 ms (creates) and 99 ms (edits), the ten pages holding each entry once with one content hash, 2.3 MB in all. Every page still reads the whole changeset's drafts once for the content hash; that is linear in the changeset but plain rows, no plans. The dry run measured 7.6 s against a 7.4 s publish in the same run |
| 12 | Low | Moving a page next to a stored sort key ending in '0' is a 500 (the product never writes such keys) | **Fixed.** A lower neighbour ending in '0' works as it is and an upper one drops its trailing zeros; where no key fits (equal keys, `b` and `b0`) the move or positioned create is `conflict`/`noRoomBetween` |
| 13 | Low | MCP routes send only nosniff, though 09 lists CSP and Referrer-Policy | **Fixed.** Every `/mcp` answer, challenges and rate-limit refusals included, carries nosniff, `default-src 'none'; frame-ancestors 'none'` and `no-referrer` |
| 14 | Low | Identity providers that send no second-factor claim (Dex here) can never step up, so their users can't approve (as specified); only the "Not confirmed" page says so | **Documented; Dex's users step up with a passkey.** Checking it showed "both step-up rules empty" (any fresh sign-in counts) couldn't be configured, since an empty list binds as none, so `StepUpAnySignIn: true` now says it, for providers that send `auth_time` but no `amr`/`acr` (`ApprovalTests`: a fresh `auth_time` without `amr` steps up, none or a stale one doesn't). It doesn't help Dex: the verifier found that Dex v2.44 sends no `auth_time`, not even with `prompt=login` and `max_age`, and as decided the freshness rule stays (`iat` doesn't stand in for it). 09 says so and names the way for Dex's approvers: a passkey, the first one from an invitation accepted before their first Dex sign-in (which then links only with `LinkByEmail`) or a recovery link with `Recovery:AllowLinkedUsers`; the step-up page offers a person's passkey whatever they signed in with. The "Not confirmed" page now says when the token had no `auth_time` and points at the passkey |
| 15 | Info | The pruning jobs run daily, so a 30-minute soak can't show they keep up; `large.sh` covers `versions.prune` | **Checked: they keep up.** One `stress.sh soak` (30 min, 10 000 pages, 50 reads/s, writers, a 500-change publish every 2 min) with every retention at 5 minutes, autosave checkpoints every 30 s, and `versions.prune`, `retention.prune`, `blobs.collect` and `transforms.cleanup` made due every minute. Every bar passes (RSS 239 → 252 MB, 5.4 %; GC heap 18 MB first, 42 peak, 26 last; resolve p95 3.45 ms). Each pruning run took at most 22 ms, none failed; draft-class events stayed at about 3 200 and webhook deliveries at about 5 100 from minute 10 to the end; no checkpoint older than the retention was left prunable at any sample; the checkpoints that remain are the ones kept by design (a publish's parent, a part's newest version). A first run with a startup hook loaded (for #18) failed the RSS bar (217 → 258 MB) and lost its runtime counters, since the hook also loaded into `dotnet-counters`; the rerun without it is the result |
| 16 | Info | The background loops log about 16 errors during a 12 s Postgres outage; webhooks are delivered at least once after a crash | **Fixed.** Each loop (scheduled publishing, runs, search and vector indexing, jobs, webhooks) logs an outage once: a warning when it first can't reach the database, debug while it lasts, one information line with the failed passes and duration when it gets through again (`LoopLog`); the LISTEN listener logs its reconnects the same way. Other failures are still errors each time. `crash.sh postgres` again (a 12.2 s stop): each loop logged one warning and one recovery line ("after 6 failed passes over 00:00:12"), the listener one warning and one "back" per restart, and no loop errors; what remains loud is ASP.NET Core's health check service, which logs each failed readiness probe |
| 17 | Info | Node 26's `fetch` stalls 425–500 ms per request after short gaps on this machine (reproduced without Aronia) | **Checked.** It reproduces in a clean `node:26.7.0-bookworm` container on the host's network, with the server in-process or in another process: after a gap of 20 ms a request takes about 480 ms, after 300 ms about 200 ms, after 1 s about 2 s, so answers land on a 500 ms beat. `node:http` on Node 26 and `fetch` on Node 22 (same kernel) answer in under 1 ms. It is Node 26's bundled `fetch`, not Aronia; front ends that call the host with `fetch` (`@aronia-cms/client`) should run on Node 22 or 24 until it is fixed upstream |
| 18 | Info | `dotnet-counters` shows a small, steady count of `IOException`s in the host | **Checked: benign.** A startup hook counting first-chance `IOException`s by throw site through the 30-minute soak found 40, every one from `HttpConnection.CheckUsabilityOnScavenge` in `System.Net.Http`: `SocketsHttpHandler` cancels the zero-byte read it keeps on an idle pooled connection when its scavenger closes the connection (here, connections to the webhook receiver), and catches the exception itself. Two `SocketException`s (connection refused) were deliveries tried before the receiver listened. Nothing to fix |
| 19 | Low | A page of the routes listing costs what the site's routes cost: at `limit=500` on 100 000 pages p50 79 ms, p95 136 ms (`large.sh` case 1, found while adding `parent` and `order`, which changed nothing measurable: the code before measured 80 and 137) | **Fixed (breaking: the order).** The listing is a sitemap feed by locale and entry id, no longer by path: a page is one range of the canonical-routes index after the cursor, and each route's anchored full path and document are read for that route alone (`LATERAL … LIMIT 1`). A page of 500 takes 2.2 ms through the engine on 100 000 pages, in a locale or across all (0.8 ms for the last page; the whole listing's 201 pages in 0.52 s), against 79 ms. `parent` and `order` are gone: the tree endpoint pages a whole tree now. A preview stack merges two streams in that order, each limited on its own: the published routes no layer touches, and its own |
| 20 | Low | Appending pages one at a time made sort keys grow: `FractionalIndex.Between(last, null)` halved toward the end of the key space, so keys grew a character per six appends (10 000 appends made 2 000-character keys, which every tree index entry and cursor carries) | **Fixed.** With one bound open, `Between` steps from the other bound (read as a base-62 number of at least three digits, plus or minus one), so 10 000 appends or prepends stay at three digits, and keys stay at three digits for about 119 000 appends (03). Keys the halving made keep their places and interleave with new ones. Found by the paged tree's spike, which measured cursor sizes |
| 21 | Low | Publishing can leave two siblings with one sort key, and a preview can't foresee their order: a page a changeset places after the last sibling (a move or a positioned create) records `Between(last, null)`, and a shared draft's new page appended under the same parent when it publishes steps from the same sibling. After both publish they tie and order by id (consistently, in the tree, listings by parent and cursors), but a preview of the stack put the shared page after every keyed sibling. It predates the paged tree (the halving keys tied the same way) and the property suites found it at 300 iterations: `TreeProperties` and `QueryProperties` now compare previews only where publishing left no tie | **Fixed (breaking: where such a page lands).** Siblings never share a key (03). Publishing reads, with its publish inputs, the siblings' keys around every recorded key it places (`GetPublishInputsAsync`' sibling probes, one statement); a recorded key a sibling holds by then goes right after that sibling, `Between(key, the next key above)`, and pages of one publish at one key keep their publish order. A preview stack places its pages layer by layer with the same rule (`StackPlacements`, over `SiblingPlacer`, which `Publisher` uses too), so it foresees the order. The `placements_sibling_key` constraint (it was added with a re-key of the ties left before, in place, by entry id) adds `placements_sibling_key`, unique (site, parent, sort key), checked at commit. A move between two tied siblings is a typed `noRoomBetween`, whose text no longer blames keys written outside Aronia. `TreeProperties` (with programs that tie on purpose) and `QueryProperties` (pages placed after a sibling) compare every preview and check that nothing ties; `TreeFixTests` holds the two-changeset scenario |

### Found while fixing

- **A preview stack's tree** computed sort keys over the whole site before cutting (its `nodes` CTE), so it was as
  slow as the published tree had been. Fixed with the paged tree: the stack's own rows are read once per page and
  merged with the published tree index (310 pages of a changeset over 100 000: 8.6 ms of store time for a page of 50,
  against 3.0 ms published).
