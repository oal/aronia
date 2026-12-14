using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Assistant;

/// <summary>What a tool call came to.</summary>
internal abstract record ToolOutcome(string Content)
{
    /// <summary>The operation's result.</summary>
    public sealed record Done(string Content, JsonObject Data) : ToolOutcome(Content);

    /// <summary>A problem, which goes back to the model as the tool's result.</summary>
    public sealed record Refused(string Content, string Reason) : ToolOutcome(Content);

    /// <summary>A write that needs the person's confirmation: its dry run and the token (kept by the host).</summary>
    public sealed record Confirm(string Operation, JsonObject Input, JsonObject DryRun, string Token, DateTimeOffset Expires) : ToolOutcome("");
}

/// <summary>
/// The assistant's tools (docs/spec/08-agents.md#its-tools): the catalog's operations marked <c>[McpTool(Assistant = true)]</c>,
/// with the MCP servers' names and descriptions, sorted by name, each with its operation's input schema (writes without
/// <c>changeset</c> and <c>target</c>: the loop sets them), so the list is the same bytes for every person on the host.
/// Every call runs through the executor as the assistant's actor; a problem is the tool's result.
/// </summary>
public sealed partial class AssistantTools
{
    private sealed record ToolEntry(AIFunctionDeclaration Declaration, OperationDescriptor Operation);

    private readonly OperationExecutor _executor;
    private readonly ILogger<AssistantTools> _logger;
    private readonly SortedDictionary<string, ToolEntry> _tools = new(StringComparer.Ordinal);

    /// <summary>The longest rich text <c>get_entry</c> returns whole without <c>full</c> (characters of its JSON).</summary>
    private const int TruncateAbove = 2000;

