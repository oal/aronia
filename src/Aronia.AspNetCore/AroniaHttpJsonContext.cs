using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Aronia.AspNetCore;

public sealed record MetaResponse(
    string Version,
    string Environment,
    string CatalogHash,
    string SchemaHash,
    bool SchemaApplied,
    MetaActor Actor,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> Features)
{
    /// <summary>The actor's effective permissions: grants narrowed by the token's scopes.</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];

    /// <summary>The readiness signal: the code's schema waits for a plan to apply (writes are refused; Query API reads use the applied manifest).</summary>
    public bool SchemaPending { get; init; }

    /// <summary>The database was stamped by another environment (a restored copy) and not adopted here (M10-B): outbound work is off outside production.</summary>
    public bool Restored { get; init; }
}

public sealed record MetaActor(string Kind, string Id, string? Name, string? Client, bool Agent, Guid? Token);

public sealed record OperationDescription(
    string Name,
    string Effect,
    string Scope,
    string Summary,
    bool Idempotent,
    bool DryRun,
    OperationHttp? Http,
    JsonElement Input,
    JsonElement Result)
{
    public IReadOnlyList<string> Permissions { get; init; } = [];

    public bool Destructive { get; init; }

    public bool LongRunning { get; init; }

    /// <summary>Only people and the site's own code may run it; an agent or the assistant is refused.</summary>
    public bool NoAgents { get; init; }

    /// <summary>The most bytes of JSON its input may have on this host.</summary>
    public int MaxInputBytes { get; init; }

    public IReadOnlyList<OperationExampleView> Examples { get; init; } = [];

    /// <summary>The problem reasons it can return: its own and the ones every operation can.</summary>
    public IReadOnlyList<ReasonView> Reasons { get; init; } = [];

    /// <summary>The MCP tool both MCP servers expose it as (<c>[McpTool]</c>), or null.</summary>
    public OperationMcpTool? McpTool { get; init; }

    /// <summary>Answers with a file instead of JSON (<c>IFileResult</c>, as <c>uploads.file</c> does).</summary>
    public bool File { get; init; }

    /// <summary>Answers with a live event stream instead of JSON (<c>IEventStreamResult</c>, as <c>live.stream</c> does).</summary>
    public bool Stream { get; init; }
}

/// <summary>
/// An operation's MCP tool as the catalog lists it: what both MCP servers build the tool from, and whether the admin
/// assistant offers it too (<c>[McpTool(Assistant = true)]</c>).
/// </summary>
public sealed record OperationMcpTool(string Name, string Title, string Description, Aronia.Operations.McpToolAnnotations Annotations, bool Assistant);

public sealed record OperationHttp(string Method, string Path, int SuccessStatus);

public sealed record OperationExampleView(string Summary, JsonObject Input);

public sealed record ReasonView(string Code, string Reason, string Description, string Hint);

public sealed record OperationList(IReadOnlyList<OperationDescription> Items, string? Next);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(MetaResponse))]
[JsonSerializable(typeof(OperationDescription))]
[JsonSerializable(typeof(OperationList))]
internal sealed partial class AroniaHttpJsonContext : JsonSerializerContext
{
    /// <summary>The context with the wire encoder (no needless escaping).</summary>
    public static AroniaHttpJsonContext Wire { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = Aronia.Json.StoredJson.MaxDepth,
    });
}
