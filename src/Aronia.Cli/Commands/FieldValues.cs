using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>field=value</c> arguments, parsed by the field's kind in the host's schema (docs/spec/08-agents.md#commands-outline):
/// numbers and booleans as such, references as ids, JSON for objects, lists and components, Markdown or HTML for rich text
/// (<c>{ "$markdown" }</c>, <c>{ "$html" }</c>), <c>field=@file</c> read from a file, and an empty value as null. Field names are checked
/// against the type, with suggestions.
/// </summary>
internal static class FieldValues
{
    /// <summary>The field kinds <see cref="Value"/> has a rule for; a kind from a newer host is sent as text.</summary>
    internal static readonly IReadOnlySet<string> KnownKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "", "richText", "number", "boolean", "refs",
        "list", "object", "objects", "components", "component", "link", "geo", "json", "asset",
        "text", "slug", "enum", "date", "time", "instant", "decimal", "ref", "blob",
    };

    /// <summary>The host's schema manifest (<c>schema.get</c>), cached by its hash.</summary>
    public static async Task<SchemaManifest> SchemaAsync(Connection connection, CancellationToken cancellationToken)
    {
        var meta = await connection.MetaAsync(cancellationToken).ConfigureAwait(false);
        var cache = Path.Combine(connection.Context.ConfigDirectory, "cache", $"schema-{CachedCatalog.KeyOf(CredentialStore.Key(connection.BaseUrl), meta.SchemaHash)}.json");
        if (meta.SchemaHash.Length > 0 && File.Exists(cache))
        {
            try
            {
                return ManifestLoader.Parse(await File.ReadAllTextAsync(cache, cancellationToken).ConfigureAwait(false), cache);
            }
            catch (CliProblemException)
            {
                // A damaged cache is read again from the host.
            }
        }
        var result = await Exec.RunAsync(connection, "schema.get", [], new ExecOptions(), cancellationToken).ConfigureAwait(false);
        var text = result.Data?["manifest"]?.ToJsonString() ?? "{}";
        try
        {
            connection.Context.EnsureConfigDirectory("cache");
            await File.WriteAllTextAsync(cache, text, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Only slower without a cache.
        }
        return ManifestLoader.Parse(text, "schema.get");
    }

    public static ManifestType Type(SchemaManifest schema, string key) =>
        schema.Types.FirstOrDefault(t => t.Key == key) ?? throw new CliProblemException(new CliProblem("usage", "unknownType", $"There is no content type '{key}'.",
            Hint: Suggestions.Closest(key, schema.Types.Where(t => t.IsEntryType).Select(t => t.Key)) is { } close
                ? $"Did you mean '{close}'? See {Invocation.Prefix} types." : $"The content types are: {string.Join(", ", schema.Types.Where(t => t.IsEntryType).Select(t => t.Key))}.",
            Fix: Invocation.Fix("types"),
            Details: new JsonObject { ["suggestions"] = new JsonArray(Suggestions.Closest(key, schema.Types.Select(t => t.Key)) is { } s ? [(JsonNode)s] : []) }));

    /// <summary>Parses <c>field=value</c> assignments into a <c>set</c> object for the type.</summary>
    public static JsonObject Parse(CliContext context, ManifestType type, IEnumerable<string> assignments, bool markdown, bool html = false)
    {
        if (markdown && html)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", "Choose one of --markdown and --html.",
                Hint: "Rich text values take one format at a time."));
        }
        var set = new JsonObject();
        foreach (var assignment in assignments)
        {
            var eq = assignment.IndexOf('=');
            if (eq <= 0)
            {
                throw new CliProblemException(new CliProblem("usage", "badInput", $"'{assignment}' isn't field=value.",
                    Hint: "Write each change as field=value (field=@file reads a file; field= clears it)."));
            }
            var path = assignment[..eq];
            var raw = assignment[(eq + 1)..];
            var name = path.Split('.', '[')[0];
            var field = type.Fields.FirstOrDefault(f => f.Key == name && !f.Retired);
            if (field is null)
            {
                var close = Suggestions.Closest(name, type.Fields.Where(f => !f.Retired).Select(f => f.Key));
                throw new CliProblemException(new CliProblem("usage", "unknownField", $"'{type.Key}' has no field '{name}'.",
                    Hint: close is not null ? $"Did you mean '{close}'? See {Invocation.Prefix} type {type.Key}." : $"See {Invocation.Prefix} type {type.Key}.",
                    Fix: Invocation.Fix($"type {type.Key}"),
                    Details: new JsonObject { ["suggestions"] = new JsonArray(close is null ? [] : [(JsonNode)close]) }));
            }
            var fromFile = raw.StartsWith('@') && raw.Length > 1;
            var text = fromFile ? Exec.ReadValue(context, raw) : raw;
            var kind = path == name ? field.Kind : "";
            var asMarkdown = markdown || (fromFile && !html && raw.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
            var asHtml = html || (fromFile && !markdown && (raw.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || raw.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)));
            set[path] = Value(kind, text, asMarkdown, asHtml, path);
        }
        return set;
    }

    internal static JsonNode? Value(string kind, string text, bool markdown, bool html, string path)
    {
        if (text.Length == 0)
        {
            return null;
        }
        switch (kind)
        {
            case "richText":
                if (html)
                {
                    return new JsonObject { ["$html"] = text };
                }
                return markdown || !text.TrimStart().StartsWith('{') ? new JsonObject { ["$markdown"] = text } : Json(text, path);
            case "number":
                return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                    ? JsonValue.Create(number)
                    : throw Bad(path, $"'{text}' isn't a number");
            case "boolean":
                return text.ToLowerInvariant() switch
                {
                    "true" or "yes" or "1" => true,
                    "false" or "no" or "0" => false,
                    _ => throw Bad(path, $"'{text}' isn't true or false"),
                };
            case "refs":
                return text.TrimStart().StartsWith('[') ? Json(text, path) : new JsonArray([.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(id => (JsonNode)id)]);
            case "list" or "object" or "objects" or "components" or "component" or "link" or "geo" or "json" or "asset":
                var trimmed = text.TrimStart();
                return trimmed.StartsWith('{') || trimmed.StartsWith('[') ? Json(text, path) : JsonValue.Create(text);
            case "" or "text" or "slug" or "enum" or "date" or "time" or "instant" or "decimal" or "ref" or "blob":
            default:
                return JsonValue.Create(text);
        }
    }

    private static JsonNode? Json(string text, string path)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException e)
        {
            throw Bad(path, $"isn't valid JSON: {e.Message}");
        }
    }

    private static CliProblemException Bad(string path, string message) =>
        new(new CliProblem("usage", "badInput", $"{path}: {message}.", Hint: "Numbers and booleans as such, references as ids, JSON for objects and lists, Markdown or JSON for rich text."));
}