    public AssistantTools(OperationExecutor executor, ILogger<AssistantTools> logger)
    {
        _executor = executor;
        _logger = logger;
        foreach (var operation in executor.Catalog.Operations.Where(o => o.Metadata.McpTool is { Assistant: true }))
        {
            var tool = operation.Metadata.McpTool!;
            if (_tools.ContainsKey(tool.Name))
            {
                continue;
            }
            var schema = JsonNode.Parse(executor.Catalog.InputSchema(operation).GetRawText())!.AsObject();
            schema.Remove("additionalProperties");
            schema.Remove("unevaluatedProperties");
            schema.Remove("$schema");
            var properties = schema["properties"] as JsonObject ?? [];
            schema["properties"] = properties;
            if (IsWrite(operation))
            {
                properties.Remove("changeset");
                properties.Remove("target");
                if (schema["required"] is JsonArray required)
                {
                    schema["required"] = new JsonArray([.. required.Where(r => (string?)r is not ("changeset" or "target")).Select(r => r?.DeepClone())]);
                }
            }
            if (tool.Name == "get_entry")
            {
                properties["full"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return long rich-text fields whole." };
                properties["select"] = new JsonObject { ["type"] = "string", ["description"] = "Only these fields (comma-separated), returned whole." };
            }
            var element = JsonSerializer.SerializeToElement(schema, AssistantJsonContext.Default.JsonObject);
            _tools[tool.Name] = new ToolEntry(AIFunctionFactory.CreateDeclaration(tool.Name, Describe(tool.Description ?? operation.Metadata.Summary), element), operation);
        }
    }

    /// <summary>
    /// A tool's description for the assistant: the MCP tools' text, where it tells an agent it chooses its changeset (its
    /// per-client one, a named one or shared) said as the assistant's case, its conversation's changeset. The same text
    /// every time, so the cached prefix stays stable.
    /// </summary>
    internal static string Describe(string description) =>
        PerClient().Replace(description, "this conversation's changeset");

    [System.Text.RegularExpressions.GeneratedRegex(@"your per-client changeset unless you name a changeset or target shared(; the result's target says which)?")]
    private static partial System.Text.RegularExpressions.Regex PerClient();

    /// <summary>The tool declarations, sorted by name.</summary>
    public IReadOnlyList<AITool> Declarations => [.. _tools.Values.Select(t => (AITool)t.Declaration)];

    /// <summary>The tools' names, sorted.</summary>
    public IReadOnlyList<string> Names => [.. _tools.Keys];

    private static bool IsWrite(OperationDescriptor operation) => operation.Metadata.Effect != Effect.Read;

    /// <summary>Whether a tool writes (so its target is the conversation's changeset).</summary>
    internal bool Writes(string name) => _tools.TryGetValue(name, out var tool) && IsWrite(tool.Operation);

    /// <summary>
    /// Runs a tool as <paramref name="actor"/>, with <paramref name="changeset"/> as every write's target. A write that needs
    /// confirming comes back as its dry run and token; a problem as the tool's result.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A tool's failure is its result, never a dead turn.")]
    internal async Task<ToolOutcome> RunAsync(Actor actor, string name, JsonObject arguments, Guid? changeset, CancellationToken ct)
    {
        if (!_tools.TryGetValue(name, out var tool))
        {
            return Problem("not_found", "tool", $"There is no tool '{name}'.", "Use one of the tools you were given.");
        }
        var operation = tool.Operation;
        var input = (JsonObject)arguments.DeepClone();
        var full = name == "get_entry" && Take(input, "full") is JsonValue f && f.TryGetValue<bool>(out var whole) && whole;
        var select = name == "get_entry" ? Take(input, "select") is JsonValue s && s.TryGetValue<string>(out var text) ? text : null : null;
        if (IsWrite(operation))
        {
            input.Remove("target");
            input.Remove("dryRun");
            input.Remove("confirmToken");
            if (changeset is { } id)
            {
                input["changeset"] = id.ToString();
            }
            else
            {
                input.Remove("changeset");
            }
        }
        try
        {
            OperationOutcome outcome;
            try
            {
                outcome = await RunAsync(actor, operation, input, dryRun: false, null, ct).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NeedsConfirmation)
            {
                var dry = await RunAsync(actor, operation, input, dryRun: true, null, ct).ConfigureAwait(false);
                if (dry.ConfirmToken is not { } token)
                {
                    throw;
                }
                return new ToolOutcome.Confirm(operation.Name, input, Trim(Serialize(operation, dry.Result)), token, dry.ConfirmTokenExpires ?? DateTimeOffset.MaxValue);
            }
            return Shape(operation, outcome.Result, name, full, select);
        }
        catch (ProblemException ex)
        {
            return Problem(ex.Problem);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure(_logger, name, ex);
            return Problem("internal", "unexpected", "The tool failed unexpectedly.", "Tell the person; trying again may help.");
        }
    }

    /// <summary>Runs a confirmed write with the dry run's token.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A tool's failure is its result, never a dead turn.")]
    internal async Task<ToolOutcome> ConfirmAsync(Actor actor, string toolName, string operationName, JsonObject input, string token, CancellationToken ct)
    {
        var operation = _executor.Catalog.Find(operationName)!;
        try
        {
            var outcome = await RunAsync(actor, operation, input, dryRun: false, token, ct).ConfigureAwait(false);
            return Shape(operation, outcome.Result, toolName, false, null);
        }
        catch (ProblemException ex)
        {
            return Problem(ex.Problem);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure(_logger, toolName, ex);
            return Problem("internal", "unexpected", "The tool failed unexpectedly.", "Tell the person; trying again may help.");
        }
    }

    private async Task<OperationOutcome> RunAsync(Actor actor, OperationDescriptor operation, JsonObject input, bool dryRun, string? confirmToken, CancellationToken ct)
    {
        var value = await _executor.BindInputAsync(operation, input, ct).ConfigureAwait(false);
        return await _executor.RunAsync(operation, value, new ExecutionOptions(actor, dryRun) { ConfirmToken = confirmToken }, ct).ConfigureAwait(false);
    }

    private ToolOutcome.Done Shape(OperationDescriptor operation, object? result, string name, bool full, string? select)
    {
        var data = Serialize(operation, result);
        if (select is not null && data["fields"] is JsonObject fields)
        {
            var wanted = select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            data["fields"] = new JsonObject(fields.Where(f => wanted.Contains(f.Key)).Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone())));
        }
        else if (name == "get_entry" && !full)
        {
            data = (JsonObject)Truncate(data)!;
        }
        var shaped = IsWrite(operation) ? Trim(data) : data;
        return new ToolOutcome.Done(shaped.ToJsonString(), data);
    }

    private JsonObject Serialize(OperationDescriptor operation, object? result)
    {
        var node = result is null ? null : JsonSerializer.SerializeToNode(result, _executor.Catalog.ResultInfo(operation));
        return node as JsonObject ?? new JsonObject { ["result"] = node };
    }

    /// <summary>A write's result names the entry it wrote instead of repeating its fields (its changes say what changed), as MCP's do.</summary>
    private static JsonObject Trim(JsonObject data)
    {
        if (data["entry"] is not JsonObject entry || entry["fields"] is null)
        {
            return data;
        }
        var trimmed = new JsonObject();
        foreach (var (key, value) in data)
        {
            trimmed[key] = key == "entry"
                ? new JsonObject
                {
                    ["id"] = entry["id"]?.DeepClone(), ["type"] = entry["type"]?.DeepClone(), ["locale"] = entry["locale"]?.DeepClone(), ["sys"] = entry["sys"]?.DeepClone(),
                    ["withheld"] = entry["withheld"]?.DeepClone(),
                }
                : value?.DeepClone();
        }
        return trimmed;
    }

    private static ToolOutcome.Refused Problem(Problem p)
    {
        var error = new JsonObject { ["code"] = p.Code.WireName(), ["reason"] = p.Reason, ["message"] = p.Detail ?? p.Title, ["hint"] = p.Hint };
        if (p.Errors.Count > 0)
        {
            error["errors"] = new JsonArray([.. p.Errors.Select(e => (JsonNode)new JsonObject { ["pointer"] = e.Pointer, ["code"] = e.Code, ["message"] = e.Message })]);
        }
        return new ToolOutcome.Refused(new JsonObject { ["error"] = error }.ToJsonString(), p.Reason ?? p.Code.WireName());
    }

    private static ToolOutcome.Refused Problem(string code, string reason, string message, string hint) =>
        new(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["reason"] = reason, ["message"] = message, ["hint"] = hint } }.ToJsonString(), reason);

    private static JsonNode? Take(JsonObject input, string name)
    {
        var value = input[name];
        input.Remove(name);
        return value;
    }

    /// <summary>Long rich text shortened to a preview, unless <c>full</c>.</summary>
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

    [LoggerMessage(Level = LogLevel.Error, Message = "The assistant's tool {Tool} failed")]
    private static partial void LogFailure(ILogger logger, string tool, Exception exception);
}

