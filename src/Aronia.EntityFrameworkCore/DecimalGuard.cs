using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
#pragma warning disable EF1001 // The bridge is Npgsql's (AroniaOptionsExtension.Validate): its postprocessor is the one it wraps.
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Refuses a decimal field in an ordering comparison, a sort, <c>MIN</c> or <c>MAX</c>, checked on the translated SQL,
/// so every LINQ shape that reaches one (<c>let</c>, <c>??</c>, <c>CompareTo</c>, <c>Order()</c>, a projection's
/// <c>Max()</c>) is caught. Decimals are stored as JSON strings and <c>Field()</c> reads the stored <c>jsonb</c>, which
/// would compare them as text ("19.9" &gt; "100"): only equality holds, as in the Query API's <c>where</c>.
/// </summary>
internal sealed class DecimalGuardFactory(
    QueryTranslationPostprocessorDependencies dependencies,
    RelationalQueryTranslationPostprocessorDependencies relationalDependencies) : IQueryTranslationPostprocessorFactory
{
    private readonly NpgsqlQueryTranslationPostprocessorFactory _inner = new(dependencies, relationalDependencies);

    public QueryTranslationPostprocessor Create(QueryCompilationContext queryCompilationContext) =>
        new Postprocessor(_inner.Create(queryCompilationContext), dependencies, queryCompilationContext);

    private sealed class Postprocessor(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies, QueryCompilationContext context)
        : QueryTranslationPostprocessor(dependencies, context)
    {
        public override Expression Process(Expression query)
        {
            var processed = inner.Process(query);
            new Checker().Visit(processed is ShapedQueryExpression shaped ? shaped.QueryExpression : processed);
            return processed;
        }
    }

    private sealed class Checker : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case SqlBinaryExpression { OperatorType: ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual } binary:
                    Refuse("compared with <, <=, > or >=", binary.Left, binary.Right);
                    break;
                case OrderingExpression ordering:
                    Refuse("sorted", ordering.Expression);
                    break;
                case SqlFunctionExpression { Name: var name, Arguments: [var argument] }
                    when name.Equals("MIN", StringComparison.OrdinalIgnoreCase) || name.Equals("MAX", StringComparison.OrdinalIgnoreCase):
                    Refuse("used in Min or Max", argument);
                    break;
            }
            return base.VisitExtension(node);
        }

        private static void Refuse(string use, params SqlExpression[] operands)
        {
            var stored = operands.Where(IsStoredDecimal).ToList();
            if (stored.Count == 0)
            {
                return;
            }
            // Name the field's expression rather than the parameter it is compared with.
            var shown = stored.FirstOrDefault(o => o is not (SqlParameterExpression or SqlConstantExpression)) ?? stored[0];
            throw new NotSupportedException(
                $"A decimal field ({new ExpressionPrinter().PrintExpression(shown)}) can't be {use}: decimals are stored as JSON strings, "
                + "so only equality holds (as in the Query API's where).");
        }

        /// <summary>A decimal read as the stored <c>jsonb</c>: Field() on a decimal, or anything that took its type mapping.</summary>
        private static bool IsStoredDecimal(SqlExpression operand) =>
            operand.TypeMapping is { StoreType: "jsonb" } mapping && (Nullable.GetUnderlyingType(mapping.ClrType) ?? mapping.ClrType) == typeof(decimal);
    }
}
