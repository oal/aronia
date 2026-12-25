using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Aronia.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Translates <see cref="AroniaFunctions"/> to function calls of the names <see cref="AroniaSqlGenerator"/> writes as the
/// read model's field expressions. A function node takes part in EF Core's equality, caching, nullability processing and
/// precompiled queries without anything of its own.
/// </summary>
internal sealed class SqliteFieldTranslatorPlugin(ISqlExpressionFactory sql, IRelationalTypeMappingSource mappings) : IMethodCallTranslatorPlugin
{
    public IEnumerable<IMethodCallTranslator> Translators { get; } = [new Translator(sql, mappings)];

    private sealed class Translator(ISqlExpressionFactory sql, IRelationalTypeMappingSource mappings) : FieldTranslator
    {
        protected override SqlExpression SortKey(SqlExpression sortKeys, string key) =>
            Call(AroniaSqlGenerator.SortKey, sortKeys, key, typeof(string), mappings.FindMapping(typeof(string))!);

        protected override SqlExpression Reference(SqlExpression document, string key, Type type) =>
            Call(AroniaSqlGenerator.Reference, document, key, type, SqliteRefMappingPlugin.For(Nullable.GetUnderlyingType(type) ?? type));

        protected override SqlExpression Scalar(SqlExpression document, string key, Type type) =>
            Call(AroniaSqlGenerator.Field, document, key, type, SqliteScalars.Mapping(Nullable.GetUnderlyingType(type) ?? type, mappings));

        /// <summary>
        /// The value is null for a JSON null and a missing key, not only when the document is: no argument propagates
        /// nullability, or EF Core would rewrite IS NULL and &lt;&gt; on it to the document.
        /// </summary>
        private SqlExpression Call(string name, SqlExpression document, string key, Type type, RelationalTypeMapping mapping) =>
            sql.Function(name, [document, sql.Constant(key)], nullable: true, argumentsPropagateNullability: [false, false], type, mapping);
    }
}

/// <summary>A decimal as the stored JSON string has it; the class is how <see cref="DecimalGuard"/> knows one.</summary>
internal sealed class StoredDecimalConverter() : ValueConverter<decimal, string>(
    v => FieldJson.FormatDecimal(v), s => decimal.Parse(s, NumberStyles.Number, CultureInfo.InvariantCulture));

/// <summary>
/// A scalar field's C# value as <c>-&gt;&gt;</c> gives it from the read model: text in FieldJson's formats, numbers as
/// numbers, booleans as 0 and 1. EF Core's own mappings fit strings, booleans, numbers and dates; the others write other
/// text than the read model.
/// </summary>
internal static class SqliteScalars
{
    private static readonly ConcurrentDictionary<Type, RelationalTypeMapping> Converted = new();

    private static readonly ConditionalWeakTable<IRelationalTypeMappingSource, RelationalTypeMapping> BooleanMappings = [];

    /// <summary>
    /// The converter that marks a boolean read from a stored field, as Postgres's jsonb converter does: SQLite's own
    /// boolean mapping has none, and the guard needs to know which reads are content's. It changes no value.
    /// </summary>
    public static readonly ValueConverter<bool, bool> ContentBoolean = new(v => v, v => v);

    public static RelationalTypeMapping Mapping(Type clr, IRelationalTypeMappingSource mappings)
    {
        if (clr == typeof(bool))
        {
            return BooleanMappings.GetValue(mappings,
                m => (RelationalTypeMapping)m.FindMapping(typeof(bool))!.WithComposedConverter(ContentBoolean));
        }
        ValueConverter? converter = clr switch
        {
            _ when clr == typeof(Slug) => new ValueConverter<Slug, string>(v => v.Value ?? "", s => new Slug(s)),
            _ when clr == typeof(decimal) => new StoredDecimalConverter(),
            _ when clr == typeof(TimeOnly) => new ValueConverter<TimeOnly, string>(v => FieldJson.FormatTime(v), s => TimeOnly.Parse(s, CultureInfo.InvariantCulture)),
            _ when clr == typeof(DateTimeOffset) => new ValueConverter<DateTimeOffset, string>(
                v => FieldJson.FormatInstant(v), s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)),
            _ => null,
        };
        return converter is null
            ? mappings.FindMapping(clr)!
            : Converted.GetOrAdd(clr, _ => (RelationalTypeMapping)new StringTypeMapping("TEXT", System.Data.DbType.String).WithComposedConverter(converter));
    }
}