/// <summary>
/// The system text (docs/spec/08-agents.md#the-assistants-rules): the assistant's rules, the site's instructions, and a
/// compact summary of the content model. The same for every person and turn until a deploy or a schema change: nothing
/// per person, date or page goes in it.
/// </summary>
public sealed class AssistantPrompt
{
    public AssistantPrompt(AssistantOptions options, SchemaRegistry schema, IHostEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(schema);
        var rules = new StringBuilder("# Your rules\n\n").Append(AssistantRules.Text);
        var instructions = options.Instructions;
        if (options.InstructionsFile is { Length: > 0 } file)
        {
            var path = Path.IsPathRooted(file) ? file : Path.Combine(environment?.ContentRootPath ?? AppContext.BaseDirectory, file);
            instructions = File.ReadAllText(path);
        }
        if (instructions is { Length: > 0 })
        {
            rules.Append("\n\n# The site's instructions\n\n").Append(instructions.Trim());
        }
        Rules = rules.ToString();
        Schema = Summarize(JsonNode.Parse(schema.Model.ManifestJson)!.AsObject());
    }

    /// <summary>The first system block: the rules and the site's instructions.</summary>
    public string Rules { get; }

    /// <summary>The second system block: the content model.</summary>
    public string Schema { get; }

    /// <summary>The system message the loop sends first.</summary>
    public ChatMessage Message => new(ChatRole.System, [new TextContent(Rules), new TextContent(Schema)]);

