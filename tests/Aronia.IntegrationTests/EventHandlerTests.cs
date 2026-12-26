using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>What the test handlers and jobs saw, and switches that make them fail (one per host: a singleton).</summary>
public sealed class HandlerProbe
{
    public ConcurrentQueue<(string Handler, Guid Event, string Type)> Calls { get; } = new();

    public ConcurrentQueue<NotifyInput?> Notified { get; } = new();

    /// <summary>Entries whose events the failing handler throws on.</summary>
    public ConcurrentDictionary<Guid, bool> FailOn { get; } = new();

    /// <summary>Entries the kind-filter test handlers handled.</summary>
    public ConcurrentQueue<(string Handler, Guid? Entry)> HandledEntries { get; } = new();

    /// <summary>Cancelled by the queueing handler right after it queued: the process "dies" between handling and commit.</summary>
    public CancellationTokenSource? CrashAfterQueueing { get; set; }

    public int CallsOf(string handler) => Calls.Count(c => c.Handler == handler);
}

public sealed record NotifyInput(Guid Entry, string? Note = null, IReadOnlyList<Guid>? Related = null);

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(NotifyInput))]
public sealed partial class HandlerTestJson : JsonSerializerContext;

/// <summary>A job with typed input: what an event handler queues.</summary>
public sealed class NotifyJob(HandlerProbe probe) : IJob<NotifyInput>
{
    public static JobDefinition Definition => new("test.notify", null) { Description = "Records its input." };

    public static JsonTypeInfo<NotifyInput> InputType => HandlerTestJson.Default.NotifyInput;

    public Task<JsonNode?> RunAsync(JobContext context, NotifyInput? input, CancellationToken cancellationToken)
    {
        probe.Notified.Enqueue(input);
        return Task.FromResult<JsonNode?>(new JsonObject { ["entry"] = input?.Entry.ToString() });
    }
}

/// <summary>A job with optional input and a schedule.</summary>
public sealed class DigestJob(HandlerProbe probe) : IJob<NotifyInput>
{
    public static JobDefinition Definition => new("test.digest", "1d") { InputOptional = true };

    public static JsonTypeInfo<NotifyInput> InputType => HandlerTestJson.Default.NotifyInput;

    public Task<JsonNode?> RunAsync(JobContext context, NotifyInput? input, CancellationToken cancellationToken)
    {
        probe.Notified.Enqueue(input);
        return Task.FromResult<JsonNode?>(null);
    }
}

/// <summary>The handler the roadmap's "done when" names: on an article's publish, queue a job with input.</summary>
public sealed class QueueOnPublish(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.queue", ["entry.published"]) { Types = ["article"] };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((Definition.Name, e.Event.Id, e.Event.Type));
        var published = e.Payload<EntryPublishedPayload>();
        await context.Jobs.QueueAsync<NotifyJob, NotifyInput>(new(e.Event.EntryId!.Value, published.Type), ct: cancellationToken);
        // The test's crash: the host stops after the handler's writes, before the commit that moves the cursor.
        if (probe.CrashAfterQueueing is { } crash)
        {
            probe.CrashAfterQueueing = null;
            await crash.CancelAsync();
        }
    }
}

/// <summary>Fails on the entries the probe names; records the rest.</summary>
public sealed class FailingHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.failing", ["entry.published"]) { MaxAttempts = 2 };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        if (probe.FailOn.ContainsKey(e.Event.EntryId ?? Guid.Empty))
        {
            // With a NUL and half a surrogate pair, which Postgres' text doesn't take as they are.
            throw new InvalidOperationException($"cannot handle {e.Event.EntryId}: a\0b\uD83D");
        }
        probe.Calls.Enqueue((Definition.Name, e.Event.Id, e.Event.Type));
        return Task.CompletedTask;
    }
}

/// <summary>Fails on what the probe says, under one name, for any publish: what <see cref="NarrowedHandler"/> was before a deploy.</summary>
public sealed class WideHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.narrowed", ["entry.published"]);

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) =>
        probe.FailOn.ContainsKey(e.Event.EntryId ?? Guid.Empty) ? throw new InvalidOperationException("Not this one.") : Task.CompletedTask;
}

