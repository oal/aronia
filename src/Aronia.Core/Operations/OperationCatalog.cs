using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using Aronia.Json;

namespace Aronia.Operations;

/// <summary>
/// Every operation the host knows, by name and by input type: Aronia's own (<see cref="CoreOperations"/>) and any a
/// module adds, each catalog with its own source-generated JSON contract. JSON goes through <see cref="Json"/>, which
/// resolves Aronia's types and the modules' (no reflection).
/// </summary>
public sealed class OperationCatalog
{
    private readonly Dictionary<string, OperationDescriptor> _byName;
    private readonly Dictionary<Type, OperationDescriptor> _byType;
    private readonly Dictionary<string, (JsonElement Input, JsonElement Result)> _schemas = new(StringComparer.Ordinal);
    private string? _hash;

    public OperationCatalog(IEnumerable<OperationDescriptor> descriptors, IEnumerable<IJsonTypeInfoResolver>? json = null)
    {
        Operations = [.. descriptors.OrderBy(d => d.Name, StringComparer.Ordinal)];
        var duplicate = Operations.GroupBy(d => d.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Aronia: two operations are named '{duplicate.Key}'.");
        }
        _byName = Operations.ToDictionary(d => d.Name, StringComparer.Ordinal);
        _byType = Operations.ToDictionary(d => d.InputType);
        var extra = json?.ToList() ?? [];
        Json = extra.Count == 0
            ? AroniaJson.Options
            : new JsonSerializerOptions(AroniaJson.Options) { TypeInfoResolver = JsonTypeInfoResolver.Combine([AroniaJson.Context, .. extra]) };
        foreach (var op in Operations)
        {
            if (op.Http is { } http && (!OperationPaths.IsHostPath(http.Path) || http.Path.StartsWith('/')))
            {
                throw new InvalidOperationException(
                    $"Aronia: '{op.Name}' has the HTTP path '{http.Path}'. An operation's path is relative to the API's base: segments of letters, digits, -._~ and {{name}} placeholders.");
            }
            // Making a contract is work for the JIT, and a start needs only a few: Aronia's own are checked by a test, a module's here.
            if (op.InputType.Assembly != typeof(OperationCatalog).Assembly && (!Json.TryGetTypeInfo(op.InputType, out _) || !Json.TryGetTypeInfo(op.ResultType, out _)))
            {
                throw new InvalidOperationException(
                    $"Aronia: '{op.Name}' has no JSON contract for {op.InputType.Name} or {op.ResultType.Name}. Add both to the JsonSerializerContext registered with its catalog.");
            }
        }
    }

    public IReadOnlyList<OperationDescriptor> Operations { get; }

    /// <summary>The JSON contract of every operation's input and result.</summary>
    public JsonSerializerOptions Json { get; }

    public OperationDescriptor? Find(string name) => _byName.GetValueOrDefault(name);

