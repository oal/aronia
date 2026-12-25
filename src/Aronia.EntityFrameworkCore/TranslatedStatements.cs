using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
#pragma warning disable EF1001 // A split query's collections keep their selects in the shaper.

namespace Aronia.EntityFrameworkCore;

/// <summary>The SQL statements a translated query becomes, which is what the guards check.</summary>
internal static class TranslatedStatements
{
    /// <summary>
    /// Every statement of <paramref name="processed"/>: the query's select, each split collection's of its own (at any depth),
    /// or the update or delete itself.
    /// </summary>
    public static IReadOnlyList<Expression> Of(Expression processed)
    {
        if (processed is not ShapedQueryExpression shaped)
        {
            return [processed];
        }
        var splits = new Splits();
        splits.Found.Add(shaped.QueryExpression);
        splits.Visit(shaped.ShaperExpression);
        return splits.Found;
    }

    private sealed class Splits : ExpressionVisitor
    {
        public List<Expression> Found { get; } = [];

        protected override Expression VisitExtension(Expression node)
        {
            if (node is RelationalSplitCollectionShaperExpression split)
            {
                Found.Add(split.SelectExpression);
                Visit(split.InnerShaper);
                return node;
            }
            return base.VisitExtension(node);
        }
    }
}

/// <summary>Walks a statement's SQL, an update's setters included (the update's own children leave them out).</summary>
internal abstract class StatementVisitor : ExpressionVisitor
{
    protected override Expression VisitExtension(Expression node)
    {
        if (node is UpdateExpression update)
        {
            Visit(update.Table);
            Visit(update.SelectExpression);
            foreach (var setter in update.ColumnValueSetters)
            {
                Visit(setter.Column);
                Visit(setter.Value);
            }
            return node;
        }
        return base.VisitExtension(node);
    }
}
