# SQLite as a second storage provider, for sites in one process

Aronia kept its content in Postgres and nowhere else. A small site then runs a database server for a few hundred pages, on a
machine where that server takes as much memory as it has to spare. The storage contract (`IStorage`) can be kept by a SQLite file
inside the host's process, so there are now two providers:

- **`Aronia.Postgres` is the reference.** Every feature works on it, and it is the default in the template and the sample.
- **`Aronia.Sqlite`** (`UseSqlite(path)`) is for a site that one host process serves. It keeps the same contract, checked by the
  same test suites, and gives up what needs a second process or a Postgres extension ([02](../spec/02-architecture.md#sqlite-storage)).

This amends principle 10 ([01](../spec/01-vision-scope.md)), "Postgres is the platform", and [ADR 0009](0009-explicit-sql-no-orm.md): explicit
SQL stays, but it is no longer all Postgres's.

## What it costs

**Every storage change is written twice and tested twice.** That is the price, and it doesn't go away. It is worth paying only
while nobody can forget it, so the suites (integration, properties, Razor, CLI) run on either storage, and a change isn't done until they pass on
both. A test for one storage alone says why, and where the other one's is.

## Considered options

- **Postgres only, with settings for a small machine.** A Postgres cut down to 16 MB of shared buffers adds about 130 MB to the host, and gives
  every feature. It is still right for many sites, and wrong for those who want no second service to run, back up and
  upgrade.
- **EF Core with two providers.** The core's storage isn't built on an ORM (ADR 0009), and the queries that matter are those an ORM
  hides. What differs between the two is how they lock, what they index and where a loop is cheaper than a statement.
- **One SQL dialect both understand.** It would give up JSONB, `ltree`, row locks and full-text search on Postgres, for the benefit of the smaller
  sites.
- **An embedded Postgres** that the host starts itself: the memory stays, and so do major upgrades.
- **Two providers behind the contract** (chosen).

## Consequences

- **One process.** The host refuses to start beside another on the same file. So there are no replicas, no separate worker and no
  site-only host, and a deploy stops the old host before the new one starts: a pause of some seconds each time.
- **One writer at a time.** Writers queue in the process; readers never wait. An operation run inside another's transaction joins it, where on
  Postgres it commits on its own. Code must not rely on either.
- **The core's locks become one.** Every advisory lock is the process's one right to write. What is held while something slow happens (a sync pull's
  source, an event consumer) is a claim in the process instead, so editors can go on.
- **Search ranks as Postgres does**, by its `ts_rank_cd` written again in C#, and not by FTS5's `bm25`: that counts every document, so a rank, and a
  cursor made from it, would tell of documents the reader may not see.
- **The planner's statistics are written by the provider, not measured** (`ANALYZE`), so every database gets the same plans.
- **Backups use `VACUUM INTO`**, not the online backup, which starts over at each write by another connection.
- The host does what a database administrator does elsewhere: it makes its own nightly backups, copies the file before an
  upgrade, and checks at startup that the file is whole and its own.
- Vector search, the EF Core bridge and a database user that may only read stay Postgres's.
- Changing storage later is an [environment sync](../spec/11-dx-testing.md#environment-sync), not a copy of the database: published content comes over,
  history and users don't.
- `Aronia.Testing` depends on both providers, so a site's tests can run on the storage the site uses.
- The provider is new. Its suites, stress and crash harnesses pass, and no production site has run on it.

## Since 2026-12-25

The EF Core bridge is no longer Postgres's alone (issue 685). On SQLite an app keeps its tables in a file of its own and
the bridge attaches Aronia's to the app's connections, read-only, so that the app's write transactions don't take Aronia's
write lock ([10](../spec/10-platform.md#on-sqlite-storage)). Vector search and a database user that may only read stay
Postgres's. The bridge is one more thing that is written twice.
