using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Media.NetVips;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Plans;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.PropertyTests;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// A Postgres server whose lock table is as small as Postgres allows, started for the first test that needs it: 40 connections of
/// 10 locks, so a transaction takes the covering lock from 101 entries on, and the server runs out somewhere between 1,000 and 1,400.
/// </summary>
public sealed class SmallLockTable : IAsyncDisposable
{
    /// <summary>The most entries a transaction locks one by one here (<see cref="PostgresContentStore.EntriesOneByOne"/>).</summary>
    public const int OneByOne = 40 * 10 / 4;

    private readonly Lazy<Task<AroniaPostgres>> _server = new(() => AroniaPostgres.StartAsync(new Dictionary<string, string>
    {
        ["max_connections"] = "40",
        ["max_locks_per_transaction"] = "10",
        ["autovacuum_worker_slots"] = "3",
        ["max_worker_processes"] = "2",
        ["max_wal_senders"] = "0",
        ["wal_level"] = "minimal",
    }));

    private readonly string _blobs = Path.Combine(Path.GetTempPath(), "aronia-locks-" + Guid.NewGuid().ToString("N"));

    internal async Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips(),
            configuration: configuration, server: await _server.Value);

    public async ValueTask DisposeAsync()
    {
        if (_server.IsValueCreated)
        {
            await (await _server.Value).DisposeAsync();
        }
        if (Directory.Exists(_blobs))
        {
            Directory.Delete(_blobs, recursive: true);
        }
    }
}

