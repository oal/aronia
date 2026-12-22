using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Serialization;

namespace Aronia.Content;

/// <summary>A validation finding on one field, with a JSON Pointer into the entry.</summary>
public sealed record FieldIssue(string Path, string Code, string Message);

/// <summary>
/// Shape and validation rules for field values. Values are checked for their kind on every write (a number field
/// never holds a string); required fields and constraints are enforced when a publish is validated, and a draft
/// write only warns about them.
/// </summary>
public static partial class FieldValues
{
    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    private const double MaxSafeInteger = 9007199254740991d;

    /// <summary>
    /// Checks a value's shape for its kind and returns it in canonical form (instants in UTC, numbers in their
    /// format), so equal values compare equal and anything returned can be sent back unchanged.
    /// </summary>
    /// <exception cref="ProblemException">The value doesn't have the field's kind (<c>validation</c>/<c>fieldInvalid</c>).</exception>
    public static JsonNode? Normalize(FieldSchema field, JsonNode? value) => Normalize(field, value, "/fields/" + field.Key);

    /// <summary>
    /// <see cref="Normalize(FieldSchema, JsonNode?)"/> for a value at <paramref name="pointer"/>, for scalar kinds and
    /// rich text. Structured kinds (references, links, components and objects) go through <see cref="ValueNormalizer"/>.
    /// </summary>
    public static JsonNode? Normalize(FieldSchema field, JsonNode? value, string pointer)
    {
        if (value is null)
        {
            if (!field.AcceptsNull)
            {
                throw Invalid(field, pointer, "can't be null; send it in 'unset' to restore its default");
            }
            return null;
        }

        return field.Kind switch
        {
            FieldKind.Text or FieldKind.Slug => JsonValue.Create(String(field, pointer, value)),
            FieldKind.Boolean => value.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                ? JsonValue.Create(value.GetValue<bool>())
                : throw Invalid(field, pointer, "must be true or false"),
            FieldKind.Number => Number(field, pointer, value),
            FieldKind.Date => JsonValue.Create(Date(field, pointer, value)),
            FieldKind.Time => JsonValue.Create(Time(field, pointer, value)),
            FieldKind.Instant => JsonValue.Create(Instant(field, pointer, value)),
            FieldKind.RichText => RichTextValidator.CheckAllowed(field, RichTextValidator.Validate(field.Key, value, pointer, null), pointer),
            FieldKind.Decimal => JsonValue.Create(Decimal(field, pointer, value)),
            FieldKind.Enum => JsonValue.Create(Enum(field, pointer, value)),
            FieldKind.Geo => Geo(field, pointer, value),
            FieldKind.Json => Json(field, pointer, value),
            FieldKind.List => List(field, pointer, value),
            _ => throw Invalid(field, pointer, "has a structured kind; normalise it with a ValueNormalizer"),
        };
    }

    private static readonly Regex DecimalPattern = new(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?$", RegexOptions.CultureInvariant);

    /// <summary>A decimal as the wire carries it: a string in invariant culture, no exponent, no trailing zeros. A JSON number is accepted too.</summary>
    private static string Decimal(FieldSchema field, string pointer, JsonNode value)
    {
        var text = value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => value.ToJsonString(),
            _ => null,
        };
        if (text is null || !(DecimalPattern.IsMatch(text) || value.GetValueKind() == JsonValueKind.Number) ||
            !decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            throw Invalid(field, pointer, "must be a decimal number as a string, such as \"19.99\"");
        }
        // decimal.Parse rounds silently past 28-29 significant digits; a value that doesn't fit exactly is refused.
        if (Canonical(text) != Canonical(number.ToString(CultureInfo.InvariantCulture)))
        {
            throw Invalid(field, pointer, "has more digits than a decimal holds (28 significant digits)");
        }
        return Serialization.FieldJson.FormatDecimal(number);
    }

