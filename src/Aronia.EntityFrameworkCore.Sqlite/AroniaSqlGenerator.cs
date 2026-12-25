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
        if (IsContent(orderingExpression.Expression, false, 0))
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

    /// <summary>
    /// Whether an ordering's value comes from content: a field or sort key, or a published document's column that a join
    /// can leave empty, however it is computed (<c>??</c>, <c>?:</c>, arithmetic, <c>Max</c>, a subquery, either side of a union).
    /// Postgres puts the nulls of such an ordering last ascending and first descending, as it does every other.
    /// </summary>
    private bool IsContent(SqlExpression expression, bool nullable, int depth)
    {
        if (depth > 64)
        {
            return false;
        }
        switch (expression)
        {
            case SqlFunctionExpression { Name: Field or Reference or SortKey }:
                return true;
            case ScalarSubqueryExpression { Subquery: { Projection: [var only] } subquery }:
                Register(subquery);
                // A subquery without a row is null, whatever it projects.
                return IsContent(only.Expression, true, depth + 1);
            case ColumnExpression column when _tables.TryGetValue(column.TableAlias, out var table):
                nullable |= column.IsNullable;
                switch (table)
                {
                    case FromSqlExpression published:
                        return nullable && published.Sql.Contains(SqliteBridge.Schema + ".published_documents", StringComparison.Ordinal);
                    case SelectExpression select:
                        return IsProjected(select, column.Name, nullable, depth);
                    case SetOperationBase set:
                        var at = set.Source1.Projection.Select((p, i) => (p.Alias, i)).FirstOrDefault(p => p.Alias == column.Name).i;
                        Register(set.Source1);
                        Register(set.Source2);
                        return new[] { set.Source1, set.Source2 }.Any(s => at < s.Projection.Count && IsContent(s.Projection[at].Expression, nullable, depth + 1));
                    case ValuesExpression { RowValues: { } rows } values when values.ColumnNames.ToList().IndexOf(column.Name) is var index and >= 0:
                        return rows.Any(r => IsContent(r.Values[index], nullable, depth + 1));
                    default:
                        return false;
                }
            case ColumnExpression:
                return false;
            default:
                var operands = new Operands();
                operands.Gather(expression);
                return operands.Found.Any(o => IsContent(o, nullable, depth + 1));
        }
    }

    private bool IsProjected(SelectExpression select, string name, bool nullable, int depth)
    {
        Register(select);
        return select.Projection.FirstOrDefault(p => p.Alias == name) is { } projection && IsContent(projection.Expression, nullable, depth + 1);
    }

    /// <summary>The expressions an expression is computed from, whatever it is: its direct SQL children.</summary>
    private sealed class Operands : System.Linq.Expressions.ExpressionVisitor
    {
        private SqlExpression? _root;

        public List<SqlExpression> Found { get; } = [];

        public void Gather(SqlExpression root)
        {
            _root = root;
            Visit(root);
        }

        protected override System.Linq.Expressions.Expression VisitExtension(System.Linq.Expressions.Expression node)
        {
            if (node is SqlExpression sql && !ReferenceEquals(sql, _root))
            {
                Found.Add(sql);
                return node;
            }
            // A subquery under EXISTS or IN gives a boolean, not its rows' values.
            return node is SelectExpression ? node : base.VisitExtension(node);
        }
    }
}
