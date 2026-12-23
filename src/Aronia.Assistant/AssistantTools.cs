using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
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

    /// <summary>
    /// A call that started and whose end nobody saw (it failed unexpectedly, or the turn broke off under it): it may have
    /// changed something, and the model is told so. Never said of a call that didn't run.
    /// </summary>
    public sealed record Unknown() : ToolOutcome(UnknownContent);

    private const string UnknownContent =
        "{\"error\":{\"code\":\"internal\",\"reason\":\"outcomeUnknown\",\"message\":\"The tool failed unexpectedly while it ran, so its outcome is unknown: it may have made its change.\","
        + "\"hint\":\"Read what it would have changed before trying again, and tell the person.\"}}";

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
    private sealed record ToolEntry(AIFunctionDeclaration Declaration, OperationDescriptor Operation, bool TakesChangeset);

    private readonly OperationExecutor _executor;
    private readonly ILogger<AssistantTools> _logger;
    private readonly SortedDictionary<string, ToolEntry> _tools = new(StringComparer.Ordinal);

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
            var takesChangeset = properties.ContainsKey("changeset");
            if (IsWrite(operation) && takesChangeset)
            {
                properties.Remove("changeset");
                properties.Remove("target");
                if (schema["required"] is JsonArray required)
                {
                    schema["required"] = new JsonArray([.. required.Where(r => (string?)r is not ("changeset" or "target")).Select(r => r?.DeepClone())]);
                }
            }
            AgentTools.Describe(tool.Name, properties);
            var element = JsonSerializer.SerializeToElement(schema, AssistantJsonContext.Default.JsonObject);
            _tools[tool.Name] = new ToolEntry(AIFunctionFactory.CreateDeclaration(tool.Name, Describe(tool.Description ?? operation.Metadata.Summary), element), operation, takesChangeset);
        }
        DeclarationsLength = _tools.Values.Sum(t => t.Declaration.Name.Length + t.Declaration.Description.Length + t.Declaration.JsonSchema.GetRawText().Length);
    }

    /// <summary>
    /// A tool's description for the assistant: the MCP tools' text, where it tells an agent it chooses its changeset (its
    /// per-client one, a named one or shared) said as the assistant's case, its conversation's changeset, and where it tells
    /// the agent to ask the user and pass the <c>confirmToken</c>, what happens here: the host asks the person. The same
    /// text every time, so the cached prefix stays stable.
    /// </summary>
    internal static string Describe(string description) =>
        Confirming().Replace(PerClient().Replace(description, "this conversation's changeset"),
            "The person is asked first: call it once, and they are shown what it would do and answer Apply or Don't.");

    [System.Text.RegularExpressions.GeneratedRegex(@"your per-client changeset unless you name a changeset or target shared(; the result's target says which)?")]
    private static partial System.Text.RegularExpressions.Regex PerClient();

    [System.Text.RegularExpressions.GeneratedRegex(@"Needs the confirmToken from a dry run: call it, show the user the dry run it returns, and call it again with confirmToken only if they agree\.")]
    private static partial System.Text.RegularExpressions.Regex Confirming();

    /// <summary>The declarations' size in characters, for the estimate of a call whose provider reported no usage.</summary>
    internal long DeclarationsLength { get; }

    /// <summary>The tool declarations, sorted by name.</summary>
    public IReadOnlyList<AITool> Declarations => [.. _tools.Values.Select(t => (AITool)t.Declaration)];

    /// <summary>The tools' names, sorted.</summary>
    public IReadOnlyList<string> Names => [.. _tools.Keys];

    private static bool IsWrite(OperationDescriptor operation) => operation.Metadata.Effect != Effect.Read;

    /// <summary>Whether a tool writes.</summary>
    internal bool Writes(string name) => _tools.TryGetValue(name, out var tool) && IsWrite(tool.Operation);

    /// <summary>Whether a tool writes to the changeset it is given: the loop gives it the conversation's. A module's tool may write without one (to something of its own).</summary>
    internal bool WritesToChangeset(string name) => _tools.TryGetValue(name, out var tool) && IsWrite(tool.Operation) && tool.TakesChangeset;

    /// <summary>
    /// The actor a tool runs as: confined to the conversation's changeset (the nil UUID while there is none), so the core
    /// refuses content written anywhere else, whatever the tool's handler does with its input, or is marked as.
    /// </summary>
    private static Actor Confined(Actor actor, Guid? changeset) => actor with { ConfinedTo = changeset ?? Guid.Empty };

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
        var writes = IsWrite(operation);
        var input = (JsonObject)arguments.DeepClone();
        actor = Confined(actor, changeset);
        try
        {
            var extras = AgentTools.TakeExtras(name, input);
            if (writes)
            {
                input.Remove("dryRun");
                input.Remove("confirmToken");
                if (tool.TakesChangeset)
                {
                    input.Remove("target");
                    input["changeset"] = (changeset ?? throw new InvalidOperationException($"'{name}' writes to a changeset and was given none.")).ToString();
                }
            }
            if (AgentTools.AsksFirst(operation) && await AskAsync(actor, operation, input, ct).ConfigureAwait(false) is { } ask)
            {
                return ask;
            }
            OperationOutcome outcome;
            try
            {
                outcome = await RunAsync(actor, operation, input, dryRun: false, null, ct).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (writes && ex.Problem.Code == ProblemCode.NeedsConfirmation)
            {
                if (await AskAsync(actor, operation, input, ct).ConfigureAwait(false) is { } needed)
                {
                    return needed;
                }
                throw;
            }
            return await ShapeAsync(actor, operation, outcome.Result, input, extras, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            return Problem(ex.Problem);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogFailure(_logger, name, ex);
            return writes ? new ToolOutcome.Unknown() : Problem("internal", "unexpected", "The tool failed unexpectedly. It only reads, so nothing changed.", "Tell the person; trying again may help.");
        }
    }

    /// <summary>The call's dry run and its confirm token, for the person to answer; null when there is nothing to confirm.</summary>
    private async Task<ToolOutcome.Confirm?> AskAsync(Actor actor, OperationDescriptor operation, JsonObject input, CancellationToken ct)
    {
        var dry = await RunAsync(actor, operation, input, dryRun: true, null, ct).ConfigureAwait(false);
        return dry.ConfirmToken is { } token
            ? new ToolOutcome.Confirm(operation.Name, input, AgentTools.TrimWrite(AgentTools.Serialize(_executor, operation, dry.Result)), token, dry.ConfirmTokenExpires ?? DateTimeOffset.MaxValue)
            : null;
    }

    /// <summary>Runs a confirmed write with the dry run's token. With a token that was used already, the executor answers with the first call's result.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A tool's failure is its result, never a dead turn.")]
    internal async Task<ToolOutcome> ConfirmAsync(Actor actor, string toolName, string operationName, JsonObject input, Guid? changeset, string token, CancellationToken ct)
    {
        var operation = _executor.Catalog.Find(operationName)!;
        actor = Confined(actor, changeset);
        try
        {
            var outcome = await RunAsync(actor, operation, input, dryRun: false, token, ct).ConfigureAwait(false);
            return await ShapeAsync(actor, operation, outcome.Result, input, AgentTools.TakeExtras("", input), ct).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            return Problem(ex.Problem);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogFailure(_logger, toolName, ex);
            return new ToolOutcome.Unknown();
        }
    }

    private async Task<OperationOutcome> RunAsync(Actor actor, OperationDescriptor operation, JsonObject input, bool dryRun, string? confirmToken, CancellationToken ct)
    {
        var value = await _executor.BindInputAsync(operation, input, actor, ct).ConfigureAwait(false);
        return await _executor.RunAsync(operation, value, new ExecutionOptions(actor, dryRun) { ConfirmToken = confirmToken }, ct).ConfigureAwait(false);
    }

    private async Task<ToolOutcome.Done> ShapeAsync(Actor actor, OperationDescriptor operation, object? result, JsonObject input, AgentTools.Extras extras, CancellationToken ct)
    {
        var data = AgentTools.ShapeEntry(AgentTools.Serialize(_executor, operation, result), extras);
        await AgentTools.AddDiffAsync(_executor, actor, data, input["changeset"], extras, ct).ConfigureAwait(false);
        return new ToolOutcome.Done((IsWrite(operation) ? AgentTools.TrimWrite(data) : data).ToJsonString(Conversation.ModelJson), data);
    }

    private static ToolOutcome.Refused Problem(Problem p)
    {
        p = p.Listed();
        var error = new JsonObject { ["code"] = p.Code.WireName(), ["reason"] = p.Reason, ["message"] = p.Detail ?? p.Title, ["hint"] = p.Hint };
        if (p.Errors.Count > 0)
        {
            error["errors"] = new JsonArray([.. p.Errors.Select(e => (JsonNode)new JsonObject { ["pointer"] = e.Pointer, ["code"] = e.Code, ["message"] = e.Message })]);
            if (p.ErrorCount is { } count)
            {
                error["errorCount"] = count;
            }
        }
        if (p.Extensions?["pages"] is { } pages)
        {
            // The pages of a treeCycle, which its hint speaks of.
            error["pages"] = pages.DeepClone();
        }
        return new ToolOutcome.Refused(new JsonObject { ["error"] = error }.ToJsonString(Conversation.ModelJson), p.Reason ?? p.Code.WireName());
    }

    private static ToolOutcome.Refused Problem(string code, string reason, string message, string hint) =>
        new(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["reason"] = reason, ["message"] = message, ["hint"] = hint } }.ToJsonString(Conversation.ModelJson), reason);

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

    /// <summary>The system text's size in characters, for the estimate of a call whose provider reported no usage.</summary>
    internal long Length => Rules.Length + Schema.Length;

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
