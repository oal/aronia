# SQLite storage: plan and spike results

Status: **spike, phases 1 and 2 done and phase 3 begun on the branch `spike/sqlite-storage`**, not merged. Nothing here is a promise to users, and the
[spec](../spec/01-vision-scope.md) still says Postgres is the platform. If the full provider is wanted, the decision needs an
ADR (it changes principle 10 of [01 Vision and scope](../spec/01-vision-scope.md)).

## The question

Can a small site run Aronia without a Postgres server, on a machine with little memory, at the price of some features?

## The answer

**Yes, technically. Go, if we accept what it costs to keep.** The path from a seed to a published, listed page runs on a
SQLite file with the same answers as on Postgres, no second process, about 40 % less memory than with a tuned Postgres,
and faster requests. None of the risks that could have stopped it did.

**Phase 1 says go on** ([results](#phase-1-both-storages-under-one-test-suite)): the suites test the storage contract, not
Postgres, and SQLite keeps that contract under the property suite's random and concurrent programs.

The cost isn't in SQLite's limits. It is that every storage change from then on is written twice and tested twice. So
the recommendation had a condition: **phase 1 (the existing test suites run on either storage) first.** Without those
suites a second provider would drift from the first unnoticed.

| Criterion | Result |
| --- | --- |
| The slice answers as on Postgres | Met: 97 calls, no difference but the order of versions made at the same instant, which Postgres doesn't fix either |
| An operation run inside an event handler's transaction doesn't deadlock | Met, with a change in meaning ([below](#sessions-and-the-one-writer)) |
| Unique rules that Postgres defers to commit hold | Met: swaps pass, real duplicates are refused with the same problem |
| Readers don't wait for a writer | Met |
| A killed process loses nothing it confirmed | Met: 20 kills, 3 250 confirmed publishes, none lost. Power loss wasn't tested |
| Clearly less memory than the smallest Postgres that works | Met: 211 MB against 338 MB after a burst |
| No change to the core | Met: nothing under `src/Aronia.Core` or `src/Aronia.Postgres` changed |

## What was built

`src/Aronia.Sqlite` (not packed) implements `IStorage` with its own SQL. There is no shared dialect layer, and no ORM
(ADR 0009). About 340 of the storage contract's 425 methods are written; the other 85 throw `NotSupportedException` with
the method's name (`Unsupported.cs`). Written: migration, schema apply and restart, seed, drafts, publishing, moves,
anchors, redirects, changesets, unpublish, delete and restore, the Query API's listings, resolve, tree, breadcrumbs,
references and routes (through a preview stack too), GraphQL, event handlers with the jobs they queue, and since phase 2
runs and chunked plans, schema plans with their approvals, history, where-used pages, and all of `entries.find`. From phase 3:
uploads and their collector, transforms and their queue, jobs, webhooks and deliveries, retention, throttle counters, and
restored mode with adopting.

Not written, and failing when used: search, identity (users, sign-in, connections), sync. Much of
the admin therefore doesn't work on it.

To try it, with the sample host (also how the numbers below were made):

```sh
cd samples/Example.Cms
ConnectionStrings__aronia="Data Source=/tmp/aronia.db" dotnet run -c Release --urls http://localhost:5271
# from samples/: aronia login --env http://localhost:5271, then aronia seed --env http://localhost:5271
node scripts/spike-sqlite/scenario.mjs http://localhost:5271 out.txt   # a transcript to compare with a Postgres host's
node scripts/spike-sqlite/load.mjs http://localhost:5271 2000
node scripts/spike-sqlite/crash.mjs <folder of the built host> <a seeded database file> 10
```

The transcripts are compared with JSON keys sorted: `jsonb` reorders an object's keys and SQLite keeps the model's order.
Tests: `tests/Aronia.Sqlite.Tests` (no container needed).

## Results

One machine (32 cores, NVMe), Release build, the sample site seeded, then 6 000 reads over 16 connections. Memory is the
host's resident set, and for Postgres its container's (anonymous, shared and kernel memory).

| After the burst | Host | Postgres | Total | Reads |
| --- | --- | --- | --- | --- |
| SQLite, `GCConserveMemory=9` | 211 MB | – | **211 MB** | 7 100/s |
| SQLite, default GC | 279 MB | – | 279 MB | 8 600/s |
| Postgres cut down (16 MB buffers, pool 11), `GCConserveMemory=9` | 205 MB | 133 MB | **338 MB** | 3 200/s |
| Postgres and host with defaults | 252 MB | 245 MB | 497 MB | 4 000/s |

With 2 000 more articles, made and published by four writers, then the same burst:

| | Create and publish | Total memory | Reads |
| --- | --- | --- | --- |
| SQLite, `GCConserveMemory=9` | 183/s, p95 25 ms | 249 MB | 10 100/s |
| Postgres cut down | 75/s, p95 65 ms | 425 MB | 4 100/s |

- **The host is now what needs memory.** It takes about 190 MB before any load, on either database. SQLite removes
  Postgres's share and nothing else; a smaller host is separate work.
- **Lowest cap:** limited to 128 MB without swap, the SQLite host started, took the seed and served the burst. At 112 MB it
  was killed. The library files it maps were already in the machine's page cache and not counted, so a fresh
  machine needs more than 128 MB. A small machine itself wasn't tested.
- **In memory:** a file on `/dev/shm` works and took 303 creates and publishes a second against 168 on disk. It is gone
  when the machine restarts. `:memory:` is refused: each connection would get a database of its own.

What went wrong on the way, and stays worth knowing:

- **SQLite first scaled to about two readers.** A resolve went from 1 850/s alone to 2 100/s with 16 connections: the native
  library's allocation statistics take a lock for the whole process. Turning them off (`SQLITE_CONFIG_MEMSTATUS`) made it
  18 400/s. It has to happen before the library's first use in the process, so a host that already uses SQLite for its own
  data may keep the old speed.
- **The default native library has a published advisory** and fails our build. The project references
  `SQLitePCLRaw.bundle_e_sqlite3` 3.x itself.
- **Method lists from one run miss things.** Tracing a Postgres host listed what the slice needs, but a second start, event
  handler failures and idempotency keys weren't in it. The missing methods said so by name, which is why they do.

## Phase 1: both storages under one test suite

`ARONIA_TEST_STORAGE=sqlite` runs every `AroniaTestHost` on a SQLite file of its own, copied from a template
(`tests/Aronia.TestStorage`). Tests keep writing Postgres SQL: `TestDb` respells it for SQLite, and `TestDb.Of` takes both
where they differ in more than spelling.

| Suite | On Postgres | On SQLite |
| --- | --- | --- |
| Property | 15 of 15, 38 s | 15 of 15, 30 s |
| Integration | 1 106 of 1 106 (13 skipped), 106 s | 851 pass, 255 fail, 84 s (after phase 1: 647 pass, after phase 2: 770) |
| Razor | 87 of 87 | 82 of 87 |
| CLI | 53 of 53 | 42 of 46; the seven browser sign-in tests wait for sign-in methods that aren't written |

**Why the 255 fail** (read one by one after the files, jobs and webhooks of phase 3). None of them is left to what is written:

- 119 need identity (phase 4), 26 sync and 21 search (the rest of phase 3), and 50 are the assistant's, whose usage table is
  written for Postgres.
- 39 are about Postgres itself: the EF Core bridge (11), its query plans and indexes, its migrations, locks held by a second
  writer, `pg_terminate_backend`, a TCP proxy in front of the server. Where the rule matters here too, `tests/Aronia.Sqlite.Tests`
  has a test of its own: sort keys and paths checked at commit, unique rules, claims that wait, a blob referenced by a write that
  hasn't committed, and the indexes that listings and workers read.

In Razor, all five need a second process on the database. In CLI, three need unwritten methods and one Postgres' connection
limit.

**The contract holds where it is written.** The property suite's draft, changeset, scheduling, lease, route and move
programs pass at 300 iterations, and the concurrent ones passed ten runs at 300 (seven before the last fixes, three after): every round of simultaneous writes
was one the model can explain in some order.

Differences found and fixed in the provider:

- Connections could run out while every session holding one waited for the writer, which then couldn't go on.
- A session could go on writing after the transaction it had joined ended.
- Entry locks after a first write weren't refused (harmless with one writer, but the same code would be wrong on Postgres).
- JSON keys came back in the order they were written, not in `jsonb`'s, so responses and ETags differed.
- A page placed twice in one transaction was refused as a conflict: an `INSERT OR IGNORE` in a trigger takes the conflict rule
  of the statement that fired it.

Known and left for the phase that meets them:

- A Postgres-only test that still lacks a counterpart: a time limit on reads.
- Inside another session's transaction a claim that is taken fails at once, as a deadlock would, where Postgres waits: the
  outer session keeps the right to write.
- An operation that does slow work outside the database holds up every other writer meanwhile, where on Postgres it holds its own
  rows. `uploads.create` puts the file in the blob store after it recorded the blob (a file on disk is quick, a bucket isn't).
  `webhooks.test` waits for the receiver, up to the webhooks' timeout, when a user runs it: a user's write takes the access lock first.
  `users.invite` and `users.recover` send their email before they commit (phase 4). The workers don't: deliveries, renders, the blob
  collector and the recovery emails commit first. A site's event handler that writes or queues a job and then calls out does the same
  harm.
- A run's heartbeat waits while a step holds the right to write, so a lease can pass its end. No other worker can take the run
  meanwhile: taking it is a write too.
- Writes aren't held back (`DeferWrites`), so a broken unique rule shows at the write and not at the flush.
- A storage decorator must not make `BeginAsync` an `async` method: the session it begins would be lost to those inside it.
- A broken foreign key is refused at commit, where Postgres can refuse the statement. Leases check for themselves; other
  places weren't audited.
- One bug isn't SQLite's. With `ARONIA_PROPERTY_SEED=1eS0rgbKzxn1` and `ARONIA_PROPERTY_ITERATIONS=1`,
  `Routes_hold_on_a_site_with_a_host_per_locale` fails on Postgres as well: two pages get the same fallback route.

### A crash that belongs to the runtime build

A short suite on SQLite sometimes died at its start with "Internal CLR error (0x80131506)" in the runtime's own method
invocation. Repeated runs of the Razor suite, eight at a time, on a Linux distribution's own build of .NET 10.0.16 and on
Microsoft's build of the same version:

| Runtime | Storage | Runs | Crashes |
| --- | --- | --- | --- |
| the distribution's | SQLite | 1020 | 24 |
| the distribution's | Postgres | 200 | 0 |
| Microsoft's | SQLite | 500 | 0 |

In eight dumps no thread was in SQLite or in this provider. Turning the native library's memory setting back on didn't
remove the crash (3 of 240). So it looks like a fault in that runtime build, which SQLite's quick start reaches and the wait for a
Postgres container hides; its cause inside the runtime isn't known. If a run dies this way, run it again on Microsoft's
build before looking here.

## What a SQLite site gives up

| | |
| --- | --- |
| More than one host process | One process owns the file. No replicas, no separate worker, no site-only host. The spike doesn't enforce this yet |
| Vector search | No pgvector. Full-text search stays (FTS5, phase 3) |
| Stemming outside English | FTS5 stems English only: a Norwegian search finds the word as written, and prefixes |
| Writes at the same time | They queue, in the process. A long publish makes other writers wait, though never readers |
| Fast filters on list and reference-list fields | No index into JSON arrays: these read all of a type's documents (about 23 ms for 10 000 in a separate probe) |
| Sorting titles by language | Titles sort by code point: `å` comes before `æ` and `ø`. A collation of our own could fix it |
| A time limit on one slow read | Not written; `sqlite3_interrupt` can do it |
| EF Core beside Aronia | `Aronia.EntityFrameworkCore` is written for Postgres ([follow-up](#ef-core)) |
| Moving to Postgres by copying the database | Use environment sync or export and seed, once written |

Backups change too: copying the file while the host runs isn't safe, so it needs an `aronia` verb over SQLite's backup API.

## Design

### Sessions and the one writer

SQLite has one writer at a time for the whole file. A session therefore reads without a transaction until its first
lock or write, then waits for the process's one right to write and begins. Every advisory lock the core takes is that
right, so ADR 0022's lock order has nothing left to protect. Read sessions and Query API reads hold a snapshot (WAL) and
never wait.

An event handler that has queued a job and then runs an operation would wait for itself. The inner session finds the
outer one (an `AsyncLocal`) and joins its transaction as a savepoint. **This differs from Postgres:** the operation is
committed with the handler, not before it. If the handler fails afterwards, the operation is undone and done again on the
retry. That is arguably better, but code must not rely on either. Work started inside a session and not awaited would
join a transaction that may already have ended. Joined sessions therefore end innermost first: a session that commits
while one inside it is open, or goes on after the outer one ended, throws. Sessions begun one after the other in the same
flow count as nested, so a test of two workers gives each a flow of its own.

The writer must never wait for a connection, because those who have one may be waiting for the writer. Sessions have
their own limit, a nested session doesn't count, and reads outside a session have another limit.

Event consumers are claimed in the process and hold no transaction, and a worker's polling looks before it takes the right
to write, so an idle worker doesn't hold up editors.

What Postgres claims with `FOR UPDATE SKIP LOCKED` (runs, deliveries) is claimed here by an update that commits at once: what
survives a killed process is the lease in the row, on both. The collector's `FOR KEY SHARE` became the right to write, taken when
the blobs a write names are looked up. A request for a cached image and a webhook's document warning look before they write, so
an image waits for an editor at most once an hour, when its last use is written down.

### Schema

`Schema.sql` was made from the Postgres schema: ids as lowercase text, times as UTC text of one width (so text order is
time order), JSON and arrays as JSON text with the keys in `jsonb`'s order (so reads and ETags are the same on both),
`STRICT` tables. Foreign keys are deferred to commit as in Postgres. SQLite
can't defer unique constraints, so triggers note the routes and placements written, and the session checks those rows
before it commits. Both mechanisms were
taken out once to see the tests notice: without the check two fail, and without joining sessions the handler tests hang.

### Queries

A field is `doc -> 'fields' ->> 'key'`, and the schema plan indexes the same expression. A statement costs microseconds in
the process, so what Postgres does in one large statement to save round trips (the tree walk, breadcrumbs, references) is
a C# loop here: the 280-line tree statement became a 130-line class (since grown to read preview stacks too).

Nothing runs `ANALYZE`. Without statistics SQLite takes a site or a locale for something few rows share and reads a site's every
route to find one entry's, so `Schema.sql` writes what to expect of each index itself, and so does a field's index when it is
made. Every database gets the same plans. One index more than on Postgres lists the versions that name a file: the blob collector asks
them, not every version, for each blob it removes, since it is the writer then (9 ms with 10 000 of them among 100 000 versions, in a separate probe).

A listing's page is made to come from an index in order: the site's documents and the shared ones, and those with and without a
value of the field sorted by, are each read and limited on their own. Below an ancestor with over 1 000 pages the listing is read
in its order and each page asked whether it is below; with fewer, the pages are listed. One page of 50 through the Query API,
40 000 pages in one process, p50 in ms (the published site, and a preview stack of two changesets):

| Listing | Before | After |
| --- | --- | --- |
| by date | 179, 2.4 | 1.1, 2.5 |
| `parent`, the root's children | 215, 98 | 0.7, 1.9 |
| `parent`, a section's 4 000 | 177, 4.0 | 1.1, 2.4 |
| `ancestor`, the root | 208, 137 | 1.2, 3.0 |
| `ancestor`, a section | 188, 16 | 2.8, 5.3 |
| sorted by a field, descending | 325, 140 | 1.8, 3.1 |
| sorted by a field, ascending | 325, 140 | 1.6, 3.1 |
| `ancestor`, a section, sorted by a field | 205, 44 | 3.8, 8.4 |
| sorted by title | 292, 109 | 114, 106 |

Still growing with the site: sorting by title, `createdAt` or `updatedAt` (no index, nor on Postgres), reading a fallback chain of locales (every entry's first
locale is found before sorting, as on Postgres), filters on list fields, an exact count, and a large subtree whose pages all come
late in the order.

## Plan

Each phase ends with its part of the existing suites green on SQLite. 85 of about 425 storage methods are still to write: 11 for
sync, 72 in identity and two for search.

1. **Both storages under one test suite. Done.** `AroniaTestHost` takes a storage, chosen with an environment variable; helpers
   that run Postgres SQL get a counterpart or mark their test Postgres only. Run the integration and property suites on
   SQLite and record what fails. *Go on only if most tests need no change of their own.* The property suite is the
   important one: it checks invariants after random programs, in order and concurrently.
2. **Content, complete. Done** (the rest of the content, schema, event, operation and query methods): preview stacks and their overlay, history,
   where-used, runs, chunked plans, schema plans with expand and contract, all of `entries.find`.
3. **Platform**: webhooks, jobs, uploads and assets, retention and throttle counters (**done**), then sync, and search on FTS5
   for published and draft documents. A sync pull holds its source's lock while it reads the source over HTTP: here that lock
   must be a claim in the process that waits, never the right to write, or every editor waits for another site's network.
4. **Identity**: users, passkeys, the OAuth server, connections, approvals. Mostly plain statements; those in the spike
   moved over with few changes.
5. **Ready to offer:** a lock that refuses a second process, versioned migrations, `aronia backup`, a guard for settings
   that need Postgres (roles, vector search), `doctor`, `dotnet new aronia --storage sqlite`, the E2E, stress and upgrade
   harnesses on it, a test on a machine with 256 MB and a power-loss test, the spec, the glossary and the ADR.

Until phase 5 the package isn't published. Afterwards a storage change isn't done until both providers have it, and CI
runs both suites.

### EF Core

EF Core can't provide this storage: the core's storage isn't built on it (ADR 0009). What is possible is the reverse, the
bridge for a site's own `DbContext` ([10](../spec/10-platform.md#ef-core-beside-aronia)) reading a SQLite site's published
documents. It needs its own translation of field expressions, and the site's tables in another file (attached or not), since
a site's writes to the same file would meet Aronia's writer. Decide after phase 5.

## When to stop

- Phase 1 shows that large parts of the suites depend on Postgres itself, not on the storage contract.
- A rule of the core turns out to need two transactions writing at the same time.
- Nobody needs it: for a site that can spare about 130 MB more, a Postgres cut down as above gives every feature today.
  Those settings are worth documenting either way.
