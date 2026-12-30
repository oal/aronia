using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;

namespace Aronia.Cli.Commands;

/// <summary>
/// The text of a changeset's diff (<c>aronia cs diff</c> on a terminal): each entry with what publishing would change,
/// one line per field as <c>before → after</c> (per locale), long values and rich text summarised, references by
/// title, created, deleted and moved entries said so. JSON output stays the API's result.
/// </summary>
internal static class DiffText
{
    /// <summary>Strings longer than this are cut, with an ellipsis.</summary>
    public const int ValueLength = 60;

    /// <summary>At most this many entries.get calls per page for names (referenced entries, moved pages' parents); past it, ids.</summary>
    public const int MaxLookups = 40;

    /// <summary>Reads the names the text shows (titles of referenced entries, moved pages' parents before and after), then renders the page.</summary>
    public static async Task<string> RenderAsync(Connection connection, JsonObject diff, CancellationToken ct)
    {
        var changeset = (string?)diff["changeset"];
        var names = new DiffNames();
        var entries = diff["entries"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        foreach (var entry in entries)
        {
            if ((string?)entry["entry"] is { } id && (string?)entry["title"] is { } title)
            {
                names.Titles[id] = title;
            }
        }
        var catalog = await connection.DispatchCatalogAsync(ct).ConfigureAwait(false);
        var get = catalog.Get("entries.get");
        var calls = 0;
        async Task<JsonNode?> GetAsync(string id, bool inChangeset)
        {
            if (calls++ >= MaxLookups)
            {
                return null;
            }
            var input = new JsonObject { ["entry"] = id };
            if (inChangeset && changeset is not null)
            {
                input["changeset"] = changeset;
            }
            try
            {
                return (await OperationCaller.CallAsync(connection, get, input, new CallOptions(), ct).ConfigureAwait(false)).Data;
            }
            catch (CliProblemException)
            {
                // Gone, or not visible to this actor: the id stands in for its name.
                return null;
            }
        }
        foreach (var entry in entries.Where(e => e["changes"]?.AsArray().Any(c => (string?)c?["kind"] == "move") == true))
        {
            var id = (string)entry["entry"]!;
            var before = (string?)(await GetAsync(id, inChangeset: false).ConfigureAwait(false))?["sys"]?["parent"];
            var after = (string?)(await GetAsync(id, inChangeset: true).ConfigureAwait(false))?["sys"]?["parent"];
            names.Parents[id] = (before, after);
        }
        var wanted = new List<string>();
        foreach (var change in entries.SelectMany(Changes))
        {
            References(change["before"], wanted);
            References(change["after"], wanted);
        }
        wanted.AddRange(names.Parents.Values.SelectMany(p => new[] { p.Before, p.After }).OfType<string>());
        foreach (var id in wanted.Distinct(StringComparer.Ordinal).Where(id => !names.Titles.ContainsKey(id)).ToList())
        {
            if ((string?)(await GetAsync(id, inChangeset: true).ConfigureAwait(false))?["sys"]?["title"] is { } title)
            {
                names.Titles[id] = title;
            }
        }
        return Text(diff, names);
    }

    /// <summary>The page as text, with the names read for it.</summary>
    public static string Text(JsonObject diff, DiffNames names)
    {
        var text = new StringBuilder();
        var total = (int?)diff["total"] ?? 0;
        text.Append($"changeset {diff["changeset"]}  [{diff["state"]}]  {total} {(total == 1 ? "entry" : "entries")}");
        if ((bool?)diff["review"]?["approved"] == true)
        {
            text.Append("  approved");
        }
        else if ((bool?)diff["review"]?["approvalStale"] == true)
        {
            text.Append("  approval stale (changed since)");
        }
        text.Append($"\ncontentHash: {diff["contentHash"]}\n");
        var entries = diff["entries"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        if (entries.Count == 0)
        {
            text.Append("\n(no changes)\n");
        }
        foreach (var entry in entries)
        {
            Entry(text, entry, names);
        }
        return text.ToString().TrimEnd('\n');
    }

    private static void Entry(StringBuilder text, JsonObject entry, DiffNames names)
    {
        var id = (string?)entry["entry"];
        var created = (bool?)entry["created"] == true;
        var structural = entry["changes"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        text.Append('\n').Append(entry["type"]);
        if ((string?)entry["title"] is { Length: > 0 } title)
        {
            text.Append(' ').Append(Quote(title));
        }
        text.Append("  ").Append(id);
        if (created)
        {
            text.Append("  created");
        }
        foreach (var kind in new[] { "delete", "restore" })
        {
            if (structural.Any(c => (string?)c["kind"] == kind && c["locale"] is null))
            {
                text.Append(kind == "delete" ? "  deleted" : "  restored");
            }
        }
        text.Append('\n');
        foreach (var change in structural)
        {
            var locale = (string?)change["locale"] is { } l ? $" [{l}]" : "";
            switch ((string?)change["kind"])
            {
                case "move" when id is not null && names.Parents.TryGetValue(id, out var parents) && parents.Before == parents.After:
                    text.Append($"  moved among its siblings under {Parent(parents.After, names)}\n");
                    break;
                case "move" when id is not null && names.Parents.TryGetValue(id, out var parents):
                    text.Append($"  moved: parent {Parent(parents.Before, names)} → {Parent(parents.After, names)}\n");
                    break;
                case "move":
                    text.Append("  moved\n");
                    break;
                case "unpublish":
                    text.Append($"  unpublished{locale}\n");
                    break;
                case "delete" or "restore" when change["locale"] is null:
                    break;
                case { } other:
                    text.Append($"  {other}{locale}\n");
                    break;
            }
        }
        foreach (var part in entry["parts"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var prefix = (string?)part["locale"] is { } locale ? $"[{locale}] " : "";
            foreach (var change in part["changes"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                text.Append("  ").Append(prefix).Append(Field(change, created, names)).Append('\n');
            }
            foreach (var conflict in part["conflicts"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                text.Append("  ").Append(prefix).Append($"conflict on {conflict["field"]}: published now {Value(conflict["theirs"], names)}, this draft {Value(conflict["mine"], names)}\n");
            }
        }
    }

    /// <summary>One field change: <c>path: before → after</c>, or for a created entry <c>path: value</c>.</summary>
    private static string Field(JsonObject change, bool created, DiffNames names)
    {
        var path = (string?)change["path"] ?? "";
        var before = change["before"];
        var after = change["after"];
        if (path.EndsWith("#order", StringComparison.Ordinal))
        {
            return $"{path[..^"#order".Length]}: reordered";
        }
        if (IsItem(before) || IsItem(after))
        {
            var item = (before ?? after) as JsonObject;
            var type = (string?)item?["type"] ?? (string?)change["component"];
            return $"{path}: {(before is null ? "added" : after is null ? "removed" : "changed")}{(type is null ? "" : $" ({type})")}";
        }
        if (before is JsonObject from && Render.IsRichText(from) && after is JsonObject to && Render.IsRichText(to))
        {
            return $"{path}: {RichTextChange(Render.PlainText(from), Render.PlainText(to))}";
        }
        return created && before is null ? $"{path}: {Value(after, names)}" : $"{path}: {Value(before, names)} → {Value(after, names)}";
    }

    /// <summary>How rich text changed, in characters of its text: what differs between the common start and end.</summary>
    internal static string RichTextChange(string before, string after)
    {
        if (before == after)
        {
            return "rich text changed (formatting only)";
        }
        var start = 0;
        while (start < before.Length && start < after.Length && before[start] == after[start])
        {
            start++;
        }
        var end = 0;
        while (end < before.Length - start && end < after.Length - start && before[^(end + 1)] == after[^(end + 1)])
        {
            end++;
        }
        return $"rich text changed (+{after.Length - start - end}/−{before.Length - start - end} chars)";
    }

    /// <summary>A value on one line: strings quoted and cut, references and links by title, rich text and long JSON summarised.</summary>
    internal static string Value(JsonNode? value, DiffNames names)
    {
        switch (value)
        {
            case null:
                return "(none)";
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                return Quote(v.GetValue<string>());
            case JsonValue v:
                return v.ToJsonString();
            case JsonObject doc when Render.IsRichText(doc):
                return $"rich text ({Render.PlainText(doc).Length} chars)";
            case JsonObject reference when Reference(reference) is { } id:
                return Name(id, (string?)reference["type"], names);
            case JsonObject link when (string?)link["kind"] == "internal" && link["ref"] is JsonObject target && Reference(target) is { } id:
            {
                var query = (string?)link["query"] is { Length: > 0 } q ? "?" + q : "";
                var anchor = (string?)link["anchor"] is { Length: > 0 } a ? "#" + a : "";
                return $"link to {Name(id, (string?)target["type"], names)}{query}{anchor}";
            }
            case JsonObject link when (string?)link["kind"] == "external" && (string?)link["href"] is { } href:
                return $"link to {Cut(href)}";
            case JsonObject blob when (string?)blob["sha256"] is not null && (string?)blob["name"] is { } name:
                return $"file {Quote(name)}";
            case JsonArray list when list.Count > 0 && list.All(i => i is JsonObject o && Reference(o) is not null):
                return Cut(string.Join(", ", list.Select(i => Name(Reference((JsonObject)i!)!, (string?)i!["type"], names))));
            case JsonArray { Count: 0 }:
                return "(empty)";
            default:
                return Cut(value.ToJsonString());
        }
    }

    private static string Parent(string? id, DiffNames names) => id is null ? "(root)" : Name(id, null, names);

    private static string Name(string id, string? type, DiffNames names) =>
        names.Titles.TryGetValue(id, out var title) ? title : $"{type ?? "entry"} {id}";

    /// <summary>A reference's entry id: an object with an id (a UUID) and a type.</summary>
    private static string? Reference(JsonObject node) =>
        (string?)(node["id"] as JsonValue) is { } id && Guid.TryParse(id, out _) && node["type"] is JsonValue ? id : null;

    /// <summary>A list item (a component or an object in a keyed list): its key and fields.</summary>
    private static bool IsItem(JsonNode? node) => node is JsonObject o && o["key"] is JsonValue && o["fields"] is JsonObject;

    private static IEnumerable<JsonObject> Changes(JsonObject entry) =>
        entry["parts"]?.AsArray().OfType<JsonObject>().SelectMany(p => p["changes"]?.AsArray().OfType<JsonObject>() ?? []) ?? [];

    private static void References(JsonNode? node, List<string> into)
    {
        switch (node)
        {
            case JsonObject doc when Render.IsRichText(doc) || IsItem(doc):
                // Rich text and list items are summarised without the entries they name.
                break;
            case JsonObject obj:
                if (Reference(obj) is { } id)
                {
                    into.Add(id);
                }
                foreach (var (_, child) in obj)
                {
                    References(child, into);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    References(item, into);
                }
                break;
        }
    }

    private static string Quote(string text) => $"\"{Cut(text)}\"";

    private static string Cut(string text)
    {
        var line = text.ReplaceLineEndings(" ").Replace('\t', ' ');
        return line.Length <= ValueLength ? line : line[..ValueLength].TrimEnd() + "…";
    }
}

/// <summary>Names a diff's text shows: entries' titles by id, and each moved page's parent before and after (null: a root page).</summary>
internal sealed class DiffNames
{
    public Dictionary<string, string> Titles { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, (string? Before, string? After)> Parents { get; } = new(StringComparer.Ordinal);
}
