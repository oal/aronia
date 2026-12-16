# SQLite storage: plan and spike results

Status: **spike done on the branch `spike/sqlite-storage`**, not merged. Nothing here is a promise to users, and the
[spec](../spec/01-vision-scope.md) still says Postgres is the platform. If the full provider is wanted, the decision needs an
ADR (it changes principle 10 of [01 Vision and scope](../spec/01-vision-scope.md)).

## The question

Can a small site run Aronia without a Postgres server, on a machine with little memory, at the price of some features?

## The answer

**Yes, technically. Go, if we accept what it costs to keep.** The path from a seed to a published, listed page runs on a
SQLite file with the same answers as on Postgres, no second process, about 40 % less memory than with a tuned Postgres,
and faster requests. None of the risks that could have stopped it did.

The cost isn't in SQLite's limits. It is that every storage change from then on is written twice and tested twice. So
the recommendation has a condition: **do phase 1 (the existing test suites run on either storage) first, and stop there
if it turns out too expensive.** Without those suites a second provider would drift from the first unnoticed.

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
(ADR 0009). About 170 of the storage contract's 425 methods are written; the other 254 throw `NotSupportedException` with
the method's name (`Unsupported.cs`). Written: migration, schema apply and restart, seed, drafts, publishing, moves,
anchors, redirects, changesets, unpublish, delete and restore, the Query API's listings, resolve, tree, breadcrumbs,
references and routes, and event handlers with the jobs they queue.

Not written, and failing when used: search, GraphQL beyond what the listings give (untested), preview stacks, identity
(users, sign-in, connections), assets and uploads, runs and chunked plans, webhooks' deliveries, jobs' pages, sync, where-used
pages and history's pruning. Much of the admin therefore doesn't work on it.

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
join a transaction that may already have ended; a search of the core found none, and phase 1 should add a guard.

Event consumers are claimed in the process and hold no transaction, and a worker's polling looks before it takes the right
to write, so an idle worker doesn't hold up editors.

### Schema

`Schema.sql` was made from the Postgres schema: ids as lowercase text, times as UTC text of one width (so text order is
time order), JSON and arrays as JSON text, `STRICT` tables. Foreign keys are deferred to commit as in Postgres. SQLite
can't defer unique constraints, so triggers note the routes and placements written, and the session checks those rows
before it commits. Both mechanisms were
taken out once to see the tests notice: without the check two fail, and without joining sessions the handler tests hang.

### Queries

A field is `doc -> 'fields' ->> 'key'`, and the schema plan indexes the same expression. A statement costs microseconds in
the process, so what Postgres does in one large statement to save round trips (the tree walk, breadcrumbs, references) is
a C# loop here: the 280-line tree statement became a 130-line class (published trees only so far).

## Plan

Each phase ends with its part of the existing suites green on SQLite. Sizes are in storage methods still to write.

1. **Both storages under one test suite.** `AroniaTestHost` takes a storage, chosen with an environment variable; helpers
   that run Postgres SQL get a counterpart or mark their test Postgres only. Run the integration and property suites on
   SQLite and record what fails. *Go on only if most tests need no change of their own.* The property suite is the
   important one: it checks invariants after random programs, in order and concurrently.
2. **Content, complete** (78 content, 9 schema, 6 event and 11 operation methods, 9 query methods): preview stacks and their overlay, history,
   where-used, runs, chunked plans, schema plans with expand and contract, all of `entries.find`.
3. **Platform** (58): webhooks, jobs, uploads and assets, retention, rate and throttle counters, sync, and search on FTS5
   for published and draft documents.
4. **Identity** (83): users, passkeys, the OAuth server, connections, approvals. Mostly plain statements; those in the spike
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
