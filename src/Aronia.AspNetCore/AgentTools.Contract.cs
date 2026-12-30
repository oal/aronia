using System.Text;
using System.Text.Json.Nodes;

#if ARONIA_CLI
namespace Aronia.Cli.Mcp;
#else
namespace Aronia.AspNetCore;
#endif

/// <summary>
/// The tool contract every agent gets, whichever way it comes in (the remote MCP server, the admin assistant and the CLI's
/// stdio MCP server, docs/spec/08-agents.md#tools): a tool's definition, the inputs it takes beside its operation's, how its
/// result is shaped for a model, and how a problem is told. The CLI compiles this file too, so it uses nothing of the core;
/// each host's own part of the class makes its problems (<see cref="BadInput"/>).
/// </summary>
internal static partial class AgentTools
{
    /// <summary>The longest rich text a read returns whole when nobody asked for all of it (characters of its JSON).</summary>
    private const int TruncateAbove = 2000;

    /// <summary>A preview's length.</summary>
    private const int PreviewLength = 280;

    /// <summary>A tool made from an operation, as an agent sees it.</summary>
    public sealed record Definition(string Name, string Title, string Description, JsonObject InputSchema);

    /// <summary>The inputs a call took beside its operation's: <c>full</c> and <c>select</c> of <c>get_entry</c>, <c>diff</c> and <c>diffCursor</c> of <c>get_changeset</c>. <paramref name="Entry"/> says that the result has entries whose long rich text is shortened.</summary>
    public sealed record Extras(bool Entry, bool Full, string? Select, bool Diff, string? DiffCursor);

    /// <summary>What a tool's error says. <paramref name="Fix"/> is as the host has it (an operation with its input, or a command).</summary>
    public sealed record ToolProblem(string Code, string? Reason, string Message, string? Hint, JsonObject? Fix = null)
    {
        public IReadOnlyList<ToolProblemItem> Errors { get; init; } = [];

        /// <summary>The pages of a treeCycle, which its hint speaks of.</summary>
        public JsonNode? Pages { get; init; }
    }

    /// <summary>One of a problem's errors. <paramref name="Title"/> is a publish check's title in English and Norwegian, as the admin shows it.</summary>
    public sealed record ToolProblemItem(string Pointer, string Code, string Message, string? Entry = null, string? Locale = null,
        string? Detail = null, string? Hint = null, ToolTitle? Title = null);

    /// <summary>A text in the languages the admin speaks, English and Norwegian.</summary>
    public sealed record ToolTitle(string En, string Nb);

    /// <summary>The host's own <c>usage</c>/<c>badInput</c> problem, for an input of the wrong type.</summary>
    private static partial Exception BadInput(string message, string hint);

    /// <summary>
    /// A tool that is one operation: its input schema (copied) with the tool's extras, and with <c>dryRun</c> and
    /// <c>confirmToken</c> where the agent <paramref name="confirms"/> a write itself. The host checks input against the
    /// operation's own schema, so what only a validator needs is left out.
    /// </summary>
    public static Definition Define(string name, string title, string description, JsonObject? operationInput, bool confirms)
    {
        var schema = operationInput?.DeepClone().AsObject() ?? new JsonObject { ["type"] = "object" };
        schema.Remove("additionalProperties");
        schema.Remove("unevaluatedProperties");
        schema.Remove("$schema");
        var properties = schema["properties"] as JsonObject ?? [];
        schema["properties"] = properties;
        if (name == "get_entry")
        {
            properties["full"] = Property("boolean", "Return long rich-text fields whole.");
            properties["select"] = Property("string", "Only these fields (comma-separated), returned whole.");
        }
        if (name == "get_changeset")
        {
            properties["diff"] = Property("boolean", "Include the diff (changesets.diff): its first page of entries, with total and next.");
            properties["diffCursor"] = Property("string", "The diff's next from an earlier call: the diff's next page (implies diff).");
        }
        if (confirms)
        {
            properties["dryRun"] = Property("boolean", "Run it and roll it back: see what would happen and get a confirmToken.");
            properties["confirmToken"] = Property("string", "The confirmToken from this tool's dry run, once the user agreed.");
        }
        return new Definition(name, title, description, schema);
    }

    private static JsonObject Property(string type, string description) => new() { ["type"] = type, ["description"] = description };

    /// <summary>Takes a tool's extras out of a call's arguments, which are then the operation's.</summary>
    public static Extras TakeExtras(string tool, JsonObject input) => tool switch
    {
        "get_entry" => new Extras(true, Flag(Take(input, "full"), "full"), Words(Take(input, "select"), "select"), false, null),
        // Its select is the operation's own; the listed fields are shortened as get_entry's are.
        "find_entries" => new Extras(true, false, null, false, null),
        "get_changeset" => new Extras(false, false, null, Flag(Take(input, "diff"), "diff"), Words(Take(input, "diffCursor"), "diffCursor")),
        _ => new Extras(false, false, null, false, null),
    };

