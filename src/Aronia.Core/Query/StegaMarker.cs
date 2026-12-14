using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Query;

/// <summary>
/// Marks an entry's values with their fields' addresses for the admin's preview pane (docs/spec/07-frontend.md#stega),
/// as the shaper projects them: only text a person reads. Text fields without a <c>[Format]</c> and not
/// <c>[Unique]</c>, the items of a list of such text, and the first text node of each top-level block of rich text
/// (not in a code block);
/// the same inside objects and embedded components (by key). Never slugs, links, enums, numbers, dates, references,
/// keys, assets, <c>[Hidden]</c> or <c>[Stega(false)]</c> fields, a keyed singleton's key, computed values or
/// <c>sys</c>. Expanded references are entries of their own, marked with their own addresses when they are shaped. A
/// shared component's fields (in a component field or in rich text) are its own entry's: they carry that entry's address,
/// in the locale of the document read (<c>sys.locale</c>), with paths from its root.
/// </summary>
internal static class StegaMarker
{
    public static void Mark(ContentSchema schema, ContentTypeSchema type, JsonObject fields, Guid entryId, string locale)
    {
        if (type.Manifest.AssetKind is not null)
        {
            return;
        }
        var marker = new Walker(schema, $"{entryId}:{locale}:", type.Manifest.SingletonKey);
        marker.Fields(type, fields, "");
    }

    private sealed class Walker(ContentSchema schema, string prefix, string? singletonKey)
    {
        public void Fields(IFieldSet set, JsonObject values, string at)
        {
            foreach (var field in set.Fields)
            {
                if (!values.TryGetPropertyValue(field.Key, out var value) || value is null || field.Manifest.Stega == false || field.Manifest.Hidden)
                {
                    continue;
                }
                if (at.Length == 0 && field.Key == singletonKey)
                {
                    continue;
                }
                var path = at + field.Key;
                switch (field.Kind)
                {
                    case FieldKind.Text when Readable(field) && value is JsonValue text && text.TryGetValue<string>(out var s):
                        values[field.Key] = Stega.Mark(s, prefix + path);
                        break;
                    case FieldKind.List when field.Item is { Kind: FieldKind.Text } item && Readable(item) && value is JsonArray items:
                        for (var i = 0; i < items.Count; i++)
                        {
                            if (items[i] is JsonValue v && v.TryGetValue<string>(out var itemText))
                            {
                                items[i] = Stega.Mark(itemText, prefix + path);
                            }
                        }
                        break;
                    case FieldKind.RichText when value is JsonObject doc:
                        RichText(doc, path);
                        break;
                    case FieldKind.Object when value is JsonObject obj && field.Object is { } objectType:
                        Fields(objectType, obj, path + ".");
                        break;
                    case FieldKind.Objects when value is JsonArray list && field.Object is { } itemType:
                        foreach (var item in list.OfType<JsonObject>())
                        {
                            if ((string?)item["key"] is { } key && item["fields"] is JsonObject itemFields)
                            {
                                Fields(itemType, itemFields, $"{path}[k:{key}].");
                            }
                        }
                        break;
                    case FieldKind.Component when value is JsonObject component:
                        Component(component, path + ".");
                        break;
                    case FieldKind.Components when value is JsonArray components:
                        foreach (var component in components.OfType<JsonObject>())
                        {
                            if ((string?)component["key"] is { } key)
                            {
                                Component(component, $"{path}[k:{key}].");
                            }
                        }
                        break;
                }
            }
        }

        /// <summary>A text field a person reads: no <c>[Format]</c> (an email, a URL, a colour) and not <c>[Unique]</c> (an identifier).</summary>
        private static bool Readable(FieldSchema field) => field.TextFormat is null && !field.Constraints.Unique;

        /// <summary>
        /// A component's fields: an embedded one's under its place in this entry, a shared one's (<c>sys.ref</c>) with its own
        /// entry's address.
        /// </summary>
        private void Component(JsonObject component, string at)
        {
            if ((string?)component["type"] is not { } typeKey || schema.FindType(typeKey) is not { } type || component["fields"] is not JsonObject fields)
            {
                return;
            }
            Within(component["sys"], type, fields, at);
        }

        /// <summary>
        /// Marks a component's fields where they belong: at <paramref name="at"/> in this entry when it is embedded, else in
        /// the shared entry its <paramref name="sys"/> names, in the locale read (nothing when the read doesn't say it).
        /// </summary>
        private void Within(JsonNode? sys, ContentTypeSchema type, JsonObject fields, string at)
        {
            if (sys?["ref"] is not JsonValue shared)
            {
                Fields(type, fields, at);
                return;
            }
            if (shared.TryGetValue<string>(out var id) && Guid.TryParse(id, out var entry) && (string?)sys["locale"] is { Length: > 0 } locale)
            {
                new Walker(schema, $"{entry}:{locale}:", null).Fields(type, fields, "");
            }
        }

        /// <summary>
        /// Rich text: the first text node of each top-level block (code blocks aside) carries the field's address, before its
        /// text (<see cref="Stega.MarkBefore"/>: the overlay makes the block the region of a mark that opens a text); an embedded component's
        /// fields carry theirs (<c>body[k:7Hq2].text</c>, the path the form gives them), a shared one's its own entry's.
        /// </summary>
        private void RichText(JsonObject doc, string path)
        {
            if (doc["content"] is not JsonArray blocks)
            {
                return;
            }
            foreach (var block in blocks.OfType<JsonObject>())
            {
                if ((string?)block["type"] == "component")
                {
                    if (block["attrs"] is JsonObject attrs && (string?)attrs["componentType"] is { } typeKey && schema.FindType(typeKey) is { } type &&
                        attrs["fields"] is JsonObject fields && ((string?)attrs["key"] is not null || attrs["sys"]?["ref"] is JsonValue))
                    {
                        Within(attrs["sys"], type, fields, $"{path}[k:{(string?)attrs["key"]}].");
                    }
                    continue;
                }
                if (FirstText(block) is { } node && node["text"] is JsonValue text && text.TryGetValue<string>(out var s))
                {
                    node["text"] = Stega.MarkBefore(s, prefix + path);
                }
            }
        }

        /// <summary>
        /// The first text node in a block, outside code blocks: code is copied and run, so it carries no mark (a quote or
        /// list holding only code has none).
        /// </summary>
        private static JsonObject? FirstText(JsonObject node)
        {
            var type = (string?)node["type"];
            if (type == "text")
            {
                return node;
            }
            if (type == "codeBlock")
            {
                return null;
            }
            if (node["content"] is JsonArray children)
            {
                foreach (var child in children.OfType<JsonObject>())
                {
                    if (FirstText(child) is { } found)
                    {
                        return found;
                    }
                }
            }
            return null;
        }
    }
}
