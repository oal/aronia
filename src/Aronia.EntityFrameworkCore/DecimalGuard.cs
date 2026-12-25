using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Refuses a decimal field in an ordering comparison, a sort, <c>MIN</c>, <c>MAX</c>, a sum, arithmetic or any other
/// function, checked on the translated SQL, so every LINQ shape that reaches one (<c>let</c>, <c>??</c>, <c>CompareTo</c>,
/// <c>Order()</c>, a projection's <c>Max()</c>) is caught. Decimals are stored as JSON strings and <c>Field()</c> reads the
/// stored value, which would compare them as text ("19.9" &gt; "100"), and SQLite would compute with it as a float
/// (19.9 * 3 = 59.699999999999996): only equality holds, as in the Query API's <c>where</c>. Selecting it, null checks,
/// <c>Count</c>, <c>Distinct</c> and <c>GroupBy</c> stay. Each provider wraps its own postprocessor and says which operands
/// are stored decimals.
/// </summary>
internal static class DecimalGuard
{
    public static QueryTranslationPostprocessor Wrap(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, Func<SqlExpression, bool> isStoredDecimal) =>
        new Postprocessor(inner, dependencies, context, isStoredDecimal);

    private sealed class Postprocessor(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies, QueryCompilationContext context,
        Func<SqlExpression, bool> isStoredDecimal) : QueryTranslationPostprocessor(dependencies, context)
    {
        public override Expression Process(Expression query)
        {
            var processed = inner.Process(query);
            var checker = new Checker(isStoredDecimal);
            foreach (var statement in TranslatedStatements.Of(processed))
            {
                checker.Visit(statement);
            }
            return processed;
        }
    }

    private sealed class Checker(Func<SqlExpression, bool> isStoredDecimal) : StatementVisitor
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
                case SqlFunctionExpression { Name: var name, Arguments: [var argument] }
                    when name.Equals("SUM", StringComparison.OrdinalIgnoreCase) || name.Equals("AVG", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("TOTAL", StringComparison.OrdinalIgnoreCase):
                    Refuse("added up", argument);
                    break;
                case SqlBinaryExpression { OperatorType: not (ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.AndAlso or ExpressionType.OrElse) } arithmetic:
                    Refuse("computed with", arithmetic.Left, arithmetic.Right);
                    break;
                // IS NULL and IS NOT NULL aside, and a conversion that keeps it a decimal.
                case SqlUnaryExpression { OperatorType: not (ExpressionType.Equal or ExpressionType.NotEqual) } unary
                    when !(unary.OperatorType == ExpressionType.Convert && (Nullable.GetUnderlyingType(unary.Type) ?? unary.Type) == typeof(decimal)):
                    Refuse("converted or computed with", unary.Operand);
                    break;
                case SqlFunctionExpression { Arguments: { } arguments, Name: var name }
                    when !name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase) && !name.Equals("COUNT", StringComparison.OrdinalIgnoreCase):
                    Refuse("used in a function", [.. arguments]);
                    break;
            }
            return base.VisitExtension(node);
        }

        private void Refuse(string use, params SqlExpression[] operands)
        {
            var stored = operands.Where(isStoredDecimal).ToList();
            if (stored.Count == 0)
            {
                return;
            }
            // Name the field's expression rather than the parameter it is compared with.
            var shown = stored.FirstOrDefault(o => o is not (SqlParameterExpression or SqlConstantExpression)) ?? stored[0];
            throw new NotSupportedException(
                $"A decimal field ({new ExpressionPrinter().PrintExpression(shown)}) can't be {use}: decimals are stored as JSON strings, "
                + "so only equality holds (as in the Query API's where). Read it and compute or compare it in memory.");
        }

    }
}
