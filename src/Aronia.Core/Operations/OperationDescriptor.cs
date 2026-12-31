using Microsoft.Extensions.DependencyInjection;

namespace Aronia.Operations;

public sealed record OperationMetadata(string Name, Effect Effect, string Scope, string Summary, bool Idempotent)
{
    /// <summary>Permissions beyond the scope's (<see cref="OperationAttribute.Permissions"/>).</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];

    public bool Destructive { get; init; }

    public bool LongRunning { get; init; }

    /// <summary>Only people and the site's own code may run it: an agent or the assistant is refused, and no tool server offers it.</summary>
    public bool NoAgents { get; init; }

    /// <summary>The most bytes of JSON its input may have, unless <see cref="MaxInputBytesSetting"/> says otherwise (<see cref="OperationLimits"/>).</summary>
    public int MaxInputBytes { get; init; } = InputSizes.Default;

    public string? MaxInputBytesSetting { get; init; }

    public IReadOnlyList<OperationExample> Examples { get; init; } = [];

    /// <summary>The operation's own problem reasons, as <c>code/reason</c> pairs.</summary>
    public IReadOnlyList<Problems.ReasonRef> Reasons { get; init; } = [];

    /// <summary>The MCP tool the operation is exposed as (<see cref="McpToolAttribute"/>), or null.</summary>
    public McpToolMetadata? McpTool { get; init; }

    /// <summary>The module the operation comes with (<see cref="OperationCatalogAttribute.Module"/>); null for the core's own.</summary>
    public string? Module { get; init; }

    /// <summary>Every write can be dry-run.</summary>
    public bool DryRunnable => Effect != Effect.Read;

    /// <summary>The permissions the operation needs: its scope's, and the ones it declares.</summary>
    public IReadOnlyList<string> RequiredPermissions =>
        [.. Access.AccessRules.PermissionOf(Scope) is { } p ? Permissions.Prepend(p) : Permissions];
}

/// <summary>An operation's own MCP tool: its name, description and title (<see cref="McpToolAttribute"/>).</summary>
public sealed record McpToolMetadata(string Name, string? Description, string? Title = null)
{
    /// <summary>Whether the admin assistant offers the tool too (<see cref="McpToolAttribute.Assistant"/>).</summary>
    public bool Assistant { get; init; }
}

/// <summary>An MCP tool's annotations (the MCP specification's hints).</summary>
public sealed record McpToolAnnotations(bool ReadOnlyHint, bool DestructiveHint, bool IdempotentHint, bool OpenWorldHint);

/// <summary>
/// The rules both MCP servers build tools by (docs/spec/08-agents.md#tools), kept in one place: annotations come from
/// the operation's metadata (a read is read-only and idempotent; publishing, destructive and external effects are
/// destructive; external effects are open-world), and a write's tool takes <c>dryRun</c> and <c>confirmToken</c> beside
/// the operation's input.
/// </summary>
public static class McpToolRules
{
    public static McpToolAnnotations Annotations(OperationMetadata m)
    {
        var read = m.Effect == Effect.Read;
        return new McpToolAnnotations(read, ConfirmationRules.AsksFirst(m),
            read || m.Idempotent, m.Effect == Effect.External);
    }

    /// <summary>The tool's title: the declared one, or the name with spaces.</summary>
    public static string Title(McpToolMetadata tool) => tool.Title ?? tool.Name.Replace('_', ' ');
}

/// <summary>An example input of an operation.</summary>
public sealed record OperationExample(string Summary, string Input);

public sealed record HttpEndpointMetadata(string Method, string Path, int SuccessStatus);

/// <summary>
/// One operation in the catalog: its metadata, its HTTP projection, its input and result types, and a dispatcher
/// that runs its handler. Built by generated code; no reflection is involved in dispatch.
/// </summary>
public sealed class OperationDescriptor
{
    private readonly Func<IServiceProvider, object, OperationContext, CancellationToken, ValueTask<object?>> _invoke;

    private OperationDescriptor(
        OperationMetadata metadata,
        HttpEndpointMetadata? http,
        Type inputType,
        Type resultType,
        Func<IServiceProvider, object, OperationContext, CancellationToken, ValueTask<object?>> invoke)
    {
        Metadata = metadata;
        Http = http;
        InputType = inputType;
        ResultType = resultType;
        _invoke = invoke;
    }

    public OperationMetadata Metadata { get; }

    public string Name => Metadata.Name;

    public HttpEndpointMetadata? Http { get; }

    public Type InputType { get; }

    public Type ResultType { get; }

    /// <summary>Answers with a file instead of JSON (<see cref="Media.IFileResult"/>).</summary>
    public bool AnswersWithFile => typeof(Media.IFileResult).IsAssignableFrom(ResultType);

    /// <summary>Answers with a live event stream instead of JSON (<see cref="Live.IEventStreamResult"/>).</summary>
    public bool AnswersWithStream => typeof(Live.IEventStreamResult).IsAssignableFrom(ResultType);

    public static OperationDescriptor Create<TOperation, TResult, THandler>(OperationMetadata metadata, HttpEndpointMetadata? http)
        where TOperation : IOperation<TResult>
        where THandler : IOperationHandler<TOperation, TResult> =>
        new(metadata, http, typeof(TOperation), typeof(TResult), static async (services, operation, context, ct) =>
        {
            var handler = services.GetRequiredService<THandler>();
            return await handler.Handle((TOperation)operation, context, ct).ConfigureAwait(false);
        });

    internal ValueTask<object?> Invoke(IServiceProvider services, object operation, OperationContext context, CancellationToken ct) =>
        _invoke(services, operation, context, ct);
}
