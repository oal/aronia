using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Codegen;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Json;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Mcp;

/// <summary>
/// The stdio MCP server's tools (docs/spec/08-agents.md#tools): every operation the host's catalog marks with
/// <c>[McpTool]</c> (the curated, task-shaped tools and modules' own, with the name, title, description and annotations
/// the catalog gives, the same the remote MCP server uses), each taking its operation's input schema (plus
/// <c>dryRun</c> and <c>confirmToken</c> for writes); the composite tools (<c>whoami</c>, <c>describe_schema</c>,
/// <c>preview_link</c>, <c>upload_asset</c>); and the developer tools (<c>schema_status</c>, <c>schema_plan</c>,
/// <c>codegen</c>).
/// </summary>
internal sealed class McpTools
{
    private sealed record Tool(string Name, string Title, string Description, JsonObject InputSchema, JsonObject Annotations,
        Func<JsonObject, CancellationToken, Task<JsonObject>> Call);

    private readonly McpServer _server;
    private readonly Catalog _catalog;
    private readonly Func<System.CommandLine.Command> _root;
    private readonly List<Tool> _tools = [];

    public McpTools(McpServer server, Catalog catalog, Func<System.CommandLine.Command> root)
    {
        _server = server;
        _catalog = catalog;
        _root = root;
        Build();
    }

    /// <summary>The server instructions: the rules agents are given, and what this environment and actor allow.</summary>
    public static string Instructions(MetaInfo? meta, string environment)
    {
        var text = new System.Text.StringBuilder("Aronia: the content of this project's CMS. Work only through these tools.\n\nRules:\n");
        for (var i = 0; i < SkillGenerator.Rules.Length; i++)
        {
            text.Append($"{i + 1}. {SkillGenerator.Rules[i]}\n");
        }
        if (meta is not null)
        {
            var publish = meta.Permissions.Contains("content.publish");
            var delete = meta.Permissions.Contains("content.delete");
            text.Append($"\nEnvironment: {environment} ({meta.Environment}). You are {meta.ActorLabel}{(meta.Actor.Agent ? ", an agent: untargeted writes go to your per-client changeset" : "")}.\n");
            text.Append($"This token may {(publish ? "" : "not ")}publish and may {(delete ? "" : "not ")}delete. ");
            text.Append("publish_changeset and delete_entry need the confirmToken from their dry run: they return the dry run and the token, or ask the user directly where the host supports it.\n");
            if (meta.Environment == "production")
            {
                text.Append("This is production: propose changesets for a person to approve.\n");
            }
            text.Append("You can't approve changesets. Where publishing needs a person's approval, request_review returns the approval page (and opens it for the user where your host can); publish only after a person approved it.\n");
        }
        text.Append("\nStart with whoami and describe_schema. Find entries with find_entries, read them with get_entry, change them with update_entry (rich text takes { \"$markdown\": \"…\" } or { \"$html\": \"…\" }).");
        return text.ToString();
    }

