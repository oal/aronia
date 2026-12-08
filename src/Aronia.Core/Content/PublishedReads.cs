using System.Text.Json.Nodes;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Content;

/// <summary>
/// Helpers for published reads. The query engine (<see cref="Aronia.Query.QueryEngine"/>) shapes documents; this serves
/// renamed fields under their earlier keys too.
/// </summary>
public static class PublishedReads
{
    /// <summary>
    /// A renamed field's earlier keys, served beside it as deprecated aliases while <c>[RenamedFrom]</c> stays, so a
    /// front end generated from the previous manifest keeps working (ADR 0021). Fields of plain objects and embedded
    /// components get theirs too, as codegen declares them.
    /// </summary>
    public static void AddAliases(ContentTypeSchema type, JsonObject fields) => AddAliases(type.Schema, type, fields, 0);

    private static void AddAliases(ContentSchema? schema, IFieldSet set, JsonObject fields, int depth)
    {
        if (depth > 8)
        {
            return;
        }
        foreach (var field in set.Fields)
        {
            if (fields[field.Key] is { } value)
            {
                AddNested(schema, field, value, depth);
            }
            foreach (var earlier in field.RenamedFrom.Where(k => set.FindField(k) is null && !fields.ContainsKey(k)))
            {
                fields[earlier] = fields[field.Key]?.DeepClone();
            }
        }
    }

    private static void AddNested(ContentSchema? schema, FieldSchema field, JsonNode value, int depth)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } objectType:
                AddAliases(schema, objectType, obj, depth + 1);
                break;
            case FieldKind.Objects when value is JsonArray items && field.Object is { } itemType:
                foreach (var item in items.OfType<JsonObject>())
                {
                    if (item["fields"] is JsonObject itemFields)
                    {
                        AddAliases(schema, itemType, itemFields, depth + 1);
                    }
                }
                break;
            case FieldKind.Component when value is JsonObject component:
                AddComponent(schema, component, depth);
                break;
            case FieldKind.Components when value is JsonArray components:
                foreach (var component in components.OfType<JsonObject>())
                {
                    AddComponent(schema, component, depth);
                }
                break;
        }
    }

    private static void AddComponent(ContentSchema? schema, JsonObject component, int depth)
    {
        if ((string?)component["type"] is { } key && schema?.FindType(key) is { } type && component["fields"] is JsonObject fields)
        {
            AddAliases(schema, type, fields, depth + 1);
        }
    }
}
