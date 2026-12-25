using Aronia.Sqlite;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
#pragma warning disable EF1001 // The bridge is SQLite's: its SQL generator is the one it extends.
using Microsoft.EntityFrameworkCore.Sqlite.Query.Internal;

namespace Aronia.EntityFrameworkCore;

internal sealed class AroniaSqlGeneratorFactory(QuerySqlGeneratorDependencies dependencies) : IQuerySqlGeneratorFactory
{
    public QuerySqlGenerator Create() => new AroniaSqlGenerator(dependencies);
}

/// <summary>
/// Writes the field functions as <c>Aronia.Sqlite.DocumentSql</c> has them (SQLite uses an index only for that exact
/// expression: EF Core's <c>doc -&gt;&gt; '$.fields.key'</c> would scan), and puts the nulls of an ordering by a content field
/// where Postgres and the Query API put them (SQLite's own place is the other one).
/// </summary>
internal sealed class AroniaSqlGenerator(QuerySqlGeneratorDependencies dependencies) : SqliteQuerySqlGenerator(dependencies)
{
    public const string Field = "aronia_field", Reference = "aronia_reference", SortKey = "aronia_sort_key";

    /// <summary>Stands for the document or sort keys column in DocumentSql's text.</summary>
    private const string Column = "\u0001";

    /// <summary>The tables of every select written so far, by alias (unique within a query): an ordering's column is traced through them.</summary>
    private readonly Dictionary<string, TableExpressionBase> _tables = new(StringComparer.Ordinal);

    protected override System.Linq.Expressions.Expression VisitSelect(SelectExpression selectExpression)
    {
        Register(selectExpression);
        return base.VisitSelect(selectExpression);
    }

    protected override System.Linq.Expressions.Expression VisitSqlFunction(SqlFunctionExpression sqlFunctionExpression)
    {
        if (sqlFunctionExpression is not { Arguments: [var document, SqlConstantExpression { Value: string key }] }
            || sqlFunctionExpression.Name is not (Field or Reference or SortKey))
        {
            return base.VisitSqlFunction(sqlFunctionExpression);
        }
        var text = sqlFunctionExpression.Name switch
        {
            SortKey => DocumentSql.SortKey(key, null).Replace("sort_keys ->>", Column + " ->>", StringComparison.Ordinal),
            _ => DocumentSql.Scalar(key, Column),
        };
        if (sqlFunctionExpression.Name == Reference)
        {
            // A reference field is an object: its id.
            text = $"({DocumentSql.Field(key, Column)} ->> 'id')";
        }
        var parts = text.Split(Column);
        Sql.Append(parts[0]);
        Visit(document);
        Sql.Append(parts[1]);
        return sqlFunctionExpression;
    }

    protected override System.Linq.Expressions.Expression VisitOrdering(OrderingExpression orderingExpression)
    {
        base.VisitOrdering(orderingExpression);
        if (IsContent(orderingExpression.Expression, 0))
        {
            Sql.Append(orderingExpression.IsAscending ? " NULLS LAST" : " NULLS FIRST");
        }
        return orderingExpression;
    }

    private void Register(SelectExpression select)
    {
        foreach (var table in select.Tables)
        {
            var source = table is JoinExpressionBase join ? join.Table : table;
            if (source.Alias is { } alias)
            {
                _tables[alias] = source;
            }
        }
    }

    /// <summary>Whether an ordering's value is a content field or sort key, as written or as a column of a subquery.</summary>
    private bool IsContent(SqlExpression expression, int depth)
    {
        if (depth > 64)
        {
            return false;
        }
        switch (expression)
        {
            case SqlFunctionExpression { Name: Field or Reference or SortKey }:
                return true;
            case CollateExpression collate:
                return IsContent(collate.Operand, depth + 1);
            case SqlUnaryExpression { OperatorType: System.Linq.Expressions.ExpressionType.Convert } convert:
                return IsContent(convert.Operand, depth + 1);
            case ScalarSubqueryExpression { Subquery: { Projection: [var only] } subquery }:
                Register(subquery);
                return IsContent(only.Expression, depth + 1);
            case ColumnExpression column when _tables.TryGetValue(column.TableAlias, out var table):
                var select = table as SelectExpression ?? (table as SetOperationBase)?.Source1;
                if (select is null)
                {
                    return false;
                }
                Register(select);
                return select.Projection.FirstOrDefault(p => p.Alias == column.Name) is { } projection && IsContent(projection.Expression, depth + 1);
            default:
                return false;
        }
    }
}