    /// <summary>A tool's flag (dryRun, full, diff): a JSON boolean or absent; anything else is a usage problem, as on HTTP.</summary>
    public static bool Flag(JsonNode? value, string name) => value switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag,
        _ => throw BadInput($"'{name}' is true or false.", $"Send {name} as a JSON boolean, or leave it out."),
    };

    /// <summary>A tool's text: a JSON string or absent; anything else is a usage problem.</summary>
    public static string? Words(JsonNode? value, string name) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        _ => throw BadInput($"'{name}' is text.", $"Send {name} as a JSON string, or leave it out."),
    };

    public static JsonNode? Take(JsonObject input, string name)
    {
        var value = input[name];
        input.Remove(name);
        return value;
    }

    /// <summary>An entry read's fields as the call asked: the selected ones whole, or every one with long rich text previewed.</summary>
    public static JsonObject ShapeEntry(JsonObject data, Extras extras)
    {
        if (extras.Select is { } select && data["fields"] is JsonObject fields)
        {
            var wanted = select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            data["fields"] = new JsonObject(fields.Where(f => wanted.Contains(f.Key)).Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone())));
            return data;
        }
        return extras.Entry && !extras.Full ? (JsonObject)Truncate(data)! : data;
    }

    /// <summary>
    /// A write's result names the entry it wrote (<c>{ id, type, locale, sys }</c>, and what was <c>withheld</c>) instead of
    /// repeating its fields: its <c>changes</c> say exactly what changed, and <c>get_entry</c> reads the rest (08, tools).
    /// </summary>
    public static JsonObject TrimWrite(JsonObject data)
    {
        if (data["entry"] is not JsonObject entry || entry["fields"] is null || data["changes"] is not JsonArray)
        {
            return data;
        }
        var trimmed = new JsonObject();
        foreach (var (key, value) in data)
        {
            if (key != "entry")
            {
                trimmed[key] = value?.DeepClone();
                continue;
            }
            var named = new JsonObject { ["id"] = entry["id"]?.DeepClone(), ["type"] = entry["type"]?.DeepClone(), ["locale"] = entry["locale"]?.DeepClone(), ["sys"] = entry["sys"]?.DeepClone() };
            if (entry["withheld"] is { } withheld)
            {
                named["withheld"] = withheld.DeepClone();
            }
            trimmed[key] = named;
        }
        return trimmed;
    }

    /// <summary>
    /// A copy with every long rich-text document (<c>{"type":"doc",…}</c>) replaced by
    /// <c>{ "$truncated": true, "length": …, "preview": "…" }</c> (docs/spec/08-agents.md#output-contract).
    /// </summary>
    public static JsonNode? Truncate(JsonNode? node) => node switch
    {
        JsonObject doc when Text(doc["type"]) == "doc" && doc["content"] is JsonArray
            && doc.ToJsonString().Length is var length && length > TruncateAbove => new JsonObject
            {
                ["$truncated"] = true,
                ["length"] = length,
                ["preview"] = Preview(doc),
            },
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Truncate(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Truncate)]),
        _ => node?.DeepClone(),
    };

    /// <summary>The start of a document's text, as its text nodes have it (a code block keeps its newlines), with a space after each paragraph, heading and list item.</summary>
    private static string Preview(JsonObject doc)
    {
        var text = new StringBuilder();
        void Walk(JsonNode? n)
        {
            if (n is not JsonObject obj || text.Length > PreviewLength)
            {
                return;
            }
            var type = Text(obj["type"]);
            if (type == "text")
            {
                text.Append(Text(obj["text"]));
            }
            foreach (var child in obj["content"] as JsonArray ?? [])
            {
                Walk(child);
            }
            if (type is "paragraph" or "heading" or "listItem")
            {
                text.Append(' ');
            }
        }
        Walk(doc);
        var s = text.ToString().Trim();
        return s.Length > PreviewLength ? Cut(s, PreviewLength) + "…" : s;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The first <paramref name="length"/> characters of a text, one fewer where that would split a surrogate pair.</summary>
    public static string Cut(string text, int length) =>
        text.Length <= length ? text : text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]) ? length - 1 : length)];

    /// <summary>
    /// A problem as a tool's result: <c>{ "error": { code, reason, message, hint, fix?, errors?, pages? } }</c>.
    /// </summary>
    /// <param name="problem">What went wrong.</param>
    /// <param name="withFix">Whether the agent is shown the fix: not where it couldn't run it as it is written.</param>
    public static JsonObject Error(ToolProblem problem, bool withFix)
    {
        var error = new JsonObject { ["code"] = problem.Code, ["reason"] = problem.Reason, ["message"] = problem.Message, ["hint"] = problem.Hint };
        if (withFix && problem.Fix is { } fix)
        {
            error["fix"] = fix.DeepClone();
        }
        if (problem.Errors.Count > 0)
        {
            error["errors"] = new JsonArray([.. problem.Errors.Select(Item)]);
        }
        if (problem.Pages is { } pages)
        {
            error["pages"] = pages.DeepClone();
        }
        return new JsonObject { ["error"] = error };
    }

    private static JsonNode Item(ToolProblemItem error)
    {
        var item = new JsonObject { ["pointer"] = error.Pointer, ["code"] = error.Code, ["message"] = error.Message };
        if (error.Detail is { } detail)
        {
            item["detail"] = detail;
        }
        if (error.Hint is { } hint)
        {
            item["hint"] = hint;
        }
        if (error.Title is { } title)
        {
            item["title"] = new JsonObject { ["en"] = title.En, ["nb"] = title.Nb };
        }
        if (error.Entry is { } entry)
        {
            item["entry"] = entry;
        }
        if (error.Locale is { } locale)
        {
            item["locale"] = locale;
        }
        return item;
    }
}