    public OperationDescriptor Get(Type inputType) =>
        _byType.TryGetValue(inputType, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException($"'{inputType.Name}' isn't an operation in the catalog.");

    public JsonTypeInfo InputInfo(OperationDescriptor operation) => Json.GetTypeInfo(operation.InputType);

    public JsonTypeInfo ResultInfo(OperationDescriptor operation) => Json.GetTypeInfo(operation.ResultType);

    /// <summary>The input JSON Schema of an operation.</summary>
    public JsonElement InputSchema(OperationDescriptor operation) => Schemas(operation).Input;

    /// <summary>The result JSON Schema of an operation.</summary>
    public JsonElement ResultSchema(OperationDescriptor operation) => Schemas(operation).Result;

    private (JsonElement Input, JsonElement Result) Schemas(OperationDescriptor operation)
    {
        lock (_schemas)
        {
            if (!_schemas.TryGetValue(operation.Name, out var schemas))
            {
                schemas = (Schema(InputInfo(operation)), Schema(ResultInfo(operation)));
                _schemas[operation.Name] = schemas;
            }
            return schemas;
        }
    }

    /// <summary>
    /// A hash over every operation's name, metadata, HTTP projection and schemas. Clients compare it with the one
    /// they were built against (<c>GET /meta</c>).
    /// </summary>
    public string Hash => _hash ??= ComputeHash();

    private string ComputeHash()
    {
        var sb = new StringBuilder();
        foreach (var op in Operations)
        {
            var m = op.Metadata;
            sb.Append(m.Name).Append('|').Append(m.Effect).Append('|').Append(m.Scope).Append('|').Append(m.Idempotent)
                .Append('|').Append(string.Join(",", m.RequiredPermissions)).Append('|').Append(m.Destructive).Append('|').Append(m.LongRunning).Append('|').Append(m.NoAgents)
                .Append('|').Append(string.Join(",", m.Reasons)).Append('|').Append(m.MaxInputBytes).Append('|').Append(op.AnswersWithFile).Append('|').Append(op.AnswersWithStream)
                .Append('|').Append(op.Http?.Method).Append(' ').Append(op.Http?.Path)
                .Append('|').Append(InputSchema(op).GetRawText())
                .Append('|').Append(ResultSchema(op).GetRawText())
                .Append('\n');
        }
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static JsonObject EntryRefSchema(JsonNode? type) => new()
    {
        ["type"] = type,
        ["description"] = "An entry reference: an entry id (UUID), optionally followed by @version (a version id) or :locale; or the path or full URL of a published page.",
        ["pattern"] = "^([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(@[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|:[A-Za-z0-9-]+)?|/.*|[A-Za-z][A-Za-z0-9_-]*:/.*)$",
        ["examples"] = new JsonArray("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90:nb", "/docs/routes"),
        ["x-aronia-reason"] = "badRef",
    };

    /// <summary>Real schemas for the types that serialize through custom converters (which export as <c>true</c>).</summary>
    private static JsonNode DescribeCustomTypes(JsonSchemaExporterContext context, JsonNode schema)
    {
        var type = context.TypeInfo.Type;
        var nullable = Nullable.GetUnderlyingType(type) is not null;
        JsonNode? Type() => nullable ? new JsonArray("string", "null") : "string";
        if (type == typeof(Content.EntryRef) || type == typeof(Content.EntryRef?))
        {
            return EntryRefSchema(Type());
        }
        // The exporter leaves out the items it has no schema for before they are described here.
        if (context.TypeInfo.ElementType == typeof(Content.EntryRef) && schema is JsonObject list && !list.ContainsKey("items"))
        {
            list["items"] = EntryRefSchema("string");
        }
        if (type == typeof(DateTimeOffset) || type == typeof(DateTimeOffset?))
        {
            // A time keeps its property's description (below).
            schema = new JsonObject { ["type"] = Type(), ["format"] = "date-time" };
        }
        // A property's [Description] and [AllowedValues] (what an agent reads in a tool's input schema).
        if (context.PropertyInfo?.AttributeProvider is { } provider && schema is JsonObject described)
        {
            if (provider.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), true) is [System.ComponentModel.DescriptionAttribute description, ..])
            {
                described["description"] = description.Description;
            }
            if (provider.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.AllowedValuesAttribute), true) is [System.ComponentModel.DataAnnotations.AllowedValuesAttribute allowed, ..])
            {
                described["enum"] = new JsonArray([.. allowed.Values.Select(v => v is int number ? JsonValue.Create(number) : JsonValue.Create(v?.ToString()))]);
            }
            // A [Range] is the schema's minimum and maximum, which binding checks (a page size's bounds, say).
            if (provider.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RangeAttribute), true) is [System.ComponentModel.DataAnnotations.RangeAttribute range, ..]
                && range.Minimum is int minimum && range.Maximum is int maximum)
            {
                described["minimum"] = minimum;
                described["maximum"] = maximum;
            }
        }
        // [MaxItems] and [MaxLength] are the schema's own, which binding checks before it looks inside: a list's, an object's properties and a text's.
        if (context.PropertyInfo is { AttributeProvider: { } limits } limited && schema is JsonObject bounded)
        {
            if (limits.GetCustomAttributes(typeof(MaxItemsAttribute), true) is [MaxItemsAttribute items, ..])
            {
                bounded[limited.PropertyType == typeof(JsonObject) ? "maxProperties" : "maxItems"] = items.Count;
            }
            if (limits.GetCustomAttributes(typeof(MaxLengthAttribute), true) is [MaxLengthAttribute length, ..])
            {
                bounded["maxLength"] = length.Length;
            }
        }
        return schema;
    }

    /// <summary>A type's JSON schema as operations' inputs get theirs (a job's input, say).</summary>
    internal static JsonElement SchemaOf(JsonTypeInfo info) => Schema(info);

    private static JsonElement Schema(JsonTypeInfo info)
    {
        var node = info.GetJsonSchemaAsNode(new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = DescribeCustomTypes,
        });
        return JsonSerializer.SerializeToElement(node, AroniaJson.Context.JsonNode);
    }
}