    /// <summary>The content model in a few lines per type: sites, types with their fields, components and enums.</summary>
    internal static string Summarize(JsonObject manifest)
    {
        var text = new StringBuilder("# The content model\n\nSites:");
        foreach (var site in manifest["sites"] as JsonArray ?? [])
        {
            text.Append($"\n- {(string?)site!["id"]}: locales {string.Join(", ", (site["locales"] as JsonArray ?? []).Select(l => (string?)l))} (default {(string?)site["defaultLocale"]})");
        }
        text.Append("\n\nContent types (key \"label\" (kind): fields as key \"label\" kind and flags):");
        foreach (var type in manifest["types"] as JsonArray ?? [])
        {
            var t = type!.AsObject();
            text.Append($"\n- {(string?)t["key"]} \"{(string?)t["label"] ?? (string?)t["name"]}\" ({(string?)t["kind"]}{((bool?)t["localized"] == true ? ", localized" : "")}{((bool?)t["singleton"] == true ? ", singleton" : "")})");
            if ((string?)t["description"] is { Length: > 0 } description)
            {
                text.Append(": ").Append(description);
            }
            if (t["childTypes"] is JsonArray children)
            {
                text.Append($"; children: {string.Join(", ", children.Select(c => (string?)c))}");
            }
            text.Append("\n  fields: ").Append(Fields(t["fields"] as JsonArray));
        }
        if (manifest["objects"] is JsonArray { Count: > 0 } objects)
        {
            text.Append("\n\nObjects:");
            foreach (var obj in objects)
            {
                text.Append($"\n- {(string?)obj!["name"]}: {Fields(obj["fields"] as JsonArray)}");
            }
        }
        if (manifest["enums"] is JsonArray { Count: > 0 } enums)
        {
            text.Append("\n\nEnums:");
            foreach (var e in enums)
            {
                text.Append($"\n- {(string?)e!["name"]}: {string.Join(", ", (e["values"] as JsonArray ?? []).Select(v => (string?)v))}");
            }
        }
        return text.ToString();
    }

    private static string Fields(JsonArray? fields) => string.Join("; ", (fields ?? []).Where(f => (bool?)f!["retired"] != true && (bool?)f["builtIn"] != true || (string?)f!["kind"] == "slug").Select(f =>
    {
        var field = f!.AsObject();
        var flags = new List<string> { (string?)field["kind"] ?? "" };
        if ((bool?)field["required"] == true)
        {
            flags.Add("required");
        }
        if ((bool?)field["localized"] == true)
        {
            flags.Add("localized");
        }
        if ((bool?)field["personalData"] == true)
        {
            flags.Add("personal data");
        }
        if (field["targets"] is JsonArray targets)
        {
            flags.Add("to " + string.Join("|", targets.Select(x => (string?)x)));
        }
        if (field["components"] is JsonArray components)
        {
            flags.Add("components " + string.Join("|", components.Select(x => (string?)x)));
        }
        if ((string?)field["enum"] is { } named)
        {
            flags.Add("enum " + named);
        }
        if ((string?)field["object"] is { } obj)
        {
            flags.Add("object " + obj);
        }
        if (field["constraints"]?["maxLength"] is JsonValue max)
        {
            flags.Add("max " + max.ToJsonString());
        }
        var label = (string?)field["label"] is { } l ? $" \"{l}\"" : "";
        return $"{(string?)field["key"]}{label} {string.Join(", ", flags)}";
    }));
}
