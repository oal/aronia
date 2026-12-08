using System.Globalization;
using System.Text.Json.Nodes;
using HotChocolate.Language;

namespace Aronia.GraphQL;

/// <summary>
/// Coerces an operation's variable values against their declared types over the schema (the spec's CoerceVariableValues),
/// before anything binds them: scalars by kind (<c>Int</c> a whole number in 32 bits, <c>ID</c> a string or a whole
/// number, <c>Date</c> and <c>DateTime</c> in their formats, <c>JSON</c> anything), enums by their values, input objects
/// field by field (no unknown fields, required ones present, defaults applied), lists item by item (a single value is a
/// list of one). An error names the variable, the path inside it, and the variable definition's location.
/// </summary>
internal static class GraphQLVariables
{
    public static JsonObject Coerce(GraphQLSchema schema, OperationDefinitionNode operation, JsonObject? given, Func<IValueNode, JsonNode?> literal)
    {
        var result = new JsonObject();
        given ??= [];
        foreach (var declared in operation.VariableDefinitions)
        {
            var name = declared.Variable.Name.Value;
            try
            {
                if (given.TryGetPropertyValue(name, out var value))
                {
                    if (value is null && declared.Type is NonNullTypeNode)
                    {
                        throw new VariableError($"is required (of type {declared.Type}), not null");
                    }
                    result[name] = Value(schema, value, declared.Type, literal);
                }
                else if (declared.DefaultValue is { } fallback)
                {
                    result[name] = Value(schema, literal(fallback), declared.Type, literal);
                }
                else if (declared.Type is NonNullTypeNode)
                {
                    throw new VariableError($"is required (of type {declared.Type})");
                }
            }
            catch (VariableError ex)
            {
                var error = new GraphQLError($"The variable '${name}{ex.Path}' {ex.Message}.", "badVariables");
                error.At(declared.Location);
                throw error;
            }
        }
        return result;
    }

    private sealed class VariableError(string message, string path = "") : Exception(message)
    {
        public string Path { get; } = path;

        public VariableError Under(string segment) => new(Message, segment + Path);
    }

    private static JsonNode? Value(GraphQLSchema schema, JsonNode? value, ITypeNode type, Func<IValueNode, JsonNode?> literal)
    {
        if (type is NonNullTypeNode nonNull)
        {
            return value is null ? throw new VariableError($"is required (of type {type}), not null") : Value(schema, value, nonNull.Type, literal);
        }
        if (value is null)
        {
            return null;
        }
        if (type is ListTypeNode list)
        {
            if (value is not JsonArray items)
            {
                // Input coercion: a single value is a list of one.
                return new JsonArray(Value(schema, value, list.Type, literal));
            }
            var result = new JsonArray();
            for (var i = 0; i < items.Count; i++)
            {
                try
                {
                    result.Add(Value(schema, items[i], list.Type, literal));
                }
                catch (VariableError ex)
                {
                    throw ex.Under($"[{i}]");
                }
            }
            return result;
        }
        var name = ((NamedTypeNode)type).Name.Value;
        switch (name)
        {
            case "String":
                return value is JsonValue s && s.TryGetValue<string>(out var text) ? text : throw new VariableError("must be a string");
            case "ID":
                return value is JsonValue id && (id.TryGetValue<string>(out var idText) ? idText : Whole(id)?.ToString(CultureInfo.InvariantCulture)) is { } idValue
                    ? idValue : throw new VariableError("must be an ID (a string or a whole number)");
            case "Int":
                return value is JsonValue i && Whole(i) is { } whole && whole is >= int.MinValue and <= int.MaxValue ? (int)whole
                    : throw new VariableError("must be a whole number in 32 bits");
            case "Float":
                return value is JsonValue f && f.GetValueKind() == System.Text.Json.JsonValueKind.Number
                    && double.TryParse(f.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                    ? number : throw new VariableError("must be a finite number");
            case "Boolean":
                return value is JsonValue b && b.TryGetValue<bool>(out var flag) ? flag : throw new VariableError("must be true or false");
            case "Date":
                return value is JsonValue d && d.TryGetValue<string>(out var date) && DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? date : throw new VariableError("must be a date, yyyy-MM-dd");
            case "DateTime":
                return value is JsonValue t && t.TryGetValue<string>(out var instant) && IsInstant(instant)
                    ? instant : throw new VariableError("must be an instant, ISO 8601 with an offset (2027-01-01T12:00:00Z)");
            case "JSON":
                return value.DeepClone();
        }
        switch (schema.Find(name))
        {
            case EnumTypeDefinitionNode e:
                return value is JsonValue v && v.TryGetValue<string>(out var member) && e.Values.Any(x => x.Name.Value == member)
                    ? member : throw new VariableError($"must be one of {string.Join(", ", e.Values.Select(x => x.Name.Value))}");
            case InputObjectTypeDefinitionNode input:
            {
                if (value is not JsonObject fields)
                {
                    throw new VariableError($"must be an object ({name})");
                }
                if (fields.Select(p => p.Key).FirstOrDefault(k => input.Fields.All(f => f.Name.Value != k)) is { } unknown)
                {
                    throw new VariableError($"has no field '{unknown}' ({name} takes {string.Join(", ", input.Fields.Select(f => f.Name.Value))})");
                }
                var result = new JsonObject();
                foreach (var field in input.Fields)
                {
                    var key = field.Name.Value;
                    try
                    {
                        if (fields.TryGetPropertyValue(key, out var inner))
                        {
                            result[key] = Value(schema, inner, field.Type, literal);
                        }
                        else if (field.DefaultValue is { } fallback)
                        {
                            result[key] = Value(schema, literal(fallback), field.Type, literal);
                        }
                        else if (field.Type is NonNullTypeNode)
                        {
                            throw new VariableError($"is required (of type {field.Type})");
                        }
                    }
                    catch (VariableError ex)
                    {
                        throw ex.Under("." + key);
                    }
                }
                return result;
            }
            default:
                // A custom scalar the schema declares: passed on as it is.
                return value.DeepClone();
        }
    }

    private static readonly string[] InstantFormats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK"];

    /// <summary>An instant as the schema documents it: ISO 8601 with a date, a time and an offset (<c>Z</c> or <c>±hh:mm</c>).</summary>
    internal static bool IsInstant(string text) =>
        text.Length is >= 17 and <= 40
        && (text[^1] is 'Z' or 'z' || (text.Length > 6 && text[^6] is '+' or '-' && text[^3] == ':'))
        && DateTimeOffset.TryParseExact(text, InstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static long? Whole(JsonValue value) =>
        value.GetValueKind() == System.Text.Json.JsonValueKind.Number && decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && decimal.Truncate(number) == number && Math.Abs(number) <= long.MaxValue ? (long)number : null;
}