    private void Build()
    {
        Custom("whoami", "Who am I", "Who you are signed in as: the actor, its scopes and permissions, the environment and its kind, and what the policy lets you do here. Call it first.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, ReadOnly(), async (_, ct) =>
            {
                var meta = await _server.Connection.MetaAsync(ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToNode(meta, CliJsonContext.Default.MetaInfo)!.AsObject();
            });
        Custom("describe_schema", "Describe the schema", "The content model: sites and locales, content types with their fields (kind, required, localized, constraints). Pass type for one type only.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["type"] = new JsonObject { ["type"] = "string", ["description"] = "One content type's key." } } },
            Annotations("schema.get"), async (args, ct) =>
            {
                var result = await CallOperationAsync("schema.get", [], ct).ConfigureAwait(false);
                var manifest = result["manifest"] as JsonObject ?? [];
                if ((string?)args["type"] is { } key)
                {
                    return manifest["types"]?.AsArray().FirstOrDefault(t => (string?)t!["key"] == key)?.DeepClone().AsObject()
                        ?? throw new CliProblemException(new CliProblem("usage", "unknownType", $"There is no content type '{key}'.", Hint: "Call describe_schema without type for the list."));
                }
                return new JsonObject { ["sites"] = manifest["sites"]?.DeepClone(), ["types"] = manifest["types"]?.DeepClone(), ["enums"] = manifest["enums"]?.DeepClone(), ["objects"] = manifest["objects"]?.DeepClone() };
            });
        // The curated tools and modules' own: every operation the host's catalog marks with [McpTool] (one definition, shared
        // with the remote MCP server). get_entry and get_changeset take client-side extras.
        foreach (var operation in _catalog.Operations.Where(o => o.McpTool is not null && !o.NoAgents))
        {
            var tool = operation.McpTool!;
            JsonObject? extra = tool.Name switch
            {
                "get_entry" => new JsonObject
                {
                    ["full"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return long rich-text fields whole." },
                    ["select"] = new JsonObject { ["type"] = "string", ["description"] = "Only these fields (comma-separated), returned whole." },
                },
                "get_changeset" => new JsonObject
                {
                    ["diff"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the diff (changesets.diff): its first page of entries, with total and next." },
                    ["diffCursor"] = new JsonObject { ["type"] = "string", ["description"] = "The diff's next from an earlier call: the diff's next page (implies diff)." },
                },
                _ => null,
            };
            if (_tools.All(t => t.Name != tool.Name))
            {
                Mapped(tool.Name, tool.Title ?? tool.Name.Replace('_', ' '), operation.Name, tool.Description, extra);
            }
        }
        Custom("preview_link", "Preview link", "A preview of changesets over the shared drafts, for the user to look at: a preview token and, when the project configures one, the front end's preview URL.",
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
            Annotations("preview.createToken"), async (args, ct) =>
            {
                var changesets = args["changesets"]?.AsArray().Select(c => (string)c!).ToList() ?? [];
                return await ChangesetCommands.PreviewLinkAsync(_server.Connection, changesets, (string?)args["site"], (bool?)args["shared"] ?? true, ct).ConfigureAwait(false);
            });

        Custom("upload_asset", "Upload an asset", "Upload a file from the project (a path relative to the folder with aronia.json; it can't leave it) and create an asset entry for it, with alt text for images. Writes go where your other writes go (your changeset). Returns the asset entry; reference it by its id from an asset field.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "The file, relative to the project folder (seed/files/hero.jpg)." },
                    ["alt"] = new JsonObject { ["type"] = "string", ["description"] = "The text alternative (for images): what the image shows." },
                    ["type"] = new JsonObject { ["type"] = "string", ["description"] = "The asset type (default: image, video, audio or file by the file's kind)." },
                    ["locale"] = new JsonObject { ["type"] = "string", ["description"] = "The locale of the alt text (default: the site's default)." },
                    ["changeset"] = new JsonObject { ["type"] = "string", ["format"] = "uuid", ["description"] = "Write into this changeset." },
                },
                ["required"] = new JsonArray("path"),
            },
            Annotations("uploads.create"), UploadAssetAsync);

        // Developer tools: the coding agent's side of the loop.
        Custom("schema_status", "Schema status", "Whether the host has applied the code's schema: pending steps (a schema apply would run them) and retired fields still served.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, ReadOnly(), (_, ct) => SchemaCommands.StatusAsync(_server.Connection, ct));
        Mapped("schema_plan", "Schema plan", "schema.plan", "The schema plan: each step from the applied manifest to the code's, consumer-safe or breaking, destructive or not.");
        Custom("codegen", "Generate the TypeScript types", "Regenerate the front end's aronia.gen.ts from the model's manifest (aronia codegen). With check true, write nothing and say whether it is out of date.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["check"] = new JsonObject { ["type"] = "boolean", ["description"] = "Only check." } } },
            new JsonObject { ["readOnlyHint"] = false, ["destructiveHint"] = false, ["idempotentHint"] = true, ["openWorldHint"] = false }, CodegenAsync);

    }

    public IEnumerable<JsonNode> Definitions() => _tools.Select(t => (JsonNode)new JsonObject
    {
        ["name"] = t.Name,
        ["title"] = t.Title,
        ["description"] = t.Description,
        ["inputSchema"] = t.InputSchema.DeepClone(),
        ["annotations"] = t.Annotations.DeepClone(),
    });

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A tool's failure is its result (isError), never a dead server.")]
    public async Task<JsonObject> CallAsync(string name, JsonNode? arguments, CancellationToken cancellationToken)
    {
        var tool = _tools.FirstOrDefault(t => t.Name == name) ?? throw new McpToolNotFoundException($"There is no tool '{name}'.");
        var warnings = _server.Connection.Output.Warnings;
        var before = warnings.Count;
        JsonObject Finish(JsonObject structured, bool isError) => Result(WithWarnings(structured, warnings.Skip(before).ToList()), isError);
        try
        {
            var args = CheckArguments(arguments);
            var result = await tool.Call(args, cancellationToken).ConfigureAwait(false);
            if (name == "request_review" && HostAddresses.Page(_server.Connection.BaseUrl, (string?)result["review"]?["approvalPath"]) is { } url)
            {
                // The step the policy reserves for a person: the approval page, opened through URL elicitation where the host can.
                result["approvalUrl"] = url;
                result["approval"] = await AskForApprovalAsync(url,
                    $"\"{Commands.Render.ChangesetName(result)}\" is ready for review. A person approves it on its approval page (with their passkey); the assistant can't.", cancellationToken).ConfigureAwait(false);
            }
            return Finish(result, isError: false);
        }
        catch (CliProblemException e)
        {
            var p = e.Problem;
            var error = new JsonObject
            {
                ["code"] = p.Code, ["reason"] = p.Reason, ["message"] = p.Message, ["hint"] = p.Hint,
                ["fix"] = p.Fix?.DeepClone(), ["details"] = p.Details?.DeepClone(),
            };
            if (p.Reason is "approvalRequired" or "approvalStale" && HostAddresses.Page(_server.Connection.BaseUrl, (string?)p.Details?["approvalPath"]) is { } url)
            {
                error["approvalUrl"] = url;
                error["approval"] = await AskForApprovalAsync(url, $"{p.Message} A person approves it on its approval page; then publish it again.", cancellationToken).ConfigureAwait(false);
            }
            return Finish(new JsonObject { ["error"] = error }, isError: true);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Finish(new JsonObject { ["error"] = new JsonObject { ["code"] = "internal", ["reason"] = "unexpected", ["message"] = e.Message } }, isError: true);
        }
    }

    /// <summary>Adds a tool call's CLI warnings to its answer's warnings, as the CLI's JSON envelope carries them.</summary>
    private static JsonObject WithWarnings(JsonObject structured, IReadOnlyList<JsonNode> added)
    {
        if (added.Count == 0)
        {
            return structured;
        }
        if (structured["warnings"] is not JsonArray warnings)
        {
            warnings = [];
            structured["warnings"] = warnings;
        }
        foreach (var warning in added)
        {
            var text = warning.ToJsonString();
            if (!warnings.Any(existing => existing?.ToJsonString() == text))
            {
                warnings.Add(warning.DeepClone());
            }
        }
        return structured;
    }

    private static JsonObject CheckArguments(JsonNode? arguments)
    {
        if (arguments is not (null or JsonObject))
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", "The arguments must be an object."));
        }
        try
        {
            RequestJson.Check(arguments);
            return arguments as JsonObject ?? [];
        }
        catch (JsonException e)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", $"The arguments aren't valid JSON: {e.Message}"));
        }
    }