/// <summary>The same handler after a deploy that narrowed its filter to articles.</summary>
public sealed class NarrowedHandler : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.narrowed", ["entry.published"]) { Types = ["article"] };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Takes every event, so its cursor never moves past one it doesn't want.</summary>
public sealed class EveryEventHandler : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.every", ["*"]);

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Blocks on what it fails on, in strict order.</summary>
public sealed class BlockingHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.blocking", ["entry.published"]) { OnFailure = HandlerFailureMode.Block, MaxAttempts = 1 };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        if (probe.FailOn.ContainsKey(e.Event.EntryId ?? Guid.Empty))
        {
            throw new InvalidOperationException("blocked");
        }
        probe.Calls.Enqueue((Definition.Name, e.Event.Id, e.Event.Type));
        return Task.CompletedTask;
    }
}

/// <summary>Changes content through an operation as itself: on every created author, another one (which it must not see).</summary>
public sealed class EchoingHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.echo", ["entry.*"]) { Types = ["author"], MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((Definition.Name, e.Event.Id, e.Event.Type));
        if (e.Event.Type == "entry.created")
        {
            await context.ExecuteAsync(new CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Echo" } }, cancellationToken, context.IdempotencyKey);
        }
    }
}

/// <summary>Too slow: ignores its token and outlasts its timeout.</summary>
public sealed class SlowHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.slow", ["entry.published"]) { Types = ["author"], Timeout = TimeSpan.FromMilliseconds(300), MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((Definition.Name, e.Event.Id, e.Event.Type));
        await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
    }
}

/// <summary>A backfill: starts at the beginning of the log.</summary>
public sealed class BackfillHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.backfill", ["entry.created"]) { StartAt = HandlerStart.Beginning };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((Definition.Name, e.Event.Id, e.Event.Type));
        return Task.CompletedTask;
    }
}

/// <summary>Gets only page publishes, whatever the page type is called.</summary>
public sealed class PageKindHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.pageKind", ["entry.published"]) { Kinds = ["page"] };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.HandledEntries.Enqueue((Definition.Name, e.Event.EntryId));
        return Task.CompletedTask;
    }
}

/// <summary>Kinds and types together narrow: only article publishes (a page type).</summary>
public sealed class ArticlePageHandler(HandlerProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.articlePage", ["entry.published"]) { Kinds = ["page"], Types = ["article"] };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        probe.HandledEntries.Enqueue((Definition.Name, e.Event.EntryId));
        return Task.CompletedTask;
    }
}

