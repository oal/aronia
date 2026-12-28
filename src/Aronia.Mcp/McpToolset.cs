using System.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Mcp;

/// <summary><c>Aronia:Mcp</c>: the remote MCP server's settings.</summary>
public sealed class AroniaMcpOptions
{
    public const string Section = "Aronia:Mcp";

    /// <summary>The site's own additions to the server instructions.</summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// How long a session without a request or an open event stream is kept. A client that comes back later is answered 404 and
    /// starts a new one.
    /// </summary>
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How many sessions one person may have, over all their clients. One more ends their own that was idle longest, else one
    /// with only an event stream open; with a request running in each, it is refused (429, <c>tooManySessions</c>).
    /// </summary>
    public int MaxSessionsPerPerson { get; set; } = 50;
}

internal sealed class AroniaMcpOptionsValidator : IValidateOptions<AroniaMcpOptions>
{
    public ValidateOptionsResult Validate(string? name, AroniaMcpOptions options) =>
        options.SessionIdleTimeout <= TimeSpan.Zero ? ValidateOptionsResult.Fail("Aronia:Mcp:SessionIdleTimeout must be positive.")
        : options.MaxSessionsPerPerson < 1 ? ValidateOptionsResult.Fail("Aronia:Mcp:MaxSessionsPerPerson must be at least 1.")
        : ValidateOptionsResult.Success;
}

/// <summary>
/// The remote MCP server's tools (docs/spec/08-agents.md#tools), built from the operation catalog: every operation
/// with <c>[McpTool]</c> (the curated tools and modules' own) with its declared name, title and description, its input
/// schema (plus <c>dryRun</c> and <c>confirmToken</c> for writes) and the annotations <see cref="McpToolRules"/> derive
/// from its metadata, the same definition <c>aronia mcp</c> reads from <c>GET /operations</c>; and the composite tools
/// <c>whoami</c>, <c>describe_schema</c> and <c>preview_link</c>. Every call runs through the operation executor as the
/// signed-in user (an agent, with its OAuth client as its client), so untargeted writes land in its per-client
/// changeset, and publishing or deleting goes through the confirmation flow: elicitation where the host supports it,
/// else the dry run and a confirm token for the agent to show the user.
/// </summary>
public sealed partial class McpToolset
{
    private const int TruncateAbove = 2000;

    private sealed record ToolEntry(Tool Tool, OperationDescriptor? Operation, Func<Actor, McpServer, JsonObject, CancellationToken, Task<JsonObject>>? Composite);

    private readonly OperationExecutor _executor;
    private readonly IStorage _storage;
    private readonly AccessOptions _access;
    private readonly TimeProvider _clock;
    private readonly HostInfo _host;
    private readonly AroniaMcpOptions _options;
    private readonly Aronia.Schema.SchemaRegistry _schema;
    private readonly List<ToolEntry> _tools = [];

    private readonly Microsoft.Extensions.Logging.ILogger<McpToolset> _logger;

    public McpToolset(OperationExecutor executor, IStorage storage, AccessOptions access, HostInfo host, IOptions<AroniaMcpOptions> options, Aronia.Schema.SchemaRegistry schema, Microsoft.Extensions.Logging.ILogger<McpToolset> logger,
        TimeProvider clock)
    {
        _logger = logger;
        _clock = clock;
        _executor = executor;
        _storage = storage;
        _access = access;
        _host = host;
        _options = options.Value;
        _schema = schema;
        Build();
    }

    /// <summary>The largest message a client may send: what the tool that takes the most does, and room for what is around the arguments.</summary>
    internal int MaxMessageBytes => _tools.Where(t => t.Operation is not null).Select(t => _executor.Limits.MaxInputBytes(t.Operation!)).DefaultIfEmpty(InputSizes.Default).Max() + McpMessages.MaxEnvelopeBytes;

    /// <summary>The tool definitions, in order.</summary>
    public IReadOnlyList<Tool> Tools => [.. _tools.Select(t => t.Tool)];