    /// <summary>Points the user at an approval page: URL elicitation where the host supports it, else the URL in the result for the agent to give the user.</summary>
    private async Task<JsonObject> AskForApprovalAsync(string url, string message, CancellationToken ct)
    {
        if (await _server.ElicitUrlAsync(message, url, ct).ConfigureAwait(false) is not { } answer)
        {
            return new JsonObject { ["url"] = url, ["elicited"] = false, ["message"] = "Give the user this link: a person approves there (agents can't approve)." };
        }
        var action = (string?)answer["action"];
        return new JsonObject
        {
            ["url"] = url,
            ["elicited"] = true,
            ["action"] = action,
            ["message"] = action == "accept" ? "The approval page was opened for the user. Once a person approves it, publish it (ask the user first)." : "The user didn't open the approval page.",
        };
    }

    // The JSON once, as text: the tools declare no output schema, and a host that passes both to the model reads it twice.
    private static JsonObject Result(JsonObject structured, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString() }),
        ["isError"] = isError,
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

    private void Custom(string name, string title, string description, JsonObject schema, JsonObject annotations, Func<JsonObject, CancellationToken, Task<JsonObject>> call) =>
        _tools.Add(new Tool(name, title, description, schema, annotations, call));

    /// <summary>A tool that is one operation: its input schema (with dryRun, and confirmToken where it applies), its annotations, the confirmation flow.</summary>
    private void Mapped(string name, string title, string operationName, string description, JsonObject? extra = null)
    {
        if (_catalog.Find(operationName) is not { } operation)
        {
            return;
        }
        var schema = operation.Input?.DeepClone().AsObject() ?? new JsonObject { ["type"] = "object" };
        var properties = schema["properties"] as JsonObject ?? [];
        schema["properties"] = properties;
        foreach (var (key, value) in extra ?? [])
        {
            properties[key] = value?.DeepClone();
        }
        if (!operation.IsRead)
        {
            properties["dryRun"] = new JsonObject { ["type"] = "boolean", ["description"] = "Run it and roll it back: see what would happen and get a confirmToken." };
            properties["confirmToken"] = new JsonObject { ["type"] = "string", ["description"] = "The confirmToken from this tool's dry run, once the user agreed." };
        }
        // Tool inputs are checked by the host's operation schema; MCP clients only need the shape.
        schema.Remove("additionalProperties");
        schema.Remove("unevaluatedProperties");
        _tools.Add(new Tool(name, title, description, schema, Annotations(operationName), (args, ct) => RunAsync(name, operation, args, ct)));
    }

    /// <summary>A tool's flag (dryRun, full, diff): a JSON boolean or absent; anything else is a usage problem, as on HTTP.</summary>
    private static bool Flag(JsonNode? value, string name) => value switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag,
        _ => throw new CliProblemException(new CliProblem("usage", "badInput", $"'{name}' is true or false.", Hint: $"Send {name} as a JSON boolean, or leave it out.")),
    };

    private async Task<JsonObject> RunAsync(string toolName, CatalogOperation operation, JsonObject args, CancellationToken ct)
    {
        var input = (JsonObject)args.DeepClone();
        var dryRun = Flag(input["dryRun"], "dryRun");
        var confirmToken = (string?)input["confirmToken"];
        var full = Flag(input["full"], "full");
        var diff = Flag(input["diff"], "diff");
        var diffCursor = toolName == "get_changeset" ? (string?)input["diffCursor"] : null;
        input.Remove("dryRun");
        input.Remove("confirmToken");
        var select = (string?)input["select"];
        if (toolName == "get_entry")
        {
            input.Remove("full");
            input.Remove("select");
        }
        if (toolName == "get_changeset")
        {
            input.Remove("diff");
            input.Remove("diffCursor");
        }
        var connection = _server.Connection;
        await connection.SignInAsync(ct).ConfigureAwait(false);
        CallResult result;
        if (operation.IsRead || dryRun || confirmToken is not null)
        {
            result = await OperationCaller.CallAsync(connection, operation, input, new CallOptions { DryRun = dryRun && !operation.IsRead, ConfirmToken = confirmToken }, ct).ConfigureAwait(false);
        }
        else if (operation.NeedsConfirmation)
        {
            return await ConfirmAsync(toolName, operation, input, ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                result = await OperationCaller.CallAsync(connection, operation, input, new CallOptions(), ct).ConfigureAwait(false);
            }
            catch (CliProblemException e) when (e.Problem.Code == "needs_confirmation")
            {
                return await ConfirmAsync(toolName, operation, input, ct).ConfigureAwait(false);
            }
        }
        var data = result.Data is JsonObject obj ? obj : new JsonObject { ["result"] = result.Data?.DeepClone() };
        if (toolName == "get_entry" && select is not null && data["fields"] is JsonObject fields)
        {
            data["fields"] = ContentCommands.Select(fields, select);
        }
        else if (toolName == "get_entry" && !full)
        {
            data = (JsonObject)Render.Truncate(data)!;
        }
        if (!operation.IsRead)
        {
            data = TrimWrite(data);
        }
        if (toolName == "get_changeset" && (diff || diffCursor is not null))
        {
            var diffInput = new JsonObject { ["changeset"] = input["changeset"]?.DeepClone() };
            if (diffCursor is not null)
            {
                diffInput["cursor"] = diffCursor;
            }
            var changes = await OperationCaller.CallAsync(connection, _catalog.Get("changesets.diff"), diffInput, new CallOptions(), ct).ConfigureAwait(false);
            data["diff"] = changes.Data?.DeepClone();
        }
        if (result.DryRun)
        {
            return new JsonObject { ["dryRun"] = true, ["confirmToken"] = result.ConfirmToken, ["result"] = data };
        }
        return data;
    }

    /// <summary>
    /// A publishing or destructive call without a token: its dry run, then the user's answer through elicitation where the
    /// host supports it, or the dry run and the token for the agent to show the user (08, human in the loop).
    /// </summary>
    private async Task<JsonObject> ConfirmAsync(string toolName, CatalogOperation operation, JsonObject input, CancellationToken ct)
    {
        var connection = _server.Connection;
        var dry = await OperationCaller.CallAsync(connection, operation, input, new CallOptions { DryRun = true }, ct).ConfigureAwait(false);
        if (dry.ConfirmToken is null)
        {
            var done = await OperationCaller.CallAsync(connection, operation, input, new CallOptions(), ct).ConfigureAwait(false);
            return done.Data as JsonObject ?? new JsonObject { ["result"] = done.Data?.DeepClone() };
        }
        var summary = Render.Text(dry.Data, "  ");
        var answer = await _server.ElicitAsync($"{operation.Name} on {connection.Name}: confirm?\n{(summary.Length > 1500 ? summary[..1500] + "…" : summary)}",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["confirm"] = new JsonObject { ["type"] = "boolean", ["title"] = "Yes, go ahead", ["description"] = $"Run {operation.Name} as shown." } },
                ["required"] = new JsonArray("confirm"),
            }, ct).ConfigureAwait(false);
        if (answer is not null)
        {
            if ((string?)answer["action"] == "accept" && (bool?)answer["content"]?["confirm"] == true)
            {
                var done = await OperationCaller.CallAsync(connection, operation, input, new CallOptions { ConfirmToken = dry.ConfirmToken }, ct).ConfigureAwait(false);
                return done.Data as JsonObject ?? new JsonObject { ["result"] = done.Data?.DeepClone() };
            }
            return new JsonObject { ["declined"] = true, ["message"] = "The user didn't confirm, so nothing changed. Don't retry unless they ask." };
        }
        return new JsonObject
        {
            ["needsConfirmation"] = true,
            ["message"] = $"Nothing changed yet. Show the user this dry run and ask. Only if they agree, call {toolName} again with the same arguments and confirmToken.",
            ["confirmToken"] = dry.ConfirmToken,
            ["dryRun"] = dry.Data?.DeepClone(),
        };
    }

    private async Task<JsonObject> CallOperationAsync(string operation, JsonObject input, CancellationToken ct)
    {
        await _server.Connection.SignInAsync(ct).ConfigureAwait(false);
        var result = await OperationCaller.CallAsync(_server.Connection, _catalog.Get(operation), input, new CallOptions(), ct).ConfigureAwait(false);
        return result.Data as JsonObject ?? [];
    }

    private async Task<JsonObject> UploadAssetAsync(JsonObject args, CancellationToken ct)
    {
        var connection = _server.Connection;
        var folder = connection.Config is { } config ? System.IO.Path.GetDirectoryName(config.Path)! : _server.Context.WorkingDirectory;
        var relative = ((string?)args["path"] ?? "").Replace('\\', '/');
        if (relative.Length == 0)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", "upload_asset needs the file's path."));
        }
        var path = Plans.PlanFile.ResolveReference("@" + relative, folder, "upload_asset");
        var sha = await Plans.PlanAssets.EnsureUploadedAsync(connection, path, ct).ConfigureAwait(false);
        var blob = await CallOperationAsync("uploads.get", new JsonObject { ["sha256"] = sha }, ct).ConfigureAwait(false);
        var mediaType = (string?)blob["mediaType"] ?? "application/octet-stream";
        var type = (string?)args["type"] ?? (mediaType.Split('/')[0] is "image" or "video" or "audio" ? mediaType.Split('/')[0] : "file");
        var fields = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = System.IO.Path.GetFileName(path) } };
        if ((string?)args["alt"] is { } alt)
        {
            fields["alt"] = alt;
        }
        var input = new JsonObject { ["type"] = type, ["fields"] = fields };
        if ((string?)args["locale"] is { } locale)
        {
            input["locale"] = locale;
        }
        if ((string?)args["changeset"] is { } changeset)
        {
            input["changeset"] = changeset;
        }
        var created = await CallOperationAsync("entries.create", input, ct).ConfigureAwait(false);
        created["blob"] = blob;
        return created;
    }

    private async Task<JsonObject> CodegenAsync(JsonObject args, CancellationToken ct)
    {
        var context = _server.Context;
        var buffer = new StringWriter();
        var quiet = new CliContext { Out = buffer, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = context.WorkingDirectory, GetEnvironmentVariable = context.GetEnvironmentVariable };
        var output = new CliOutput(quiet, OutputFormat.Json);
        var code = await CliRunner.RunAsync(output, () => CodegenCommand.RunAsync(quiet, output, new CodegenCommand.CodegenOptions(null, null, null, false, (bool?)args["check"] == true), ct), ct).ConfigureAwait(false);
        var envelope = JsonNode.Parse(buffer.ToString().Trim().Split('\n')[^1])!.AsObject();
        if (code != ExitCodes.Ok && envelope["error"] is JsonObject error)
        {
            throw new CliProblemException(new CliProblem((string?)error["code"] ?? "internal", (string?)error["reason"] ?? "codegen", (string?)error["message"] ?? "codegen failed",
                (string?)error["hint"], error["fix"]?.DeepClone() as JsonObject));
        }
        return envelope["data"]?.DeepClone() as JsonObject ?? [];
    }

    private static JsonObject ReadOnly() => new() { ["readOnlyHint"] = true, ["destructiveHint"] = false, ["idempotentHint"] = true, ["openWorldHint"] = false };

    /// <summary>MCP annotations from an operation's metadata: effect read → read-only; publishing, destructive and external effects → destructive; external → open world.</summary>
    private JsonObject Annotations(string operationName, bool? readOnly = null)
    {
        if (_catalog.Find(operationName) is not { } operation)
        {
            return ReadOnly();
        }
        if (readOnly is null && operation.McpTool?.Annotations is { } declared)
        {
            // The host's rule (McpToolRules in the core), the same the remote MCP server uses.
            return declared.DeepClone().AsObject();
        }
        var isRead = readOnly ?? operation.IsRead;
        return new JsonObject
        {
            ["readOnlyHint"] = isRead,
            ["destructiveHint"] = !isRead && (operation.Destructive || operation.Effect is "publish" or "destructive" or "external"),
            ["idempotentHint"] = isRead || operation.Idempotent,
            ["openWorldHint"] = operation.Effect == "external",
        };
    }
}
