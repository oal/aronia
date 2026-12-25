using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Query;

/// <summary>
/// The placeholder hints of a shaped preview document (docs/spec/06-api.md#field-hints): for every selected field that is
/// present in the document, empty, readable and not admin-hidden, and declares a placeholder, its name and hint in the
/// reader's language. Only fields the shaper returned are reported, so a value withheld from the reader is never mistaken
/// for an empty one.
/// </summary>
internal static class HintMarker
{
    private readonly record struct Pending(IFieldSet Set, JsonObject Values, Guid Entry, string Prefix, string? UsedIn, Selection? Selection);

    public static JsonObject Hints(ContentSchema schema, ContentTypeSchema type, JsonObject fields, Guid entryId, Reader reader, string? language,
        IReadOnlySet<(JsonObject Parent, string Key)>? removed = null, Selection? selection = null)
    {
        var hints = new JsonObject();
        var pending = new Queue<Pending>();
        pending.Enqueue(new Pending(type, fields, entryId, "", null, selection));
        while (pending.Count > 0)
        {
            var (set, values, entry, prefix, usedIn, chosen) = pending.Dequeue();
            foreach (var field in set.Fields)
            {
                // Missing is withheld, unselected or unknown to this model: never empty. A field read only as a computed
                // value's input isn't in the answer either (a typed projection trims it after shaping).
                if (!values.TryGetPropertyValue(field.Key, out var value) || field.Manifest.Hidden || field.Retired || field.Manifest.ReadOnly ||
                    (chosen is not null && !chosen.IncludesAll && !chosen.Fields.Any(p => !p.Value.ComputedInput && field.GoesBy(p.Key))))
                {
                    continue;
                }
                if (field.Visibility is not null && !field.Admits(reader))
                {
                    continue;
                }
                var path = prefix + field.Key;
                var exists = removed?.Contains((values, field.Key)) != true;
                switch (field.Kind)
                {
                    case FieldKind.Object when value is JsonObject obj && field.Object is { } objectType:
                        pending.Enqueue(new Pending(objectType, obj, entry, path + ".", FieldHints.UsedIn(set, usedIn, field.Key), Nested(chosen, field.Key)));
                        break;
                    case FieldKind.Objects when value is JsonArray items && field.Object is { } itemType:
                        foreach (var item in items.OfType<JsonObject>())
                        {
                            if ((string?)item["key"] is { } key && item["fields"] is JsonObject itemFields)
                            {
                                pending.Enqueue(new Pending(itemType, itemFields, entry, $"{path}[k:{key}].", FieldHints.UsedIn(set, usedIn, field.Key), Nested(chosen, field.Key)));
                            }
                        }
                        break;
                    case FieldKind.Component when value is JsonObject component:
                        Component(component, entry, path + ".", schema, pending, Nested(chosen, field.Key));
                        break;
                    case FieldKind.Components when value is JsonArray { Count: > 0 } components:
                        foreach (var component in components.OfType<JsonObject>())
                        {
                            if ((string?)component["key"] is { } key)
                            {
                                Component(component, entry, $"{path}[k:{key}].", schema, pending, Nested(chosen, field.Key));
                            }
                        }
                        break;
                    case FieldKind.RichText when value is JsonObject doc:
                        if (doc["content"] is not JsonArray { Count: > 0 } && exists)
                        {
                            Add(schema, set, field, entry, path, language, usedIn, hints);
                        }
                        if (field.Components.Count > 0)
                        {
                            foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(doc, ""))
                            {
                                if ((string?)attrs["key"] is { } key)
                                {
                                    Component(attrs, entry, $"{path}[k:{key}].", schema, pending, Nested(chosen, field.Key));
                                }
                            }
                        }
                        break;
                    case FieldKind.Text or FieldKind.Asset or FieldKind.RichText or FieldKind.Component or FieldKind.Components when exists && Empty(field, value):
                        Add(schema, set, field, entry, path, language, usedIn, hints);
                        break;
                }
            }
        }
        return hints;
    }

    private static Selection? Nested(Selection? selection, string field) =>
        selection?.Fields.TryGetValue(field, out var chosen) == true ? chosen.Nested : null;

    private static void Component(JsonObject component, Guid entry, string prefix, ContentSchema schema, Queue<Pending> pending, Selection? selection)
    {
        if (component["fields"] is JsonObject fields && (string?)(component["componentType"] ?? component["type"]) is { } typeKey &&
            schema.FindType(typeKey) is { IsComponent: true } type)
        {
            if (component["sys"]?["ref"] is JsonValue shared && Guid.TryParse((string?)shared, out var sharedEntry))
            {
                entry = sharedEntry;
                prefix = "";
            }
            pending.Enqueue(new Pending(type, fields, entry, prefix, null, selection?.ForComponent(typeKey)));
        }
    }

    private static bool Empty(FieldSchema field, JsonNode? value) => field.Kind switch
    {
        FieldKind.Text => field.TextFormat is null && (value is null || value is JsonValue text && text.TryGetValue<string>(out var s) && s.Length == 0),
        FieldKind.RichText => value is null || value is JsonObject doc && doc["content"] is not JsonArray { Count: > 0 },
        FieldKind.Asset => value is null,
        FieldKind.Component => value is null,
        FieldKind.Components => value is null || value is JsonArray list && list.Count == 0,
        _ => false,
    };

    private static void Add(ContentSchema schema, IFieldSet set, FieldSchema field, Guid entry, string path, string? language, string? usedIn, JsonObject hints)
    {
        var (label, placeholder) = FieldHints.Resolve(schema, set, field, language, usedIn);
        if (placeholder is null)
        {
            return;
        }
        hints[$"{entry}:{path}"] = new JsonObject
        {
            ["label"] = label,
            ["placeholder"] = placeholder,
            ["kind"] = field.Kind switch
            {
                FieldKind.Text => "text",
                FieldKind.RichText => "richText",
                FieldKind.Asset => "asset",
                _ => "components",
            },
        };
    }
}
