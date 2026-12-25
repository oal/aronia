using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Operations.Entries;

/// <summary>
/// Applies a type's starting content (<c>[StartingContent]</c>, docs/spec/03-content-model.md#starting-content) to
/// <c>entries.create</c>: only to the top-level fields the input leaves out (a field sent as <c>null</c> or empty
/// was sent), only for fields the actor may write, and with every component or list item key removed so the ordinary
/// patch gives the new entry fresh ones.
/// </summary>
internal static class StartingContent
{
    public static JsonObject? Apply(OperationContext ctx, ContentTypeSchema type, JsonObject? given)
    {
        if (type.Manifest.StartingContent is not { Count: > 0 } starting)
        {
            return given;
        }
        var rights = FieldRights.ForNew(ctx, type);
        JsonObject? merged = null;
        foreach (var field in type.Fields)
        {
            if (field.Retired || !starting.TryGetPropertyValue(field.Key, out var value) || field.ReadKeys.Any(k => given?.ContainsKey(k) == true))
            {
                continue;
            }
            // Field permissions: starting content never grants a value in a field the actor may not write, nor
            // makes a create fail because of one (a limited grant that gives a permission only at some places leaves
            // it out too). Input that names such a field is checked as any write is.
            if (rights.Keeps(field) || !MayWriteEverywhere(ctx, field.Schema ?? ctx.Schema, field, []))
            {
                continue;
            }
            var copy = value?.DeepClone();
            StripKeys(field.Schema ?? ctx.Schema, field, copy);
            // The input's own fields come first in the merged object, as the caller sent them.
            if (merged is null)
            {
                merged = given is null ? new JsonObject() : (JsonObject)given.DeepClone();
            }
            merged[field.Key] = copy;
        }
        return merged ?? given;
    }

    /// <summary>Whether the actor holds every permission a field (and the nested fields of its objects and components) needs everywhere, so applying it can never be refused for want of one.</summary>
    private static bool MayWriteEverywhere(OperationContext ctx, ContentSchema schema, FieldSchema field, HashSet<FieldSchema> seen)
    {
        if (!field.RequiredPermissions.All(p => ctx.Actor.HasPermissionEverywhere(p)))
        {
            return false;
        }
        if (!seen.Add(field))
        {
            return true;
        }
        IEnumerable<FieldSchema> Within(FieldSchema owner) => owner.Kind switch
        {
            FieldKind.Object or FieldKind.Objects => owner.Object?.Fields ?? [],
            FieldKind.Component or FieldKind.Components or FieldKind.RichText => owner.Components.Select(schema.FindType).OfType<ContentTypeSchema>().SelectMany(t => t.Fields),
            _ => [],
        };
        return Within(field).All(inner => MayWriteEverywhere(ctx, schema, inner, seen));
    }

    /// <summary>
    /// Removes every component key, list item key and rich-text component key from a starting value, so keys are
    /// always made fresh for each entry and never shared between entries.
    /// </summary>
    private static void StripKeys(ContentSchema schema, FieldSchema field, JsonNode? value)
    {
        if (value is null)
        {
            return;
        }
        switch (field.Kind)
        {
            case FieldKind.Component when value is JsonObject component:
                StripComponent(schema, component);
                break;
            case FieldKind.Components when value is JsonArray components:
                foreach (var item in components)
                {
                    if (item is JsonObject component)
                    {
                        StripComponent(schema, component);
                    }
                }
                break;
            case FieldKind.Object when value is JsonObject obj && field.Object is { } objectSchema:
                StripFields(schema, objectSchema, obj);
                break;
            case FieldKind.Objects when value is JsonArray objects && field.Object is { } itemSchema:
                foreach (var item in objects)
                {
                    if (item is JsonObject entry && entry["fields"] is JsonObject itemFields)
                    {
                        StripFields(schema, itemSchema, itemFields);
                    }
                }
                break;
            case FieldKind.RichText when value is JsonObject doc:
                StripRichText(schema, doc);
                break;
        }
    }

    private static void StripComponent(ContentSchema schema, JsonObject component)
    {
        component.Remove("key");
        if ((string?)component["type"] is { } typeKey && component["fields"] is JsonObject fields
            && schema.FindTypeOrAlias(typeKey) is { IsComponent: true } componentType)
        {
            StripFields(schema, componentType, fields);
        }
    }

    private static void StripFields(ContentSchema schema, IFieldSet set, JsonObject fields)
    {
        foreach (var field in set.Fields)
        {
            if (fields.TryGetPropertyValue(field.Key, out var value))
            {
                StripKeys(schema, field, value);
            }
        }
    }

    private static void StripRichText(ContentSchema schema, JsonObject doc)
    {
        if (doc["content"] is JsonArray blocks)
        {
            StripRichTextContent(schema, blocks);
        }
    }

    private static void StripRichTextContent(ContentSchema schema, JsonArray blocks)
    {
        foreach (var block in blocks)
        {
            if (block is not JsonObject node)
            {
                continue;
            }
            if ((string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
            {
                attrs.Remove("key");
                if ((string?)attrs["componentType"] is { } typeKey && attrs["fields"] is JsonObject fields
                    && schema.FindTypeOrAlias(typeKey) is { IsComponent: true } componentType)
                {
                    StripFields(schema, componentType, fields);
                }
            }
            if (node["content"] is JsonArray children)
            {
                StripRichTextContent(schema, children);
            }
        }
    }
}
