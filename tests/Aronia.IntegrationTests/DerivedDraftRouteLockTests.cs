using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Postgres;
using Aronia.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Several writers at once in one layer where two of them used to take its shared draft-routes lock and then ask for it
/// exclusively: they deadlocked, and the executor ran out of retries. A blocker holds the published routes table so every
/// writer is past its lock decision and waiting together before they go on; none of it depends on timing to pass.
/// </summary>
public sealed class DerivedDraftRouteLockTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<long> DeadlocksAsync(AroniaTestHost host) =>
        Database.ScalarAsync(host, "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()");

    private sealed record Blocked(List<Reply> Replies, bool Inspected);

    private static async Task<Blocked> BlockedAsync(AroniaTestHost host, IReadOnlyList<Func<Task<Reply>>> calls, Func<Task<bool>>? whileBlocked = null)
    {
        await using var blocker = new NpgsqlConnection(host.ConnectionString);
        await blocker.OpenAsync(Ct);
        await using var transaction = await blocker.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("LOCK TABLE aronia.routes IN ACCESS EXCLUSIVE MODE", blocker, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        var running = calls.Select(call => call()).ToList();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await Database.ScalarAsync(host,
                   "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < calls.Count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"{calls.Count} writers wait for a lock");
            await Task.Delay(20, Ct);
        }
        var inspected = whileBlocked is null || await whileBlocked();
        await transaction.CommitAsync(Ct);
        return new Blocked((await Task.WhenAll(running)).ToList(), inspected);
    }

    private static void ExpectOk(IReadOnlyList<Reply> replies)
    {
        Assert.All(replies, reply => reply.Expect(HttpStatusCode.OK));
    }

    private static void ExpectSuccess(IReadOnlyList<Reply> replies)
    {
        Assert.All(replies, reply => Assert.True((int)reply.Status is >= 200 and < 300, $"request answered {(int)reply.Status}: {reply.Json}"));
    }

    private static void Key(HttpRequestMessage request) => request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

    /// <summary>
    /// Runs <paramref name="one"/> until it waits for a lock, then <paramref name="other"/> until both do, and returns the
    /// mode each writer that waits for the layer's lock asked for. The order matters: Postgres queues a shared request
    /// behind an exclusive one that already waits, so which writers show up there depends on who asked first.
    /// </summary>
    private static async Task<List<string>> AtOnceAsync(AroniaTestHost host, Guid layer, Func<Task<Reply>> one, Func<Task<Reply>> other)
    {
        var layerKey = Migrator.LockKey($"aronia:aronia:draftRoutes:{layer}");
        const string Here = "FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
        var keyed = $"((classid::bigint << 32) | objid::bigint) = {layerKey}";
        await using var blocker = new NpgsqlConnection(host.ConnectionString);
        await blocker.OpenAsync(Ct);
        await using var transaction = await blocker.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock_shared($1)", blocker, transaction))
        {
            command.Parameters.AddWithValue(layerKey);
            await command.ExecuteNonQueryAsync(Ct);
        }
        // Hold the published routes too, so a writer that takes the layer's shared side instead of its exclusive lock can wait
        // while holding it, as two writers would before one upgrades.
        await using (var command = new NpgsqlCommand("LOCK TABLE aronia.routes IN ACCESS EXCLUSIVE MODE", blocker, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        async Task WaitingAsync(Task writer, int writers)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!writer.IsCompleted && await Database.ScalarAsync(host,
                       "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < writers)
            {
                Assert.True(DateTime.UtcNow < deadline, $"{writers} writers wait for a lock");
                await Task.Delay(20, Ct);
            }
        }
        var first = one();
        await WaitingAsync(first, 1);
        var second = other();
        await WaitingAsync(second, 2);
        var blockerPid = await PidAsync(host, blocker);
        var waitingOnLayer = (await Database.ScalarTextAsync(host,
            "SELECT string_agg(mode, ' ' ORDER BY mode) " + Here + $" AND NOT granted AND {keyed} AND pid <> {blockerPid}"))?.Split(' ').ToList() ?? [];
        await transaction.CommitAsync(Ct);
        ExpectSuccess([await first, await second]);
        return waitingOnLayer;
    }

    private static async Task<long> PidAsync(AroniaTestHost host, NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
    }

    private static async Task<HashSet<string>> StoredRoutesAsync(AroniaTestHost host)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT concat_ws(' ', left(c.title, 2), r.locale, r.kind, r.path, right(r.entry_id::text, 4), 'from', right(r.derived_from::text, 4)) FROM aronia.draft_routes r LEFT JOIN aronia.changesets c ON c.id = r.layer_id");
        var set = new HashSet<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            set.Add(reader.GetString(0));
        }
        return set;
    }

    private static async Task ProjectAllAsync(AroniaTestHost host)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command("SELECT e.id::text FROM aronia.entries e LEFT JOIN aronia.placements p ON p.entry_id = e.id WHERE e.lifecycle = 'active' ORDER BY length(coalesce(p.tree_path::text, '')), e.id");
        var ids = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                ids.Add(Guid.Parse(reader.GetString(0)));
            }
        }
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        await executor.RunInTransactionAsync(catalog.Get(typeof(UpdateEntry)), Actor.LocalDeveloper("probe"), new UpdateEntry { Entry = new EntryRef(ids[0]) },
            async (ctx, ct) =>
            {
                await ctx.Content.LockEntriesAsync([.. ids.Order()], ct);
                await DraftProjection.RefreshAsync(ctx, ids, ct);
                await DraftProjection.SyncLayerMountsAsync(ctx, ct);
            }, Ct);
    }

    private static async Task AssertProjectionFreshAsync(AroniaTestHost host)
    {
        var stored = await StoredRoutesAsync(host);
        await ProjectAllAsync(host);
        var fresh = await StoredRoutesAsync(host);
        Assert.True(stored.SetEquals(fresh),
            $"Draft routes differ from a fresh projection.\nStored only: {string.Join("; ", stored.Except(fresh))}\nFresh only: {string.Join("; ", fresh.Except(stored))}");
    }

    public static TheoryData<string, bool> PairCases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in new[] { "moveshared", "moveshared-story", "locale-child", "locale-child-shared", "first-parent-child", "takeover" })
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(PairCases))]
    public async Task Two_writes_at_once_leave_the_draft_routes_a_fresh_projection_makes(string name, bool swap)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        Func<Task<Reply>> one, two;
        var root = name.StartsWith("locale", StringComparison.Ordinal) ? "" : await Routes.PageAsync(host, "home");
        var layer = await Cs.CreateAsync(host, "Layer");
        Task<Reply> Patch(string id, string? changeset, JsonObject set, string? locale = null)
        {
            var body = new JsonObject { ["set"] = set };
            if (changeset is not null)
            {
                body["changeset"] = changeset;
            }
            if (locale is not null)
            {
                body["locale"] = locale;
            }
            return host.Authoring.PatchJson($"entries/{id}", body, Key);
        }
        static JsonObject Heading(string field = "heading") => new() { [field] = "X" + Guid.NewGuid() };
        async Task<string> Draft(string slug, string? parent, string? changeset = null)
        {
            var body = Entries.LandingPage(slug, "D", "main", parent);
            return await Entries.CreateAsync(host, changeset is null ? body : body.With("changeset", changeset));
        }
        switch (name)
        {
            case "moveshared":
            {
                var guides = await Routes.PageAsync(host, "guides", root);
                var p = await Draft("p", root);
                var c = await Draft("c", p);
                (await Patch(p, layer, Heading())).Expect(HttpStatusCode.OK);
                one = () => host.Authoring.PostJson($"entries/{p}/move", new JsonObject { ["parent"] = guides }, Key);
                two = () => Patch(c, layer, Heading());
                break;
            }
            case "moveshared-story":
            {
                var guides = await Routes.PageAsync(host, "guides", root);
                var p = await Draft("p", root);
                var news = await Routes.PageAsync(host, "news", root);
                var settings = await Routes.SettingsAsync(host, news);
                var story = await Entries.CreateAndPublishAsync(host, Routes.Story("story"));
                (await Patch(p, layer, Heading())).Expect(HttpStatusCode.OK);
                (await Patch(settings, layer, new JsonObject { ["newsPage"] = p })).Expect(HttpStatusCode.OK);
                one = () => host.Authoring.PostJson($"entries/{p}/move", new JsonObject { ["parent"] = guides }, Key);
                two = () => Patch(story, layer, Heading());
                break;
            }
            case "locale-child" or "locale-child-shared":
            {
                var changeset = name == "locale-child" ? layer : null;
                var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
                var r = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
                (await host.Authoring.PostJson($"entries/{r}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" } }))
                    .Expect(HttpStatusCode.Created);
                (await host.Authoring.PostJson($"entries/{r}/publish", new JsonObject { ["locales"] = new JsonArray("en", "nb") })).Expect(HttpStatusCode.OK);
                JsonObject InLayer(JsonObject body) => changeset is null ? body : body.With("changeset", changeset);
                var p = await Entries.CreateAsync(host, InLayer(Entries.Article("p", "P", author, parent: r)));
                var c = await Entries.CreateAsync(host, InLayer(Entries.Article("c", "C", author, parent: p)));
                JsonObject AddNb(string slug) => InLayer(new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug } });
                one = () => host.Authoring.PostJson($"entries/{p}/locales", AddNb("pn"), Key);
                two = () => host.Authoring.PostJson($"entries/{c}/locales", AddNb("cn"), Key);
                break;
            }
            case "first-parent-child":
            {
                var q = await Draft("q", root);
                var c = await Draft("c", q);
                one = () => Patch(q, layer, Heading());
                two = () => Patch(c, layer, Heading());
                break;
            }
            case "takeover":
            {
                var section = await Routes.PageAsync(host, "guides", root);
                var p = await Routes.PageAsync(host, "p", section);
                var c = await Routes.PageAsync(host, "c", p);
                await Routes.PageAsync(host, "d", c);
                (await Routes.SlugAsync(host, section, "manuals", layer)).Expect(HttpStatusCode.OK);
                one = () => Patch(p, layer, Heading());
                two = () => Patch(c, layer, Heading());
                break;
            }
            default:
                throw new InvalidOperationException(name);
        }
        if (swap)
        {
            (one, two) = (two, one);
        }
        var subjectLayer = name == "locale-child-shared" ? Guid.Empty : Guid.Parse(layer);
        var waitingOnLayer = await AtOnceAsync(host, subjectLayer, one, two);
        // A writer that changes what the layer's draft routes derive from takes its exclusive lock before the first write; one
        // that takes the shared side and waits to upgrade deadlocks with another holding it. In moveshared-story only the move
        // changes the path: the story's heading write takes the shared side, which it gets at once when it asks first and
        // otherwise waits for, queued behind the move.
        await AssertProjectionFreshAsync(host);
        string[] expected = name != "moveshared-story" ? ["ExclusiveLock", "ExclusiveLock"]
            : swap ? ["ExclusiveLock"]
            : ["ExclusiveLock", "ShareLock"];
        Assert.Equal(expected, waitingOnLayer);
    }

    [Fact]
    public async Task Plans_into_an_existing_changeset_take_its_lock_exclusively_before_any_entry_lock()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Reads Postgres's advisory locks; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var layer = await Cs.CreateAsync(host, "Shared plans");
        var page = await Routes.PageAsync(host, "p0", root);
        var changesetKey = Migrator.LockKey($"aronia:aronia:changeset:{layer}");
        var entryKey = Migrator.LockKey($"aronia:aronia:entry:{page}");
        var layerKey = Migrator.LockKey($"aronia:aronia:draftRoutes:{layer}");
        const string Here = "FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
        string Keyed(long key) => $"((classid::bigint << 32) | objid::bigint) = {key}";
        await using var blocker = new NpgsqlConnection(host.ConnectionString);
        await blocker.OpenAsync(Ct);
        await using var transaction = await blocker.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock_shared($1)", blocker, transaction))
        {
            command.Parameters.AddWithValue(changesetKey);
            await command.ExecuteNonQueryAsync(Ct);
        }
        // Hold the routes too: a plan without the changeset's exclusive lock would take entry and layer locks first and wait
        // here on its first step, rather than waiting on the changeset's lock before any of them.
        await using (var command = new NpgsqlCommand("LOCK TABLE aronia.routes IN ACCESS EXCLUSIVE MODE", blocker, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        var running = host.Authoring.PostJson("plans/apply", new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["changeset"] = new JsonObject { ["title"] = "Plan", ["id"] = layer },
                ["steps"] = new JsonArray
                {
                    new JsonObject { ["set"] = page, ["fields"] = new JsonObject { ["heading"] = "Plan" } },
                    new JsonObject { ["set"] = page, ["fields"] = new JsonObject { ["slug"] = "plan" } },
                },
            },
        });
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!running.IsCompleted && await Database.ScalarAsync(host,
                   "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "the plan waits for the changeset's lock");
            await Task.Delay(20, Ct);
        }
        var blockerPid = await PidAsync(host, blocker);
        var waitingOnChangeset = await Database.ScalarAsync(host, "SELECT count(DISTINCT pid) " + Here + $" AND NOT granted AND {Keyed(changesetKey)} AND pid <> {blockerPid}");
        var heldBelow = await Database.ScalarAsync(host, "SELECT count(*) " + Here + $" AND granted AND pid IN (SELECT pid {Here} AND NOT granted AND {Keyed(changesetKey)} AND pid <> {blockerPid}) AND ({Keyed(entryKey)} OR {Keyed(layerKey)})");
        await transaction.CommitAsync(Ct);
        (await running).Expect(HttpStatusCode.OK);
        Assert.Equal(1, waitingOnChangeset);
        Assert.Equal(0, heldBelow);
    }

    [Fact]
    public async Task Several_writers_changing_paths_at_once_never_deadlock()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var before = await DeadlocksAsync(host);
        var root = await Routes.PageAsync(host, "home");
        var replies = new List<Reply>();

        // An unpublished page whose slug follows its title: each save changes its own route's slug.
        var fresh = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            fresh.Add(await Entries.CreateAsync(host, Entries.LandingPage($"fresh-{i}", "Fresh", "main", root)));
        }
        replies.AddRange((await BlockedAsync(host, [.. fresh.Select((page, i) => (Func<Task<Reply>>)(() =>
            Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = $"Title {i}", ["slug"] = $"fresh-{i}-new" })))])).Replies);

        // Headings of pages drafted below a section the changeset renamed, each with a published page below it (derived rows).
        var section = await Routes.PageAsync(host, "guides", root);
        var pages = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var page = await Routes.PageAsync(host, $"p{i}", section);
            await Routes.PageAsync(host, $"c{i}", page);
            pages.Add(page);
        }
        var renamed = await Cs.CreateAsync(host, "Renamed");
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, renamed, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
        }
        (await Routes.SlugAsync(host, section, "manuals", renamed)).Expect(HttpStatusCode.OK);
        replies.AddRange((await BlockedAsync(host, [.. pages.Select((page, i) => (Func<Task<Reply>>)(() =>
            Cs.PatchAsync(host, page, renamed, new JsonObject { ["heading"] = $"Headings {i}" })))])).Replies);

        // Slugs set back to their published values in a changeset.
        var reverted = await Cs.CreateAsync(host, "Reverted");
        var back = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var page = await Routes.PageAsync(host, $"r{i}", root);
            (await Routes.SlugAsync(host, page, $"x{i}", reverted)).Expect(HttpStatusCode.OK);
            back.Add(page);
        }
        replies.AddRange((await BlockedAsync(host, [.. back.Select((page, i) => (Func<Task<Reply>>)(() =>
            Routes.SlugAsync(host, page, $"r{i}", reverted)))])).Replies);

        // Unpublished pages moved under another parent in the shared draft.
        var target = await Routes.PageAsync(host, "target", root);
        var moved = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            moved.Add(await Entries.CreateAsync(host, Entries.LandingPage($"m{i}", "Moved", "main", root)));
        }
        var globalKey = Migrator.LockKey("aronia:aronia:draftRoutes");
        var move = await BlockedAsync(host, [.. moved.Select(page => (Func<Task<Reply>>)(() =>
            host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = target })))],
            async () => await Database.ScalarAsync(host,
                $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) " +
                $"AND mode = 'ExclusiveLock' AND ((classid::bigint << 32) | objid::bigint) = {globalKey}") == 0);
        replies.AddRange(move.Replies);

        await Task.Delay(1200, Ct);
        Assert.Equal(before, await DeadlocksAsync(host));
        ExpectOk(replies);
        Assert.True(move.Inspected, "no writer holds the global draft-routes lock exclusively");
    }
}
