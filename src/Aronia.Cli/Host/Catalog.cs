using System.Text.Json.Nodes;

namespace Aronia.Cli.Host;

// The wire shapes of GET /meta and GET /operations as the CLI reads them (docs/spec/06-api.md#the-operation-catalog).
// The CLI is "protocol only": its own copy of the shapes; members it doesn't know are ignored.

internal sealed record MetaInfo
{
    public string Version { get; init; } = "";

    public string Environment { get; init; } = "";

    public string CatalogHash { get; init; } = "";

    public string SchemaHash { get; init; } = "";

    public bool SchemaApplied { get; init; }

    public bool SchemaPending { get; init; }

    public MetaActorInfo Actor { get; init; } = new();

    public List<string> Scopes { get; init; } = [];

    public List<string> Permissions { get; init; } = [];

    public List<string> Features { get; init; } = [];

    /// <summary><c>name (client)</c>, as the envelope's <c>meta.actor</c> shows it.</summary>
    public string ActorLabel => Actor.Client is { } client ? $"{Actor.Name ?? Actor.Id} ({client})" : Actor.Name ?? Actor.Id;
}

internal sealed record MetaActorInfo
{
    public string Kind { get; init; } = "";

    public string Id { get; init; } = "";

    public string? Name { get; init; }

    public string? Client { get; init; }

    public bool Agent { get; init; }

    public Guid? Token { get; init; }
}

/// <summary>A cached catalog: the host and catalog hash it was read for, and its content with the content's SHA-256.</summary>
internal sealed record CachedCatalog
{
    public string Host { get; init; } = "";

    public string CatalogHash { get; init; } = "";

    public string ContentSha256 { get; init; } = "";

    public string? Content { get; init; }

    /// <summary>The cache file's key: a hash of the host and the catalog hash, so two hosts never share a cached catalog.</summary>
    public static string KeyOf(string host, string catalogHash) => Sha256(host + "\n" + catalogHash)[..32];

    public static string Sha256(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
}

internal sealed record CatalogList
{
    public List<CatalogOperation> Items { get; init; } = [];
}

/// <summary>The catalog without what only <c>op</c>, <c>ops</c>, <c>mcp</c> and <c>skill</c> read (input and result schemas, examples, reasons, MCP tool).</summary>
internal sealed record CatalogSummaryList
{
    /// <summary>
    /// What this CLI reads of an operation, as part of its cache file's name: a CLI that reads something more doesn't take an
    /// earlier one's file, which lacks it.
    /// </summary>
    public static string Shape { get; } = CachedCatalog.Sha256(string.Join('\n',
        CliJsonContext.Default.CatalogSummary.Properties.Concat(CliJsonContext.Default.CatalogHttp.Properties).Select(p => p.Name)))[..8];

    public List<CatalogSummary> Items { get; init; } = [];
}

/// <summary>One operation as calling it needs it.</summary>
internal sealed record CatalogSummary
{
    public string Name { get; init; } = "";

    public string Effect { get; init; } = "";

    public string Scope { get; init; } = "";

    public string Summary { get; init; } = "";

    public bool Idempotent { get; init; }

    public bool DryRun { get; init; }

    public CatalogHttp? Http { get; init; }

    public List<string> Permissions { get; init; } = [];

    public bool Destructive { get; init; }

    public bool LongRunning { get; init; }

    public bool NoAgents { get; init; }

    /// <summary>Answers with a file instead of JSON (<c>uploads.file</c>).</summary>
    public bool File { get; init; }

    /// <summary>Answers with a live event stream instead of JSON (<c>live.stream</c>).</summary>
    public bool Stream { get; init; }

    public CatalogOperation ToOperation() => new()
    {
        Name = Name,
        Effect = Effect,
        Scope = Scope,
        Summary = Summary,
        Idempotent = Idempotent,
        DryRun = DryRun,
        Http = Http,
        Permissions = Permissions,
        Destructive = Destructive,
        LongRunning = LongRunning,
        NoAgents = NoAgents,
        File = File,
        Stream = Stream,
    };
}

/// <summary>One operation as <c>GET /operations</c> describes it: what the CLI binds <c>aronia op</c>, the curated verbs and the MCP tools from.</summary>
internal sealed record CatalogOperation
{
    public string Name { get; init; } = "";

    /// <summary><c>read</c>, <c>write</c>, <c>publish</c>, <c>destructive</c> or <c>external</c>.</summary>
    public string Effect { get; init; } = "";

    public string Scope { get; init; } = "";

    public string Summary { get; init; } = "";

    public bool Idempotent { get; init; }

    public bool DryRun { get; init; }

    public CatalogHttp? Http { get; init; }

    public JsonObject? Input { get; init; }

    public JsonObject? Result { get; init; }

    public List<string> Permissions { get; init; } = [];

    public bool Destructive { get; init; }

    public bool LongRunning { get; init; }

    /// <summary>Only people and the site's own code may run it; neither MCP server offers it as a tool.</summary>
    public bool NoAgents { get; init; }

    /// <summary>Answers with a file instead of JSON, so its bytes need a path or redirected standard output.</summary>
    public bool File { get; init; }

    /// <summary>Answers with a live event stream instead of JSON, which the CLI does not read.</summary>
    public bool Stream { get; init; }

    public List<CatalogExample> Examples { get; init; } = [];

    public List<CatalogReason> Reasons { get; init; } = [];

    public CatalogMcpTool? McpTool { get; init; }

    /// <summary>Changes published content, removes data or acts outside Aronia: confirmed before it runs (08, confirmations).</summary>
    public bool NeedsConfirmation => Effect is "publish" or "destructive" or "external" || (Destructive && !IsRead);

    public bool IsRead => Effect == "read";
}

internal sealed record CatalogHttp(string Method, string Path, int SuccessStatus);

internal sealed record CatalogExample(string Summary, JsonObject Input);

internal sealed record CatalogReason(string Code, string Reason, string Description, string Hint);

/// <summary>An operation's MCP tool as the host's catalog declares it (<c>[McpTool]</c>): name, title, description, annotations.</summary>
internal sealed record CatalogMcpTool(string Name, string Description)
{
    public string? Title { get; init; }

    /// <summary>The annotations the host computed from the operation's metadata (older hosts send none).</summary>
    public JsonObject? Annotations { get; init; }
}

/// <summary>The catalog, by name.</summary>
internal sealed class Catalog(IReadOnlyList<CatalogOperation> operations, string hash)
{
    private readonly Dictionary<string, CatalogOperation> _byName = operations.ToDictionary(o => o.Name, StringComparer.Ordinal);

    public IReadOnlyList<CatalogOperation> Operations { get; } = operations;

    public string Hash { get; } = hash;

    public CatalogOperation? Find(string name) => _byName.GetValueOrDefault(name);

    public CatalogOperation Get(string name) => Find(name) ?? throw new CliProblemException(new CliProblem("not_found", "operation",
        $"The host has no operation '{name}'.", Hint: Suggestions.Closest(name, _byName.Keys) is { } close ? $"Did you mean '{close}'? See {Invocation.Prefix} ops." : $"See {Invocation.Prefix} ops.",
        Fix: Invocation.Fix("ops"), Details: new JsonObject { ["suggestions"] = new JsonArray(Suggestions.Closest(name, _byName.Keys) is { } s ? [(JsonNode)s] : []) }));
}
