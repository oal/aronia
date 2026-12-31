using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

public sealed class NoteJob : IJob
{
    public static JobDefinition Definition => new("test.note-job", null);

    public Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken) => Task.FromResult<JsonNode?>(null);
}

/// <summary>What the handler does after it has queued its job, which makes its transaction the writer.</summary>
public sealed class NoteProbe
{
    public Func<EventHandlerContext, CancellationToken, Task> Then { get; set; } = (_, _) => Task.CompletedTask;
}

public sealed class NoteHandler(NoteProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.note", ["entry.published"]) { Timeout = TimeSpan.FromSeconds(5), MaxAttempts = 3 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        await context.Jobs.QueueAsync<NoteJob>(ct: cancellationToken);
        await probe.Then(context, cancellationToken);
    }
}

/// <summary>The parts of the storage contract SQLite has no counterpart for (docs/spec/02-architecture.md#sqlite-storage).</summary>
public sealed class TransactionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CreateEntry Tag(string label) => new() { Type = "tag", Fields = new JsonObject { ["label"] = label } };

    /// <summary>A host whose handler has handled the root page's publish (and queued one job).</summary>
    private static async Task<SqliteHost> HandlerHostAsync(NoteProbe probe)
    {
        var host = await SqliteHost.StartAsync(cms =>
        {
            cms.AddJob<NoteJob>().AddEventHandler<NoteHandler>();
            cms.Services.AddSingleton(probe);
        });
        Assert.Equal(1, await HandleAsync(host));
        Assert.Equal(1, await host.CountAsync(Jobs));
        return host;
    }

    private static Task<int> HandleAsync(SqliteHost host) =>
        host.Services.GetRequiredService<EventHandlers>().RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

    private const string Tags = "entries WHERE type = 'tag'";
    private const string Jobs = "job_runs WHERE job = 'test.note-job'";

    [Fact]
    public async Task An_operation_run_by_a_handler_that_has_written_joins_the_handlers_transaction()
    {
        var probe = new NoteProbe();
        await using var host = await HandlerHostAsync(probe);
        var seen = -1L;
        probe.Then = async (context, ct) =>
        {
            await context.ExecuteAsync(Tag("From a handler"), ct, context.IdempotencyKey);
            seen = await Task.Run(() => host.CountAsync(Tags), ct);
        };
        await host.PageAsync("one");

        var handled = await HandleAsync(host);
        Assert.Null(await host.HandlerErrorAsync());
        Assert.Equal(1, handled);

        // Committed with the handler's own transaction, not before it as on Postgres.
        Assert.Equal(0, seen);
        Assert.Equal(1, await host.CountAsync(Tags));
        Assert.Equal(2, await host.CountAsync(Jobs));
        Assert.Equal(0, await HandleAsync(host));
    }

    [Fact]
    public async Task A_handler_that_fails_after_its_operation_leaves_nothing_and_the_retry_does_it_once()
    {
        var probe = new NoteProbe();
        await using var host = await HandlerHostAsync(probe);
        probe.Then = async (context, ct) =>
        {
            await context.ExecuteAsync(Tag("From a handler"), ct, context.IdempotencyKey);
            throw new InvalidOperationException("after the operation");
        };
        await host.PageAsync("one");

        Assert.Equal(0, await HandleAsync(host));
        Assert.Equal(0, await host.CountAsync(Tags));
        Assert.Equal(1, await host.CountAsync(Jobs));
        Assert.Equal(1, await host.CountAsync("handler_failures WHERE state = 'retrying'"));

        probe.Then = (context, ct) => context.ExecuteAsync(Tag("From a handler"), ct, context.IdempotencyKey);
        await using (var session = await host.Storage.BeginAsync(Ct))
        {
            await ((SqliteSession)session).BecomeWriterAsync(Ct);
            ((SqliteSession)session).Db.Execute("UPDATE handler_failures SET next_attempt_at = first_failed_at");
            await session.CommitAsync(Ct);
        }
        Assert.Equal(1, await HandleAsync(host));
        Assert.Equal(1, await host.CountAsync(Tags));
        Assert.Equal(2, await host.CountAsync(Jobs));
    }

    [Fact]
    public async Task A_refused_operation_inside_a_handler_undoes_itself_and_not_the_handler()
    {
        var probe = new NoteProbe();
        await using var host = await HandlerHostAsync(probe);
        var page = await host.PageAsync("one");
        await host.PageAsync("two");
        probe.Then = async (context, ct) =>
        {
            // Creates a page and then can't publish it: the address is taken.
            await context.ExecuteAsync(new UpdateEntry { Entry = page, Set = new JsonObject { ["slug"] = "two" } }, ct, context.IdempotencyKey + "a");
            await Assert.ThrowsAsync<ProblemException>(() => context.ExecuteAsync(new PublishEntry { Entry = page }, ct, context.IdempotencyKey + "b"));
        };

        var handled = await HandleAsync(host);
        Assert.Null(await host.HandlerErrorAsync());
        Assert.True(handled >= 2);
        Assert.Equal(await host.CountAsync("events WHERE type = 'entry.published'"), await host.CountAsync(Jobs));
        Assert.Equal("one", await host.HeadingAsync("/one"));
        Assert.Equal("two", await host.HeadingAsync("/two"));
    }

    [Fact]
    public async Task Two_pages_swap_addresses_in_one_changeset()
    {
        await using var host = await SqliteHost.StartAsync();
        var (one, two) = (await host.PageAsync("one"), await host.PageAsync("two"));
        var changeset = (await host.RunAsync(new CreateChangeset { Title = "Swap" })).Id;
        await host.RunAsync(new UpdateEntry { Entry = one, Changeset = changeset, Set = new JsonObject { ["slug"] = "two" } });
        await host.RunAsync(new UpdateEntry { Entry = two, Changeset = changeset, Set = new JsonObject { ["slug"] = "one" } });

        await host.RunAsync(new PublishChangeset { Changeset = changeset });

        Assert.Equal("two", await host.HeadingAsync("/one"));
        Assert.Equal("one", await host.HeadingAsync("/two"));
    }

    [Fact]
    public async Task Two_routes_with_one_path_are_refused_at_commit()
    {
        await using var host = await SqliteHost.StartAsync();
        await host.PageAsync("one");
        var two = await host.PageAsync("two");

        await using (var session = await host.Storage.BeginAsync(Ct))
        {
            await ((SqliteSession)session).BecomeWriterAsync(Ct);
            Assert.True(((SqliteSession)session).Db.Execute("UPDATE routes SET path = '/one' WHERE entry_id = $1 AND kind = 'canonical' AND locale = 'en'", Sql.Uuid(two)) > 0);
            var problem = await Assert.ThrowsAsync<ProblemException>(async () => await session.CommitAsync(Ct));
            Assert.Contains("took this path", problem.Message, StringComparison.Ordinal);
        }
        Assert.Equal("two", await host.HeadingAsync("/two"));
    }

    [Fact]
    public async Task Siblings_swap_sort_keys_and_two_with_one_key_are_refused_at_commit()
    {
        await using var host = await SqliteHost.StartAsync();
        var parent = await host.PageAsync("parent");
        var (one, two) = (await host.PageAsync("one", parent), await host.PageAsync("two", parent));

        await using (var session = await host.Storage.BeginAsync(Ct))
        {
            await session.Content.LockEntriesAsync([one, two], Ct);
            var (a, b) = ((await session.Content.GetPlacementAsync(one, Ct))!, (await session.Content.GetPlacementAsync(two, Ct))!);
            await session.Content.UpsertPlacementAsync(a with { SortKey = b.SortKey }, Ct);
            await session.Content.UpsertPlacementAsync(b with { SortKey = a.SortKey }, Ct);
            await session.CommitAsync(Ct);
        }
        await using (var session = await host.Storage.BeginAsync(Ct))
        {
            await session.Content.LockEntriesAsync([one, two], Ct);
            var (a, b) = ((await session.Content.GetPlacementAsync(one, Ct))!, (await session.Content.GetPlacementAsync(two, Ct))!);
            Assert.True(string.CompareOrdinal(a.SortKey, b.SortKey) > 0);
            await session.Content.UpsertPlacementAsync(a with { SortKey = b.SortKey }, Ct);
            await Assert.ThrowsAsync<ProblemException>(async () => await session.CommitAsync(Ct));
        }
        Assert.Equal(0, await host.CountAsync("placements p JOIN placements o ON o.parent_id = p.parent_id AND o.sort_key = p.sort_key AND o.entry_id <> p.entry_id"));
    }

    [Fact]
    public async Task Readers_neither_wait_for_a_writer_nor_see_its_work_before_it_commits()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        await using var snapshot = await host.Storage.BeginReadAsync(Ct);
        long InSnapshot() => ((SqliteSession)snapshot).Db.List("SELECT count(*) FROM published_documents WHERE doc LIKE '%changed%'", r => r.GetInt64(0))[0];
        Assert.Equal(0, InSnapshot());

        await using (var writer = await host.Storage.BeginAsync(Ct))
        {
            await writer.Content.LockEntryAsync(page, Ct);
            ((SqliteSession)writer).Db.Execute("UPDATE published_documents SET doc = json_set(doc, '$.fields.heading', 'changed') WHERE entry_id = $1", Sql.Uuid(page));
            var reads = Enumerable.Range(0, 64).Select(_ => Task.Run(() => host.HeadingAsync("/one"), Ct));
            Assert.All(await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(10), Ct), heading => Assert.Equal("one", heading));
            await writer.CommitAsync(Ct);
        }

        Assert.Equal(0, InSnapshot());
        Assert.Equal(1, await host.CountAsync("published_documents WHERE doc LIKE '%changed%'"));
    }

    [Fact]
    public async Task Writers_at_once_take_turns_and_none_is_refused()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        var writes = Enumerable.Range(0, 60).Select(i => Task.Run(async () =>
        {
            await host.RunAsync<EntryWriteResult>(i % 2 == 0 ? new UpdateEntry { Entry = page, Set = new JsonObject { ["summary"] = $"Summary {i}" } } : Tag($"Tag {i}"));
            await host.HeadingAsync("/one");
        }, Ct));
        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(30, await host.CountAsync(Tags));
    }

    [Fact]
    public async Task Writers_waiting_their_turn_keep_neither_the_writer_nor_readers_from_a_connection()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Begun before the writer's session, so that they aren't inside it; more of them than there are connections.
        var waiting = Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
        {
            await started.Task;
            await host.RunAsync(Tag($"Tag {i}"));
        }, Ct)).ToList();

        await using (var writer = await host.Storage.BeginAsync(Ct))
        {
            await writer.Content.LockEntryAsync(page, Ct);
            started.SetResult();
            await Task.Delay(500, Ct);
            Assert.Equal("one", await host.HeadingAsync("/one").WaitAsync(TimeSpan.FromSeconds(5), Ct));
            await using (var inner = await host.Storage.BeginAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct))
            {
                await inner.Content.LockEntryAsync(page, Ct);
                await inner.CommitAsync(Ct);
            }
            await writer.CommitAsync(Ct);
        }
        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(40, await host.CountAsync(Tags));
    }

    [Fact]
    public async Task A_session_with_one_inside_it_still_open_is_not_committed()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        await using (var outer = await host.Storage.BeginAsync(Ct))
        {
            await outer.Content.LockEntryAsync(page, Ct);
            await using var first = await host.Storage.BeginAsync(Ct);
            await first.Content.LockEntryAsync(page, Ct);
            await using var second = await host.Storage.BeginAsync(Ct);
            await second.Content.LockEntryAsync(page, Ct);
            ((SqliteSession)second).Db.Execute("DELETE FROM published_documents");

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await outer.CommitAsync(Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await first.CommitAsync(Ct));
            // Rolling back the first undoes the second, which then can neither write nor commit.
            await first.RollbackAsync(Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await second.Content.LockEntryAsync(page, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await second.CommitAsync(Ct));
            await outer.CommitAsync(Ct);
        }
        Assert.Equal("one", await host.HeadingAsync("/one"));
        await host.RunAsync(new PublishEntry { Entry = page }).WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task An_entry_lock_after_the_first_write_is_refused()
    {
        await using var host = await SqliteHost.StartAsync();
        var (one, two) = (await host.PageAsync("one"), await host.PageAsync("two"));
        await using var session = await host.Storage.BeginAsync(Ct);
        await session.Content.LockEntryAsync(one, Ct);
        await session.Content.NextRevisionAsync(one, Ct);
        await session.Content.LockEntryAsync(one, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.Content.LockEntryAsync(two, Ct));
    }

    [Fact]
    public async Task A_session_that_is_not_committed_leaves_nothing_and_lets_the_next_writer_in()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("one");
        await using (var session = await host.Storage.BeginAsync(Ct))
        {
            await session.Content.LockEntryAsync(page, Ct);
            ((SqliteSession)session).Db.Execute("DELETE FROM published_documents");
        }

        Assert.Equal("one", await host.HeadingAsync("/one"));
        await host.RunAsync(new UpdateEntry { Entry = page, Set = new JsonObject { ["heading"] = "after" } }).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await host.RunAsync(new PublishEntry { Entry = page });
        Assert.Equal("after", await host.HeadingAsync("/one"));
    }

    [Fact]
    public async Task What_a_handlers_operations_wrote_is_there_for_the_next_ones()
    {
        var probe = new NoteProbe();
        await using var host = await HandlerHostAsync(probe);
        string? label = null;
        var ids = new List<Guid>();
        probe.Then = async (context, ct) =>
        {
            var created = await context.ExecuteAsync(Tag("From a handler"), ct, context.IdempotencyKey);
            label = (string?)(await context.ExecuteAsync(new GetEntry { Entry = new EntryRef(created.Entry.Id) }, ct)).Fields["label"];
            // Asked again with the same key, it answers what it did.
            ids.Add(created.Entry.Id);
            ids.Add((await context.ExecuteAsync(Tag("From a handler"), ct, context.IdempotencyKey)).Entry.Id);
        };
        await host.PageAsync("one");

        var handled = await HandleAsync(host);
        Assert.Null(await host.HandlerErrorAsync());
        Assert.Equal(1, handled);
        Assert.Equal("From a handler", label);
        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(1, await host.CountAsync(Tags));
    }

    [Fact]
    public async Task A_read_session_inside_a_writers_reads_what_that_one_wrote_and_one_beside_it_does_not()
    {
        await using var host = await SqliteHost.StartAsync();
        const string pages = "SELECT count(*) FROM published_documents";
        static long Count(IStorageSession session) => ((SqliteSession)session).Read(db => db.Number(pages), Ct);

        await using var beside = await host.Storage.BeginReadAsync(Ct);
        var before = Count(beside);
        Assert.True(before > 0);
        await using (var writer = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await writer.BecomeWriterAsync(Ct);
            writer.Write(db => db.Execute("DELETE FROM published_documents"));
            await using (var inside = await host.Storage.BeginReadAsync(Ct))
            {
                Assert.Equal(0, Count(inside));
                await inside.CommitAsync(Ct);
            }
            // The Query API's reads are all of what is committed, wherever they are made.
            await using (var query = await host.Storage.BeginQueryReadAsync(Ct))
            {
                Assert.Equal(before, Count(query));
            }
            Assert.Equal(before, Count(beside));
            await writer.RollbackAsync(Ct);
        }
        await using var after = await host.Storage.BeginReadAsync(Ct);
        Assert.Equal(before, Count(after));
    }

    [Fact]
    public async Task A_commit_that_was_given_up_commits_nothing()
    {
        await using var host = await SqliteHost.StartAsync();
        await using (var session = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await session.BecomeWriterAsync(Ct);
            session.Write(db => db.Execute("DELETE FROM published_documents"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await session.CommitAsync(new CancellationToken(canceled: true)));
        }
        Assert.Equal("home", await host.HeadingAsync("/"));
    }

    [Fact]
    public async Task A_read_with_a_token_does_not_wait_for_a_writer_to_note_the_tokens_use()
    {
        await using var host = await SqliteHost.StartAsync();
        var token = (await host.RunAsync(new Aronia.Operations.Tokens.CreateToken { Kind = "read", Name = "site", Site = "main" })).Secret;
        async Task ReadAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/query/v1/sites/main/resolve?path=/", UriKind.Relative));
            request.Headers.Authorization = new("Bearer", token);
            using var response = await host.Query.SendAsync(request, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        }
        Task reading;
        await using (var writer = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await writer.BecomeWriterAsync(Ct);
            using (ExecutionContext.SuppressFlow())
            {
                reading = Task.Run(ReadAsync, Ct);
            }
            await reading;
            await writer.RollbackAsync(Ct);
        }
        Assert.Equal(0, await host.CountAsync("api_tokens WHERE last_used_at IS NOT NULL"));
    }
}
