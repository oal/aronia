# SQLite storage

Read [the storage notes](../Aronia.Postgres/AGENTS.md): they cover both providers. Why there are two is in [ADR 0036](../../docs/adr/0036-sqlite-as-a-second-storage-provider.md), how a
site runs on this one in [02](../../docs/spec/02-architecture.md#sqlite-storage). The comments on `SqliteSession`, `SqliteConnections`, `ProcessLock` and `DatabaseCopy` say how each works.

- **One writer.** A session reads without a transaction until its first lock or write, then waits for the right to write. An operation that does slow work after
  that holds up every other writer.
- **A session inside another joins it** (an `AsyncLocal`), and is committed or undone with it, unlike on Postgres: code must not rely on either. Sessions begun one after the other
  in the same flow count as nested, so a test of two workers gives each a flow of its own. A storage decorator must not make `BeginAsync` an `async` method: the session
  would be lost to those inside it.
- **Whatever touches a connection holds its session's gate** and looks whether the session is still alive. Take gates from the inner session outwards, and never wait
  for the right to write while holding one.
- **The writer never waits for a connection**, since those who have one may wait for the writer.
- **Never hold the right to write while something slow happens**: claim a name in the process. A session inside one that has the right can't wait for a claim, and fails as after a deadlock.
- **A row lock is the right to write, taken before the row is read**, so a code, link or refresh token is taken by one of many. A worker looks before it takes the right.
- **Leases** are counted from when the right to write is had, but what is due is decided as of when it was asked for. A job writes its outcome before its waiting heartbeat is cancelled.
- **The file.** Ids are lowercase text, times UTC text of one width, JSON has its keys in `jsonb`'s order, so ETags are Postgres's. SQLite can't defer unique
  constraints: triggers note the routes and placements written, and the session checks them before it commits (`deferred_checks`).
- **Stopping a read** goes through the session's progress handler, never `sqlite3_interrupt`, which could reach the connection's next read. A session that writes is never stopped.
  A full disk undoes the transaction by itself, so a session checks that it is still there before it writes on.
- **Loops are cheap, statements are not saved.** What Postgres does in one large statement to save round trips is a loop in C# here, with a fixed number of statements.
- **A parameter compared with a column that partial indexes name is written `+$4`** (`kind`, `state`). Bare, SQLite plans by its value and compiles the statement again each time
  it is bound, which cost more than finding a route.
- **Search.** Everything that reads text is C# (`SearchText`, `SearchTerms`), and a query never reaches FTS5 as its own syntax. Triggers on the search documents are the index's only writers.
  A stemmer isn't safe to share between threads.
- A run that dies at its start with "Internal CLR error (0x80131506)" on a Linux distribution's build of .NET is the runtime's: run it on Microsoft's build before looking here.
