using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;

namespace Aronia.Operations.Entries;

/// <summary>
/// Applies a type's starting content (the static <c>StartingContent</c> property, docs/spec/03-content-model.md#starting-content) to
/// <c>entries.create</c>: only to the top-level fields the input leaves out (a field sent as <c>null</c> or empty
/// was sent), and only for fields the actor may write (looking at the fields the starting value actually uses). Fresh
/// keys for starting component lists, object lists and rich text are given by the ordinary patch.
/// </summary>
internal static class StartingContent
{
    public static JsonObject? Apply(OperationContext ctx, ContentTypeSchema type, JsonObject? given, ISet<string> fromStarting)
    {
        if (type.Manifest.StartingContent is not { Count: > 0 } starting)
        {
            return given;
        }
        JsonObject? merged = null;
        foreach (var field in type.Fields)
        {
            if (!starting.TryGetPropertyValue(field.Key, out var value) || field.ReadKeys.Any(k => given?.ContainsKey(k) == true))
            {
                continue;
            }
            var schema = field.Schema ?? ctx.Schema;
            // Field permissions: starting content never grants a value in a field the actor may not write, nor
            // makes a create fail because of one. Only the nested fields this starting value uses count (an unused
            // component type with a restricted field doesn't take the value away), and a read-only or renamed field
            // (on a host following a newer model) is left out too.
            if (!MayWrite(ctx, schema, field, value, 0))
            {
                continue;
            }
            // The input's own fields come first in the merged object, as the caller sent them.
            if (merged is null)
            {
                merged = given is null ? new JsonObject() : (JsonObject)given.DeepClone();
            }
            merged[field.Key] = value?.DeepClone();
            fromStarting.Add(field.Key);
        }
        return merged ?? given;
    }

    /// <summary>
    /// Whether the actor may write this field and every nested field the value actually gives a value to, everywhere
    /// the grant applies. Fields the value leaves out keep their defaults when it is normalized, so they aren't writes.
    /// </summary>
    private static bool MayWrite(OperationContext ctx, ContentSchema schema, FieldSchema field, JsonNode? value, int depth)
    {
        if (depth > 64 || EntryWrites.ReadOnly(field) || !field.RequiredPermissions.All(p => ctx.Actor.HasPermissionEverywhere(p)))
        {
            return false;
        }
        if (value is null)
        {
            return true;
        }
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } objectSchema:
                return MayWriteFields(ctx, schema, objectSchema, obj, depth + 1);
            case FieldKind.Objects when value is JsonArray items && field.Object is { } itemSchema:
                return items.All(item => item is JsonObject entry && entry["fields"] is JsonObject fields
                    && MayWriteFields(ctx, schema, itemSchema, fields, depth + 1));
            case FieldKind.Component when value is JsonObject component:
                return MayWriteComponent(ctx, schema, component, depth + 1);
            case FieldKind.Components when value is JsonArray components:
                return components.All(item => item is JsonObject component && MayWriteComponent(ctx, schema, component, depth + 1));
            case FieldKind.RichText when value is JsonObject doc:
                return MayWriteRichText(ctx, schema, doc, depth + 1);
            default:
                return true;
        }
    }

    private static bool MayWriteFields(OperationContext ctx, ContentSchema schema, IFieldSet set, JsonObject values, int depth) =>
        set.Fields.Where(f => values.ContainsKey(f.Key)).All(f => MayWrite(ctx, schema, f, values[f.Key], depth));

    private static bool MayWriteComponent(OperationContext ctx, ContentSchema schema, JsonObject component, int depth)
    {
        if ((string?)component["type"] is not { } typeKey || schema.FindTypeOrAlias(typeKey) is not { IsComponent: true } componentType)
        {
            return false;
        }
        return component["fields"] is not JsonObject fields || MayWriteFields(ctx, schema, componentType, fields, depth);
    }

    private static bool MayWriteRichText(OperationContext ctx, ContentSchema schema, JsonObject doc, int depth)
    {
        if (doc.TryGetPropertyValue("$markdown", out var markdown) && markdown is JsonValue markdownValue
            && markdownValue.TryGetValue<string>(out var source))
        {
            try
            {
                doc = Markdown.ToRichText(source).Document;
            }
            catch (MarkdownTooLargeException)
            {
                return false;
            }
        }
        if (doc["content"] is not JsonArray blocks)
        {
            return true;
        }
        foreach (var block in blocks)
        {
            if (block is JsonObject { } node && (string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
            {
                if ((string?)attrs["componentType"] is not { } typeKey || schema.FindTypeOrAlias(typeKey) is not { IsComponent: true } componentType)
                {
                    return false;
                }
                if (attrs["fields"] is JsonObject fields && !MayWriteFields(ctx, schema, componentType, fields, depth + 1))
                {
                    return false;
                }
                // A directive's body goes into the component's first rich-text field.
                if (attrs.ContainsKey("body"))
                {
                    var body = componentType.Fields.FirstOrDefault(f => f.Kind == FieldKind.RichText && !f.Retired);
                    if (body is not null && !MayWrite(ctx, schema, body, attrs["body"], depth + 1))
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }
}
