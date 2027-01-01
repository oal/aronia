using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Json;
using Aronia.Problems;

namespace Aronia.Operations;

/// <summary>
/// Turns surface input into an operation's input record, the same way for every surface: string values from a route
/// or a query string are typed by the input's JSON Schema, then the whole input is validated against the schema
/// (errors reported together, each with a JSON Pointer), then deserialized.
/// </summary>
public static class InputBinding
{
    /// <summary>
    /// A string value (from a route or a query string) as the JSON value the schema wants for the property: a number,
    /// a boolean, an array (comma-separated, or repeated values), or the string itself. Values that don't parse stay
    /// strings, and validation reports them.
    /// </summary>
    public static JsonNode? Coerce(JsonElement? propertySchema, IReadOnlyList<string> values)
    {
        var schema = propertySchema;
        if (schema is { } s && Types(s).Contains("array"))
        {
            var item = s.TryGetProperty("items", out var items) ? items : (JsonElement?)null;
            var parts = values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return new JsonArray([.. parts.Select(p => Scalar(item, p))]);
        }
        return Scalar(schema, values.Count == 0 ? "" : values[^1]);
    }

    private static JsonNode? Scalar(JsonElement? schema, string value)
    {
        var types = schema is { } s ? Types(s) : [];
        if (types.Contains("null") && value is "null")
        {
            return null;
        }
        if (types.Contains("boolean") && bool.TryParse(value, out var flag))
        {
            return JsonValue.Create(flag);
        }
        if (types.Contains("integer") && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
        {
            return JsonValue.Create(whole);
        }
        if (types.Contains("number") && decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return JsonValue.Create(number);
        }
        if ((types.Contains("object") || (types.Count > 0 && !types.Contains("string"))) && value.TrimStart().StartsWith('{'))
        {
            try
            {
                return RequestJson.Parse(value);
            }
            catch (JsonException)
            {
                return JsonValue.Create(value);
            }
        }
        return JsonValue.Create(value);
    }

    /// <summary>The schema of a property of an object schema (null when it has none, or allows any).</summary>
    public static JsonElement? PropertySchema(JsonElement objectSchema, string name) =>
        objectSchema.ValueKind == JsonValueKind.Object && objectSchema.TryGetProperty("properties", out var properties) &&
        properties.TryGetProperty(name, out var property) ? property : null;

    /// <summary>
    /// The JSON Pointer of the first string or property name holding a NUL character (U+0000), or null: Postgres can't
    /// store one in text or jsonb, so no input may carry one, whatever its schema says.
    /// </summary>
    public static string? FindNul(JsonNode? value)
    {
        // A pointer is put together on the way out, only for what was found: one per value would be more text than the input.
        switch (value)
        {
            case JsonObject obj:
                // By index: a foreach over a JsonObject boxes its enumerator.
                for (var i = 0; i < obj.Count; i++)
                {
                    var (name, child) = obj.GetAt(i);
                    if (name.Contains('\0', StringComparison.Ordinal))
                    {
                        return "/" + Segment(name);
                    }
                    if (FindNul(child) is { } found)
                    {
                        return "/" + Segment(name) + found;
                    }
                }
                return null;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (FindNul(array[i]) is { } found)
                    {
                        return $"/{i}{found}";
                    }
                }
                return null;
            // JSON writes the character as an escape only: a parsed text without one isn't read, which would copy it.
            case JsonValue parsed when parsed.TryGetValue<JsonElement>(out var element) &&
                (element.ValueKind != JsonValueKind.String || JsonMarshal.GetRawUtf8Value(element).IndexOf("\\u0000"u8) < 0):
                return null;
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                return text.Contains('\0', StringComparison.Ordinal) ? "" : null;
            default:
                return null;
        }
    }

    /// <summary>The most errors one refusal lists: enough to mend an input by, however many a large one has.</summary>
    public const int MaxErrors = 50;

