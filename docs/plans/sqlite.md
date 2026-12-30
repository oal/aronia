# SQLite storage: design notes

For those who maintain `src/Aronia.Sqlite`. Why it exists is in [ADR 0036](../adr/0036-sqlite-as-a-second-storage-provider.md), how a site runs on it in
[02](../spec/02-architecture.md#sqlite-storage), numbers in [docs/perf/sqlite.md](../perf/sqlite.md). Its answers are Postgres's, checked by
the same suites (`ARONIA_TEST_STORAGE=sqlite`); this page is about what it does differently to give them.

## Sessions and the one writer

SQLite has one writer at a time for the whole file. A session therefore reads without a transaction until its first lock or write, then waits for the
process's one right to write and begins. Every advisory lock the core takes is that right, so ADR 0022's lock order has nothing left to protect. Read sessions
and Query API reads hold a snapshot (WAL) and never wait.

- **A session inside another joins it.** An event handler that has queued a job and then runs an operation would wait for itself. The inner session finds
  the outer one (an `AsyncLocal`) and joins its transaction as a savepoint. This differs from Postgres: the operation is committed with the handler, not before it, and
  undone with it if the handler fails. Code must not rely on either. Joined sessions end innermost first; a session that commits while one inside it is open, or goes on
  after the outer one ended, throws. Sessions begun one after the other in the same flow count as nested, so a test of two workers gives each a flow
  of its own. A storage decorator must not make `BeginAsync` an `async` method: the session it begins would be lost to those inside it.
- **Whoever ends a session may not be who uses it.** A worker gives up on an event handler past its timeout, and the handler's thread goes on. Every statement, and every end of a
  session, therefore holds the gate of the session whose connection it is, and looks there whether the session is still alive. Gates are taken from the inner session to the
  outer ones, and nobody waits for the right to write while holding one. A statement under way is asked to stop by a flag of the session's, which its progress handler reads, and its connection is
  closed instead of pooled. An operation that the handler begins after that is on its own, as on Postgres.
- **A handler and a job run on a thread of their own**, since calls here come back only when they are done: otherwise the worker couldn't watch the handler's deadline (`IStorage.KeepsCallersThread`).
- **A joined session's claims go to the outer one**, like its signals: what they guard can't be seen until that one commits. Sessions inside the same one may still take them.
- **The writer never waits for a connection**, because those who have one may wait for the writer. Sessions have a limit of their own, a nested
  session doesn't count, and reads outside a session have another limit.
- **What is held while something slow happens is never the right to write.** A sync pull holds its source's lock while it reads over HTTP: here that is a
  claim in the process, so another pull of that source waits and every editor goes on. Waiting for a claim gives up the right to write; a session inside one that
  has it can't, so it fails at once, as after a deadlock, where Postgres waits.
- **A person's access lock waits for nobody.** The session notes which change of that access it counts on. If it has changed when the session comes to
  write, the session fails as after a deadlock and the executor runs the operation again. A scheduled publish is rolled back whole and stays due, without counting as an
  attempt. The OAuth server and the sign-in rules lock rows instead, and a row lock is the right to write, taken **before** the row is read: a code, link or
  refresh token is taken by exactly one of many.
- Event consumers are claimed in the process and hold no transaction, and a worker looks before it takes the right to write, so an idle one doesn't hold up editors. What
  Postgres claims with `FOR UPDATE SKIP LOCKED` is claimed by an update that commits at once; the lease in the row survives a killed process on both. A claim or heartbeat of
  a run or a job reads the clock for its lease once it has the right to write; what is due is decided as of when it asked, since a heartbeat may wait behind it.
  A job that ends writes its outcome before its waiting heartbeat is cancelled, so that a claim behind the heartbeat finds the run leased or ended.

An operation that does slow work after its first write holds up every other writer meanwhile, where on Postgres it holds its own rows. Known one: a password is hashed after
its attempt is counted. Uploads put their file before the transaction and account emails go out from the worker's job after commit (#115).

## One process

The lock is a write transaction held open on a small SQLite database, `aronia.db-lock`: the kind of lock the database itself relies on, so it works where SQLite works (on Windows,
and between containers that share a volume on one machine), and the system drops it however the process ends. The file stays and means nothing by itself. It isn't on
the database, so that `sqlite3` and backup tools can go on reading. Hosts in one process share it (tests with two hosts). Detecting a network file system goes by what the
system calls it, so a drive that hides it isn't noticed.

`site` is always refused as a role. Others than `web,worker` are refused in staging and production, and allowed in development and test, where tests call the
worker's loops themselves.

## The file

- **Schema.** Ids are lowercase text, times UTC text of one width (text order is time order), JSON and arrays are text with the keys in `jsonb`'s order, so reads and ETags are
  Postgres's; tables are `STRICT`. Foreign keys are deferred to commit. SQLite can't defer unique constraints, so triggers note the routes and placements written, and
  the session checks those rows (`deferred_checks`) before it commits.
- **Migrations** are `Migrations/NNNN_name.sql`, `system_migrations` lists those applied and `user_version` is the highest. Each runs in a transaction with its number, foreign keys off as SQLite's way
  of remaking a table needs, then checked. A released script never changes. A file from a newer version, or that isn't Aronia's (`application_id`), is refused. Without room
  for the copy before an upgrade, the upgrade goes on with a warning: a full disk undoes a script too. A copy's name has the version it holds and the one the upgrade goes to: with the
  database between the two, the upgrade was cut off and its copy is kept. The file is switched to a write-ahead log before the scripts run, so that an upgrade cut off leaves
  no rollback journal: SQLite would play that back into a backup put in the file's place.
- **What depends on the code and not on a script** is checked at every start: the planner's statistics (`Statistics.cs`) and the search documents (`SearchText.Version`).
- **The log** is moved into the file every 1 000 pages, but begins again only when nobody reads from it, which under constant reads is never. Past 16 MB it is cut back: the writers' turn
  is held for up to 250 ms while readers leave; past 64 MB new reads wait too. It is tried again after 16 MB more, or 5 s.
- **Backups** use `VACUUM INTO`, not the online backup: it can be stopped, reads every row, and gives a compact file without a log. The online backup starts over at each write
  by another connection, unless it is made in one step. A copy is marked as having no log, so a host that finds one beside it moves it aside.
- **Guards:** `cell_size_check` on, `trusted_schema` off, files 0600 and folders 0700, nothing below the web root. The file isn't mapped into memory: a failing disk would
  end the process. A full disk undoes the whole transaction by itself, so a session checks that its transaction is still there before it writes on.
- **Slow reads** are stopped by a progress handler on their own connection. `sqlite3_interrupt` from a timer could reach the connection's next read. A session that writes
  is never stopped.
- The native library's allocation statistics are turned off (`SQLITE_CONFIG_MEMSTATUS`): they take a lock for the whole process and kept 16 readers at the speed of two. That has to happen
  before the library's first use, so a host that already uses SQLite for its own data may keep the old speed. The project names `SQLitePCLRaw.bundle_e_sqlite3` 3.x itself, since
  the version Microsoft.Data.Sqlite brings has a published advisory.

## Queries

A field is `doc -> 'fields' ->> 'key'`, and the schema plan indexes the same expression. A statement costs microseconds in the process, so what Postgres does in one large statement to save round
trips (the tree walk, breadcrumbs) is a loop in C# here; a level's references are read in a fixed number of statements, however many entries they name.

**Nothing runs `ANALYZE`.** Without statistics SQLite takes a site or a locale for something few rows share, so the provider writes what to expect of each index itself
(`Statistics.cs`), also of a field's index when it is made. Every database gets the same plans. One index more than on Postgres lists the versions that name a file, for the blob collector.

A listing's page comes from an index in order: the site's documents and the shared ones, and those with and without a value of the field sorted by, are each read and limited on their
own. Below an ancestor with over 1 000 pages the listing is read in its order and each page asked whether it is below; with fewer, the pages are listed. What still grows with the site:
sorting by title, `createdAt` or `updatedAt` (no index, nor on Postgres), a fallback chain of locales, filters on list fields, an exact count, and a large subtree whose
pages all come late in the order.

## Search

FTS5 keeps only which search document has which words. Everything that reads text is C#: `SearchText` takes a text apart and stems it, `SearchTerms` reads a query as `websearch_to_tsquery`
does, ranks and excerpts. A query never reaches FTS5 as its own syntax.

- **The index can't drift unseen.** It is an external-content table, and triggers on the search documents are its only writers. FTS5's integrity check compares the two after every
  step of the property programs and after every kill in the stress harness.
- **Rank** is Postgres's `ts_rank_cd` written again: over 120 000 random searches with phrases and excluded words the same match and the same rank as Postgres 18 gives, stop words
  in phrases apart (below). FTS5's `bm25` counts every document, so a rank, and the cursor made from it, would say something of documents the
  reader may not see.
- **Stems** come from Snowball's own C# (`libstemmer.net`, MIT) for 28 languages. Compared with Postgres 18 word by word: Norwegian the same for all 401 588 words, English for
  all but 13 of 125 315, 20 other languages without a difference, German (1.0 %) and Romanian (1.6 %) a little different, Estonian without a stemmer. A stemmer isn't safe to
  share between threads. Changing it needs the index built again, which `SearchText.Version` does at startup.
- **Stop words** are English's only. Letters with diacritics are letters of their own, as on Postgres.
- **Other differences:** an address, a file name or a hyphenated word is its separate words (Postgres also has it whole, which also moves the words after it and so their rank); a
  number is one word with its points (`3.14`, `1.2.3`), but without a sign in front of it, which Postgres keeps; text that looks like a tag (`<App>`) can be found; a phrase
  matches its stop words too, where Postgres takes any word in their place; text split by formatting inside a word is one word.

## Other differences from Postgres

- Writes aren't held back (`DeferWrites`), so a broken unique rule shows at the write and not at the flush. A broken foreign key is refused at commit.
- Titles and `[Sortable]` text fields sort by the language's alphabet through stored keys ([sorting.md](sorting.md)).
- `AddVectorSearch` refuses SQLite. `Aronia.Assistant` keeps its two tables behind `IAssistantUsageStore`, which the storage provider may register; it isn't
  part of `IStorage` because a provider then couldn't do without it.
- EF Core can't provide this storage. The [bridge](../spec/10-platform.md#on-sqlite-storage) for a site's own `DbContext` reads a SQLite site's documents (`Aronia.EntityFrameworkCore.Sqlite`):
  the app's tables are in another file, Aronia's is attached to the app's connections read-only, and the field expressions are `DocumentSql`'s, written by a SQL generator of the bridge's
  (EF Core's own JSON operators wouldn't use the fields' indexes). The app's ids, times and decimals are other text than content's, so queries that would compare them are refused when they compile.

## A crash that belongs to a runtime build

A suite on SQLite sometimes died at its start with "Internal CLR error (0x80131506)" on a Linux distribution's own build of .NET 10.0.16: 24 of 1 020 runs of the Razor suite, against none of 500 on
Microsoft's build of the same version, and none of 200 on Postgres, whose container hides a quick start. Eight dumps had no thread in SQLite or this provider. If a run dies this way, run
it on Microsoft's build before looking here.
