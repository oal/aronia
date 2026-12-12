using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;

namespace Aronia.Mcp;

/// <summary><c>Aronia:Mcp</c>: the remote MCP server's settings.</summary>
public sealed class AroniaMcpOptions
{
    public const string Section = "Aronia:Mcp";

    /// <summary>The front end's preview URL with <c>{token}</c> (as <c>preview.url</c> in aronia.json), for <c>preview_link</c>.</summary>
    public string? PreviewUrl { get; set; }

    /// <summary>The site's own additions to the server instructions.</summary>
    public string? Instructions { get; set; }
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
    private readonly HostInfo _host;
    private readonly AroniaMcpOptions _options;
    private readonly Aronia.Schema.SchemaRegistry _schema;
    private readonly List<ToolEntry> _tools = [];

    private readonly Microsoft.Extensions.Logging.ILogger<McpToolset> _logger;
    private readonly Aronia.AspNetCore.HostNames _names;

    public McpToolset(OperationExecutor executor, HostInfo host, IOptions<AroniaMcpOptions> options, Aronia.Schema.SchemaRegistry schema, Microsoft.Extensions.Logging.ILogger<McpToolset> logger,
        IServiceProvider services)
    {
        _names = services.GetRequiredService<Aronia.AspNetCore.HostNames>();
        _logger = logger;
        _executor = executor;
        _host = host;
        _options = options.Value;
        _schema = schema;
        Build();
    }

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
        foreach (var operation in _executor.Catalog.Operations.Where(o => o.Metadata.McpTool is not null))
        {
            var tool = operation.Metadata.McpTool!;
            if (_tools.Any(t => t.Tool.Name == tool.Name))
            {
                continue;
            }
            var schema = JsonNode.Parse(_executor.Catalog.InputSchema(operation).GetRawText())!.AsObject();
            var properties = schema["properties"] as JsonObject ?? [];
            schema["properties"] = properties;
            if (tool.Name == "get_entry")
            {
                properties["full"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return long rich-text fields whole." };
                properties["select"] = new JsonObject { ["type"] = "string", ["description"] = "Only these fields (comma-separated), returned whole." };
            }
            if (tool.Name == "get_changeset")
            {
                properties["diff"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the diff (changesets.diff): its first page of entries, with total and next." };
                properties["diffCursor"] = new JsonObject { ["type"] = "string", ["description"] = "The diff's next from an earlier call: the diff's next page (implies diff)." };
            }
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
            Composite("preview_link", "Preview link", "A preview of changesets over the shared drafts, for the user to look at: a preview token and, when the host configures one, the front end's preview URL.",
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
        text.Append("publish_changeset and delete_entry need the confirmToken from their dry run: they ask the user directly where your host supports it, or return the dry run and the token for you to show the user.\n");
        if (_host.Environment == "production")
        {
            text.Append("This is production: propose changesets for a person to approve.\n");
        }
        text.Append("You can't approve changesets. Where publishing needs a person's approval, request_review returns the approval page (and opens it for the user where your host can); publish only after a person approved it.\n");
        text.Append("\nStart with whoami and describe_schema. Find entries with find_entries, read them with get_entry, change them with update_entry (rich text takes { \"$markdown\": \"…\" }), and give the user a preview_link to look at your changes.");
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
        var args = new JsonObject();
        foreach (var (key, value) in arguments ?? new Dictionary<string, JsonElement>())
        {
            args[key] = JsonNode.Parse(value.GetRawText());
        }
        try
        {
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
            if (entry.Tool.Name == "preview_link" && (string?)result["token"] is { } secret)
            {
                if ((_options.PreviewUrl ?? (origin is null ? null : _names.PreviewUrl(origin.TrimEnd('/')))) is { } template)
                {
                    result["url"] = template.Replace("{token}", Uri.EscapeDataString(secret), StringComparison.Ordinal);
                }
                else
                {
                    result["note"] = "No preview URL is configured (Aronia:Mcp:PreviewUrl): give the front end's preview route this token.";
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
    private static async Task<JsonObject> AskForApprovalAsync(McpServer server, string url, string message, CancellationToken ct)
    {
        if (server.ClientCapabilities?.Elicitation?.Url is null)
        {
            return new JsonObject { ["url"] = url, ["elicited"] = false, ["message"] = "Give the user this link: a person approves there (agents can't approve)." };
        }
        var answer = await server.ElicitAsync(new ElicitRequestParams { Mode = "url", Url = url, Message = message, ElicitationId = Guid.NewGuid().ToString("N") }, ct)
            .ConfigureAwait(false);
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

    private static CallToolResult Result(JsonObject structured, bool isError) => new()
    {
        // The JSON once, as text: the tools declare no output schema, and a host that passes both to the model reads it twice.
        Content = [new TextContentBlock { Text = structured.ToJsonString() }],
        IsError = isError,
    };

    /// <summary>
    /// A write's result names the entry it wrote (<c>{ id, type, locale, sys }</c>) instead of repeating its fields: its
    /// <c>changes</c> say exactly what changed, and <c>get_entry</c> reads the rest (08, tools).
    /// </summary>
    private static JsonObject TrimWrite(JsonObject data)
    {
        if (data["entry"] is not JsonObject entry || entry["fields"] is null || data["changes"] is not JsonArray)
        {
            return data;
        }
        var trimmed = new JsonObject();
        foreach (var (key, value) in data)
        {
            trimmed[key] = key == "entry"
                ? new JsonObject { ["id"] = entry["id"]?.DeepClone(), ["type"] = entry["type"]?.DeepClone(), ["locale"] = entry["locale"]?.DeepClone(), ["sys"] = entry["sys"]?.DeepClone() }
                : value?.DeepClone();
        }
        return trimmed;
    }

    /// <summary>A tool's flag (dryRun, full, diff): a JSON boolean or absent; anything else is a usage problem, as on HTTP.</summary>
    private static bool Flag(JsonNode? value, string name) => value switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag,
        _ => throw Fail.Usage(UsageReason.BadInput, $"'{name}' is true or false.", $"Send {name} as a JSON boolean, or leave it out."),
    };

    private async Task<JsonObject> RunMappedAsync(Actor actor, McpServer server, string toolName, OperationDescriptor operation, JsonObject args, CancellationToken ct)
    {
        var input = (JsonObject)args.DeepClone();
        var dryRun = Flag(Take(input, "dryRun"), "dryRun");
        var confirmToken = (string?)Take(input, "confirmToken");
        var full = toolName == "get_entry" && Flag(Take(input, "full"), "full");
        var select = toolName == "get_entry" ? (string?)Take(input, "select") : null;
        var diff = toolName == "get_changeset" && Flag(Take(input, "diff"), "diff");
        var diffCursor = toolName == "get_changeset" ? (string?)Take(input, "diffCursor") : null;
        var isRead = operation.Metadata.Effect == Effect.Read;
        var needsConfirmation = !isRead && (operation.Metadata.Destructive || operation.Metadata.Effect is Effect.Publish or Effect.Destructive or Effect.External);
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
        var data = Serialize(operation, outcome.Result);
        if (select is not null && data["fields"] is JsonObject fields)
        {
            var wanted = select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            data["fields"] = new JsonObject(fields.Where(f => wanted.Contains(f.Key)).Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone())));
        }
        else if (toolName == "get_entry" && !full)
        {
            data = (JsonObject)Truncate(data)!;
        }
        if (!isRead)
        {
            data = TrimWrite(data);
        }
        if ((diff || diffCursor is not null) && _executor.Catalog.Find("changesets.diff") is { } diffOperation)
        {
            var diffInput = new JsonObject { ["changeset"] = input["changeset"]?.DeepClone() };
            if (diffCursor is not null)
            {
                diffInput["cursor"] = diffCursor;
            }
            var changes = await RunAsync(actor, diffOperation, diffInput, false, null, ct).ConfigureAwait(false);
            data["diff"] = Serialize(diffOperation, changes.Result);
        }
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
        if (server.ClientCapabilities?.Elicitation is not null)
        {
            var summary = dryData.ToJsonString();
            var answer = await server.ElicitAsync(new ElicitRequestParams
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
                var done = await RunAsync(actor, operation, input, false, dry.ConfirmToken, ct).ConfigureAwait(false);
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

    private async Task<OperationOutcome> RunAsync(Actor actor, OperationDescriptor operation, JsonObject input, bool dryRun, string? confirmToken, CancellationToken ct)
    {
        var value = await _executor.BindInputAsync(operation, input, ct).ConfigureAwait(false);
        return await _executor.RunAsync(operation, value, new ExecutionOptions(actor, dryRun) { ConfirmToken = confirmToken }, ct).ConfigureAwait(false);
    }

    private JsonObject Serialize(OperationDescriptor operation, object? result)
    {
        var node = result is null ? null : JsonSerializer.SerializeToNode(result, _executor.Catalog.ResultInfo(operation));
        return node as JsonObject ?? new JsonObject { ["result"] = node };
    }

    private static JsonNode? Take(JsonObject input, string name)
    {
        var value = input[name];
        input.Remove(name);
        return value;
    }

    private JsonObject WhoAmI(Actor actor) => new()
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
        if ((string?)args["type"] is { } key)
        {
            return manifest["types"]?.AsArray().FirstOrDefault(t => (string?)t!["key"] == key)?.DeepClone().AsObject()
                ?? throw Fail.Usage(UsageReason.UnknownType, $"There is no content type '{key}'.", "Call describe_schema without type for the list.");
        }
        return new JsonObject { ["sites"] = manifest["sites"]?.DeepClone(), ["types"] = manifest["types"]?.DeepClone(), ["enums"] = manifest["enums"]?.DeepClone(), ["objects"] = manifest["objects"]?.DeepClone() };
    }

    private async Task<JsonObject> PreviewLinkAsync(Actor actor, McpServer server, JsonObject args, CancellationToken ct)
    {
        var operation = _executor.Catalog.Find("preview.createToken")!;
        var site = (string?)args["site"] ?? (_schema.Schema.Manifest.Sites is [var only] ? only.Id : null)
            ?? throw Fail.Usage(UsageReason.BadInput, "Name the site: this host serves more than one.", "Pass site.");
        var input = new JsonObject { ["site"] = site, ["shared"] = (bool?)args["shared"] ?? true, ["changesets"] = args["changesets"]?.DeepClone() ?? new JsonArray() };
        var created = Serialize(operation, (await RunAsync(actor, operation, input, false, null, ct).ConfigureAwait(false)).Result);
        var secret = (string?)created["secret"];
        var result = new JsonObject
        {
            ["token"] = secret,
            ["expiresAt"] = created["token"]?["expiresAt"]?.DeepClone(),
            ["site"] = site,
        };
        return result;
    }

    /// <summary>Long rich text shortened to a preview (as <c>aronia mcp</c> does), unless <c>full</c>.</summary>
    private static JsonNode? Truncate(JsonNode? node) => node switch
    {
        JsonObject doc when doc["type"] is JsonValue t && (string?)t == "doc" && doc["content"] is JsonArray && doc.ToJsonString().Length is var length && length > TruncateAbove => new JsonObject
        {
            ["$truncated"] = true,
            ["length"] = length,
            ["preview"] = Preview(doc),
        },
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Truncate(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Truncate)]),
        _ => node?.DeepClone(),
    };

    private static string Preview(JsonObject doc)
    {
        var text = new StringBuilder();
        void Walk(JsonNode? n)
        {
            if (n is not JsonObject obj || text.Length > 280)
            {
                return;
            }
            if (obj["type"] is JsonValue t && (string?)t == "text")
            {
                text.Append((string?)obj["text"]);
            }
            foreach (var child in obj["content"] as JsonArray ?? [])
            {
                Walk(child);
            }
            if (obj["type"] is JsonValue b && (string?)b is "paragraph" or "heading" or "listItem")
            {
                text.Append(' ');
            }
        }
        Walk(doc);
        var s = text.ToString().Trim();
        return s.Length > 280 ? s[..280] + "…" : s;
    }
}
