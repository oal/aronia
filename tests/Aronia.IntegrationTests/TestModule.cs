using System.Text.Json;
using System.Text.Json.Serialization;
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

    /// <summary>Fails after queueing (the operation rolls back).</summary>
    public bool? FailAfter { get; init; }
}

public sealed record EchoResult(string Message, string Actor, bool DryRun, Guid? Run = null);

internal sealed class EchoHandler : IOperationHandler<Echo, EchoResult>
{
    public async ValueTask<EchoResult> Handle(Echo op, OperationContext ctx, CancellationToken ct)
    {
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

/// <summary>The test module's catalog: the generator fills in Descriptors and AddHandlers.</summary>
[OperationCatalog]
public static partial class TestModuleOperations;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Echo))]
[JsonSerializable(typeof(EchoResult))]
public sealed partial class TestModuleJsonContext : JsonSerializerContext;