    private void Build()
    {
        Composite("whoami", "Who am I", "Who you are signed in as: the user, your client, your scopes and permissions, the environment, and what you may do here. Call it first.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, new McpToolAnnotations(true, false, true, false), (actor, _, _, _) => Task.FromResult(WhoAmI(actor)));
        if (_executor.Catalog.Find("schema.get") is { } schemaGet)
        {
            Composite("describe_schema", "Describe the schema", "The content model: sites and locales, content types with their fields (kind, required, localized, constraints). Pass type for one type only.",
                new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["type"] = new JsonObject { ["type"] = "string", ["description"] = "One content type's key." } } },
                McpToolRules.Annotations(schemaGet.Metadata), DescribeSchemaAsync);
        }
        foreach (var operation in _executor.Catalog.Operations.Where(o => o.Metadata.McpTool is not null && !o.Metadata.NoAgents))
        {
            var tool = operation.Metadata.McpTool!;
            if (_tools.Any(t => t.Tool.Name == tool.Name))
            {
                continue;
            }
            var schema = JsonNode.Parse(_executor.Catalog.InputSchema(operation).GetRawText())!.AsObject();
            var properties = schema["properties"] as JsonObject ?? [];
            schema["properties"] = properties;
            AgentTools.Describe(tool.Name, properties);
            if (operation.Metadata.Effect != Effect.Read)
            {
                properties["dryRun"] = new JsonObject { ["type"] = "boolean", ["description"] = "Run it and roll it back: see what would happen and get a confirmToken." };
                properties["confirmToken"] = new JsonObject { ["type"] = "string", ["description"] = "The confirmToken from this tool's dry run, once the user agreed." };
            }
            // The executor checks input against the operation's schema; clients only need the shape.
            schema.Remove("additionalProperties");
            schema.Remove("unevaluatedProperties");
            schema.Remove("$schema");
            _tools.Add(new ToolEntry(Define(tool.Name, McpToolRules.Title(tool), tool.Description ?? operation.Metadata.Summary, schema, McpToolRules.Annotations(operation.Metadata)),
                operation, null));
        }
        if (_executor.Catalog.Find("preview.createToken") is { } preview)
        {
            Composite("preview_link", "Preview link", "A preview of changesets over the shared drafts, for the user to look at: a preview token and, when the site has a preview address, the link to open.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["changesets"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" }, ["description"] = "The changesets, lowest layer first." },
                        ["site"] = new JsonObject { ["type"] = "string", ["description"] = "The site (default: the only one)." },
                        ["shared"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the shared drafts under them (default true)." },
                    },
                },
                McpToolRules.Annotations(preview.Metadata), PreviewLinkAsync);
        }
    }

    private void Composite(string name, string title, string description, JsonObject schema, McpToolAnnotations annotations, Func<Actor, McpServer, JsonObject, CancellationToken, Task<JsonObject>> call) =>
        _tools.Add(new ToolEntry(Define(name, title, description, schema, annotations), null, call));

    private static Tool Define(string name, string title, string description, JsonObject schema, McpToolAnnotations annotations) => new()
    {
        Name = name,
        Title = title,
        Description = description,
        InputSchema = JsonDocument.Parse(schema.ToJsonString()).RootElement.Clone(),
        Annotations = new ToolAnnotations
        {
            Title = title,
            ReadOnlyHint = annotations.ReadOnlyHint,
            DestructiveHint = annotations.DestructiveHint,
            IdempotentHint = annotations.IdempotentHint,
            OpenWorldHint = annotations.OpenWorldHint,
        },
    };

    /// <summary>The server instructions for a session: the rules, the actor, the environment and what its token may do, the site's additions.</summary>
    public string Instructions(Actor actor)
    {
        var text = new StringBuilder("Aronia: the content of this CMS. Work only through these tools.\n\nRules:\n");
        for (var i = 0; i < AgentRules.All.Count; i++)
        {
            text.Append(i + 1).Append(". ").Append(AgentRules.All[i]).Append('\n');
        }
        var publish = actor.HasPermission(Aronia.Operations.Access.Permissions.ContentPublish);
        var delete = actor.HasPermission(Aronia.Operations.Access.Permissions.ContentDelete);
        text.Append($"\nEnvironment: {_host.Environment}. You are {actor.Name ?? actor.Id} through {actor.Client}, an agent: untargeted writes go to your per-client changeset.\n");
        text.Append($"You may {(publish ? "" : "not ")}publish and may {(delete ? "" : "not ")}delete. ");
        foreach (var lapsed in actor.Lapsed)
        {
            text.Append($"Roles from {lapsed.Provider} don't count for this connection now. Tell the user: {lapsed.Hint} ");
        }
        text.Append("publish_changeset and delete_entry need the confirmToken from their dry run: they ask the user directly where your host supports it, or return the dry run and the token for you to show the user.\n");
        if (_host.Environment == "production")
        {
            text.Append("This is production: propose changesets for a person to approve.\n");
        }
        text.Append("You can't approve changesets. Where publishing needs a person's approval, request_review returns the approval page (and opens it for the user where your host can); publish only after a person approved it.\n");
        text.Append("\nStart with whoami and describe_schema. Find entries with find_entries, read them with get_entry, change them with update_entry (rich text takes { \"$markdown\": \"…\" } or { \"$html\": \"…\" }), and give the user a preview_link to look at your changes.");
        if (_options.Instructions is { Length: > 0 } extra)
        {
            text.Append("\n\n").Append(extra);
        }
        return text.ToString();
    }

    /// <summary>Runs a tool as the actor; a problem is a tool result with <c>isError</c> and the code, reason, hint and fix.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A tool's failure is its result (isError), never a dead session.")]
    public async Task<CallToolResult> CallAsync(Actor actor, McpServer server, string name, IDictionary<string, JsonElement>? arguments, CancellationToken cancellationToken,
        string? origin = null)
    {
        var entry = _tools.FirstOrDefault(t => t.Tool.Name == name);
        if (entry is null)
        {
            return Result(Error("not_found", "tool", $"There is no tool '{name}'.", "List the tools again."), isError: true);
        }
        try
        {
            // What the call sent, before it is made into an input: the same limit as the operation's own over HTTP.
            if (entry.Operation is { } limited)
            {
                _executor.Limits.Check(limited, arguments?.Sum(a => (long)JsonMarshal.GetRawUtf8Value(a.Value).Length) ?? 0);
            }
            var args = new JsonObject();
            foreach (var (key, value) in arguments ?? new Dictionary<string, JsonElement>())
            {
                args[key] = JsonNode.Parse(value.GetRawText());
            }
            var result = entry.Composite is { } composite
                ? await composite(actor, server, args, cancellationToken).ConfigureAwait(false)
                : await RunMappedAsync(actor, server, entry.Tool.Name, entry.Operation!, args, cancellationToken).ConfigureAwait(false);
            if (entry.Tool.Name == "request_review" && (string?)result["review"]?["approvalPath"] is { } path && origin is not null)
            {
                // The step the policy reserves for a person: the approval page, opened through URL elicitation where the host can.
                var url = origin.TrimEnd('/') + path;
                result["approvalUrl"] = url;
                result["approval"] = await AskForApprovalAsync(server, url,
                    $"\"{Aronia.Operations.Changesets.ChangesetNames.English(result)}\" is ready for review. A person approves it on its approval page (with their passkey); the assistant can't.", cancellationToken).ConfigureAwait(false);
            }
            if (entry.Tool.Name == "preview_link" && result["token"] is not null)
            {
                // The host builds the link from the site's preview address; a site it renders on its own address previews here.
                if ((string?)result["url"] is { } url && url.StartsWith('/'))
                {
                    result["url"] = origin is null ? null : origin.TrimEnd('/') + url;
                }
                if (result["url"] is null)
                {
                    result["note"] = $"The site has no preview address here (Aronia:Sites:{(string?)result["site"]}:PreviewUrl, or its Origin): give the front end's preview route this token.";
                }
            }
            return Result(result, isError: false);
        }
        catch (ProblemException ex)
        {
            var p = ex.Problem;
            var error = Error(p.Code.WireName(), p.Reason ?? "", p.Detail ?? p.Title, p.Hint);
            if (p.Reason is "approvalRequired" or "approvalStale" && (string?)p.Extensions?["approvalPath"] is { } path && origin is not null)
            {
                var url = origin.TrimEnd('/') + path;
                error["error"]!["approvalUrl"] = url;
                error["error"]!["approval"] = await AskForApprovalAsync(server, url, $"{p.Detail} A person approves it on its approval page; then publish it again.", cancellationToken)
                    .ConfigureAwait(false);
            }
            if (p.Fix is { } fix)
            {
                error["error"]!["fix"] = new JsonObject { ["operation"] = fix.Operation, ["input"] = fix.Input.DeepClone() };
            }
            if (p.Errors.Count > 0)
            {
                error["error"]!["errors"] = new JsonArray([.. p.Errors.Select(e =>
                {
                    var item = new JsonObject { ["pointer"] = e.Pointer, ["code"] = e.Code, ["message"] = e.Message };
                    if (e.Detail is { } detail)
                    {
                        item["detail"] = detail;
                    }
                    if (e.Hint is { } hint)
                    {
                        item["hint"] = hint;
                    }
                    if (e.Title is { } title)
                    {
                        item["title"] = new JsonObject { ["en"] = title.En, ["nb"] = title.Nb };
                    }
                    if (e.Entry is { } entry)
                    {
                        item["entry"] = entry.ToString();
                    }
                    if (e.Locale is { } locale)
                    {
                        item["locale"] = locale;
                    }
                    return (JsonNode)item;
                })]);
            }
            if (p.Extensions?["pages"] is { } pages)
            {
                // The pages of a treeCycle, which its hint speaks of.
                error["error"]!["pages"] = pages.DeepClone();
            }
            return Result(error, isError: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure(_logger, name, ex);
            return Result(Error("internal", "unexpected", "The tool failed unexpectedly.", "Try again; report it if it persists."), isError: true);
        }
    }

    /// <summary>
    /// Points the user at an approval page through URL elicitation (MCP's out-of-band mode) where the host supports it: the
    /// host opens the page, where the person approves with their passkey. Returns what happened, for the tool's result
    /// (the URL is in the result either way, for a host that can't elicit).
    /// </summary>
    private async Task<JsonObject> AskForApprovalAsync(McpServer server, string url, string message, CancellationToken ct)
    {
        if (server.ClientCapabilities?.Elicitation?.Url is null)
        {
            return new JsonObject { ["url"] = url, ["elicited"] = false, ["message"] = "Give the user this link: a person approves there (agents can't approve)." };
        }
        ElicitResult answer;
        try
        {
            answer = await ElicitAsync(server, new ElicitRequestParams { Mode = "url", Url = url, Message = message, ElicitationId = Guid.NewGuid().ToString("N") }, ct)
                .ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Reason == "confirmationTimeout")
        {
            return new JsonObject
            {
                ["url"] = url,
                ["elicited"] = false,
                ["action"] = "timeout",
                ["timedOut"] = true,
                ["message"] = $"Nobody answered whether the approval page opened within {OperationExecutor.ConfirmTokenLifetime.TotalMinutes:0} minutes. Give the user this link: a person approves there (agents can't approve).",
            };
        }
        return new JsonObject
        {
            ["url"] = url,
            ["elicited"] = true,
            ["action"] = answer.Action,
            ["message"] = answer.Action == "accept" ? "The approval page was opened for the user. Once a person approves it, publish it (ask the user first)." : "The user didn't open the approval page.",
        };
    }

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "MCP tool {Tool} failed")]
    private static partial void LogFailure(Microsoft.Extensions.Logging.ILogger logger, string tool, Exception exception);

    private static JsonObject Error(string code, string reason, string message, string? hint) =>
        new() { ["error"] = new JsonObject { ["code"] = code, ["reason"] = reason, ["message"] = message, ["hint"] = hint } };

    /// <summary>A call refused before it reached its tool, in the same form as a problem the tool reports.</summary>
    internal static CallToolResult BadInput(string message) => Result(Error(ProblemCode.Usage.WireName(), "badInput", message, null), isError: true);

    private static CallToolResult Result(JsonObject structured, bool isError) => new()
    {
        // The JSON once, as text: the tools declare no output schema, and a host that passes both to the model reads it twice.
        Content = [new TextContentBlock { Text = structured.ToJsonString() }],
        IsError = isError,
    };

    private async Task<JsonObject> RunMappedAsync(Actor actor, McpServer server, string toolName, OperationDescriptor operation, JsonObject args, CancellationToken ct)
    {
        var input = (JsonObject)args.DeepClone();
        var dryRun = AgentTools.Flag(AgentTools.Take(input, "dryRun"), "dryRun");
        var confirmToken = AgentTools.Words(AgentTools.Take(input, "confirmToken"), "confirmToken");
        var extras = AgentTools.TakeExtras(toolName, input);
        var isRead = operation.Metadata.Effect == Effect.Read;
        var needsConfirmation = ConfirmationRules.AsksFirst(operation.Metadata);
        if (!isRead && !dryRun && confirmToken is null && needsConfirmation)
        {
            return await ConfirmAsync(actor, server, toolName, operation, input, ct).ConfigureAwait(false);
        }
        OperationOutcome outcome;
        try
        {
            outcome = await RunAsync(actor, operation, input, dryRun && !isRead, confirmToken, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NeedsConfirmation && !dryRun && confirmToken is null)
        {
            return await ConfirmAsync(actor, server, toolName, operation, input, ct).ConfigureAwait(false);
        }
        var data = AgentTools.ShapeEntry(Serialize(operation, outcome.Result), extras);
        if (!isRead)
        {
            data = AgentTools.TrimWrite(data);
        }
        await AgentTools.AddDiffAsync(_executor, actor, data, input["changeset"], extras, ct).ConfigureAwait(false);
        return outcome.DryRun ? new JsonObject { ["dryRun"] = true, ["confirmToken"] = outcome.ConfirmToken, ["result"] = data } : data;
    }

    /// <summary>
    /// A publishing or destructive call without a token: its dry run, then the user's answer through form elicitation
    /// where the host supports it, else the dry run and the token for the agent to show the user (08, human in the loop).
    /// </summary>
    private async Task<JsonObject> ConfirmAsync(Actor actor, McpServer server, string toolName, OperationDescriptor operation, JsonObject input, CancellationToken ct)
    {
        var dry = await RunAsync(actor, operation, input, true, null, ct).ConfigureAwait(false);
        var dryData = Serialize(operation, dry.Result);
        if (dry.ConfirmToken is null)
        {
            // The policy asks for no confirmation here: run it.
            var done = await RunAsync(actor, operation, input, false, null, ct).ConfigureAwait(false);
            return Serialize(operation, done.Result);
        }
        // A host that only opens URLs shows no forms; the SDK reads a bare elicitation capability as forms.
        if (server.ClientCapabilities?.Elicitation?.Form is not null)
        {
            var summary = dryData.ToJsonString();
            var answer = await ElicitAsync(server, new ElicitRequestParams
            {
                Message = $"{operation.Name} in {_host.Environment}: confirm?\n{(summary.Length > 1500 ? summary[..1500] + "…" : summary)}",
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        ["confirm"] = new ElicitRequestParams.BooleanSchema { Title = "Yes, go ahead", Description = $"Run {operation.Name} as shown." },
                    },
                    Required = ["confirm"],
                },
            }, ct).ConfigureAwait(false);
            if (answer.Action == "accept" && answer.Content is { } content && content.TryGetValue("confirm", out var confirm) && confirm.ValueKind == JsonValueKind.True)
            {
                // The answer can take minutes: the call runs with what the person may do now.
                var current = await RecheckAsync(actor, ct).ConfigureAwait(false);
                var done = await RunAsync(current, operation, input, false, dry.ConfirmToken, ct).ConfigureAwait(false);
                return Serialize(operation, done.Result);
            }
            return new JsonObject { ["declined"] = true, ["message"] = "The user didn't confirm, so nothing changed. Don't retry unless they ask." };
        }
        return new JsonObject
        {
            ["needsConfirmation"] = true,
            ["message"] = $"Nothing changed yet. Show the user this dry run and ask. Only if they agree, call {toolName} again with the same arguments and confirmToken. They can also publish it themselves.",
            ["confirmToken"] = dry.ConfirmToken,
            ["dryRun"] = dryData,
        };
    }

    /// <summary>
    /// Asks the MCP host's user and ends the question after the confirm token's lifetime: a token that stops working while
    /// the question is open must not leave the call waiting forever (the host's timer is the host's clock).
    /// </summary>
    private async Task<ElicitResult> ElicitAsync(McpServer server, ElicitRequestParams request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var timer = _clock.CreateTimer(static state => ((CancellationTokenSource)state!).Cancel(), deadline, OperationExecutor.ConfirmTokenLifetime, Timeout.InfiniteTimeSpan);
        try
        {
            return await server.ElicitAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Fail.Unavailable(UnavailableReason.ConfirmationTimeout,
                $"The person didn't answer within {OperationExecutor.ConfirmTokenLifetime.TotalMinutes:0} minutes, so the question ended. Nothing changed.",
                "Ask again: the answer came too late, and the confirm token expired with the question.");
        }
    }

    /// <summary>
    /// The actor after waiting for a person, as stored work's actor is read again: the rights they hold now, or an
    /// <c>unauthenticated</c> problem when their connection was revoked or they were disabled meanwhile.
    /// </summary>
    private async Task<Actor> RecheckAsync(Actor actor, CancellationToken ct)
    {
        await using var read = await _storage.BeginReadAsync(ct).ConfigureAwait(false);
        // Without the access lock: nothing is written here, and the executor takes it for the write.
        return await StoredActors.RecheckAsync(read, _access, actor, _clock.GetUtcNow(), ct, lockAccess: false).ConfigureAwait(false);
    }

    private async Task<OperationOutcome> RunAsync(Actor actor, OperationDescriptor operation, JsonObject input, bool dryRun, string? confirmToken, CancellationToken ct)
    {
        var value = await _executor.BindInputAsync(operation, input, actor, ct).ConfigureAwait(false);
        return await _executor.RunAsync(operation, value, new ExecutionOptions(actor, dryRun) { ConfirmToken = confirmToken }, ct).ConfigureAwait(false);
    }

    private JsonObject Serialize(OperationDescriptor operation, object? result) => AgentTools.Serialize(_executor, operation, result);

    private JsonObject WhoAmI(Actor actor)
    {
        var who = Describe(actor);
        if (actor.Lapsed.Count > 0)
        {
            who["signInAgain"] = new JsonArray([.. actor.Lapsed.Select(l => (JsonNode)new JsonObject
            {
                ["provider"] = l.Provider,
                ["removed"] = l.Removed,
                ["permissions"] = new JsonArray([.. l.Permissions.Select(p => (JsonNode)p)]),
                ["hint"] = l.Hint,
            })]);
        }
        return who;
    }

    private JsonObject Describe(Actor actor) => new()
    {
        ["actor"] = new JsonObject
        {
            ["kind"] = actor.Kind.ToString().ToLowerInvariant(),
            ["id"] = actor.Id,
            ["name"] = actor.Name,
            ["client"] = actor.Client,
            ["agent"] = actor.Agent,
        },
        ["scopes"] = new JsonArray([.. actor.Scopes.Select(s => (JsonNode)s)]),
        ["permissions"] = new JsonArray([.. actor.Permissions.Select(p => (JsonNode)p)]),
        ["environment"] = _host.Environment,
        ["may"] = new JsonObject
        {
            ["write"] = actor.HasPermission(Aronia.Operations.Access.Permissions.ContentWrite),
            ["publish"] = actor.HasPermission(Aronia.Operations.Access.Permissions.ContentPublish),
            ["delete"] = actor.HasPermission(Aronia.Operations.Access.Permissions.ContentDelete),
        },
        ["writesGoTo"] = "your per-client changeset, unless you name a changeset or target shared",
    };

    private async Task<JsonObject> DescribeSchemaAsync(Actor actor, McpServer server, JsonObject args, CancellationToken ct)
    {
        var operation = _executor.Catalog.Find("schema.get")!;
        var result = Serialize(operation, (await RunAsync(actor, operation, [], false, null, ct).ConfigureAwait(false)).Result);
        var manifest = result["manifest"] as JsonObject ?? [];
        if (AgentTools.Words(args["type"], "type") is { } key)
        {
            return manifest["types"]?.AsArray().FirstOrDefault(t => (string?)t!["key"] == key)?.DeepClone().AsObject()
                ?? throw Fail.Usage(UsageReason.UnknownType, $"There is no content type '{key}'.", "Call describe_schema without type for the list.");
        }
        return new JsonObject { ["sites"] = manifest["sites"]?.DeepClone(), ["types"] = manifest["types"]?.DeepClone(), ["enums"] = manifest["enums"]?.DeepClone(), ["objects"] = manifest["objects"]?.DeepClone() };
    }

    private async Task<JsonObject> PreviewLinkAsync(Actor actor, McpServer server, JsonObject args, CancellationToken ct)
    {
        var operation = _executor.Catalog.Find("preview.createToken")!;
        // The sites this host serves (that the user's grants reach), not the model's: a host may serve one of several declared sites.
        var served = _schema.ServedSites.Where(s => actor.SeesSite(s.Id)).Select(s => s.Id).ToList();
        var site = AgentTools.Words(args["site"], "site") ?? (served is [var only] ? only : null)
            ?? throw Fail.Usage(UsageReason.BadInput, "Name the site: this host serves more than one.",
                $"Pass site: {string.Join(", ", served)}.");
        var input = new JsonObject { ["site"] = site, ["shared"] = args["shared"] is not { } shared || AgentTools.Flag(shared, "shared"), ["changesets"] = args["changesets"]?.DeepClone() ?? new JsonArray() };
        var created = Serialize(operation, (await RunAsync(actor, operation, input, false, null, ct).ConfigureAwait(false)).Result);
        var secret = (string?)created["secret"];
        var result = new JsonObject
        {
            ["token"] = secret,
            ["url"] = created["url"]?.DeepClone(),
            ["expiresAt"] = created["token"]?["expiresAt"]?.DeepClone(),
            ["site"] = site,
        };
        return result;
    }
}
