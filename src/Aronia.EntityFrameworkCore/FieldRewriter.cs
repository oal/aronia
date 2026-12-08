using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Aronia.Schema;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Rewrites <c>d.Field(x =&gt; x.Property)</c> before EF Core compiles the query: the property becomes its field key
/// (checked against the schema), and the call one EF Core can translate (<see cref="AroniaFunctions"/>).
/// </summary>
internal sealed class FieldRewriter : IQueryExpressionInterceptor
{
    private static readonly MethodInfo ScalarMethod = typeof(AroniaFunctions).GetMethod(nameof(AroniaFunctions.Scalar))!;
    private static readonly MethodInfo ReferenceMethod = typeof(AroniaFunctions).GetMethod(nameof(AroniaFunctions.Reference))!;

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        eventData.Context?.GetService<IDbContextOptions>().FindExtension<AroniaOptionsExtension>() is { } bridge
            ? new Visitor(bridge).Visit(queryExpression)
            : queryExpression;

    private sealed class Visitor(AroniaOptionsExtension bridge) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node is not { Method: { Name: nameof(PublishedDocument<>.Field), IsGenericMethod: true }, Object: { } document }
                || !document.Type.IsGenericType || document.Type.GetGenericTypeDefinition() != typeof(PublishedDocument<>))
            {
                return base.VisitMethodCall(node);
            }
            var entryType = document.Type.GetGenericArguments()[0];
            var valueType = node.Method.GetGenericArguments()[0];
            var property = Property(node.Arguments[0], entryType);
            var (_, schema) = bridge.Types.Find(entryType);
            var key = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var field = schema.FindField(key)
                ?? throw new InvalidOperationException($"{entryType.Name}.{property.Name} isn't a content field of '{schema.Key}'.");
            var method = field.Kind switch
            {
                FieldKind.Ref => ReferenceMethod,
                FieldKind.Text or FieldKind.Slug or FieldKind.Number or FieldKind.Decimal or FieldKind.Boolean or FieldKind.Date
                    or FieldKind.Time or FieldKind.Instant => ScalarMethod,
                _ => throw new NotSupportedException(
                    $"{entryType.Name}.{property.Name} is a {field.Kind} field: Field() reads scalar and reference fields; select Entry for the rest."),
            };
            var underlying = Nullable.GetUnderlyingType(valueType) ?? valueType;
            if (method == ScalarMethod && JsonScalars.For(underlying) is null)
            {
                throw new NotSupportedException($"{entryType.Name}.{property.Name}: Field() doesn't read {underlying.Name} values.");
            }
            var json = Expression.Property(Visit(document), nameof(PublishedDocument<>.Document));
            return Expression.Call(method.MakeGenericMethod(valueType), json, Expression.Constant(key));
        }

        /// <summary>The property a field lambda reads (<c>x =&gt; x.Heading</c>), and nothing more.</summary>
        private static PropertyInfo Property(Expression argument, Type entryType)
        {
            while (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote)
            {
                argument = quote.Operand;
            }
            if (argument is ConstantExpression { Value: LambdaExpression constant })
            {
                argument = constant;
            }
            if (argument is LambdaExpression { Body: var body, Parameters: [var parameter] }
                && StripConvert(body) is MemberExpression { Member: PropertyInfo property, Expression: var target } && target == parameter
                && property.DeclaringType!.IsAssignableFrom(entryType))
            {
                return property;
            }
            throw new NotSupportedException($"Field() takes a property of {entryType.Name}, written inline: d.Field(x => x.Heading).");
        }

        private static Expression StripConvert(Expression e) => e is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : e;
    }
}
