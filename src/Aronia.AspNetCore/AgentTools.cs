using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Problems;

namespace Aronia.AspNetCore;

/// <summary>
/// What the tool servers in the host share (the remote MCP server and the admin assistant, docs/spec/08-agents.md#tools):
/// the inputs a curated tool takes beside its operation's, and how its results are shaped for a model. Which tools ask a
/// person first is the core's to say (<see cref="ConfirmationRules"/>). The CLI's stdio server keeps its own copy (it references no Aronia assembly).
/// </summary>
internal static class AgentTools
{
    /// <summary>The longest rich text <c>get_entry</c> returns whole without <c>full</c> (characters of its JSON).</summary>
    private const int TruncateAbove = 2000;

    /// <summary>A preview's length.</summary>
    private const int PreviewLength = 280;

    /// <summary>
    /// The inputs a call took beside its operation's: <c>full</c> and <c>select</c> of <c>get_entry</c> (whose select is
    /// client-side), the entry results of <c>find_entries</c> (its select is the operation's own), <c>diff</c> and
    /// <c>diffCursor</c> of <c>get_changeset</c>.
    /// </summary>
    public sealed record Extras(bool Entry, bool Full, string? Select, bool Diff, string? DiffCursor);

    /// <summary>Adds those inputs to a tool's schema.</summary>
    public static void Describe(string tool, JsonObject properties)
    {
        if (tool == "get_entry")
        {
            properties["full"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return long rich-text fields whole." };
            properties["select"] = new JsonObject { ["type"] = "string", ["description"] = "Only these fields (comma-separated), returned whole." };
        }
        if (tool == "get_changeset")
        {
            properties["diff"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the diff (changesets.diff): its first page of entries, with total and next." };
            properties["diffCursor"] = new JsonObject { ["type"] = "string", ["description"] = "The diff's next from an earlier call: the diff's next page (implies diff)." };
        }
    }

    /// <summary>Takes those inputs out of a call's arguments, which are then the operation's.</summary>
    public static Extras TakeExtras(string tool, JsonObject input) => tool switch
    {
        "get_entry" => new Extras(true, Flag(Take(input, "full"), "full"), Words(Take(input, "select"), "select"), false, null),
        "find_entries" => new Extras(true, false, null, false, null),
        "get_changeset" => new Extras(false, false, null, Flag(Take(input, "diff"), "diff"), Words(Take(input, "diffCursor"), "diffCursor")),
        _ => new Extras(false, false, null, false, null),
    };

    /// <summary>A tool's flag (dryRun, full, diff): a JSON boolean or absent; anything else is a usage problem, as on HTTP.</summary>
    public static bool Flag(JsonNode? value, string name) => value switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag,
        _ => throw Fail.Usage(UsageReason.BadInput, $"'{name}' is true or false.", $"Send {name} as a JSON boolean, or leave it out."),
    };

    /// <summary>A tool's text: a JSON string or absent; anything else is a usage problem.</summary>
    public static string? Words(JsonNode? value, string name) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        _ => throw Fail.Usage(UsageReason.BadInput, $"'{name}' is text.", $"Send {name} as a JSON string, or leave it out."),
    };

    public static JsonNode? Take(JsonObject input, string name)
    {
        var value = input[name];
        input.Remove(name);
        return value;
    }

    /// <summary>Binds a call's input and runs it through the executor as <paramref name="actor"/>.</summary>
    public static async Task<OperationOutcome> RunAsync(OperationExecutor executor, Actor actor, OperationDescriptor operation, JsonObject input, bool dryRun, string? confirmToken, CancellationToken ct)
    {
        var value = await executor.BindInputAsync(operation, input, actor, ct).ConfigureAwait(false);
        return await executor.RunAsync(operation, value, new ExecutionOptions(actor, dryRun) { ConfirmToken = confirmToken }, ct).ConfigureAwait(false);
    }

    /// <summary>A result as a JSON object (anything else goes under <c>result</c>).</summary>
    public static JsonObject Serialize(OperationExecutor executor, OperationDescriptor operation, object? result)
    {
        var node = result is null ? null : JsonSerializer.SerializeToNode(result, executor.Catalog.ResultInfo(operation));
        return node as JsonObject ?? new JsonObject { ["result"] = node };
    }

    /// <summary>
    /// An entry read's fields as the call asked: the selected ones whole, or every one with long rich text previewed.
    /// Also shortens long rich text in each entry's fields of an entry listing (<c>find_entries</c>).
    /// </summary>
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

    /// <summary>Puts the changeset's diff (a page of <c>changesets.diff</c>, read as the same actor) beside it, when the call asked.</summary>
    public static async Task AddDiffAsync(OperationExecutor executor, Actor actor, JsonObject data, JsonNode? changeset, Extras extras, CancellationToken ct)
    {
        if ((!extras.Diff && extras.DiffCursor is null) || executor.Catalog.Find("changesets.diff") is not { } operation)
        {
            return;
        }
        var input = new JsonObject { ["changeset"] = changeset?.DeepClone() };
        if (extras.DiffCursor is { } cursor)
        {
            input["cursor"] = cursor;
        }
        var value = await executor.BindInputAsync(operation, input, actor, ct).ConfigureAwait(false);
        var outcome = await executor.RunAsync(operation, value, new ExecutionOptions(actor), ct).ConfigureAwait(false);
        data["diff"] = Serialize(executor, operation, outcome.Result);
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

    /// <summary>Long rich text shortened to a preview.</summary>
    private static JsonNode? Truncate(JsonNode? node) => node switch
    {
        JsonObject doc when doc["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "doc" && doc["content"] is JsonArray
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

    private static string Preview(JsonObject doc)
    {
        var text = new StringBuilder();
        void Walk(JsonNode? n)
        {
            if (n is not JsonObject obj || text.Length > PreviewLength)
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
        return s.Length > PreviewLength ? Cut(s, PreviewLength) + "…" : s;
    }

    /// <summary>The first <paramref name="length"/> characters of a text, one fewer where that would split a surrogate pair.</summary>
    public static string Cut(string text, int length) =>
        text.Length <= length ? text : text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]) ? length - 1 : length)];
}
