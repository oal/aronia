using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Translates <see cref="AroniaFunctions"/> to the read model's field expressions. EF Core needs them as SQL expression
/// trees, so this builds the same SQL as <c>Aronia.Postgres.DocumentSql.Scalar</c> (a reference reads its <c>id</c> from there) rather
/// than calling it: a change to one is a change to both (the bridge's tests check the SQL and, with EXPLAIN, the indexes).
/// </summary>
internal sealed class FieldTranslatorPlugin(ISqlExpressionFactory sql, IRelationalTypeMappingSource mappings) : IMethodCallTranslatorPlugin
{
    public IEnumerable<IMethodCallTranslator> Translators { get; } = [new Translator(sql as NpgsqlSqlExpressionFactory
        ?? throw new InvalidOperationException("UseAronia() needs Npgsql: call UseNpgsql on the same DbContext options."), mappings)];

    private sealed class Translator(NpgsqlSqlExpressionFactory sql, IRelationalTypeMappingSource mappings) : IMethodCallTranslator
    {
        public SqlExpression? Translate(SqlExpression? instance, MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
        {
            if (method.DeclaringType != typeof(AroniaFunctions) || arguments is not [var document, SqlConstantExpression { Value: string key }])
            {
                return null;
            }
            var jsonb = mappings.FindMapping(typeof(string), "jsonb")!;
            var text = mappings.FindMapping(typeof(string), "text")!;
            if (method.Name == nameof(AroniaFunctions.SortKey))
            {
                // sort_keys ->> 'key', NULLIF(…, '!!') and COLLATE "C": the key index's exact expression.
                SqlExpression keyText = sql.JsonTraversal(document, [sql.Constant(key, text)], returnsText: true, typeof(string), text);
                SqlExpression present = sql.Function("NULLIF", [keyText, new SqlFragmentExpression("'!!'", typeof(string), text)], nullable: true,
                    argumentsPropagateNullability: [false, false], typeof(string), text);
                return new CollateExpression(present, "C");
            }
            // doc -> 'fields' -> 'key', one operator at a time: the indexes are on exactly that expression.
            SqlExpression fields = sql.JsonTraversal(document, [sql.Constant("fields", text)], returnsText: false, typeof(string), jsonb);
            SqlExpression value = sql.JsonTraversal(fields, [sql.Constant(key, text)], returnsText: false, typeof(string), jsonb);
            var type = method.ReturnType;
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            if (method.Name == nameof(AroniaFunctions.Reference))
            {
                SqlExpression id = sql.JsonTraversal(value, [sql.Constant("id", text)], returnsText: true, typeof(string), text);
                return sql.Convert(id, type, RefTypeMappingPlugin.For(underlying));
            }
            var mapping = (RelationalTypeMapping)jsonb.WithComposedConverter(JsonScalars.For(underlying));
            // NULLIF is null for a JSON null too, not only when its argument is: no argument propagates nullability, or EF Core
            // would rewrite IS NULL and <> on it to the bare traversal, which a stored JSON null isn't.
            return sql.Function("NULLIF", [value, new SqlFragmentExpression("'null'::jsonb", typeof(string), jsonb)], nullable: true,
                argumentsPropagateNullability: [false, false], type, mapping);
        }
    }
}
