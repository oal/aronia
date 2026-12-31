using System.Text.Json.Nodes;
using Aronia.Plans;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Reading;

/// <summary>
/// The <c>where</c> a typed read builds (<see cref="SiteQuery{T}"/>, <see cref="SiteSearch{T}"/>): named fields and
/// operators, turned into the JSON form the query engine parses as a listing's <c>where</c>, its keys read under the
/// model's schema.
/// </summary>
internal sealed class TypedWhere(SiteReader reader, IReadOnlyList<ContentTypeSchema> types)
{
    private readonly List<(string Key, bool System, string Operator, JsonNode? Operand)> _where = [];

    public void Add(string key, bool system, Is comparison, object? value)
    {
        if (value is null && comparison is Is.EqualTo or Is.NotEqualTo)
        {
            _where.Add((key, system, "exists", JsonValue.Create(comparison == Is.NotEqualTo)));
            return;
        }
        ArgumentNullException.ThrowIfNull(value);
        _where.Add((key, system, comparison switch
        {
            Is.EqualTo => "eq",
            Is.NotEqualTo => "ne",
            Is.GreaterThan => "gt",
            Is.AtLeast => "gte",
            Is.LessThan => "lt",
            Is.AtMost => "lte",
            Is.StartingWith => "startsWith",
            Is.ContainingText => "containsText",
            _ => throw new ArgumentOutOfRangeException(nameof(comparison), comparison, null),
        }, ToJson(value)));
    }

    public void Add<TValue>(string key, bool system, string op, IEnumerable<TValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _where.Add((key, system, op, new JsonArray([.. values.Select(v => ToJson(v))])));
    }

    public void Exists(string key, bool system, bool exists) =>
        _where.Add((key, system, "exists", JsonValue.Create(exists)));

    public JsonObject? WhereOf()
    {
        var where = _where.Select(w => new JsonObject { [Key(w.Key, w.System)] = new JsonObject { [w.Operator] = w.Operand?.DeepClone() } }).ToList();
        return where.Count switch { 0 => null, 1 => where[0], _ => new JsonObject { ["and"] = new JsonArray([.. where]) } };
    }

    private string Key(string key, bool system) =>
        system ? key : types.Select(t => t.FindField(key) is { } f ? reader.Model.ReadKey(t, f) : null).FirstOrDefault(k => k is not null) ?? key;

    private JsonNode? ToJson(object? value) => value switch
    {
        // A system field compares by id.
        Guid id => JsonValue.Create(id.ToString()),
        IEntryReference reference => JsonValue.Create(reference.Id.ToString()),
        _ => PlanValues.ToJson(value, reader.Registry.Model),
    };
}
