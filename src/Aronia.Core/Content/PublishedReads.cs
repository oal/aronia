using System.Text.Json.Nodes;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Content;

/// <summary>
/// Helpers for published reads. The query engine (<see cref="Aronia.Query.QueryEngine"/>) shapes documents; this serves
/// renamed fields under their earlier keys too, and leaves out what an older model doesn't know.
/// </summary>
public static class PublishedReads
{
    /// <summary>
    /// A renamed field's earlier keys, served beside it as deprecated aliases while <c>[RenamedFrom]</c> stays, so a
    /// front end generated from the previous manifest keeps working (ADR 0021). Fields of plain objects and embedded
    /// components (in rich text too) get theirs, as codegen declares them.
    /// </summary>
    public static void AddAliases(ContentTypeSchema type, JsonObject fields) => AddAliases(type, fields, null);

    /// <summary>The same. Rich text that <paramref name="known"/> knows is looked at in its blocks alone, so the rest is never built into nodes here.</summary>
    internal static void AddAliases(ContentTypeSchema type, JsonObject fields, RichTextBlocks? known)
    {
        // Most models have renamed nothing: their documents aren't walked.
        if (type.Schema is not { HasFieldRenames: false })
        {
            AddAliases(type.Schema, type, fields, known, 0);
        }
    }

    private static void AddAliases(ContentSchema? schema, IFieldSet set, JsonObject fields, RichTextBlocks? known, int depth)
    {
        if (depth > 8)
        {
            return;
        }
        foreach (var field in set.Fields)
        {
            if (fields[field.Key] is { } value)
            {
                AddNested(schema, field, value, known, depth);
            }
            if (field.RenamedFrom.Count == 0)
            {
                continue;
            }
            foreach (var earlier in field.RenamedFrom)
            {
                if (set.FindField(earlier) is null && !fields.ContainsKey(earlier))
                {
                    fields[earlier] = fields[field.Key]?.DeepClone();
                }
            }
        }
    }

    /// <summary>
    /// Leaves out what <paramref name="values"/> hold at any depth that this model doesn't know (the applied one is newer,
    /// docs/spec/04-schema.md#applying-plans): fields of components and plain objects, and every field of a component
    /// whose type is new. Values under a key that a field here is read from stay.
    /// </summary>
    internal static void DropUnknown(ContentSchema schema, IFieldSet set, JsonObject values)
    {
        foreach (var field in set.Fields)
        {
            switch (field.Kind)
            {
                case FieldKind.Object when values[field.Key] is JsonObject obj && field.Object is { } objectType:
                    Known(objectType, obj);
                    break;
                case FieldKind.Objects when values[field.Key] is JsonArray items && field.Object is { } itemType:
                    foreach (var item in items.OfType<JsonObject>())
                    {
                        if (item["fields"] is JsonObject itemFields)
                        {
                            Known(itemType, itemFields);
                        }
                    }
                    break;
                case FieldKind.Component when values[field.Key] is JsonObject component:
                    Component(component);
                    break;
                case FieldKind.Components when values[field.Key] is JsonArray components:
                    foreach (var component in components.OfType<JsonObject>())
                    {
                        Component(component);
                    }
                    break;
                case FieldKind.RichText when values[field.Key] is JsonObject doc:
                    foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(doc, ""))
                    {
                        Component(attrs);
                    }
                    break;
            }
        }

        void Component(JsonObject component)
        {
            if (component["fields"] is not JsonObject fields)
            {
                return;
            }
            if ((string?)(component["componentType"] ?? component["type"]) is { } key && schema.FindTypeOrAlias(key) is { } type)
            {
                Known(type, fields);
            }
            else
            {
                fields.Clear();
            }
        }

        void Known(IFieldSet inner, JsonObject fields)
        {
            foreach (var key in fields.Select(p => p.Key).Where(k => inner.FindField(k) is null && !inner.Fields.Any(f => f.ReadKeys.Contains(k))).ToList())
            {
                fields.Remove(key);
            }
            DropUnknown(schema, inner, fields);
        }
    }

    private static void AddNested(ContentSchema? schema, FieldSchema field, JsonNode value, RichTextBlocks? known, int depth)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } objectType:
                AddAliases(schema, objectType, obj, known, depth + 1);
                break;
            case FieldKind.Objects when value is JsonArray items && field.Object is { } itemType:
                foreach (var item in items.OfType<JsonObject>())
                {
                    if (item["fields"] is JsonObject itemFields)
                    {
                        AddAliases(schema, itemType, itemFields, known, depth + 1);
                    }
                }
                break;
            case FieldKind.Component when value is JsonObject component:
                AddComponent(schema, component, known, depth);
                break;
            case FieldKind.Components when value is JsonArray components:
                foreach (var component in components.OfType<JsonObject>())
                {
                    AddComponent(schema, component, known, depth);
                }
                break;
            case FieldKind.RichText when value is JsonObject doc:
                foreach (var attrs in ValueWalker.RichTextComponents(doc, known))
                {
                    AddComponent(schema, attrs, known, depth);
                }
                break;
        }
    }

    private static void AddComponent(ContentSchema? schema, JsonObject component, RichTextBlocks? known, int depth)
    {
        if ((string?)(component["componentType"] ?? component["type"]) is { } key && schema?.FindType(key) is { } type && component["fields"] is JsonObject fields)
        {
            AddAliases(schema, type, fields, known, depth + 1);
        }
    }
}
