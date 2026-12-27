using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Problems;

namespace Aronia.IntegrationTests;

/// <summary>A module's operation (docs/spec/10-platform.md#modules): defined like Aronia's own, with its own catalog and JSON contract.</summary>
[Operation("testModule.echo", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Echo a message back, counting the entries it was run beside (a module operation for the tests).")]
[HttpEndpoint("POST", "test-module/echo")]
[McpTool("echo_message", Description = "Echo a message back (a module tool, for tests).")]
[OperationExample("Echo hello", """{ "message": "Hello" }""")]
[OperationReasons(UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Echo : IOperation<EchoResult>
{
    public required string Message { get; init; }

    public int? Times { get; init; }

    /// <summary>Queues a run of <c>test.notify</c> for this entry through the operation's job queue (a host with that job).</summary>
    public Guid? Notify { get; init; }

    /// <summary>Emits one of the test module's event types: <c>submitted</c>, <c>draft</c> or <c>unregistered</c> (which fails).</summary>
    public string? Emit { get; init; }

    /// <summary>A raw payload for the emitted event (for tests of consumers with reserved names of any kind).</summary>
    public JsonObject? Payload { get; init; }

    /// <summary>A raw JSON element payload, for tests that need duplicate properties in one JSON object.</summary>
    public JsonElement? Element { get; init; }

    /// <summary>Fails after emitting (the operation rolls back, so the event isn't written).</summary>
    public bool? FailAfterEmit { get; init; }

    /// <summary>Fails after queueing (the operation rolls back).</summary>
    public bool? FailAfter { get; init; }
}

public sealed record EchoResult(string Message, string Actor, bool DryRun, Guid? Run = null);

/// <summary>The test module's event types: registered with <c>cms.AddEventTypes</c> (an audit type and a draft one).</summary>
public static class TestModuleEvents
{
    public static readonly EventType Submitted = new("testmodule.submitted", EventRetention.Audit);

    public static readonly EventType DraftNote = new("testmodule.draftNote", EventRetention.Draft);

    /// <summary>A type the module emits without registering it: emitting it fails.</summary>
    public static readonly EventType Unregistered = new("testmodule.unregistered", EventRetention.Audit);

    public static readonly ModuleEventType[] Registered =
    [
        new(Submitted, new EventTypeLabel("Test module submitted", "Testmodul sendt")),
        new(DraftNote, new EventTypeLabel("Test module draft note", "Testmodul utkast")),
    ];
}

/// <summary>The payload of the test module's event types, serialised with its own source-generated context.</summary>
public sealed record TestModuleEventPayload(string Message);

internal sealed class EchoHandler : IOperationHandler<Echo, EchoResult>
{
    public async ValueTask<EchoResult> Handle(Echo op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Emit is { } emit)
        {
            var type = emit switch
            {
                "submitted" => TestModuleEvents.Submitted,
                "draft" => TestModuleEvents.DraftNote,
                "unregistered" => TestModuleEvents.Unregistered,
                _ => throw Fail.Usage(UsageReason.BadInput, $"'{emit}' isn't one of submitted, draft or unregistered."),
            };
            if (op.Element is { } element)
            {
                ctx.Emit(type, null, element, Aronia.Json.AroniaJson.Context.JsonElement);
            }
            else if (op.Payload is { } raw)
            {
                ctx.Emit(type, null, raw, Aronia.Json.AroniaJson.Context.JsonObject);
            }
            else
            {
                ctx.Emit(type, null, new TestModuleEventPayload(op.Message), TestModuleJsonContext.Default.TestModuleEventPayload);
            }
            if (op.FailAfterEmit == true)
            {
                throw Fail.Usage(UsageReason.BadInput, "Failing after emitting, as asked.");
            }
        }
        Guid? run = null;
        if (op.Notify is { } entry)
        {
            run = (await ctx.Jobs.QueueAsync<NotifyJob, NotifyInput>(new(entry, "echo"), new Jobs.JobQueueOptions { Key = $"echo:{entry}" }, ct)).Run;
        }
        if (op.FailAfter == true)
        {
            throw Fail.Usage(UsageReason.BadInput, "Failing after queueing, as asked.");
        }
        return new EchoResult(string.Concat(Enumerable.Repeat(op.Message, Math.Clamp(op.Times ?? 1, 1, 10))), ctx.Actor.Id, ctx.DryRun, run);
    }
}

/// <summary>
/// A module's tool for the admin assistant that takes no changeset (docs/spec/08-agents.md#its-tools): it keeps a word of
/// its own, and, when told to, misbehaves as a module's could (writes content to the shared draft, or breaks).
/// </summary>
[Operation("testModule.remember", Effect = Effect.Write, Scope = Scopes.ContentWrite, Summary = "Remember a word (a module operation for the assistant's tests).")]
[HttpEndpoint("POST", "test-module/remember")]
[McpTool("remember_word", Assistant = true, Description = "Remember a word (a module tool, for tests).")]
[OperationExample("Remember hello", """{ "word": "hello" }""")]
[OperationReasons(UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Remember : IOperation<RememberResult>
{
    public required string Word { get; init; }

    /// <summary>Writes the word as this article's heading, where it has no business to: <c>shared</c> or a changeset's id.</summary>
    public string? Into { get; init; }

    public Guid? Entry { get; init; }

    /// <summary>Breaks with something that isn't a problem.</summary>
    public bool? Break { get; init; }
}

public sealed record RememberResult(string Word);

internal sealed class RememberHandler(IServiceProvider services) : IOperationHandler<Remember, RememberResult>
{
    public async ValueTask<RememberResult> Handle(Remember op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Break == true)
        {
            throw new InvalidOperationException("Broken, as asked.");
        }
        if (op.Entry is { } entry)
        {
            // As a module may: the core's own operation, as this one's actor.
            await services.GetRequiredService<OperationExecutor>().ExecuteAsync(new Operations.Entries.UpdateEntry
            {
                Entry = new(entry), Locale = "en", Set = new() { ["heading"] = op.Word },
                Target = op.Into == "shared" ? "shared" : null, Changeset = Guid.TryParse(op.Into, out var changeset) ? changeset : null,
            }, new ExecutionOptions(ctx.Actor, ctx.DryRun), ct);
        }
        return new RememberResult(op.Word);
    }
}

/// <summary>A module's tool that reaches outside the host, for the assistant: a person confirms it.</summary>
[Operation("testModule.announce", Effect = Effect.External, Scope = Scopes.ContentWrite, Summary = "Announce a word outside (a module operation for the assistant's tests).")]
[HttpEndpoint("POST", "test-module/announce")]
[McpTool("announce_word", Assistant = true, Description = "Announce a word outside (a module tool, for tests).")]
[OperationExample("Announce hello", """{ "word": "hello" }""")]
[OperationReasons(UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Announce : IOperation<RememberResult>
{
    public required string Word { get; init; }

    /// <summary>Acts, then breaks with something that isn't a problem (after the claim).</summary>
    public bool? Fail { get; init; }

    /// <summary>Acts, then breaks the first time with something that isn't a problem (after the claim).</summary>
    public bool? FailOnce { get; init; }

    /// <summary>Decides by what it read to run again from the start this many times, as the executor's own retry.</summary>
    public int? RunAgain { get; init; }

    /// <summary>Meets the database's transient failure (a deadlock on Postgres, a locked database on SQLite) after announcing.</summary>
    public bool? Transient { get; init; }

    /// <summary>Waits for the call's cancellation before acting.</summary>
    public bool? Wait { get; init; }
}

internal sealed class AnnounceHandler : IOperationHandler<Announce, RememberResult>
{
    /// <summary>What was announced, for tests: words are unique per test.</summary>
    public static System.Collections.Concurrent.ConcurrentQueue<string> Announced { get; } = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Runs = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Failures = new();

    /// <summary>Completed when a waiting call has reached its wait.</summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> Waiters { get; } = new();

    public async ValueTask<RememberResult> Handle(Announce op, OperationContext ctx, CancellationToken ct)
    {
        if (!ctx.DryRun)
        {
            if (op.Wait == true)
            {
                Waiters.GetOrAdd(op.Word, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            Announced.Enqueue(op.Word);
            if (op.RunAgain is { } times && Runs.AddOrUpdate(op.Word, 1, (_, n) => n + 1) <= times)
            {
                throw new ProblemException(Fail.Usage(UsageReason.BadInput, "Asking to run again, as asked.").Problem) { RunAgain = true };
            }
            if (op.Transient == true)
            {
                throw Aronia.TestStorage.TestDb.TransientFailure();
            }
            if (op.Fail == true || (op.FailOnce == true && Failures.AddOrUpdate(op.Word, 1, (_, n) => n + 1) == 1))
            {
                throw new InvalidOperationException("Failed after announcing, as asked.");
            }
        }
        return new RememberResult(op.Word);
    }
}

/// <summary>An operation only people and the site's own code may run (docs/spec/08-agents.md, issue 833): agents, the assistant and both MCP servers are refused.</summary>
[Operation("testModule.onlyPeople", Effect = Effect.Destructive, Scope = Scopes.ContentWrite, NoAgents = true,
    Summary = "An operation only people and the site's own code may run (a module operation for the tests).")]
[HttpEndpoint("POST", "test-module/only-people")]
[McpTool("only_people", Assistant = true, Description = "An operation only people may run (a module tool, for tests).")]
[OperationExample("Run it", """{ "word": "hello" }""")]
[OperationReasons(RefusedReason.AgentNotAllowed, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OnlyPeople : IOperation<RememberResult>
{
    public string? Word { get; init; }
}

internal sealed class OnlyPeopleHandler : IOperationHandler<OnlyPeople, RememberResult>
{
    public ValueTask<RememberResult> Handle(OnlyPeople op, OperationContext ctx, CancellationToken ct) =>
        ValueTask.FromResult(new RememberResult(op.Word ?? ctx.Actor.Id));
}

/// <summary>An operation that needs the explicit form-submissions permission and its scope (issue 833).</summary>
[Operation("testModule.readSubmissions", Effect = Effect.Read, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "An operation that needs forms.readSubmissions (a module operation for the tests).")]
[HttpEndpoint("GET", "test-module/read-submissions")]
[OperationExample("Read submissions", """{ "word": "hello" }""")]
[OperationReasons(RefusedReason.AgentNotAllowed, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReadSubmissions : IOperation<RememberResult>
{
    public string? Word { get; init; }
}

internal sealed class ReadSubmissionsHandler : IOperationHandler<ReadSubmissions, RememberResult>
{
    public ValueTask<RememberResult> Handle(ReadSubmissions op, OperationContext ctx, CancellationToken ct) =>
        ValueTask.FromResult(new RememberResult(op.Word ?? ctx.Actor.Id));
}

/// <summary>The test module's catalog: the generator fills in Descriptors and AddHandlers.</summary>
[OperationCatalog]
public static partial class TestModuleOperations;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Echo))]
[JsonSerializable(typeof(EchoResult))]
[JsonSerializable(typeof(Remember))]
[JsonSerializable(typeof(RememberResult))]
[JsonSerializable(typeof(Announce))]
[JsonSerializable(typeof(OnlyPeople))]
[JsonSerializable(typeof(ReadSubmissions))]
[JsonSerializable(typeof(TestModuleEventPayload))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class TestModuleJsonContext : JsonSerializerContext;