/// <summary>A type filter the model doesn't have (and an earlier type name it does), for the startup warning.</summary>
public sealed class MissingTypeHandler : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.missingType", ["entry.published"]) { Types = ["missing", "missing", "label", "article"] };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// M18-A's event handlers and jobs with input (docs/spec/10-platform.md#event-handlers, ADR 0030): a handler's writes
/// (a queued job above all) commit with its cursor, so a crash between handling and commit queues nothing and the next
/// run queues it once; a failing event is retried, then parked while the handler and the others go on; a blocking
/// handler waits until someone skips; restored databases run neither handlers nor jobs until adopted; handlers act as
/// <c>system:{name}</c> under the grants configuration gives it and don't see their own events.
/// </summary>
public sealed class EventHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Action<Hosting.AroniaBuilder> handlers, IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddJob<NotifyJob, NotifyInput>().AddJob<DigestJob, NotifyInput>();
            cms.Services.AddSingleton<HandlerProbe>();
            handlers(cms);
        }, configuration: configuration);

    private static async Task<long> RunsOfAsync(AroniaTestHost host, string job) =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = $1", job);

    [Fact]
    public async Task A_handler_on_an_articles_publish_queues_a_job_with_input_exactly_once_across_a_crash_between_handling_and_commit()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<QueueOnPublish>());
        var handlers = host.Services.GetRequiredService<EventHandlers>();
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        var (_, article) = await Entries.DocsRootAsync(host);

        // The handler runs and queues, then the process "dies" before the commit: the queued run rolls back with the cursor.
        using (var crash = new CancellationTokenSource())
        {
            probe.CrashAfterQueueing = crash;
            await host.WaitForEventsAsync(Ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handlers.RunAsync(crash.Token));
        }
        Assert.Equal(1, probe.CallsOf("test.queue"));
        Assert.Equal(0, await RunsOfAsync(host, "test.notify"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));

        // The next run handles it again (at least once) and queues it once (exactly once), with its input.
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal(2, probe.CallsOf("test.queue"));
        Assert.Equal(1, await RunsOfAsync(host, "test.notify"));
        Assert.Equal("code", await Database.ScalarTextAsync(host, "SELECT trigger FROM aronia.job_runs WHERE job = 'test.notify'"));

        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        var notified = Assert.Single(probe.Notified);
        Assert.Equal(Guid.Parse(article), notified!.Entry);
        Assert.Equal("article", notified.Note);

        // Only the article's publish: the author's publish and the drafts don't match.
        Assert.All(probe.Calls, c => Assert.Equal("entry.published", c.Type));
        var list = (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json;
        var view = Assert.Single(list["items"]!.AsArray())!;
        Assert.Equal("test.queue", (string?)view["name"]);
        Assert.True((bool)view["declared"]!);
        Assert.Equal(0, (long)view["pending"]!);
        Assert.Equal("park", (string?)view["onFailure"]);
    }

    [Fact]
    public async Task A_retrying_event_the_handler_no_longer_matches_goes_when_it_is_passed()
    {
        var narrowed = false;
        var probe = new HandlerProbe();
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton(probe);
            _ = narrowed ? cms.AddEventHandler<NarrowedHandler>() : cms.AddEventHandler<WideHandler>();
        });
        var author = await Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Writer" } });
        probe.FailOn[Guid.Parse(author)] = true;
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures WHERE state = 'retrying'"));

        // The deploy, then an event the handler does match behind the one it doesn't any more.
        narrowed = true;
        host = await host.RestartAsync();
        await using var disposing = host;
        await Entries.DocsRootAsync(host);
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));
    }

    [Fact]
    public async Task Retrying_rows_left_behind_the_cursor_go_with_the_next_event_and_parked_and_replayed_ones_stay()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<EveryEventHandler>());
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        var now = host.Clock.GetUtcNow();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            foreach (var (state, position) in new[] { (HandlerFailureStates.Retrying, 1L), (HandlerFailureStates.Parked, 2L), (HandlerFailureStates.Replay, 3L) })
            {
                await session.Events.SaveHandlerFailureAsync(new HandlerFailureRow("test.every", Guid.CreateVersion7(), new EventCursor(0, position),
                    "entry.published", state, 1, "Earlier.", now, now, null, null), Ct);
            }
            await session.CommitAsync(Ct);
        }

        await Entries.DocsRootAsync(host);
        Assert.NotEqual(0, await host.RunEventHandlersAsync(cancellationToken: Ct));

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures WHERE state = 'retrying'"));
        // Both others stay: the replay's event isn't in the log, so it is parked too.
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures WHERE state = 'parked'"));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));
    }

    [Fact]
    public async Task A_throwing_handler_retries_then_parks_its_event_and_moves_on_while_the_others_keep_going_and_a_replay_handles_it()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<QueueOnPublish>().AddEventHandler<FailingHandler>());
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        var (author, root) = await Entries.DocsRootAsync(host);
        probe.FailOn[Guid.Parse(root)] = true;
        var second = await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Second", author, parent: root));

        await host.RunEventHandlersAsync(cancellationToken: Ct);
        // The failing handler handled the author's publish, then failed on the root and waits (order holds): the second
        // article isn't handled yet. The queueing handler went on with both articles.
        Assert.Equal(1, probe.CallsOf("test.failing"));
        Assert.Equal(2, probe.CallsOf("test.queue"));
        var failures = (await host.Authoring.GetJson("handlers/failures?handler=test.failing")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var failure = Assert.Single(failures)!;
        Assert.Equal("retrying", (string?)failure["state"]);
        Assert.Equal(1, (int)failure["attempts"]!);
        Assert.Contains($"cannot handle {root}: a\uFFFDb\uFFFD", (string?)failure["error"], StringComparison.Ordinal);
        var view = (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(h => (string?)h!["name"] == "test.failing")!;
        Assert.Equal("retrying", (string?)view["waitingOn"]!["state"]);

        // Before its backoff nothing happens; after it, the last attempt fails and the event is parked: the handler moves on.
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(1, probe.CallsOf("test.failing"));
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(2, probe.CallsOf("test.failing"));
        failure = Assert.Single((await host.Authoring.GetJson("handlers/failures?state=parked")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
        Assert.Equal(root, (string?)await Database.ScalarTextAsync(host, "SELECT entry_id::text FROM aronia.events WHERE id = $1", Guid.Parse((string)failure["event"]!)));
        Assert.Equal(2, (int)failure["attempts"]!);
        view = (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(h => (string?)h!["name"] == "test.failing")!;
        Assert.Equal(1, (int)view["parked"]!);
        Assert.Null(view["waitingOn"]);
        Assert.Equal(0, (long)view["pending"]!);
        Assert.Contains(probe.Calls, c => c.Handler == "test.failing" && c.Event.ToString() != (string?)failure["event"]);
        _ = second;

        // A replay handles it out of order once it works; its parked row goes with the commit.
        (await host.Authoring.PostJson("handlers/test.failing/replay", new JsonObject { ["event"] = Guid.NewGuid() })).Problem(HttpStatusCode.NotFound, "not_found", "handlerFailure");
        (await host.Authoring.PostJson("handlers/nope/replay")).Problem(HttpStatusCode.NotFound, "not_found", "handler");
        probe.FailOn.Clear();
        Assert.Equal(1, (int)(await host.Authoring.PostJson("handlers/test.failing/replay")).Expect(HttpStatusCode.OK).Json["replaying"]!);
        Assert.Equal(1, await host.RunEventHandlersAsync("test.failing", Ct));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures"));
        Assert.Equal(3, probe.CallsOf("test.failing"));
    }

    [Fact]
    public async Task A_blocking_handler_waits_on_its_failing_event_until_someone_skips_it_with_a_confirm_token()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<BlockingHandler>());
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        var (author, root) = await Entries.DocsRootAsync(host);
        probe.FailOn[Guid.Parse(root)] = true;
        await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Second", author, parent: root));

        await host.RunEventHandlersAsync(cancellationToken: Ct);
        for (var i = 0; i < 4; i++)
        {
            host.Clock.Advance(TimeSpan.FromHours(1));
            await host.RunEventHandlersAsync(cancellationToken: Ct);
        }
        // Past its one attempt it still waits (blocking): only the author's publish was handled.
        Assert.Equal(1, probe.CallsOf("test.blocking"));
        var failure = Assert.Single((await host.Authoring.GetJson("handlers/failures")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
        Assert.Equal("retrying", (string?)failure["state"]);
        Assert.Equal(5, (int)failure["attempts"]!);

        // A row left behind the cursor before a move removed them goes with the skip too.
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var now = host.Clock.GetUtcNow();
            await session.Events.SaveHandlerFailureAsync(new HandlerFailureRow("test.blocking", Guid.CreateVersion7(), new EventCursor(0, 1),
                "entry.published", HandlerFailureStates.Retrying, 1, "Earlier.", now, now, null, null), Ct);
            await session.CommitAsync(Ct);
        }
        (await host.Authoring.PostJson("handlers/test.blocking/skip")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var skipped = (await host.Authoring.PostConfirmed("handlers/test.blocking/skip")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("parked", (string?)skipped["skipped"]!["state"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.handler_failures WHERE state = 'retrying'"));
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal(2, probe.CallsOf("test.blocking"));
        (await host.Authoring.PostConfirmed("handlers/test.blocking/skip")).Problem(HttpStatusCode.Conflict, "conflict", "handlerNotBlocked");
    }

    [Fact]
    public async Task A_restored_database_runs_neither_handlers_nor_jobs_until_it_is_adopted_which_moves_handlers_past_what_came_before()
    {
        var host = await StartAsync(cms => cms.AddEventHandler<QueueOnPublish>().AddEventHandler<FailingHandler>());
        try
        {
            var (author, root) = await Entries.DocsRootAsync(host);
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
            var probe = host.Services.GetRequiredService<HandlerProbe>();
            Assert.Single(probe.Notified);

            await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.CreateVersion7());
            host = await host.RestartAsync();
            var scheduler = host.Services.GetRequiredService<JobScheduler>();
            probe = host.Services.GetRequiredService<HandlerProbe>();
            await Entries.CreateAndPublishAsync(host, Entries.Article("restored", "Restored", author, parent: root));
            Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
            Assert.Empty(probe.Calls);
            Assert.True((bool)(await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["restored"]!);
            (await host.Authoring.PostJson("jobs/test.notify/run", new JsonObject { ["input"] = new JsonObject { ["entry"] = Guid.NewGuid() } })).Expect(HttpStatusCode.Accepted);
            Assert.Equal(0, await scheduler.RunPendingAsync(Ct));
            Assert.Empty(probe.Notified);

            // Adopting moves every outbound consumer past what came before: the publish in restored mode is never handled.
            (await host.Authoring.PostConfirmed("environment/adopt")).Expect(HttpStatusCode.OK);
            Assert.Null(await Database.ScalarTextAsync(host, "SELECT input::text FROM aronia.job_runs WHERE job = 'test.notify' AND trigger = 'manual'"));
            Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
            await Entries.CreateAndPublishAsync(host, Entries.Article("adopted", "Adopted", author, parent: root));
            Assert.Equal(2, await host.RunEventHandlersAsync(cancellationToken: Ct));
            await scheduler.RunPendingAsync(Ct);
            Assert.Single(probe.Notified);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_handler_changes_content_as_itself_under_its_grants_and_never_sees_its_own_events()
    {
        var grants = new Dictionary<string, string?> { ["Aronia:Access:Grants:echo:User"] = "system:test.echo", ["Aronia:Access:Grants:echo:Roles:0"] = "author" };
        await using (var host = await StartAsync(cms => cms.AddEventHandler<EchoingHandler>(), grants))
        {
            var probe = host.Services.GetRequiredService<HandlerProbe>();
            await Entries.CreateAsync(host, Entries.Author("Kari"));
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.created' AND actor->>'id' = 'system:test.echo'"));
            // Every event of Kari's author (created, draft saved, variant); never the echo's own.
            Assert.Equal(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type LIKE 'entry.%' AND actor->>'id' <> 'system:test.echo'"),
                probe.CallsOf("test.echo"));
            Assert.True(probe.CallsOf("test.echo") >= 2);
            Assert.Equal("system", await Database.ScalarTextAsync(host, "SELECT actor->>'kind' FROM aronia.events WHERE actor->>'id' = 'system:test.echo' LIMIT 1"));
        }

        // Without a grant it may only read: the write is refused and the event parked (one attempt).
        await using (var host = await StartAsync(cms => cms.AddEventHandler<EchoingHandler>()))
        {
            await Entries.CreateAsync(host, Entries.Author("Kari"));
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            var failure = Assert.Single((await host.Authoring.GetJson("handlers/failures")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
            Assert.Equal("parked", (string?)failure["state"]);
            Assert.Contains("ProblemException", (string?)failure["error"], StringComparison.Ordinal);
            Assert.Equal(1, await Database.CountEventsAsync(host, "operation.refused"));
        }
    }

    [Fact]
    public async Task A_handler_past_its_timeout_fails_with_a_message_that_says_to_queue_a_job()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<SlowHandler>());
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        var failure = Assert.Single((await host.Authoring.GetJson("handlers/failures")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
        Assert.Equal("parked", (string?)failure["state"]);
        Assert.Contains("took longer than its timeout", (string?)failure["error"], StringComparison.Ordinal);
        Assert.Contains("queue a job", (string?)failure["error"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_handler_starts_at_the_end_of_the_log_a_backfill_at_its_beginning_and_one_no_longer_declared_can_be_forgotten()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<QueueOnPublish>().AddEventHandler<BackfillHandler>());
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        await Entries.DocsRootAsync(host);
        // As if both were declared only now: the queueing handler starts after the articles, the backfill before them.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.consumers WHERE name LIKE 'handler:%'");
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<EventHandlers>().EnsureConsumersAsync(Ct);
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(0, probe.CallsOf("test.queue"));
        Assert.True(probe.CallsOf("test.backfill") >= 2);

        // A handler with a cursor that this host doesn't declare: listed as such until forgotten.
        await Database.ExecuteAsync(host, "INSERT INTO aronia.consumers (name, updated_at) VALUES ('handler:gone', now())");
        var gone = (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Single(h => (string?)h!["name"] == "gone")!;
        Assert.False((bool)gone["declared"]!);
        (await host.Authoring.PostJson("handlers/test.queue/forget")).Problem(HttpStatusCode.Conflict, "conflict", "handlerDeclared");
        var forgotten = (await host.Authoring.PostJson("handlers/gone/forget")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)forgotten["cursor"]!);
        (await host.Authoring.PostJson("handlers/gone/forget")).Problem(HttpStatusCode.NotFound, "not_found", "handler");
    }

    [Fact]
    public async Task Jobs_take_typed_input_checked_in_the_core_and_runs_queued_from_code_dedupe_by_key_wait_and_take_their_own_concurrency_key()
    {
        await using var host = await StartAsync(_ => { });
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        var detail = (await host.Authoring.GetJson("jobs/test.notify")).Expect(HttpStatusCode.OK).Json["job"]!;
        Assert.True((bool)detail["inputRequired"]!);
        Assert.NotNull(detail["inputSchema"]!["properties"]!["entry"]);
        Assert.False((bool)(await host.Authoring.GetJson("jobs/test.digest")).Expect(HttpStatusCode.OK).Json["job"]!["inputRequired"]!);

        // Refused in the core, with the schema's errors: none where it is required, the wrong shape, input for a job without.
        (await host.Authoring.PostJson("jobs/test.notify/run")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var wrong = (await host.Authoring.PostJson("jobs/test.notify/run", new JsonObject { ["input"] = new JsonObject { ["entry"] = "not a guid" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.StartsWith("/input", (string?)wrong["errors"]![0]!["pointer"], StringComparison.Ordinal);
        // It says when it lists only the first of many errors.
        Assert.DoesNotContain("Only the first", (string)wrong["detail"]!, StringComparison.Ordinal);
        var many = new JsonObject { ["entry"] = Guid.NewGuid(), ["related"] = new JsonArray([.. Enumerable.Range(0, 60).Select(i => (JsonNode)$"wrong {i}")]) };
        var capped = (await host.Authoring.PostJson("jobs/test.notify/run", new JsonObject { ["input"] = many })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(50, capped["errors"]!.AsArray().Count);
        Assert.EndsWith("Only the first 50 errors are listed.", (string)capped["detail"]!, StringComparison.Ordinal);
        (await host.Authoring.PostJson("jobs/retention.expired/run", new JsonObject { ["input"] = new JsonObject() })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        var entry = Guid.NewGuid();
        var run = (await host.Authoring.PostJson("jobs/test.notify/run", new JsonObject { ["input"] = new JsonObject { ["entry"] = entry, ["note"] = "by hand" } }))
            .Expect(HttpStatusCode.Accepted).Json;
        Assert.Equal("by hand", (string?)run["input"]!["note"]);
        await scheduler.RunPendingAsync(Ct);
        Assert.Equal(entry, Assert.Single(probe.Notified)!.Entry);

        // From code: a key dedupes while its run waits to start; NotBefore delays; the concurrency key is the run's.
        var queue = host.Services.GetRequiredService<IJobQueue>();
        var later = host.Clock.GetUtcNow().AddMinutes(10);
        var first = await queue.QueueAsync<NotifyJob, NotifyInput>(new(entry), new JobQueueOptions { Key = $"notify:{entry}", NotBefore = later, ConcurrencyKey = $"entry:{entry}" }, Ct);
        var again = await queue.QueueAsync<NotifyJob, NotifyInput>(new(entry), new JobQueueOptions { Key = $"notify:{entry}" }, Ct);
        Assert.False(first.Existing);
        Assert.True(again.Existing);
        Assert.Equal(first.Run, again.Run);
        Assert.Equal($"entry:{entry}", (string?)(await host.Authoring.GetJson($"jobs/runs/{first.Run}")).Expect(HttpStatusCode.OK).Json["concurrencyKey"]);
        Assert.Equal(0, await scheduler.RunPendingAsync(Ct));
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, await scheduler.RunPendingAsync(Ct));
        // Once it ran, the key queues a new run.
        Assert.False((await queue.QueueAsync<NotifyJob, NotifyInput>(new(entry), new JobQueueOptions { Key = $"notify:{entry}" }, Ct)).Existing);

        // A scheduled job with optional input runs without it.
        (await host.Authoring.PostJson("jobs/test.digest/run")).Expect(HttpStatusCode.Accepted);
        await scheduler.RunPendingAsync(Ct);
        Assert.Contains(probe.Notified, n => n is null);
    }

    [Fact]
    public async Task Several_runs_run_at_once_up_to_MaxConcurrent()
    {
        await using var host = await StartAsync(_ => { }, new Dictionary<string, string?> { ["Aronia:Jobs:MaxConcurrent"] = "3" });
        var queue = host.Services.GetRequiredService<IJobQueue>();
        for (var i = 0; i < 5; i++)
        {
            await queue.QueueAsync<NotifyJob, NotifyInput>(new(Guid.NewGuid()), new JobQueueOptions { ConcurrencyKey = $"k{i}" }, Ct);
        }
        Assert.Equal(3, host.Services.GetRequiredService<JobOptions>().MaxConcurrent);
        Assert.Equal(5, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));
        Assert.Equal(5, host.Services.GetRequiredService<HandlerProbe>().Notified.Count);
    }

    [Fact]
    public async Task Handlers_filter_by_kind_and_types_together_and_list_their_kinds()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<PageKindHandler>().AddEventHandler<ArticlePageHandler>());
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("story", "Story", author));
        await host.RunEventHandlersAsync(cancellationToken: Ct);

        var pageKind = probe.HandledEntries.Where(h => h.Handler == "test.pageKind").Select(h => h.Entry).ToList();
        Assert.Contains(Guid.Parse(page), pageKind);
        Assert.Contains(Guid.Parse(article), pageKind);
        Assert.DoesNotContain(Guid.Parse(author), pageKind);
        Assert.Equal([Guid.Parse(article)], probe.HandledEntries.Where(h => h.Handler == "test.articlePage").Select(h => h.Entry));
        var handlers = (await host.Authoring.GetJson("handlers")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(["page"], handlers.Single(h => (string?)h!["name"] == "test.pageKind")!["kinds"]!.AsArray().Select(k => (string?)k));
        Assert.Equal(["page"], handlers.Single(h => (string?)h!["name"] == "test.articlePage")!["kinds"]!.AsArray().Select(k => (string?)k));
    }

    [Fact]
    public async Task A_handler_with_kinds_gets_an_event_that_names_no_type()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<PageKindHandler>());
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Events.AppendAsync([new EventRecord(Guid.CreateVersion7(), "entry.published", EventRetention.Audit, null, null,
                new ActorRef(ActorKind.System, "system", null), new JsonObject(), [], host.Clock.GetUtcNow())], Ct);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Contains(probe.HandledEntries, h => h.Handler == "test.pageKind" && h.Entry is null);
    }

    [Fact]
    public async Task A_handler_with_kinds_matches_a_type_added_to_the_model_while_the_host_runs()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, RunningHostTests.Skip);
        await using var host = await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<HandlerProbe>();
            cms.AddEventHandler<PageKindHandler>();
        });
        var probe = host.Services.GetRequiredService<HandlerProbe>();
        await using var newer = await RunningHostTests.Versioned.StartAsync(host, "sha256:newer", m =>
        {
            var type = (JsonObject)SchemaPlanTests.Type(m, "landingPage").DeepClone();
            type["key"] = "lounge";
            type.Remove("renamedFrom");
            m["types"]!.AsArray().Add((JsonNode)type);
        });
        await RunningHostTests.FollowAsync(host);
        var body = Entries.LandingPage("lounge", site: "main");
        body["type"] = "lounge";
        var lounge = await Entries.CreateAndPublishAsync(newer, body);
        await host.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Contains(probe.HandledEntries, h => h.Handler == "test.pageKind" && h.Entry == Guid.Parse(lounge));
    }

    [Fact]
    public async Task A_handler_type_the_model_does_not_have_warns_once_at_startup()
    {
        // The first host of a model also starts one that makes its database template, which would warn too: let that be over.
        await (await StartAsync(cms => cms.AddEventHandler<MissingTypeHandler>())).DisposeAsync();
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(cms =>
        {
            cms.AddEventHandler<MissingTypeHandler>();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        });
        var warning = Assert.Single(logs.Entries, e => e.Category == typeof(EventHandlers).FullName && e.Message.Contains("test.missingType", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("missing", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("label", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("article", warning.Message, StringComparison.Ordinal);
    }
}