/// <summary>
/// An operation over very many entries takes one lock that covers them all, where a lock each would fill Postgres' lock table (ADR
/// 0022's <i>Many entries</i>). Nothing it and the writers of single entries do is lost, in either order, and neither deadlocks.
/// </summary>
public sealed class ManyEntryLocksTests(SmallLockTable server, ITestOutputHelper output) : IClassFixture<SmallLockTable>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void SkipOnSqlite() =>
        Assert.SkipWhen(SqliteTestStorage.Selected, "About Postgres' lock table. SQLite has one writer at a time, and no locks to run out of.");

    // What the store takes

    private static ValueTask<IStorageSession> BeginAsync(AroniaTestHost host) => host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);

    private static List<Guid> Ids(int count) => [.. Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).Order()];

    /// <summary>The advisory locks held in the host's database: how many, and whether an exclusive covering lock is among them.</summary>
    private static async Task<(long Held, bool Covering)> HeldAsync(AroniaTestHost host)
    {
        const string Here = "FROM pg_locks WHERE locktype = 'advisory' AND granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
        var key = PostgresContentStore.EntriesLockKey("aronia:aronia:").ToString(CultureInfo.InvariantCulture);
        return (await Database.ScalarAsync(host, "SELECT count(*) " + Here),
            await Database.ScalarAsync(host, $"SELECT count(*) {Here} AND mode = 'ExclusiveLock' AND ((classid::bigint << 32) | objid::bigint) = {key}") > 0);
    }

    private static async Task WaitingAsync(AroniaTestHost host, Task operation, int waiters = 1)
    {
        var started = Stopwatch.GetTimestamp();
        while (await Database.ScalarAsync(host,
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") < waiters)
        {
            if (operation.IsCompleted)
            {
                Assert.Fail("The operation ended before anyone was seen waiting for a lock.");
            }
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20), "Nobody waits for a lock.");
            await Task.Delay(10, Ct);
        }
    }

    [Theory]
    [InlineData(SmallLockTable.OneByOne, false)]
    [InlineData(SmallLockTable.OneByOne + 1, true)]
    [InlineData(5000, true)]
    public async Task One_lock_covers_the_entries_from_the_number_the_server_has_room_for(int count, bool covering)
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        await using var session = await BeginAsync(host);
        var ids = Ids(count);

        await session.Content.LockEntriesAsync(ids, Ct);

        // One by one, each has its lock, beside this transaction's share of the covering one.
        Assert.Equal((covering ? 1 : count + 1, covering), await HeldAsync(host));
        // Another writer, of none of them, is kept out only by the covering lock: it gives up at once rather than wait on its
        // connection (the executor runs its operation again).
        await using (var other = await BeginAsync(host))
        {
            if (covering)
            {
                await Assert.ThrowsAsync<EntriesBusyException>(async () => await other.Content.LockEntryAsync(Guid.CreateVersion7(), Ct));
                await session.RollbackAsync(Ct);
            }
        }
        await using var after = await BeginAsync(host);
        await after.Content.LockEntryAsync(Guid.CreateVersion7(), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    [Fact]
    public async Task Locks_taken_a_few_at_a_time_count_together()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        await using var session = await BeginAsync(host);
        var ids = Ids(SmallLockTable.OneByOne + 1);
        await session.Content.LockEntriesAsync(ids[..50], Ct);
        await session.Content.LockEntriesAsync(ids[..^1], Ct); // the first 50 again, which count once
        Assert.Equal((SmallLockTable.OneByOne + 1, false), await HeldAsync(host));

        await session.Content.LockEntryAsync(ids[^1], Ct);

        Assert.True((await HeldAsync(host)).Covering);
        // Every entry is this transaction's now: another one is no lock to take, so it may come after a write.
        await WriteAsync(session);
        await session.Content.LockEntriesAsync(Ids(3), Ct);
        await session.Content.LockEntryAsync(Guid.CreateVersion7(), Ct);
    }

    [Fact]
    public async Task Locks_that_cover_every_entry_come_before_the_first_write_too()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        await using var session = await BeginAsync(host);
        await WriteAsync(session);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.Content.LockEntriesAsync(Ids(SmallLockTable.OneByOne + 1), Ct));
    }

    [Fact]
    public async Task Draft_route_locks_over_very_many_layers_take_the_global_lock_instead()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        await using var session = await BeginAsync(host);

        await session.Content.LockDraftRoutesLayersAsync([], Ids(SmallLockTable.OneByOne + 50), Ct);

        // One exclusive global lock, no layer lock per layer.
        const string Here = "FROM pg_locks WHERE locktype = 'advisory' AND granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
        var key = Migrator.LockKey("aronia:aronia:draftRoutes");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) " + Here));
        Assert.Equal(1, await Database.ScalarAsync(host, $"SELECT count(*) {Here} AND mode = 'ExclusiveLock' AND ((classid::bigint << 32) | objid::bigint) = {key}"));
        await using var other = await BeginAsync(host);
        var waiting = other.Content.LockDraftRoutesLayersAsync([], [Guid.CreateVersion7()], Ct).AsTask();
        await WaitingAsync(host, waiting);
        await session.RollbackAsync(Ct);
        await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    [Fact]
    public async Task Publishing_a_page_drafted_in_very_many_changesets_takes_the_global_lock()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "p", root);
        var other = await Routes.PageAsync(host, "q", root);
        await DraftedInAsync(host, page, 1500);
        var publish = await Cs.CreateAsync(host, "Publish");
        (await Cs.PatchAsync(host, page, publish, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, other, publish, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{publish}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    /// <summary>A table's <c>INSERT</c> columns and the same from a row <c>r</c>: every column but the generated ones, which can't be written.</summary>
    private static async Task<Dictionary<string, string>> ColumnsAsync(NpgsqlConnection connection)
    {
        var columns = new Dictionary<string, string>();
        await using var command = new NpgsqlCommand("SELECT attrelid::regclass::text, string_agg(quote_ident(attname), ', ' ORDER BY attnum), string_agg('r.' || quote_ident(attname), ', ' ORDER BY attnum) FROM pg_attribute "
            + "WHERE attnum > 0 AND NOT attisdropped AND attgenerated = '' AND attrelid IN (SELECT oid FROM pg_class WHERE relkind = 'r' AND relnamespace = 'aronia'::regnamespace) GROUP BY attrelid", connection);
        await using var tables = await command.ExecuteReaderAsync(Ct);
        while (await tables.ReadAsync(Ct))
        {
            columns.Add(tables.GetString(0).Replace("aronia.", "", StringComparison.Ordinal), $"({tables.GetString(1)}) SELECT {tables.GetString(2)}");
        }
        return columns;
    }

    /// <summary>
    /// <paramref name="page"/> drafted in <paramref name="count"/> open changesets: one the product makes, and copies of its rows
    /// (the changeset, its author, its draft, draft document and draft route) under an id and a revision each, so that thousands don't
    /// take an operation each. The copies have no events: nothing here reads the log, and locks don't depend on it.
    /// </summary>
    private static async Task DraftedInAsync(AroniaTestHost host, string page, int count)
    {
        var made = await Cs.CreateAsync(host, "C0");
        (await Cs.PatchAsync(host, page, made, new JsonObject { ["summary"] = "S" })).Expect(HttpStatusCode.OK);
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        var columns = await ColumnsAsync(connection);
        string Copy(string table, string changesetColumn) => $$"""
            INSERT INTO {{table}} {{columns[table]}} FROM {{table}} x CROSS JOIN layers c
                CROSS JOIN LATERAL jsonb_populate_record(NULL::{{table}}, replace(to_jsonb(x)::text, '{{made}}', c.id::text)::jsonb) r
                WHERE x.{{changesetColumn}} = '{{made}}';
            """;
        await using (var command = new NpgsqlCommand($"""
            SET search_path = aronia;
            CREATE TEMP TABLE layers AS SELECT uuidv7() AS id FROM generate_series(2, {count});
            BEGIN;
            {Copy("changesets", "id")}
            {Copy("changeset_authors", "changeset_id")}
            {Copy("drafts", "changeset_id")}
            {Copy("draft_documents", "layer_id")}
            {Copy("draft_routes", "layer_id")}
            UPDATE drafts d SET revision = e.revision + l.n,
                    field_revisions = (SELECT jsonb_object_agg(f.key, CASE WHEN f.value = to_jsonb(d.revision) THEN to_jsonb(e.revision + l.n) ELSE f.value END)
                        FROM jsonb_each(d.field_revisions) f)
                FROM (SELECT id, row_number() OVER (ORDER BY id) AS n FROM layers) l, entries e
                WHERE d.changeset_id = l.id AND e.id = d.entry_id;
            UPDATE entries SET revision = revision + {count - 1} WHERE id = '{page}';
            COMMIT;
            """, connection) { CommandTimeout = 120 })
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        foreach (var (table, column) in new[] { ("drafts", "changeset_id"), ("draft_documents", "layer_id"), ("draft_routes", "layer_id") })
        {
            Assert.Equal(count, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE entry_id = $1::uuid AND {column} IN (SELECT id FROM aronia.changesets)", page));
        }
        Assert.Equal(count, await Database.ScalarAsync(host, "SELECT count(DISTINCT revision) FROM aronia.drafts WHERE to_jsonb(revision) IN (SELECT value FROM jsonb_each(field_revisions)) AND entry_id = $1::uuid AND changeset_id IN (SELECT id FROM aronia.changesets)", page));
        // The rows are what drafting writes: the property suite's storage invariants hold for the page.
        await new Invariants(host.ConnectionString, [Guid.Parse(page)]).CheckAsync();
    }

    /// <summary>A move changes an unpublished page's path in every changeset that drafts it: many of them become one global lock.</summary>
    [Fact]
    public async Task Moving_an_unpublished_page_drafted_in_very_many_changesets_takes_the_global_lock()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("p", "Heading p", site: "main", parent: root));
        await DraftedInAsync(host, page, 1500);
        (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = guides })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    /// <summary>
    /// A page's move locks the page, then its subtree. A writer who waits for the page meanwhile doesn't hold a share of the
    /// covering lock, or the two would wait for each other.
    /// </summary>
    [Fact]
    public async Task A_writer_waiting_for_an_entry_doesnt_keep_its_holder_from_the_covering_lock()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        await using var many = await BeginAsync(host);
        await using var one = await BeginAsync(host);
        var page = Guid.CreateVersion7();
        await many.Content.LockEntryAsync(page, Ct);
        var waiting = one.Content.LockEntryAsync(page, Ct).AsTask();
        await WaitingAsync(host, waiting);

        await many.Content.LockEntriesAsync(Ids(SmallLockTable.OneByOne), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.False(waiting.IsCompleted);
        await many.RollbackAsync(Ct);
        try
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        }
        catch (EntriesBusyException ex)
        {
            // Postgres releases a transaction's locks some at a time, so the writer can have the page a moment before the covering
            // lock is free, and then finds no share. It runs again in its turn, as the executor has it do, and gets both.
            Assert.True(ex.Queue);
            await one.RollbackAsync(Ct);
            await using var again = await BeginInTurnAsync(host);
            await again.Content.LockEntryAsync(page, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
        }
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    /// <summary>
    /// Writers that hold their entries finish first, and take more of them while the covering lock is waited for. A new one
    /// gives up meanwhile, so the waiting transaction isn't kept waiting by writers that came after it.
    /// </summary>
    [Fact]
    public async Task A_transaction_over_many_entries_waits_for_the_writers_before_it()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        await using var many = await BeginAsync(host);
        await using var one = await BeginAsync(host);
        await one.Content.LockEntryAsync(Guid.CreateVersion7(), Ct);
        var waiting = many.Content.LockEntriesAsync(Ids(SmallLockTable.OneByOne + 1), Ct).AsTask();
        await WaitingAsync(host, waiting);

        await one.Content.LockEntriesAsync(Ids(50), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await using (var late = await BeginAsync(host))
        {
            await Assert.ThrowsAsync<EntriesBusyException>(async () => await late.Content.LockEntryAsync(Guid.CreateVersion7(), Ct));
        }

        Assert.False(waiting.IsCompleted);
        await one.RollbackAsync(Ct);
        await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    private static async Task<IStorageSession> BeginInTurnAsync(AroniaTestHost host)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        var turn = await storage.WaitForEntriesAsync(new EntriesBusyException(queue: true), TimeSpan.FromSeconds(20), Ct);
        Assert.NotNull(turn);
        return await storage.BeginAsync(turn, Ct);
    }

    /// <summary>
    /// An operation that found no share waits for one in its turn before it locks its entries, so writers of those entries don't
    /// wait behind it, and then waits for them for less than half of <c>deadlock_timeout</c>: waiting longer with a share could
    /// wait for a transaction that holds one and waits for the covering lock.
    /// </summary>
    [Fact]
    [Trait("Timing", "true")]
    public async Task A_writer_in_its_turn_waits_for_the_covering_lock_holding_no_entry()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var page = Guid.CreateVersion7();
        await using var bulk = await BeginAsync(host);
        await bulk.Content.LockEntriesAsync(Ids(SmallLockTable.OneByOne + 1), Ct);
        await using var turned = await BeginInTurnAsync(host);
        var waiting = turned.Content.LockEntryAsync(page, Ct).AsTask();
        await WaitingAsync(host, waiting);

        await using (var other = await BeginAsync(host))
        {
            // Takes the page's lock at once, finds no share, and gives up.
            var started = Stopwatch.GetTimestamp();
            await Assert.ThrowsAsync<EntriesBusyException>(async () => await other.Content.LockEntryAsync(page, Ct));
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));
        }
        await bulk.RollbackAsync(Ct);
        await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        // Another in its turn has its share at once, waits for the page half of deadlock_timeout (a second), and gives its turn up.
        await using var late = await BeginInTurnAsync(host);
        var asked = Stopwatch.GetTimestamp();
        var refused = await Assert.ThrowsAsync<EntriesBusyException>(async () => await late.Content.LockEntryAsync(page, Ct));
        Assert.InRange(Stopwatch.GetElapsedTime(asked), TimeSpan.FromMilliseconds(450), TimeSpan.FromSeconds(5));
        Assert.True(refused.Queue);
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    /// <summary>
    /// A writer in its turn waits for an entry with its share, while the entry's holder comes to ask for the covering lock
    /// exclusively: the writer stops waiting before that one looks for a deadlock, at the default <c>deadlock_timeout</c> and a
    /// low one, so the large operation goes on and nobody deadlocks. Its wait lasts at most half of <c>deadlock_timeout</c>, so
    /// a poll can miss it. The test measures that it lasted the whole lock timeout instead. Only the writer looks for a deadlock
    /// here, so one that waits too long still finds it, whenever the large operation began to wait.
    /// </summary>
    [Theory]
    [Trait("Timing", "true")]
    [InlineData("1s", 500)]
    [InlineData("200ms", 100)]
    public async Task A_writer_in_its_turn_stops_waiting_for_an_entry_before_a_deadlock(string deadlockTimeout, int lockTimeoutMilliseconds)
    {
        SkipOnSqlite();
        await using var first = await server.StartAsync();
        await Database.ExecuteAsync(first, $"DO $$ BEGIN EXECUTE format('ALTER DATABASE %I SET deadlock_timeout = %L', current_database(), '{deadlockTimeout}'); END $$");
        await using var host = await first.RestartAsync();
        var page = Guid.CreateVersion7();
        await using var bulk = await BeginAsync(host);
        await bulk.Content.LockEntryAsync(page, Ct);
        await using var turned = await BeginInTurnAsync(host);
        // With its share already held, the writer waits for the entry only, whichever of the two statements arrives first. A turn
        // takes the share in the statement that waits, so the large operation can't wait long before the writer does. Here it can,
        // and would find a deadlock while the writer's wait is still within its limit: it doesn't look for one.
        await ShareEntriesAsync(turned);
        await ExecuteAsync(bulk, "SET LOCAL deadlock_timeout = '20s'");
        var bulkIds = Ids(SmallLockTable.OneByOne + 1);
        var started = Stopwatch.GetTimestamp();
        var waiting = turned.Content.LockEntryAsync(page, Ct).AsTask();
        var bulkLock = Task.Run(() => bulk.Content.LockEntriesAsync(bulkIds, Ct).AsTask(), Ct);
        var refused = await Record.ExceptionAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        var elapsed = Stopwatch.GetElapsedTime(started);
        // As the executor does with a refused operation, so the large one goes on.
        await turned.RollbackAsync(Ct);
        await bulkLock.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var busy = Assert.IsType<EntriesBusyException>(refused);
        Assert.True(busy.Queue);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(lockTimeoutMilliseconds - 10),
            $"The writer stopped waiting after {elapsed.TotalMilliseconds:F0} ms, before the {lockTimeoutMilliseconds} ms lock timeout.");
        Assert.True((await HeldAsync(host)).Covering);
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    /// <summary>
    /// The queue's two seconds are for the covering lock only: a later lock in the same transaction waits as long as it takes, as
    /// the database has it (none, here).
    /// </summary>
    [Fact]
    public async Task A_writer_that_waited_in_its_turn_waits_for_later_locks_as_long_as_they_take()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var page = Guid.CreateVersion7();
        await using var holder = await BeginAsync(host);
        await holder.Content.LockEntryAsync(page, Ct);
        await using var turned = await BeginInTurnAsync(host);
        await turned.Content.LockEntryAsync(Guid.CreateVersion7(), Ct);

        var started = Stopwatch.GetTimestamp();
        var waiting = turned.Content.LockEntryAsync(page, Ct).AsTask();
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.False(waiting.IsCompleted);
        await holder.RollbackAsync(Ct);
        await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.True(Stopwatch.GetElapsedTime(started) > EntryQueue.Wait);
    }

    /// <summary>Takes a share of the covering lock in the session's transaction, as its statement in a turn does first.</summary>
    private static Task ShareEntriesAsync(IStorageSession session) =>
        ExecuteAsync(session, $"SELECT pg_advisory_xact_lock_shared({PostgresContentStore.EntriesLockKey("aronia:aronia:").ToString(CultureInfo.InvariantCulture)})");

    private static async Task ExecuteAsync(IStorageSession session, string sql)
    {
        await using var command = new NpgsqlCommand(sql, Assert.IsType<PostgresSession>(session).Connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Gives the transaction an id, as its first write does.</summary>
    private static ValueTask WriteAsync(IStorageSession session) =>
        session.Content.InsertEntryAsync(new EntryRow(Guid.CreateVersion7(), "author", null, "active", DateTimeOffset.UnixEpoch, Operations.Actor.System.ToRef(), 1), Ct);

    private static Task<long> DeadlocksAsync(AroniaTestHost host) =>
        Database.ScalarAsync(host, "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()");

    // Operations beside the writers of single entries

    /// <summary>
    /// Copies a published entry straight into the tables, <paramref name="count"/> times: the same row in every table with its
    /// own ids, and <paramref name="word"/>, a word of its slug that is nowhere else, numbered.
    /// </summary>
    private static async Task<List<Guid>> CopiesAsync(AroniaTestHost host, string entry, string word, int count)
    {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        var columns = await ColumnsAsync(connection);
        string Copy(string table) => $$"""
            INSERT INTO {{table}} {{columns[table]}} FROM {{table}} x CROSS JOIN copies c
                CROSS JOIN LATERAL (SELECT to_jsonb(x) || CASE WHEN to_jsonb(x) ->> 'sort_key' IS NULL THEN '{}' ELSE jsonb_build_object('sort_key', (to_jsonb(x) ->> 'sort_key') || lpad(c.n::text, 8, '0') || '1') END AS row) j
                CROSS JOIN LATERAL jsonb_populate_record(NULL::{{table}},
                    replace(replace(replace((CASE WHEN '{{table}}' = 'routes' THEN j.row || jsonb_build_object('id', uuidv7()) ELSE j.row END)::text,
                        '{{entry}}', c.id::text), (SELECT published_version_id::text FROM parts WHERE entry_id = '{{entry}}'), c.version::text), '{{word}}', '{{word}}-' || c.n)::jsonb) r
                WHERE x.{{(table == "entries" ? "id" : "entry_id")}} = '{{entry}}';
            """;
        await using (var command = new NpgsqlCommand($"""
            SET search_path = aronia;
            CREATE TEMP TABLE copies AS SELECT n, uuidv7() AS id, uuidv7() AS version FROM generate_series(1, {count}) n;
            BEGIN;
            SET LOCAL session_replication_role = replica; -- parts and versions refer to each other
            {string.Join('\n', new[] { "entries", "parts", "versions", "placements", "published_documents", "routes", "entry_find_keys" }.Select(Copy))}
            INSERT INTO reference_index (from_entry_id, from_locale, from_version_id, draft, published, field_path, to_entry_id, kind, required)
                SELECT c.id, x.from_locale, c.version, false, true, x.field_path, x.to_entry_id, x.kind, x.required FROM reference_index x CROSS JOIN copies c
                WHERE x.from_entry_id = '{entry}' AND x.published;
            COMMIT;
            ANALYZE;
            """, connection) { CommandTimeout = 1200 })
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        await using var read = new NpgsqlCommand("SELECT id FROM copies ORDER BY n", connection);
        await using var reader = await read.ExecuteReaderAsync(Ct);
        var ids = new List<Guid>(count);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }
        return ids;
    }

    /// <summary>Published products under <c>/shop/bikes</c>, where a plan that moves them all to <c>/products/bikes</c> is about to be applied.</summary>
    private static async Task<List<Guid>> ProductsToRerouteAsync(AroniaTestHost host, int count)
    {
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Bike", ["category"] = bikes },
        });
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = '/shop/bikes' WHERE kind = 'anchor' AND anchor_entry_id = $1::uuid", bikes);
        var products = await CopiesAsync(host, product, "roadster", count);
        await SchemaPlanTests.PretendAppliedAsync(host, m => SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray("literal:shop", "ref:category:slug", "slug"));
        return products;
    }

    /// <summary>Saves one entry after another until the work is done, and answers the last value each entry was given, the saves and the longest of them.</summary>
    private static async Task<(Dictionary<Guid, string> Saved, int Saves, TimeSpan Longest)> EditAsync(AroniaTestHost host, IReadOnlyList<Guid> entries, string field, Task work)
    {
        var saved = new Dictionary<Guid, string>();
        var longest = TimeSpan.Zero;
        var n = 0;
        do
        {
            var entry = entries[n % entries.Count];
            var value = $"Saved {entry} {n++}";
            var started = Stopwatch.GetTimestamp();
            (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { [field] = value } })).Expect(HttpStatusCode.OK);
            longest = TimeSpan.FromTicks(Math.Max(longest.Ticks, Stopwatch.GetElapsedTime(started).Ticks));
            saved[entry] = value;
        }
        while (!work.IsCompleted);
        return (saved, n, longest);
    }

    private static async Task SavedAsync(AroniaTestHost host, IEnumerable<(Dictionary<Guid, string> Saved, int, TimeSpan)> editors, string field)
    {
        foreach (var (entry, value) in editors.SelectMany(e => e.Saved))
        {
            var json = (await host.Authoring.GetJson($"entries/{entry}")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(value, (string?)json["fields"]![field]);
        }
    }

    /// <summary>The plan of #179, over more pages than this server has locks, while editors save some of them.</summary>
    [Fact]
    public async Task A_plan_moves_more_pages_than_the_server_has_locks_while_editors_save_them()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var products = await ProductsToRerouteAsync(host, 1600);

        var plan = SchemaPlanTests.ApplyAsync(host);
        var editors = await Task.WhenAll(Enumerable.Range(0, 4).Select(e => EditAsync(host, products[(e * 400)..(e * 400 + 7)], "name", plan)));
        await plan;

        Assert.Equal(products[41], Guid.Parse((await Routes.EntryAtAsync(host, "/products/bikes/roadster-42"))!));
        Assert.Equal(("/products/bikes/roadster-1600", 301), await Routes.RedirectAsync(host, "/shop/bikes/roadster-1600"));
        Assert.Equal(1601, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'product' AND doc -> 'sys' ->> 'url' LIKE '%/products/bikes/%'"));
        await SavedAsync(host, editors, "name");
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    /// <summary>A changeset and the shared drafts write other fields of the same entries: what each wrote is there afterwards.</summary>
    [Fact]
    public async Task A_changeset_of_many_entries_and_the_editors_of_their_shared_drafts_lose_nothing()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var first = await Routes.PageAsync(host, "leaflet", root);
        var pages = await CopiesAsync(host, first, "leaflet", SmallLockTable.OneByOne + 30);
        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Many" });
        foreach (var page in pages)
        {
            await host.ExecuteAsync(new UpdateEntry { Entry = page, Changeset = changeset.Id, Set = new JsonObject { ["summary"] = "From the changeset" } });
        }

        var publish = host.ExecuteAsync(new PublishChangeset { Changeset = changeset.Id });
        var editors = await Task.WhenAll(Enumerable.Range(0, 4).Select(e => EditAsync(host, pages[(e * 30)..(e * 30 + 11)], "tagline", publish)));
        await publish;

        await SavedAsync(host, editors, "tagline");
        Assert.Equal(pages.Count, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE doc -> 'fields' ->> 'summary' = 'From the changeset'"));
        foreach (var page in editors.SelectMany(e => e.Saved.Keys))
        {
            Assert.Equal("From the changeset", (string?)(await host.Authoring.GetJson($"entries/{page}")).Expect(HttpStatusCode.OK).Json["fields"]!["summary"]);
        }
        Assert.Equal(0, await DeadlocksAsync(host));

        // Abandoning one locks its entries in one go too.
        var dropped = await host.ExecuteAsync(new CreateChangeset { Title = "Dropped" });
        foreach (var page in pages)
        {
            await host.ExecuteAsync(new UpdateEntry { Entry = page, Changeset = dropped.Id, Set = new JsonObject { ["summary"] = "Never" } });
        }
        (await host.Authoring.PostConfirmed($"changesets/{dropped.Id}/abandon", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1::uuid", dropped.Id.ToString()));
    }

    /// <summary>A page with many pages below it gets another path while editors save the page itself, which the publish locks before the rest.</summary>
    [Fact]
    public async Task A_pages_path_changes_with_its_subtree_while_editors_save_it()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var pages = await CopiesAsync(host, await Routes.PageAsync(host, "leaflet", section), "leaflet", SmallLockTable.OneByOne + 30);

        var changes = Task.Run(async () =>
        {
            foreach (var slug in new[] { "first", "second", "third" })
            {
                (await Routes.SlugAsync(host, section, slug)).Expect(HttpStatusCode.OK);
                await Routes.PublishAsync(host, section);
            }
        }, Ct);
        var editors = await Task.WhenAll(EditAsync(host, [Guid.Parse(section)], "tagline", changes), EditAsync(host, [Guid.Parse(root)], "tagline", changes));
        await changes;

        await SavedAsync(host, editors, "tagline");
        Assert.Equal(pages[41], Guid.Parse((await Routes.EntryAtAsync(host, "/third/leaflet-42"))!));
        Assert.Equal(0, await DeadlocksAsync(host));
    }

    /// <summary>
    /// While a transaction holds every entry, saves of other entries wait without a pooled connection: more of them than the
    /// pool has for operations leave reads that need one (a file, a token not yet cached, the admin's reads) unharmed. On the
    /// shared server: two dozen writers at once would fill the small one's lock table with their tables' locks.
    /// </summary>
    /// <summary>
    /// 24 saves, of as many pages or of three: those that wait in Postgres' queue are a few, and hold no entry's lock meanwhile,
    /// so the others of the same pages don't wait behind them on connections either.
    /// </summary>
    [Theory]
    [InlineData(24)]
    [InlineData(3)]
    [Trait("Timing", "true")]
    public async Task Saves_waiting_for_every_entry_leave_the_connections_to_reads(int count)
    {
        SkipOnSqlite();
        var blobs = Path.Combine(Path.GetTempPath(), "aronia-locks-" + Guid.NewGuid().ToString("N"));
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs).UseNetVips());
        var oneByOne = (int)await Database.ScalarAsync(host, $"SELECT {PostgresContentStore.EntriesOneByOne}");
        var root = await Routes.PageAsync(host, "home");
        var pages = await CopiesAsync(host, await Routes.PageAsync(host, "leaflet", root), "leaflet", count);
        var sha = (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(64, 48), "Dot.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A dot" } });
        var read = (await host.ExecuteAsync(new CreateToken { Name = "Front end", Kind = "read", Site = "main" })).Secret;

        await using var bulk = await BeginAsync(host);
        await bulk.Content.LockEntriesAsync(Ids(oneByOne + 1), Ct);
        Assert.True((await HeldAsync(host)).Covering);
        var saves = Enumerable.Range(0, 24).Select(n => host.Authoring.PatchJson($"entries/{pages[n % count]}", new JsonObject { ["set"] = new JsonObject { ["tagline"] = $"Saved {pages[n % count]} {n}" } })).ToList();
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        var started = Stopwatch.GetTimestamp();
        (await host.Query.GetAsync(new Uri($"assets/{asset}/Dot.jpg?v={sha[..12]}", UriKind.Relative), Ct)).EnsureSuccessStatusCode();
        var file = Stopwatch.GetElapsedTime(started);
        (await host.Query.GetJson($"entries/{root}?site=main", r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", read))).Expect(HttpStatusCode.OK);
        var token = Stopwatch.GetElapsedTime(started);
        (await host.Authoring.GetJson($"entries/{pages[0]}")).Expect(HttpStatusCode.OK);
        output.WriteLine($"{count} pages: the file after {file.TotalMilliseconds:F0} ms, the token's read after {token.TotalMilliseconds:F0}, the admin's after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2), $"The reads took {Stopwatch.GetElapsedTime(started)}.");
        Assert.DoesNotContain(saves, s => s.IsCompleted);

        await bulk.RollbackAsync(Ct);
        foreach (var save in saves)
        {
            (await save).Expect(HttpStatusCode.OK);
        }
        foreach (var page in pages)
        {
            Assert.StartsWith($"Saved {page} ", (string?)(await host.Authoring.GetJson($"entries/{page}")).Expect(HttpStatusCode.OK).Json["fields"]!["tagline"], StringComparison.Ordinal);
        }
        Directory.Delete(blobs, recursive: true);
    }

    [Fact]
    public async Task A_save_that_waits_too_long_for_every_entry_is_a_problem_that_says_to_retry()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync(new Dictionary<string, string?> { ["Aronia:Storage:EntriesWait"] = "00:00:01" });
        var page = await Routes.PageAsync(host, "home");
        await using (var bulk = await BeginAsync(host))
        {
            await bulk.Content.LockEntriesAsync(Ids(SmallLockTable.OneByOne + 1), Ct);
            var refused = await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Later" } });
            refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "entriesBusy");
            Assert.Equal("5", refused.Header("Retry-After"));
        }
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Now" } })).Expect(HttpStatusCode.OK);
    }

    private static JsonObject AuthorsPlan(string prefix, int count) => new()
    {
        ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(new PlanDocument
        {
            Namespace = Guid.NewGuid(),
            Changeset = new PlanChangeset { Title = "Authors " + prefix },
            Steps = [.. Enumerable.Range(0, count).Select(i => new PlanStep { Create = "author", Key = $"{prefix}{i}", Fields = new JsonObject { ["name"] = $"Author {prefix}{i}" } })],
            Publish = true,
        }, AroniaJson.Context.PlanDocument),
    };

    /// <summary>Applies small plans that publish, one after another, until the work is done, and answers how many.</summary>
    private static async Task<int> PlansAsync(AroniaTestHost host, string loop, Task work)
    {
        var n = 0;
        do
        {
            (await host.Authoring.PostJson("plans/apply", AuthorsPlan($"{loop}-{n++}-", 2))).Expect(HttpStatusCode.OK);
        }
        while (!work.IsCompleted);
        return n;
    }

    /// <summary>
    /// A plan that publishes takes the publish lock before its entries, as a publish does: otherwise a small one holding its
    /// share of the covering lock waits for the publish lock while a large publish holding that waits for the covering lock.
    /// </summary>
    [Fact]
    public async Task Plans_that_publish_beside_a_publish_of_many_entries_dont_deadlock()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var pages = await CopiesAsync(host, await Routes.PageAsync(host, "leaflet", root), "leaflet", SmallLockTable.OneByOne + 30);
        var deadlocks = await DeadlocksAsync(host);
        for (var round = 0; round < 3; round++)
        {
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = $"Many {round}" });
            foreach (var page in pages)
            {
                await host.ExecuteAsync(new UpdateEntry { Entry = page, Changeset = changeset.Id, Set = new JsonObject { ["summary"] = $"Round {round}" } });
            }

            var publish = host.ExecuteAsync(new PublishChangeset { Changeset = changeset.Id });
            var plans = await Task.WhenAll(PlansAsync(host, $"a{round}", publish), PlansAsync(host, $"b{round}", publish));
            await publish;
            Assert.All(plans, n => Assert.True(n > 0));
        }

        Assert.Equal(deadlocks, await DeadlocksAsync(host));
    }

    /// <summary>The other way around: a plan over many entries that publishes, beside saves and publishes of single entries.</summary>
    [Fact]
    public async Task A_plan_of_many_entries_that_publishes_beside_single_publishes_doesnt_deadlock()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var pages = await CopiesAsync(host, await Routes.PageAsync(host, "leaflet", root), "leaflet", 4);
        var deadlocks = await DeadlocksAsync(host);
        for (var round = 0; round < 3; round++)
        {
            var plan = host.Authoring.PostJson("plans/apply", AuthorsPlan($"many{round}-", SmallLockTable.OneByOne + 30));
            var editors = await Task.WhenAll(pages.Select(async page =>
            {
                var n = 0;
                do
                {
                    (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = $"Round {round} {n++}" } })).Expect(HttpStatusCode.OK);
                    await Routes.PublishAsync(host, page.ToString());
                }
                while (!plan.IsCompleted);
                return n;
            }));
            (await plan).Expect(HttpStatusCode.OK);
        }

        Assert.Equal(deadlocks, await DeadlocksAsync(host));
    }

    /// <summary>
    /// Large publishes one after another, from two publishers: a save of another page queues for its share between them, and
    /// doesn't wait for the whole sequence (a retry would only get in if it landed in the gap between two of them).
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)] // More would fill this server's lock table with their relations' locks.
    [InlineData(4, true)]
    [Trait("Timing", "true")]
    public async Task Saves_get_in_between_large_operations_that_follow_each_other(int editors, bool samePage)
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        const int Each = SmallLockTable.OneByOne + 30;
        var pages = await CopiesAsync(host, await Routes.PageAsync(host, "leaflet", root), "leaflet", 12 * Each + editors);
        var changesets = new Guid[12];
        // Set-up, not what is measured: a few changesets are filled at once, each by one writer.
        await Parallel.ForAsync(0, changesets.Length, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = Ct }, async (n, _) =>
        {
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = $"Many {n}" });
            foreach (var page in pages[(n * Each)..((n + 1) * Each)])
            {
                await host.ExecuteAsync(new UpdateEntry { Entry = page, Changeset = changeset.Id, Set = new JsonObject { ["summary"] = $"Round {n}" } });
            }
            changesets[n] = changeset.Id;
        });

        var publishes = Task.WhenAll(Enumerable.Range(0, 2).Select(p => Task.Run(async () =>
        {
            for (var n = p; n < changesets.Length; n += 2)
            {
                await host.ExecuteAsync(new PublishChangeset { Changeset = changesets[n] });
            }
        }, Ct)));
        var started = Stopwatch.GetTimestamp();
        var edited = samePage ? Enumerable.Repeat(pages[^1], editors) : pages[^editors..];
        var edits = await Task.WhenAll(edited.Select(page => EditAsync(host, [page], "tagline", publishes)));
        var all = Stopwatch.GetElapsedTime(started);
        await publishes;

        var (fewest, longest) = (edits.Min(e => e.Saves), edits.Max(e => e.Longest));
        output.WriteLine($"{changesets.Length} publishes in {all.TotalMilliseconds:F0} ms; {editors} editors{(samePage ? " of one page" : "")}, {edits.Sum(e => e.Saves)} saves, the fewest {fewest}, the longest {longest.TotalMilliseconds:F0} ms");
        Assert.True(fewest >= changesets.Length / 2, $"An editor saved {fewest} times in {changesets.Length} publishes.");
        Assert.True(longest < all / 3, $"A save waited {longest.TotalMilliseconds:F0} ms of {all.TotalMilliseconds:F0}.");
    }

    /// <summary>A plan's run waits for an operation over very many entries as long as it takes, instead of failing.</summary>
    [Fact]
    public async Task A_plan_run_waits_for_every_entry_and_goes_on()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2", ["Aronia:Storage:EntriesWait"] = "00:00:01",
        });
        var accepted = (await host.Authoring.PostJson("plans/apply", AuthorsPlan("run", 5))).Expect(HttpStatusCode.Accepted);
        var run = Guid.Parse((string)accepted.Json["run"]!["id"]!);
        var processor = host.Services.GetRequiredService<RunProcessor>();

        await using (var bulk = await BeginAsync(host))
        {
            await bulk.Content.LockEntriesAsync(Ids(SmallLockTable.OneByOne + 1), Ct);
            var working = processor.RunPendingAsync(Ct);
            // Longer than a write waits here (a second), and than one wait in Postgres' queue (two).
            await Task.Delay(TimeSpan.FromSeconds(6), Ct);
            Assert.False(working.IsCompleted);
            Assert.Equal("running", (string?)(await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json["state"]);
            await bulk.RollbackAsync(Ct);
            Assert.Equal(1, await working.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        }
        var state = (await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)state["state"]);
    }

    [Fact]
    public async Task A_full_lock_table_is_a_problem_that_names_the_setting()
    {
        SkipOnSqlite();
        await using var host = await server.StartAsync();
        var page = await Routes.PageAsync(host, "home");
        await using (var other = new NpgsqlConnection(host.ConnectionString + ";Pooling=false"))
        {
            await other.OpenAsync(Ct);
            await using var fill = new NpgsqlCommand("DO $$ BEGIN FOR k IN 1..100000 LOOP PERFORM pg_advisory_lock(k); END LOOP; EXCEPTION WHEN out_of_memory THEN NULL; END $$", other);
            await fill.ExecuteNonQueryAsync(Ct);

            var refused = await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "No room" } });
            var problem = refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "lockTableFull");
            Assert.Contains("max_locks_per_transaction", (string?)problem["detail"]);
            Assert.Contains("max_locks_per_transaction", (string?)problem["hint"]);
            // Now, not when the server notices the connection is gone: the next test shares the server.
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", other);
            await unlock.ExecuteNonQueryAsync(Ct);
        }
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Room" } })).Expect(HttpStatusCode.OK);
    }

    // Measurements (ARONIA_PERF=1)

    /// <summary>#179 as it was found, on a server with Postgres' own limits (ARONIA_PERF_LOCKS for another max_locks_per_transaction), and what a save and a publish take without it.</summary>
    [Fact]
    public async Task A_plan_moves_40000_pages()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure a plan over many pages.");
        SkipOnSqlite();
        var pages = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), CultureInfo.InvariantCulture, out var n) ? n : 40_000;
        await using var standard = await AroniaPostgres.StartAsync(new Dictionary<string, string>
        {
            ["max_connections"] = "100", ["max_locks_per_transaction"] = Environment.GetEnvironmentVariable("ARONIA_PERF_LOCKS") ?? "64",
        });
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), server: standard);
        var page = Guid.Parse(await Routes.PageAsync(host, "home"));
        var saves = new List<double>();
        var publishes = new List<double>();
        for (var i = 0; i < 3500; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await host.ExecuteAsync(new UpdateEntry { Entry = page, Set = new JsonObject { ["summary"] = $"Save {i}" } });
            var saved = Stopwatch.GetTimestamp();
            await host.ExecuteAsync(new PublishEntry { Entry = page });
            if (i >= 500)
            {
                saves.Add(Stopwatch.GetElapsedTime(started, saved).TotalMilliseconds);
                publishes.Add(Stopwatch.GetElapsedTime(saved).TotalMilliseconds);
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"save p50 {At(saves, 0.5):F2} ms, p95 {At(saves, 0.95):F2}; publish p50 {At(publishes, 0.5):F2} ms, p95 {At(publishes, 0.95):F2}"));

        var products = await ProductsToRerouteAsync(host, pages);
        var begun = Stopwatch.GetTimestamp();
        await host.ExecuteAsync(new Operations.Schema.ApplySchema());
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{pages} pages rerouted in {Stopwatch.GetElapsedTime(begun).TotalSeconds:F1} s"));
        Assert.Equal(products[^1], Guid.Parse((await Routes.EntryAtAsync(host, $"/products/bikes/roadster-{pages}"))!));

        static double At(List<double> values, double share) => values.Order().ElementAt((int)(values.Count * share));
    }

    /// <summary>
    /// A changeset of 2,000 pages publishes, over the default settings' 1,600, beside four editors of other pages: how many saves
    /// they get through while it does, against as long without it, and the longest.
    /// </summary>
    [Fact]
    public async Task A_changeset_of_2000_pages_publishes_beside_editors()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure a large publish beside editors.");
        SkipOnSqlite();
        await using var standard = await AroniaPostgres.StartAsync(new Dictionary<string, string> { ["max_connections"] = "100", ["max_locks_per_transaction"] = "64" });
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), server: standard);
        var root = await Routes.PageAsync(host, "home");
        var leaflet = await Routes.PageAsync(host, "leaflet", root);
        var pages = await CopiesAsync(host, leaflet, "leaflet", 2004);
        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Many" });
        foreach (var page in pages[4..])
        {
            await host.ExecuteAsync(new UpdateEntry { Entry = page, Changeset = changeset.Id, Set = new JsonObject { ["summary"] = "From the changeset" } });
        }

        for (var round = 0; round < 3; round++)
        {
            var publish = round < 2 ? null : host.ExecuteAsync(new PublishChangeset { Changeset = changeset.Id });
            var began = Stopwatch.GetTimestamp();
            var work = publish ?? Task.Delay(TimeSpan.FromSeconds(2.8), Ct);
            var editors = await Task.WhenAll(pages[..4].Select(page => EditAsync(host, [page], "tagline", work)));
            await work;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{(publish is null ? "Without a publish" : "Beside the publish")}: {Stopwatch.GetElapsedTime(began).TotalSeconds:F2} s, {editors.Sum(e => e.Saves)} saves, the longest {editors.Max(e => e.Longest).TotalMilliseconds:F0} ms"));
        }
    }
}