    /// <summary>
    /// A decimal number's exact value as (sign, significant digits, exponent), with no leading or trailing zeros, so two
    /// spellings of one value compare equal ("1.50" and "15e-1"). Zero is "0".
    /// </summary>
    private static string Canonical(string text)
    {
        var s = text.Trim();
        var negative = s.StartsWith('-');
        s = s.TrimStart('-', '+');
        var exponent = 0;
        var e = s.IndexOfAny(['e', 'E']);
        if (e >= 0)
        {
            exponent = int.Parse(s[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            s = s[..e];
        }
        var dot = s.IndexOf('.');
        if (dot >= 0)
        {
            exponent -= s.Length - dot - 1;
            s = s.Remove(dot, 1);
        }
        var digits = s.TrimStart('0');
        var trimmed = digits.TrimEnd('0');
        exponent += digits.Length - trimmed.Length;
        return trimmed.Length == 0 ? "0" : $"{(negative ? "-" : "")}{trimmed}e{exponent}";
    }

    private static string Enum(FieldSchema field, string pointer, JsonNode value) =>
        value.GetValueKind() == JsonValueKind.String && field.EnumValues.Contains(value.GetValue<string>())
            ? value.GetValue<string>()
            : value.GetValueKind() == JsonValueKind.String && field.EnumRenames.TryGetValue(value.GetValue<string>(), out var renamed)
                ? renamed
                : throw Invalid(field, pointer, $"must be one of: {string.Join(", ", field.EnumValues.Select(v => $"\"{v}\""))}");

    private static JsonObject Geo(FieldSchema field, string pointer, JsonNode value)
    {
        if (value is JsonObject point && point.Count == 2 &&
            point["lat"] is JsonValue lat && lat.GetValueKind() == JsonValueKind.Number &&
            point["lng"] is JsonValue lng && lng.GetValueKind() == JsonValueKind.Number &&
            AsDouble(lat) is var latitude and >= -90 and <= 90 &&
            AsDouble(lng) is var longitude and >= -180 and <= 180)
        {
            return new JsonObject { ["lat"] = latitude, ["lng"] = longitude };
        }
        throw Invalid(field, pointer, "must be a point { \"lat\": -90 to 90, \"lng\": -180 to 180 }");
    }

    /// <summary>Any JSON value, kept as is; JSON's null is no value. Postgres can't store U+0000, so strings mustn't hold it.</summary>
    private static JsonNode? Json(FieldSchema field, string pointer, JsonNode value)
    {
        if (value.GetValueKind() == JsonValueKind.Null)
        {
            return null;
        }
        if (value.ToJsonString().Contains("\\u0000", StringComparison.Ordinal))
        {
            throw Invalid(field, pointer, "can't contain the NUL character (U+0000)");
        }
        return value.DeepClone();
    }

    /// <summary>A list of primitives: each item checked as a value of the item kind. Items are never null.</summary>
    private static JsonArray List(FieldSchema field, string pointer, JsonNode value)
    {
        if (value is not JsonArray items)
        {
            throw Invalid(field, pointer, $"must be a list of {field.Item!.Manifest.Kind} values");
        }
        var result = new JsonArray();
        for (var i = 0; i < items.Count; i++)
        {
            result.Add(items[i] is null
                ? throw Invalid(field, $"{pointer}/{i}", "can't hold null in its list")
                : Normalize(field.Item!, items[i], $"{pointer}/{i}"));
        }
        return result;
    }

    /// <summary>
    /// Checks a full set of field values for publishing: required fields have values, constraints hold, and components,
    /// rich text and references are ones the field allows, inside components and plain objects too. The same checks
    /// produce the warnings a draft write returns, and find what a schema plan's new rules refuse. Pointers start at
    /// <paramref name="pointer"/> (<c>/fields</c> for an entry's own fields).
    /// </summary>
    public static List<FieldIssue> Check(IFieldSet set, JsonObject fields, ContentSchema? schema = null, string pointer = "/fields")
    {
        var issues = new List<FieldIssue>();
        Check(set, fields, schema, pointer, issues);
        return issues;
    }