    /// <summary>What a refusal that lists <see cref="MaxErrors"/> errors says of the rest.</summary>
    public static string More(int errors) => errors >= MaxErrors ? $" Only the first {MaxErrors} errors are listed." : "";

    /// <summary>
    /// Validates a JSON value against a JSON Schema (the subset the operation schemas use); returns its errors, the first
    /// <see cref="MaxErrors"/> at most: it looks no further once it has them.
    /// </summary>
    public static List<ProblemError> Validate(JsonElement schema, JsonNode? value)
    {
        var errors = new List<ProblemError>();
        Validate(schema, schema, value, errors, 0);
        return errors;
    }

    private const int MaxDepth = 64;

    /// <summary>The schemas' patterns, built once each: they come from the operations and jobs a host registers, never from a request.</summary>
    private static readonly ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);

    /// <summary>
    /// A schema's pattern, matched without backtracking: the time is linear in the text, whose length the request's body
    /// bounds, so no limit on the clock is needed (one refuses a valid value when a busy machine pauses the thread).
    /// </summary>
    internal static Regex PatternOf(string pattern) =>
        Patterns.GetOrAdd(pattern, static p => new Regex(p, RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout));

    /// <summary>Adds what is wrong with a value, at pointers from the value itself (<see cref="Under"/> puts them in their place).</summary>
    private static void Validate(JsonElement root, JsonElement schema, JsonNode? value, List<ProblemError> errors, int depth)
    {
        if (errors.Count >= MaxErrors || depth > MaxDepth || schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (schema.TryGetProperty("$ref", out var reference) && reference.GetString() is { } refText && Resolve(root, refText) is { } target)
        {
            Validate(root, target, value, errors, depth + 1);
            return;
        }
        var types = Types(schema);
        var kind = KindOf(value);
        if (types.Count > 0 && !types.Contains(kind) && !(kind == "integer" && types.Contains("number")))
        {
            errors.Add(new ProblemError("", "badInput", $"must be {string.Join(" or ", types)}, not {kind}"));
            return;
        }
        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array &&
            !allowed.EnumerateArray().Any(a => JsonNode.DeepEquals(StoredJson.Parse(a.GetRawText()), value)))
        {
            errors.Add(new ProblemError("", "badInput", $"must be one of {string.Join(", ", allowed.EnumerateArray().Select(a => a.GetRawText()))}"));
            return;
        }
        // A limit is checked before what is inside: a list that is too long says so once.
        if (OverLimit(schema, value) is { } over)
        {
            errors.Add(new ProblemError("", "badInput", over));
            return;
        }
        foreach (var keyword in new[] { "anyOf", "oneOf" })
        {
            if (schema.TryGetProperty(keyword, out var options) && options.ValueKind == JsonValueKind.Array &&
                !options.EnumerateArray().Any(o => Validate(root, o, value) == 0))
            {
                errors.Add(new ProblemError("", "badInput", "doesn't match any of the allowed shapes"));
                return;
            }
        }
        switch (value)
        {
            case JsonObject obj:
                ValidateObject(root, schema, obj, errors, depth);
                break;
            case JsonArray array when schema.TryGetProperty("items", out var items):
                for (var i = 0; i < array.Count && errors.Count < MaxErrors; i++)
                {
                    var before = errors.Count;
                    Validate(root, items, array[i], errors, depth + 1);
                    if (errors.Count > before)
                    {
                        Under(errors, before, i.ToString(CultureInfo.InvariantCulture));
                    }
                }
                break;
            case JsonValue n when n.GetValueKind() == JsonValueKind.Number &&
                double.TryParse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number):
            {
                if (schema.TryGetProperty("minimum", out var minimum) && minimum.TryGetDouble(out var min) && number < min)
                {
                    errors.Add(new ProblemError("", "badInput", $"must be at least {minimum.GetRawText()}"));
                }
                else if (schema.TryGetProperty("maximum", out var maximum) && maximum.TryGetDouble(out var max) && number > max)
                {
                    errors.Add(new ProblemError("", "badInput", $"must be at most {maximum.GetRawText()}"));
                }
                break;
            }
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
            {
                var text = v.GetValue<string>();
                if (schema.TryGetProperty("pattern", out var pattern) && pattern.GetString() is { } regex &&
                    !Content.PatternEnd.IsMatch(PatternOf(regex), text))
                {
                    // A schema can name the reason its pattern stands for (an entry reference's is badRef).
                    var code = schema.TryGetProperty("x-aronia-reason", out var reason) ? reason.GetString() ?? "badInput" : "badInput";
                    var what = schema.TryGetProperty("description", out var description) ? description.GetString() : null;
                    errors.Add(new ProblemError("", code, what is null ? $"must match {regex}" : $"'{Shorten(text)}' isn't {char.ToLowerInvariant(what[0])}{what[1..].TrimEnd('.')}"));
                }
                if (schema.TryGetProperty("format", out var format) && format.GetString() is "date-time" &&
                    !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                {
                    errors.Add(new ProblemError("", "badInput", "must be an RFC 3339 instant, such as 2027-03-01T09:30:00Z"));
                }
                if (schema.TryGetProperty("format", out format) && format.GetString() is "uuid" && !Guid.TryParse(text, out _))
                {
                    errors.Add(new ProblemError("", "badInput", "must be a UUID"));
                }
                break;
            }
        }
    }

    private static string? OverLimit(JsonElement schema, JsonNode? value) => value switch
    {
        JsonArray array when Limit(schema, "maxItems") is { } max && array.Count > max => $"has {array.Count} items, and at most {max} are allowed",
        JsonObject obj when Limit(schema, "maxProperties") is { } max && obj.Count > max => $"has {obj.Count} properties, and at most {max} are allowed",
        // JSON Schema counts characters, of which a surrogate pair is one.
        JsonValue v when Limit(schema, "maxLength") is { } max && v.TryGetValue<string>(out var text) && text.Length > max && text.EnumerateRunes().Skip(max).Any() =>
            $"must be at most {max} characters",
        _ => null,
    };

    private static int? Limit(JsonElement schema, string keyword) =>
        schema.TryGetProperty(keyword, out var limit) && limit.TryGetInt32(out var max) ? max : null;

    private static int Validate(JsonElement root, JsonElement schema, JsonNode? value)
    {
        var errors = new List<ProblemError>();
        Validate(root, schema, value, errors, 1);
        return errors.Count;
    }

    private static void ValidateObject(JsonElement root, JsonElement schema, JsonObject obj, List<ProblemError> errors, int depth)
    {
        var properties = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : (JsonElement?)null;
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in required.EnumerateArray().Select(r => r.GetString()!))
            {
                if (!obj.ContainsKey(name))
                {
                    errors.Add(new ProblemError("/" + Escape(name), "badInput", $"'{name}' is required"));
                }
            }
        }
        var additional = schema.TryGetProperty("additionalProperties", out var a) ? a : (JsonElement?)null;
        foreach (var (name, child) in obj)
        {
            if (errors.Count >= MaxErrors)
            {
                return;
            }
            var before = errors.Count;
            if (properties is { } props && props.TryGetProperty(name, out var propertySchema))
            {
                Validate(root, propertySchema, child, errors, depth + 1);
            }
            else if (additional is { ValueKind: JsonValueKind.False })
            {
                var known = properties is { } k ? string.Join(", ", k.EnumerateObject().Select(o => o.Name)) : "none";
                errors.Add(new ProblemError("", "badInput", $"'{Shorten(name)}' isn't a property here (properties: {known})"));
            }
            else if (additional is { ValueKind: JsonValueKind.Object } additionalSchema)
            {
                Validate(root, additionalSchema, child, errors, depth + 1);
            }
            if (errors.Count > before)
            {
                Under(errors, before, Segment(name));
            }
        }
    }

    /// <summary>Puts the errors from <paramref name="from"/> on under a segment: what was wrong inside a value is now said of where the value is.</summary>
    private static void Under(List<ProblemError> errors, int from, string segment)
    {
        for (var i = from; i < errors.Count; i++)
        {
            errors[i] = errors[i] with { Pointer = "/" + segment + errors[i].Pointer };
        }
    }

    /// <summary>Text from the input as an error repeats it: an error is about the size of what it says, not of what was sent.</summary>
    internal static string Shorten(string text) => text.Length <= 200 ? text : text[..(char.IsHighSurrogate(text[199]) ? 199 : 200)] + "…";

    internal static string Segment(string name) => Escape(Shorten(name));

    /// <summary>
    /// The string values in <paramref name="value"/> at entry reference positions of <paramref name="schema"/> (a
    /// property whose schema names the <c>badRef</c> reason), each with a way to replace it: for resolving paths and URLs.
    /// </summary>
    public static List<(string Text, Action<string> Replace)> EntryRefs(JsonElement schema, JsonNode? value)
    {
        var found = new List<(string, Action<string>)>();
        Walk(schema, schema, value, null, 0);
        return found;

        void Walk(JsonElement root, JsonElement node, JsonNode? current, Action<string>? replace, int depth)
        {
            if (depth > MaxDepth || node.ValueKind != JsonValueKind.Object || current is null)
            {
                return;
            }
            if (node.TryGetProperty("$ref", out var reference) && reference.GetString() is { } refText && Resolve(root, refText) is { } target)
            {
                Walk(root, target, current, replace, depth + 1);
                return;
            }
            if (current is JsonValue v && v.GetValueKind() == JsonValueKind.String && replace is not null &&
                node.TryGetProperty("x-aronia-reason", out var reason) && reason.GetString() == "badRef")
            {
                found.Add((v.GetValue<string>(), replace));
                return;
            }
            foreach (var keyword in new[] { "anyOf", "oneOf" })
            {
                if (node.TryGetProperty(keyword, out var options) && options.ValueKind == JsonValueKind.Array)
                {
                    foreach (var option in options.EnumerateArray())
                    {
                        Walk(root, option, current, replace, depth + 1);
                    }
                }
            }
            switch (current)
            {
                case JsonObject obj:
                {
                    var properties = node.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : (JsonElement?)null;
                    var additional = node.TryGetProperty("additionalProperties", out var a) && a.ValueKind == JsonValueKind.Object ? a : (JsonElement?)null;
                    foreach (var (name, child) in obj.ToList())
                    {
                        var childSchema = properties is { } props && props.TryGetProperty(name, out var ps) ? ps : additional;
                        if (childSchema is { } cs)
                        {
                            Walk(root, cs, child, text => obj[name] = text, depth + 1);
                        }
                    }
                    break;
                }
                case JsonArray array when node.TryGetProperty("items", out var items):
                    for (var i = 0; i < array.Count; i++)
                    {
                        var index = i;
                        Walk(root, items, array[i], text => array[index] = text, depth + 1);
                    }
                    break;
            }
        }
    }

    private static JsonElement? Resolve(JsonElement root, string reference)
    {
        if (!reference.StartsWith('#'))
        {
            return null;
        }
        var current = root;
        foreach (var segment in reference.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(name, out var next))
            {
                current = next;
            }
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(name, CultureInfo.InvariantCulture, out var index) && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }
        return current;
    }

    private static List<string> Types(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type))
        {
            return [];
        }
        return type.ValueKind switch
        {
            JsonValueKind.String => [type.GetString()!],
            JsonValueKind.Array => [.. type.EnumerateArray().Select(t => t.GetString()!)],
            _ => [],
        };
    }

    internal static string KindOf(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => IsWhole(v) ? "integer" : "number",
            _ => "null",
        },
        _ => "null",
    };

    private static bool IsWhole(JsonValue value) =>
        value.TryGetValue<long>(out _) || (decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d));

    /// <summary>A property name as a JSON Pointer segment.</summary>
    internal static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
