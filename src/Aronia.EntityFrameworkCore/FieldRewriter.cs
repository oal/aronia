using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Aronia.Schema;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Rewrites <c>d.Field(x =&gt; x.Property)</c> before EF Core compiles the query: the property becomes its field key
/// (checked against the schema), and the call one EF Core can translate (<see cref="AroniaFunctions"/>). It refuses what
/// the read model can't answer as the Query API would: range comparisons and sorts on decimals (stored as JSON strings,
/// so they compare as text) and string functions on text fields (the expression is <c>jsonb</c>, not <c>text</c>).
/// </summary>
internal sealed class FieldRewriter : IQueryExpressionInterceptor
{
    private static readonly MethodInfo ScalarMethod = typeof(AroniaFunctions).GetMethod(nameof(AroniaFunctions.Scalar))!;
    private static readonly MethodInfo ReferenceMethod = typeof(AroniaFunctions).GetMethod(nameof(AroniaFunctions.Reference))!;

    private static readonly HashSet<string> Orderings =
    [
        nameof(Queryable.OrderBy), nameof(Queryable.OrderByDescending), nameof(Queryable.ThenBy), nameof(Queryable.ThenByDescending),
        nameof(Queryable.Min), nameof(Queryable.Max), nameof(Queryable.MinBy), nameof(Queryable.MaxBy),
    ];

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        eventData.Context?.GetService<IDbContextOptions>().FindExtension<AroniaOptionsExtension>() is { } bridge
            ? new Visitor(bridge).Visit(queryExpression)
            : queryExpression;

    private sealed record ResolvedField(Type EntryType, PropertyInfo Property, FieldSchema Field, string Key);

    private sealed class Visitor(AroniaOptionsExtension bridge) : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual)
            {
                RefuseDecimal(node.Left, "compared with <, <=, > or >=");
                RefuseDecimal(node.Right, "compared with <, <=, > or >=");
            }
            return base.VisitBinary(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (Resolve(node) is not { } resolved)
            {
                CheckUse(node);
                return base.VisitMethodCall(node);
            }
            var (entryType, property, field, key) = resolved;
            var method = field.Kind switch
            {
                FieldKind.Ref => ReferenceMethod,
                FieldKind.Text or FieldKind.Slug or FieldKind.Number or FieldKind.Decimal or FieldKind.Boolean or FieldKind.Date
                    or FieldKind.Time or FieldKind.Instant => ScalarMethod,
                _ => throw new NotSupportedException(
                    $"{entryType.Name}.{property.Name} is a {field.Kind} field: Field() reads scalar and reference fields; select Entry for the rest."),
            };
            var valueType = node.Method.GetGenericArguments()[0];
            var underlying = Nullable.GetUnderlyingType(valueType) ?? valueType;
            // The lambda may lift the property to nullable (x => (DateOnly?)x.PublishedOn), nothing more.
            if (underlying != (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType))
            {
                throw new NotSupportedException(
                    $"{entryType.Name}.{property.Name}: Field() reads the property as its own type ({property.PropertyType.Name}), not as {valueType.Name}.");
            }
            if (method == ScalarMethod && JsonScalars.For(underlying) is null)
            {
                throw new NotSupportedException($"{entryType.Name}.{property.Name}: Field() doesn't read {underlying.Name} values.");
            }
            var json = Expression.Property(Visit(node.Object!), nameof(PublishedDocument<>.Document));
            return Expression.Call(method.MakeGenericMethod(valueType), json, Expression.Constant(key));
        }

        /// <summary>Refuses a decimal field as a sort key and a text field in string functions.</summary>
        private void CheckUse(MethodCallExpression node)
        {
            if (Orderings.Contains(node.Method.Name) && node.Method.DeclaringType is { } declaring
                && (declaring == typeof(Queryable) || declaring == typeof(Enumerable)) && node.Arguments is [_, var selector, ..])
            {
                RefuseDecimal(Lambda(selector)?.Body, "sorted (or used in Min and Max)");
            }
            var stringFunction = node.Method.DeclaringType == typeof(string) && node.Method.Name != nameof(string.Equals)
                || node.Method.DeclaringType?.Name.EndsWith("DbFunctionsExtensions", StringComparison.Ordinal) == true;
            if (stringFunction)
            {
                foreach (var operand in node.Arguments.Prepend(node.Object))
                {
                    if (operand is not null && Resolve(StripConvert(operand)) is { Field.Kind: FieldKind.Text or FieldKind.Slug } r)
                    {
                        throw new NotSupportedException(
                            $"{r.EntryType.Name}.{r.Property.Name}: {node.Method.Name} doesn't apply to Field(), which reads the stored JSON value; "
                            + "compare it with == or Contains on a collection, or sort on it.");
                    }
                }
            }
        }

        private void RefuseDecimal(Expression? operand, string use)
        {
            if (operand is not null && Resolve(StripConvert(operand)) is { Field.Kind: FieldKind.Decimal } r)
            {
                throw new NotSupportedException(
                    $"{r.EntryType.Name}.{r.Property.Name} is a decimal field, which can't be {use}: decimals are stored as JSON strings, "
                    + "so only equality holds (as in the Query API's where).");
            }
        }

        /// <summary>The field a <c>d.Field(x =&gt; x.Property)</c> call reads, or null for any other expression.</summary>
        private ResolvedField? Resolve(Expression expression)
        {
            if (expression is not MethodCallExpression { Method: { Name: nameof(PublishedDocument<>.Field), IsGenericMethod: true }, Object: { } document } node
                || !document.Type.IsGenericType || document.Type.GetGenericTypeDefinition() != typeof(PublishedDocument<>))
            {
                return null;
            }
            var entryType = document.Type.GetGenericArguments()[0];
            var property = Property(node.Arguments[0], entryType);
            var (_, schema) = bridge.Types.Find(entryType);
            var key = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var field = schema.FindField(key)
                ?? throw new InvalidOperationException($"{entryType.Name}.{property.Name} isn't a content field of '{schema.Key}'.");
            return new ResolvedField(entryType, property, field, key);
        }

        private static LambdaExpression? Lambda(Expression argument)
        {
            while (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote)
            {
                argument = quote.Operand;
            }
            return argument switch
            {
                ConstantExpression { Value: LambdaExpression constant } => constant,
                LambdaExpression lambda => lambda,
                _ => null,
            };
        }

        /// <summary>The property a field lambda reads (<c>x =&gt; x.Heading</c>), and nothing more.</summary>
        private static PropertyInfo Property(Expression argument, Type entryType)
        {
            if (Lambda(argument) is { Body: var body, Parameters: [var parameter] }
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