    private static void Check(IFieldSet set, JsonObject fields, ContentSchema? schema, string pointer, List<FieldIssue> issues)
    {
        foreach (var field in set.Fields)
        {
            var value = fields[field.Key];
            var path = pointer + "/" + field.Key;
            if (IsEmpty(field, value))
            {
                if (field.Required)
                {
                    issues.Add(new FieldIssue(path, "requiredMissing", $"'{field.Key}' is required to publish"));
                }
                else if (value is null && !field.Nullable && field.Manifest.Default is not null && !field.IsList)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' can't be null"));
                }
                continue;
            }

            var constraints = field.Constraints;
            if (field.Kind is FieldKind.Text or FieldKind.Slug && value is not null)
            {
                var text = value.GetValue<string>();
                var length = new StringInfo(text).LengthInTextElements;
                if (constraints.MaxLength is { } max && length > max)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' is {length} characters; the maximum is {max}"));
                }
                if (constraints.MinLength is { } min && length < min)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' is {length} characters; the minimum is {min}"));
                }
                if (constraints.Pattern is { } pattern && !Matches(pattern, text))
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' doesn't match the pattern {pattern}"));
                }
                if (field.TextFormat is { } format && FormatProblem(format, text) is { } problem)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' {problem}"));
                }
            }
            if (field.Kind == FieldKind.Slug && value is not null && !SlugPattern().IsMatch(value.GetValue<string>()))
            {
                issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' must be lowercase letters and digits separated by single hyphens, such as 'hello-world'"));
            }
            if (field.Kind == FieldKind.Decimal && value is not null &&
                decimal.TryParse(value.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var exact))
            {
                // Compared as decimals: as doubles, 1000.0000000000000000000001 would pass a maximum of 1000.
                if (constraints.Min is { } min && exact < (decimal)min)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' is {value.GetValue<string>()}; the minimum is {min.ToString(CultureInfo.InvariantCulture)}"));
                }
                if (constraints.Max is { } max && exact > (decimal)max)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' is {value.GetValue<string>()}; the maximum is {max.ToString(CultureInfo.InvariantCulture)}"));
                }
            }
            if (field.Kind == FieldKind.Number && value is not null)
            {
                var number = AsDouble(value);
                if (constraints.Min is { } min && number < min)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' is {number.ToString(CultureInfo.InvariantCulture)}; the minimum is {min.ToString(CultureInfo.InvariantCulture)}"));
                }
                if (constraints.Max is { } max && number > max)
                {
                    issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' is {number.ToString(CultureInfo.InvariantCulture)}; the maximum is {max.ToString(CultureInfo.InvariantCulture)}"));
                }
            }
            if (field.IsList && value is JsonArray list && constraints.MaxItems is { } maxItems && list.Count > maxItems)
            {
                issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' has {list.Count} items; the maximum is {maxItems}"));
            }
            if (field.Kind == FieldKind.Enum && value is JsonValue member && !field.EnumValues.Contains(member.GetValue<string>()))
            {
                issues.Add(new FieldIssue(path, "fieldInvalid", $"'{field.Key}' is '{member.GetValue<string>()}', which isn't one of: {string.Join(", ", field.EnumValues)}"));
            }
            if (field.Kind == FieldKind.List && value is JsonArray values && field.Item is { } itemSchema)
            {
                // Each item is checked like a field of the item kind (length, pattern, range, slug format, enum members).
                for (var i = 0; i < values.Count; i++)
                {
                    var holder = new JsonObject { [itemSchema.Key] = values[i]?.DeepClone() };
                    foreach (var issue in Check(new ItemSet(itemSchema), holder, null, path + "/" + i))
                    {
                        issues.Add(issue with { Path = path + "/" + i });
                    }
                }
            }

            CheckAllowed(field, value!, path, issues);

            if (schema is null)
            {
                continue;
            }
            switch (field.Kind)
            {
                case FieldKind.Object when value is JsonObject obj && field.Object is { } objectSchema:
                    Check(objectSchema, obj, schema, path, issues);
                    break;
                case FieldKind.Objects when value is JsonArray objects && field.Object is { } objectItems:
                    for (var i = 0; i < objects.Count; i++)
                    {
                        if (objects[i]?["fields"] is JsonObject itemFields)
                        {
                            Check(objectItems, itemFields, schema, $"{path}/{i}/fields", issues);
                        }
                    }
                    break;
                case FieldKind.Component when value is JsonObject item:
                    CheckComponent(item, schema, path, issues);
                    break;
                case FieldKind.Components when value is JsonArray items:
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i] is JsonObject component)
                        {
                            CheckComponent(component, schema, $"{path}/{i}", issues);
                        }
                    }
                    break;
                case FieldKind.RichText when value is JsonObject doc && doc["content"] is JsonArray blocks:
                    for (var i = 0; i < blocks.Count; i++)
                    {
                        if (blocks[i] is JsonObject node && (string?)node["type"] == "component" && node["attrs"] is JsonObject attrs)
                        {
                            CheckComponent(attrs, schema, $"{path}/content/{i}/attrs", issues);
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// What a field takes, on a value that was stored under earlier rules: its component types (in rich text too), its rich
    /// text's nodes and marks, and the types it points to. A write is refused by the same rules as it is normalised
    /// (<see cref="ValueNormalizer"/>, <see cref="ReferenceResolver"/>).
    /// </summary>
    private static void CheckAllowed(FieldSchema field, JsonNode value, string path, List<FieldIssue> issues)
    {
        switch (field.Kind)
        {
            case FieldKind.Component when value is JsonObject item:
                Component(Text(item["type"]), path + "/type");
                break;
            case FieldKind.Components when value is JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    Component(Text(items[i]?["type"]), $"{path}/{i}/type");
                }
                break;
            case FieldKind.RichText when value is JsonObject doc:
                foreach (var (attrs, at, _) in ValueWalker.RichTextComponents(doc, path))
                {
                    Component(Text(attrs["componentType"]), at + "/componentType");
                }
                if (RichTextValidator.FindDisallowed(field, doc, path) is { } found)
                {
                    issues.Add(new FieldIssue(found.Path, "fieldInvalid", $"'{field.Key}' {found.Message}"));
                }
                break;
            case FieldKind.Ref or FieldKind.Asset:
                Reference(value, path);
                break;
            case FieldKind.Refs when value is JsonArray references:
                for (var i = 0; i < references.Count; i++)
                {
                    Reference(references[i], $"{path}/{i}");
                }
                break;
        }

        void Component(string? type, string at)
        {
            if (type is not null && DisallowedComponent(field, type) is { } message)
            {
                issues.Add(new FieldIssue(at, "fieldInvalid", $"'{field.Key}' {message}"));
            }
        }

        void Reference(JsonNode? reference, string at)
        {
            // The target's type as it was when the reference was written: a type renamed since is read under its current key.
            if (reference is JsonObject stored && Text(stored["type"]) is { } type &&
                (field.Schema?.FindTypeOrAlias(type)?.Key ?? type) is var current && !field.Targets.Contains(current))
            {
                issues.Add(new FieldIssue(at, "fieldInvalid", $"'{field.Key}' {WrongTarget(field.Targets, Text(stored["id"]), current)}"));
            }
        }

        static string? Text(JsonNode? node) => node is JsonValue text && text.GetValueKind() == JsonValueKind.String ? text.GetValue<string>() : null;
    }

    /// <summary>What is wrong with a component of <paramref name="type"/> in a field (a component, a list of them, or rich text), or null when the field allows it.</summary>
    internal static string? DisallowedComponent(FieldSchema field, string type) =>
        field.Components.Contains(type) ? null : $"doesn't allow the component type '{type}'";

    /// <summary>What is wrong with a reference to an entry of <paramref name="type"/>, which isn't one of the <paramref name="allowed"/> types.</summary>
    internal static string WrongTarget(IReadOnlyList<string> allowed, object? id, string type) =>
        $"must point to {(allowed.Count == 1 ? "a" : "one of")} {string.Join(", ", allowed.Select(a => $"'{a}'"))}; '{id}' is a '{type}'";

    /// <summary>Checks an embedded component's fields: a component in a list (<c>type</c>) or in rich text (<c>componentType</c>).</summary>
    private static void CheckComponent(JsonObject item, ContentSchema schema, string pointer, List<FieldIssue> issues)
    {
        if (item["fields"] is JsonObject fields && (string?)(item["componentType"] ?? item["type"]) is { } typeKey && schema.FindType(typeKey) is { } type)
        {
            Check(type, fields, schema, pointer + "/fields", issues);
        }
    }

    /// <summary>
    /// Checks one field's own rules (required, length, pattern, format, range, list items, and the types, nodes and targets it allows) against <paramref name="fields"/>,
    /// without the other fields of its set: a keyed singleton's key is checked this way when it is created.
    /// </summary>
    public static List<FieldIssue> CheckField(FieldSchema field, JsonObject fields, string pointer = "/fields")
    {
        var issues = new List<FieldIssue>();
        Check(new ItemSet(field), fields, null, pointer, issues);
        return issues;
    }

    /// <summary>A list's item schema as a one-field set, so items are checked with the field rules.</summary>
    private sealed class ItemSet(FieldSchema item) : IFieldSet
    {
        public IReadOnlyList<FieldSchema> Fields { get; } = [item];

        public FieldSchema? FindField(string key) => key == item.Key ? item : null;
    }

    /// <summary>
    /// Why a text doesn't have a <c>[Format]</c> (docs/spec/04-schema.md#editor-and-query-metadata), or null when it does:
    /// <c>email</c> is one <c>@</c> with text on both sides, a dot in the domain and no whitespace; <c>url</c> an absolute
    /// <c>https</c> or <c>http</c> URL with a host; <c>color</c> <c>#rgb</c> or <c>#rrggbb</c> in hexadecimal. Linear in the text.
    /// </summary>
    public static string? FormatProblem(string format, string text)
    {
        switch (format)
        {
            case TextFormats.Email:
                var at = text.IndexOf('@', StringComparison.Ordinal);
                var ok = at > 0 && at == text.LastIndexOf('@') && at < text.Length - 1 && !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
                    text.IndexOf('.', at) is var dot && dot > at + 1 && dot < text.Length - 1 && !text.EndsWith('.');
                return ok ? null : "isn't an email address (name@example.com)";
            case TextFormats.Url:
                return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Host.Length > 0 && !text.Any(char.IsWhiteSpace)
                    ? null
                    : "isn't an absolute https or http URL (https://example.com/page)";
            case TextFormats.Color:
                return text.Length is 4 or 7 && text[0] == '#' && text.Skip(1).All(Uri.IsHexDigit) ? null : "isn't a colour as #rgb or #rrggbb (#1a7f5a)";
            default:
                return null;
        }
    }

    private static bool Matches(string pattern, string text)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Whether a value counts as missing for a required field: null, an empty string, or an empty document.</summary>
    public static bool IsEmpty(FieldSchema field, JsonNode? value) => value switch
    {
        null => true,
        JsonArray list when field.IsList => list.Count == 0,
        JsonValue v when field.Kind is FieldKind.Text or FieldKind.Slug => v.GetValue<string>().Length == 0,
        JsonObject doc when field.Kind == FieldKind.RichText => doc["content"] is not JsonArray { Count: > 0 },
        _ => false,
    };

    /// <summary>
    /// A JSON number as a double, whether the node was parsed from text or created from a CLR value (a
    /// <c>JsonValue&lt;int&gt;</c> can't be read as a double directly).
    /// </summary>
    public static double AsDouble(JsonNode value) =>
        double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string String(FieldSchema field, string pointer, JsonNode value)
    {
        if (value.GetValueKind() != JsonValueKind.String)
        {
            throw Invalid(field, pointer, "must be a string");
        }
        // Stega marks (07) a value dragged or pasted out of the preview pane brought along are dropped, never stored.
        var text = Stega.Unmark(value.GetValue<string>());
        // Postgres can't store U+0000 in jsonb, and no text needs it.
        return text.Contains('\0', StringComparison.Ordinal) ? throw Invalid(field, pointer, "can't contain the NUL character (U+0000)") : text;
    }

    private static JsonNode Number(FieldSchema field, string pointer, JsonNode value)
    {
        if (value.GetValueKind() != JsonValueKind.Number)
        {
            throw Invalid(field, pointer, "must be a number");
        }
        var number = AsDouble(value);
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            throw Invalid(field, pointer, "must be a finite number");
        }
        switch (field.Format)
        {
            case NumberFormat.Int32:
                if (number != Math.Floor(number) || number < int.MinValue || number > int.MaxValue)
                {
                    throw Invalid(field, pointer, "must be a whole number between -2147483648 and 2147483647");
                }
                return JsonValue.Create((int)number);
            case NumberFormat.Int64:
                if (number != Math.Floor(number) || Math.Abs(number) > MaxSafeInteger)
                {
                    throw Invalid(field, pointer, "must be a whole number within ±9007199254740991");
                }
                return JsonValue.Create((long)number);
            default:
                return JsonValue.Create(number);
        }
    }

    private static string Date(FieldSchema field, string pointer, JsonNode value) =>
        value.GetValueKind() == JsonValueKind.String &&
        DateOnly.TryParseExact(value.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : throw Invalid(field, pointer, "must be a date as YYYY-MM-DD");

    private static readonly string[] TimeFormats = ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"];

    private static string Time(FieldSchema field, string pointer, JsonNode value) =>
        value.GetValueKind() == JsonValueKind.String &&
        TimeOnly.TryParseExact(value.GetValue<string>(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? FieldJson.FormatTime(time)
            : throw Invalid(field, pointer, "must be a time of day as HH:mm or HH:mm:ss");

    private static string Instant(FieldSchema field, string pointer, JsonNode value)
    {
        if (value.GetValueKind() == JsonValueKind.String)
        {
            var text = value.GetValue<string>();
            // RFC 3339 requires an offset: a 'Z' or ±hh:mm.
            var hasOffset = text.EndsWith('Z') || text.EndsWith('z') || Regex.IsMatch(text, @"[+-]\d{2}:\d{2}$");
            if (hasOffset && text.Contains('T', StringComparison.OrdinalIgnoreCase) &&
                DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var instant))
            {
                return FieldJson.FormatInstant(instant);
            }
        }
        throw Invalid(field, pointer, "must be an RFC 3339 instant with an offset, such as 2027-03-01T09:30:00Z");
    }

    internal static ProblemException Invalid(FieldSchema field, string pointer, string message, string? hint = null) =>
        Fail.Validation(
            ValidationReason.FieldInvalid,
            "A field value is invalid",
            $"'{field.Key}' {message}.",
            hint,
            errors: [new ProblemError(pointer, "fieldInvalid", $"'{field.Key}' {message}")]);
}
