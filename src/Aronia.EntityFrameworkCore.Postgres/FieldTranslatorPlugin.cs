using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Translates <see cref="AroniaFunctions"/> to the read model's field expressions on Postgres. EF Core needs them as SQL expression
/// trees, so this builds the same SQL as <c>Aronia.Postgres.DocumentSql.Scalar</c> (a reference reads its <c>id</c> from there) rather
/// than calling it: a change to one is a change to both (the bridge's tests check the SQL and, with EXPLAIN, the indexes).
/// </summary>
internal sealed class FieldTranslatorPlugin(ISqlExpressionFactory sql, IRelationalTypeMappingSource mappings) : IMethodCallTranslatorPlugin
{
    public IEnumerable<IMethodCallTranslator> Translators { get; } = [new Translator(sql as NpgsqlSqlExpressionFactory
        ?? throw new InvalidOperationException("UseAronia() needs Npgsql: call UseNpgsql on the same DbContext options."), mappings)];

    private sealed class Translator(NpgsqlSqlExpressionFactory sql, IRelationalTypeMappingSource mappings) : FieldTranslator
    {
        private RelationalTypeMapping Jsonb => mappings.FindMapping(typeof(string), "jsonb")!;

        private RelationalTypeMapping Text => mappings.FindMapping(typeof(string), "text")!;

        protected override SqlExpression SortKey(SqlExpression sortKeys, string key)
        {
            // sort_keys ->> 'key', NULLIF(…, '!!') and COLLATE "C": the key index's exact expression.
            SqlExpression keyText = sql.JsonTraversal(sortKeys, [sql.Constant(key, Text)], returnsText: true, typeof(string), Text);
            SqlExpression present = sql.Function("NULLIF", [keyText, new SqlFragmentExpression("'!!'", typeof(string), Text)], nullable: true,
                argumentsPropagateNullability: [false, false], typeof(string), Text);
            return new CollateExpression(present, "C");
        }

        protected override SqlExpression Reference(SqlExpression document, string key, Type type)
        {
            SqlExpression id = sql.JsonTraversal(Value(document, key), [sql.Constant("id", Text)], returnsText: true, typeof(string), Text);
            return sql.Convert(id, type, RefTypeMappingPlugin.For(Nullable.GetUnderlyingType(type) ?? type));
        }

        protected override SqlExpression Scalar(SqlExpression document, string key, Type type)
        {
            var mapping = (RelationalTypeMapping)Jsonb.WithComposedConverter(JsonScalars.For(Nullable.GetUnderlyingType(type) ?? type));
            // NULLIF is null for a JSON null too, not only when its argument is: no argument propagates nullability, or EF Core
            // would rewrite IS NULL and <> on it to the bare traversal, which a stored JSON null isn't.
            return sql.Function("NULLIF", [Value(document, key), new SqlFragmentExpression("'null'::jsonb", typeof(string), Jsonb)], nullable: true,
                argumentsPropagateNullability: [false, false], type, mapping);
        }

        /// <summary>doc -&gt; 'fields' -&gt; 'key', one operator at a time: the indexes are on exactly that expression.</summary>
        private SqlExpression Value(SqlExpression document, string key)
        {
            SqlExpression fields = sql.JsonTraversal(document, [sql.Constant("fields", Text)], returnsText: false, typeof(string), Jsonb);
            return sql.JsonTraversal(fields, [sql.Constant(key, Text)], returnsText: false, typeof(string), Jsonb);
        }
    }
}
