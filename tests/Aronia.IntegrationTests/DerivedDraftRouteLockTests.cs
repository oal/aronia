using System.Net;
using System.Text.Json.Nodes;
using Aronia.Postgres;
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
