using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Serialization;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// How a scalar field's C# value is written as the JSON the read model stores (FieldJson's formats), so a parameter
/// compares with <c>NULLIF(doc -&gt; 'fields' -&gt; 'key', 'null'::jsonb)</c> as the Query API's own values do.
/// </summary>
internal static class JsonScalars
{
    private static readonly ConcurrentDictionary<Type, ValueConverter?> Cache = new();

    /// <summary>The converter for a scalar CLR type (one per type), or null for a type Field() doesn't read.</summary>
    public static ValueConverter? For(Type clr) => Cache.GetOrAdd(clr, Create);

    private static ValueConverter? Create(Type clr) => clr switch
    {
        _ when clr == typeof(string) => Make<string>(v => Text(FieldJson.FromString(v)), s => FieldJson.ItemString(Parse(s))),
        _ when clr == typeof(Slug) => Make<Slug>(v => Text(FieldJson.FromSlug(v)), s => new Slug(FieldJson.ItemString(Parse(s)))),
        _ when clr == typeof(bool) => Make<bool>(v => Text(FieldJson.FromBoolean(v)), s => FieldJson.ItemBoolean(Parse(s))),
        _ when clr == typeof(int) => Make<int>(v => Text(FieldJson.FromInt32(v)), s => FieldJson.ItemInt32(Parse(s))),
        _ when clr == typeof(long) => Make<long>(v => Text(FieldJson.FromInt64(v)), s => FieldJson.ItemInt64(Parse(s))),
        _ when clr == typeof(double) => Make<double>(v => Text(FieldJson.FromDouble(v)), s => FieldJson.ItemDouble(Parse(s))),
        _ when clr == typeof(decimal) => new StoredJsonDecimalConverter(),
        _ when clr == typeof(DateOnly) => Make<DateOnly>(v => Text(FieldJson.FromDate(v)), s => FieldJson.ItemDate(Parse(s))),
        _ when clr == typeof(TimeOnly) => Make<TimeOnly>(v => Text(FieldJson.FromTime(v)), s => FieldJson.ItemTime(Parse(s))),
        _ when clr == typeof(DateTimeOffset) => Make<DateTimeOffset>(v => Text(FieldJson.FromInstant(v)), s => FieldJson.ItemInstant(Parse(s))),
        _ => null,
    };

    private static ValueConverter Make<T>(Expression<Func<T, string>> write, Expression<Func<string, T>> read) => new ValueConverter<T, string>(write, read);

    public static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";

    public static JsonNode Parse(string json) =>
        StoredJson.Parse(json) ?? throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"Expected a JSON value, got {json}."));
}

/// <summary>A decimal as the stored JSON has it; the class is how <see cref="DecimalGuard"/> knows one from a column of the app's own.</summary>
internal sealed class StoredJsonDecimalConverter() : ValueConverter<decimal, string>(
    v => JsonScalars.Text(FieldJson.FromDecimal(v)), s => FieldJson.ItemDecimal(JsonScalars.Parse(s)));
