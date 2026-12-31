# Storage: both providers

These notes cover `Aronia.Postgres` and `Aronia.Sqlite`.

- **There are two storage providers** behind `IStorage` ([ADR 0036](../../docs/adr/0036-sqlite-as-a-second-storage-provider.md)): `Aronia.Postgres`, the
  reference, and `Aronia.Sqlite`, for small sites in one process (how to run one: [02](../../docs/spec/02-architecture.md#sqlite-storage); what differs in
  its code: [Aronia.Sqlite](../Aronia.Sqlite/AGENTS.md)). **A storage change isn't done until both have it and the suites pass on both** (on Postgres and SQLite, in the batch's full gate; a branch runs its own tests on both).
  - `ARONIA_TEST_STORAGE=sqlite dotnet test tests/Aronia.IntegrationTests` (and `PropertyTests`, `Razor.Tests`, `Cli.IntegrationTests`) runs a suite on
    SQLite, with no container. `tests/Aronia.Sqlite.Tests` always does; it has its own entry point (`Program.cs`), since some tests start
    the test program as a second process.
  - A test about Postgres itself (its plans, locks, migrations, a second process) starts with
    `Assert.SkipWhen(SqliteTestStorage.Selected, "why, and where its counterpart is")`. If its rule holds on SQLite too, write the counterpart in `Aronia.Sqlite.Tests`.
    Prefer asserting through operations or the storage contract, which needs neither. A test's own SQL goes through `Database.*` or `TestDb`
    (`tests/Aronia.TestStorage`), which respell Postgres SQL; give both spellings with `TestDb.Of` where that isn't enough.
  - A change to the system schema is a new file in both `Migrations` folders (in one, when the other has nothing like it: a setting of a Postgres function, say), numbered on from the baselines (Postgres' 0021, SQLite's 0009; a number another branch took is skipped, never reused), after which older versions refuse to start on the database
    (`NewerDatabase` in the core, asked by both providers' migrators; `Aronia:Storage:AllowNewerDatabase`, [02](../../docs/spec/02-architecture.md#rolling-back-aronia)). A new or changed index on SQLite is also a row in `Statistics.cs`. SQLite plans by those numbers alone: a table without any
    is read by whichever index comes first. `ManyPagesTests` counts each statement's steps when a page or mount with many pages below it moves, with changesets approved, and when many pages of one parent are published; give a new way to move pages a line there. A change to an invariant
    in `Invariants.cs` is a change to `SqliteChecks.cs`, and an answer both storages must give alike can be a fixture
    (`tests/fixtures/entries-find`, written on Postgres with `ARONIA_UPDATE_SNAPSHOTS=1`).
  - What is written once per provider, and changes in both: what a content store makes at commit (`refresh_entry_find_keys`; `SqliteContentStore`'s
    `FindKeyEntries` and `InsertFindKeys`), who a visibility admits (`visibility_admits`; `SqliteDb.Admits`), a document's head
    (`document_head`; `DocumentHead.Sql`: read `sys` and an asset's `blob`, `alt` and `decorative` from `head`, never from `doc`, [05](../../docs/spec/05-storage.md#document-heads)), a field's value and comparisons in SQL
    (`DocumentSql` and `QuerySql`), published and preview relations and routes (`QuerySql`, `RouteSql`), counts by a field's values (`QuerySql.CompileCounts`), the tree's walk (`TreeSql`; `TreeWalk`),
    which approved changesets a change can stale (`GetApprovedChangesetIdsAffectedByEntriesAsync`; a new kind of edge goes in both and in `AffectedChangesetTests`), and full-text search: Postgres' own
    functions against `SearchText`, `SearchTerms` and `WordForms`, and the EF Core bridge's SQL (`PostgresBridge` and `SqliteBridge`'s
    `Published`, the field translators, decimal guard and type mappings). A change to what `SearchText` makes of a text raises `SearchText.Version`.
  - On SQLite a session inside another joins its transaction, and whoever writes is the only writer: do slow work (HTTP, files, email) before the first write or
    after the commit.
  - A site's tests use `AroniaSqlite.UseInTests()` (`Aronia.Testing`); `dev.storage` in `aronia.json` tells `aronia dev` and the AppHost to start no
    container; the template's `--storage sqlite` sets all three.
  - `scripts/e2e-sqlite.sh` is its end-to-end proof: the published sample host in Production on a file, seeded by the CLI, the built front end on it,
    a second process refused, publish, preview, search, upload, webhook, `storage.backup`, SIGKILL, restore, and the site moved to Postgres and back by
    environment sync, every page compared (that part needs podman; `ARONIA_E2E_SQLITE_MOVE=0` skips it). Ports 5206, 5207, 3206, 3207 and
    55452 (`ARONIA_E2E_SQLITE_{CMS,OTHER,WEB,HOOK,PG}_PORT`). `ARONIA_E2E_STORAGE=sqlite` runs `e2e-template.sh`, `e2e-admin.sh`, `e2e-razor.sh` and `e2e-aot.sh` on SQLite.
  - `scripts/stress/sqlite.sh [load|small|kill|copy|power]` is its stress harness: a load with editors and publishes, the same in a container of 256 MB,
    SIGKILL during publishes, uploads and backups, copies taken under SIGSTOP, and power cuts rebuilt from a recording of the host's writes and syncs (strace). Port 5216
    (`SQLITE_PORT`), results in `artifacts/stress/sqlite/<time>/` and [docs/perf/sqlite.md](../../docs/perf/sqlite.md).
- A text an index holds needs a bound, which Postgres' btree indexes have (2 704 bytes an entry) and SQLite's don't (#582): a field's is `FieldValues.MaxIndexedBytes`
  (`FieldSchema.IndexesText`; `FieldValues.Check`, and `SchemaAnalysis` for a step that makes an index), a path's `RoutePaths.MaxBytes`. A new index over text someone
  writes, a second one on the same field included, goes by one of them or cuts it, and joins `IndexedTextTests`, whose texts are random: what compresses fits by luck.
- Kept plans on Postgres ([02](../../docs/spec/02-architecture.md#kept-plans)): a published read that finds rows by key goes through `LookupAsync` or
  `KeptPlans.ReadAsync` (`PostgresQueryStore`), prepared with one plan for all values, if its text is always the same (a prepared statement stays on its connection). Anything with the reader's filter, sort, search or limit, and every
  preview stack, stays on `ListAsync`: a plan made without the values reads up to 1 500 times as much. In a batch (`ReadsTogether`) the
  lookups go last and are prepared alone. `KeptPlansTests` counts the statements and their scans; a new lookup joins it.
