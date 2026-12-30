using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Problems;

namespace Aronia.Sqlite.Tests;

/// <summary>Rules of the store's methods whose tests elsewhere ask Postgres itself, or run through parts SQLite doesn't have yet.</summary>
public sealed class StoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_page_placed_twice_in_one_transaction_is_no_conflict()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        await using var session = await host.Storage.BeginAsync(Ct);
        await session.Content.LockEntryAsync(page, Ct);
        var place = (await session.Content.GetPlacementAsync(page, Ct))!;
        await session.Content.UpsertPlacementAsync(place with { SortKey = place.SortKey + "V" }, Ct);
        await session.Content.UpsertPlacementAsync(place with { SortKey = place.SortKey + "W" }, Ct);
        await session.CommitAsync(Ct);
        Assert.Equal(1, await host.CountAsync($"placements WHERE entry_id = '{page}' AND sort_key = '{place.SortKey}W'"));
    }

    [Fact]
    public async Task A_write_that_breaks_a_unique_rule_is_a_conflict_at_once_also_among_writes_sent_together()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        await using var session = await host.Storage.BeginAsync(Ct);
        var part = (await session.Content.GetPartsAsync(page, Ct))[0];
        session.Content.DeferWrites();
        // Nothing is held back here, so the problem is the write's own and not the flush's.
        var problem = await Assert.ThrowsAsync<ProblemException>(async () => await session.Content.InsertPartAsync(part, Ct));
        Assert.Equal("entryExists", problem.Problem.Reason);
    }

    [Fact]
    public async Task Pruning_keeps_the_checkpoint_a_publish_names_and_a_parts_newest()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        async Task<Guid> SaveAsync(string summary)
        {
            await host.RunAsync(new UpdateEntry { Entry = page, Set = new JsonObject { ["summary"] = summary } });
            return (await host.RunAsync(new CheckpointDraft { Entry = page })).Versions[0].Id;
        }
        var first = await SaveAsync("One");
        var parent = await SaveAsync("Two");
        await host.RunAsync(new PublishEntry { Entry = page });
        var newest = await SaveAsync("Three");

        await using var session = await host.Storage.BeginAsync(Ct);
        Assert.Equal([first], await session.Content.LockPrunableCheckpointsAsync(DateTimeOffset.UtcNow.AddDays(1), 10, Ct));
        // The second half asks again which may go.
        Assert.Equal(1, await session.Content.DeleteCheckpointsAsync([first, parent, newest], Ct));
        await session.CommitAsync(Ct);
        Assert.Equal(2, await host.CountAsync("versions WHERE kind = 'checkpoint'"));
        Assert.Equal(0, await host.CountAsync($"versions WHERE id = '{first}'"));
    }

    [Fact]
    public async Task A_session_waits_for_a_claim_and_gives_up_the_right_to_write_meanwhile()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Flows of their own: a session begun inside another's would join it.
        var holder = Task.Run(async () =>
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            await session.ClaimAsync("consumer:one", Ct);
            claimed.SetResult();
            await release.Task;
        }, Ct);
        await claimed.Task;
        async Task WaitAsync(bool writes)
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            if (writes)
            {
                await session.Content.LockEntryAsync(page, Ct);
            }
            await session.ClaimAsync("consumer:one", Ct);
        }
        var reader = Task.Run(() => WaitAsync(writes: false), Ct);
        var writer = Task.Run(() => WaitAsync(writes: true), Ct);
        await Task.Delay(200, Ct);
        Assert.False(reader.IsCompleted || writer.IsCompleted);
        await Task.Run(() => host.RunAsync(new UpdateEntry { Entry = page, Set = new JsonObject { ["summary"] = "Meanwhile" } }), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        release.SetResult();
        await holder;
        await reader.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        // What it read before it waited may have changed: it runs again from the start, as after a deadlock.
        Assert.Equal(5, (await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => writer.WaitAsync(TimeSpan.FromSeconds(5), Ct))).SqliteErrorCode);
    }

    [Fact]
    public async Task A_claim_that_is_taken_fails_at_once_inside_a_session_that_has_the_right_to_write()
    {
        await using var host = await SqliteHost.StartAsync();
        var (claimed, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var holder = Task.Run(async () =>
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            await session.ClaimAsync("consumer:one", Ct);
            claimed.SetResult();
            await release.Task;
        }, Ct);
        await claimed.Task;

        await using (var outer = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await outer.BecomeWriterAsync(Ct);
            await using var inner = (SqliteSession)await host.Storage.BeginAsync(Ct);
            var failure = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => inner.ClaimAsync("consumer:one", Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct));
            Assert.Equal(5, failure.SqliteErrorCode);
        }
        release.SetResult();
        await holder;
    }

    /// <summary>What a claim guards can't be seen before the outer session commits, so nobody outside may have it until then.</summary>
    [Fact]
    public async Task A_claim_of_a_session_inside_another_is_kept_until_the_outer_one_has_committed()
    {
        await using var host = await SqliteHost.StartAsync();
        async Task<bool> IsFreeAsync()
        {
            await using var other = (SqliteSession)await host.Storage.BeginAsync(Ct);
            return other.TryClaim("sync:source");
        }
        // A flow without a session around it.
        Task<bool> ElsewhereAsync()
        {
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(IsFreeAsync, Ct);
            }
        }
        await using (var outer = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await outer.BecomeWriterAsync(Ct);
            async Task InsideAsync(bool commit)
            {
                await using var inner = (SqliteSession)await host.Storage.BeginAsync(Ct);
                await inner.ClaimAsync("sync:source", Ct);
                await inner.BecomeWriterAsync(Ct);
                if (commit)
                {
                    await inner.CommitAsync(Ct);
                }
            }
            await InsideAsync(commit: false);
            Assert.True(await ElsewhereAsync());
            await InsideAsync(commit: true);
            Assert.False(await ElsewhereAsync());
            // The next operation of the same handler takes it as it would if the one before had committed on its own.
            await InsideAsync(commit: true).WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.False(await ElsewhereAsync());
            await outer.CommitAsync(Ct);
        }
        Assert.True(await ElsewhereAsync());
    }

    [Fact]
    public async Task A_system_key_is_made_inside_a_session_that_has_the_right_to_write()
    {
        await using var host = await SqliteHost.StartAsync();
        byte[] key;
        await using (var outer = await host.Storage.BeginAsync(Ct))
        {
            await outer.Content.LockEntryAsync(host.Home, Ct);
            key = await host.Storage.Query.GetSystemKeyAsync("test.key", Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal(key, await host.Storage.Query.GetSystemKeyAsync("test.key", Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct));
            await outer.CommitAsync(Ct);
        }
        Assert.Equal(32, key.Length);
        Assert.Equal(key, await host.Storage.Query.GetSystemKeyAsync("test.key", Ct));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_write_that_relied_on_a_users_access_fails_once_that_has_changed(bool changes, bool fails)
    {
        await using var host = await SqliteHost.StartAsync();
        var (relied, changed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var writer = Task.Run(async () =>
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            await session.Identity.LockUserAccessAsync("kari", exclusive: false, Ct);
            relied.SetResult();
            await changed.Task;
            await session.BecomeWriterAsync(Ct);
            await session.CommitAsync(Ct);
        }, Ct);
        await relied.Task;
        // The one who changes it doesn't wait for those who rely on it: they find out when they come to write.
        await Task.Run(async () =>
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            await session.Identity.LockUserAccessAsync("kari", exclusive: true, Ct);
            if (changes)
            {
                await session.CommitAsync(Ct);
            }
        }, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        changed.SetResult();
        var failure = await Record.ExceptionAsync(() => writer.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(fails, failure is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 });
        Assert.Equal(fails, failure is not null);
    }

    [Fact]
    public async Task Where_used_pages_follow_their_index()
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var plan = session.Db.List("""
            EXPLAIN QUERY PLAN SELECT ri.id FROM reference_index ri CROSS JOIN entries e ON e.id = ri.from_entry_id AND e.lifecycle = 'active'
            WHERE ri.to_entry_id = $1 AND (ri.published OR ri.draft OR ri.latest)
            ORDER BY ri.from_entry_id, ri.from_locale, ri.draft, coalesce(ri.from_changeset_id, '00000000-0000-0000-0000-000000000000'), ri.field_path, ri.id LIMIT 10
            """, r => r.GetString(3), Sql.Uuid(host.Home));
        Assert.Contains(plan, step => step.Contains("reference_index_to_page", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""$."a"."b" """, """{ "a": { "b": null } }""", true)]
    [InlineData("""$."a"."b" """, """{ "a": [{ "c": 1 }, { "b": 1 }] }""", true)]
    [InlineData("""$."a"."b" """, """{ "a": 1 }""", false)]
    [InlineData("""$."a"[*] ? (@."type" == "hero" || @."type" == "banner")."fields"."b" """, """{ "a": [{ "type": "quote", "fields": { "b": 1 } }] }""", false)]
    [InlineData("""$."a"[*] ? (@."type" == "hero" || @."type" == "banner")."fields"."b" """, """{ "a": [{ "type": "banner", "fields": { "b": 1 } }] }""", true)]
    [InlineData("""$."a"[*] ? (exists(@."b"))""", """{ "a": [{ "c": 1 }] }""", false)]
    [InlineData("""$."a"[*] ? (exists(@."b"))""", """{ "a": [{ "b": null }] }""", true)]
    [InlineData("""$.** ? (@."type" == "x" || @."componentType" == "x")."fields" ? (exists(@."b"))""", """{ "a": [{ "type": "x", "fields": { "b": 1 } }] }""", true)]
    [InlineData("""$.** ? (@."type" == "x" || @."componentType" == "x")."fields" ? (exists(@."b"))""", """{ "a": { "content": [{ "type": "component", "attrs": { "componentType": "x", "fields": { "b": 1 } } }] } }""", true)]
    [InlineData("""$.** ? (@."type" == "x" || @."componentType" == "x")."fields" ? (exists(@."b"))""", """{ "a": [{ "type": "x", "fields": { "c": { "type": "y", "fields": { "b": 1 } } } }], "b": 1 }""", false)]
    [InlineData("""$.** ? (@."type" == "x")."fields"."c"[*]."fields" ? (exists(@."b"))""", """{ "a": { "d": { "type": "x", "fields": { "c": [{ "fields": {} }, { "fields": { "b": null } }] } } } }""", true)]
    public void A_schema_plans_path_finds_what_it_finds_on_Postgres(string path, string json, bool found) =>
        Assert.Equal(found, StoredPath.Parse(path.Trim()).Exists(JsonNode.Parse(json)));

    [Fact]
    public void A_path_no_schema_plan_writes_is_refused() => Assert.Throws<NotSupportedException>(() => StoredPath.Parse("""$."a" ? (@."b" > 3)"""));
}
