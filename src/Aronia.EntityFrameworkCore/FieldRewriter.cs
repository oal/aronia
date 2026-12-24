using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Aronia.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Rewrites <c>d.Field(x =&gt; x.Property)</c> before EF Core compiles the query: the property becomes its field key
/// (checked against the schema), and the call one EF Core can translate (<see cref="AroniaFunctions"/>). It refuses
/// string functions on text fields (the expression is <c>jsonb</c>, not <c>text</c>); range comparisons and sorts on
/// decimals are refused on the translated SQL (<see cref="DecimalGuardFactory"/>), which every LINQ shape reaches.
/// </summary>
internal sealed class FieldRewriter : IQueryExpressionInterceptor
{
    private static readonly MethodInfo ScalarMethod = typeof(AroniaFunctions).GetMethod(nameof(AroniaFunctions.Scalar))!;
    private static readonly MethodInfo ReferenceMethod = typeof(AroniaFunctions).GetMethod(nameof(AroniaFunctions.Reference))!;

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        eventData.Context?.GetService<IDbContextOptions>().FindExtension<AroniaOptionsExtension>() is { } bridge
            ? new Visitor(bridge).Visit(queryExpression)
            : queryExpression;

    private sealed record ResolvedField(Type EntryType, PropertyInfo Property, FieldSchema Field, string Key, bool SortsByKey);

    private sealed class Visitor(AroniaOptionsExtension bridge) : ExpressionVisitor
    {
        private static readonly MethodInfo SortKeyMethod = typeof(AroniaFunctions).GetMethod(nameof(AroniaFunctions.SortKey))!;
        private static readonly ConcurrentDictionary<Type, PropertyInfo> SortKeysProperties = new();
        // One view for the whole compile: every field resolved here reads the same model.
        private readonly SchemaView _view = bridge.Registry.View;

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // A direct OrderBy/ThenBy on a [Sortable] text field orders by the stored language key (and index), as
            // the Query API's sort= does. Every other shape keeps reading the field's value.
            if (IsOrdering(node) && node.Arguments.Count >= 2
                && TryDirectSortField(node.Arguments[1], out var fieldCall, out var sortField))
            {
                var arguments = new Expression[node.Arguments.Count];
                arguments[0] = Visit(node.Arguments[0]);
                arguments[1] = RewriteOrderingSelector(node.Arguments[1], fieldCall, sortField);
                for (var i = 2; i < arguments.Length; i++)
                {
                    arguments[i] = Visit(node.Arguments[i]);
                }
                return node.Update(node.Object, arguments);
            }
            if (Resolve(node) is not { } resolved)
            {
                CheckUse(node);
                return base.VisitMethodCall(node);
            }
            var (entryType, property, field, key, _) = resolved;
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

        private static bool IsOrdering(MethodCallExpression node) =>
            node.Method.DeclaringType is { } declaring
            && (declaring == typeof(Queryable) || declaring == typeof(Enumerable))
            && node.Method.Name is nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending);

        /// <summary>Whether an ordering's key selector is directly <c>d.Field(x =&gt; x.SomeText)</c> of a sortable text field.</summary>
        private bool TryDirectSortField(Expression selector, out MethodCallExpression fieldCall, out ResolvedField resolved)
        {
            fieldCall = null!;
            resolved = null!;
            if (Lambda(selector) is not { Body: var body, Parameters: [_] }
                || StripConvert(body) != body
                || body is not MethodCallExpression call
                || Resolve(call) is not { } field
                || !field.SortsByKey)
            {
                return false;
            }
            fieldCall = call;
            resolved = field;
            return true;
        }

        private Expression RewriteOrderingSelector(Expression selector, MethodCallExpression fieldCall, ResolvedField resolved) =>
            selector switch
            {
                UnaryExpression { NodeType: ExpressionType.Quote } quote =>
                    quote.Update(RewriteOrderingSelector(quote.Operand, fieldCall, resolved)),
                LambdaExpression lambda => Expression.Lambda(lambda.Type, SortKeyCall(fieldCall, resolved), lambda.Parameters),
                _ => Visit(selector),
            };

        private Expression SortKeyCall(MethodCallExpression fieldCall, ResolvedField resolved)
        {
            var document = Visit(fieldCall.Object!);
            var sortKeys = Expression.Property(document, SortKeysProperties.GetOrAdd(document.Type,
                static type => type.GetProperty("SortKeys", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!));
            var valueType = fieldCall.Method.GetGenericArguments()[0];
            return Expression.Call(SortKeyMethod.MakeGenericMethod(valueType), sortKeys, Expression.Constant(resolved.Key));
        }

        /// <summary>Refuses a text field in string functions.</summary>
        private void CheckUse(MethodCallExpression node)
        {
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
            var key = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var (_, current) = bridge.Types.Current(entryType, _view);
            var codeField = current.FindField(key)
                ?? throw new InvalidOperationException($"{entryType.Name}.{property.Name} isn't a content field of '{current.Key}'.");
            var schema = bridge.Types.Stored(current, _view);
            // The applied model can hold the field under another key: an earlier key while a plan is pending, or a
            // newer key a model applied on another host renamed it to. Tell which field it is by key history; if it is
            // gone, or more than one field could be it, don't guess (an empty answer would look like no content).
            FieldSchema? stored = null;
            if (_view.IsOlder)
            {
                var history = _view.StoredSchema.History;
                var revision = history.RevisionOf(_view.Schema.Hash);
                var taken = history.Data.Taken?.GetValueOrDefault(schema.Key)?.GetValueOrDefault(codeField.Key);
                var reading = taken?.FirstOrDefault(r => revision < r.Until);
                IReadOnlyList<string>? mappedKeys = null;
                if (reading is not null)
                {
                    mappedKeys = reading.Fields;
                }
                else if (history.Data.Fields?.GetValueOrDefault(schema.Key) is { } renames && renames.TryGetValue(codeField.Key, out var renamed) && renamed != codeField.Key)
                {
                    mappedKeys = [renamed];
                }
                if (mappedKeys is not null)
                {
                    if (mappedKeys.Count != 1 || schema.FindField(mappedKeys[0]) is not { } mapped)
                    {
                        throw Unresolved(entryType, property, key, schema);
                    }
                    stored = mapped;
                }
            }
            var candidates = new List<FieldSchema>();
            void Add(FieldSchema? candidate)
            {
                if (candidate is not null && candidates.All(c => c.Key != candidate.Key))
                {
                    candidates.Add(candidate);
                }
            }
            if (stored is null)
            {
                if (codeField.NewerKeys.Count > 0)
                {
                    foreach (var newer in codeField.NewerKeys)
                    {
                        Add(schema.FindField(newer));
                    }
                    if (candidates.Count == 0)
                    {
                        throw Unresolved(entryType, property, key, schema);
                    }
                    if (schema.FindField(codeField.Key) is { } same && candidates.All(c => c.Key != same.Key))
                    {
                        throw Unresolved(entryType, property, key, schema);
                    }
                }
                else
                {
                    Add(schema.FindField(codeField.Key));
                    foreach (var earlier in codeField.EarlierKeys)
                    {
                        Add(schema.FindField(earlier));
                    }
                    foreach (var other in schema.Fields.Where(f => f.EarlierKeys.Contains(codeField.Key)))
                    {
                        Add(other);
                    }
                    if (candidates.Count != 1)
                    {
                        throw Unresolved(entryType, property, key, schema);
                    }
                }
                stored = candidates[0];
            }
            if (codeField.Kind != stored.Kind || codeField.Format != stored.Format || codeField.Item?.Kind != stored.Item?.Kind || codeField.Item?.Format != stored.Item?.Format)
            {
                throw new InvalidOperationException(_view.IsOlder
                    ? $"{entryType.Name}.{property.Name} ('{codeField.Key}') is a {stored.Kind} field in the applied content model, not the {codeField.Kind} this host's model has: this host runs an older model than the database's. Deploy the newer model to this host."
                    : $"{entryType.Name}.{property.Name} is a {stored.Kind} field in '{schema.Key}', not a {codeField.Kind} field.");
            }
            return new ResolvedField(entryType, property, codeField, stored.Key, stored.SortsByKey);
        }

        private InvalidOperationException Unresolved(Type entryType, PropertyInfo property, string key, ContentTypeSchema schema) =>
            new(_view.IsOlder
                ? $"{entryType.Name}.{property.Name} ('{key}') isn't a field of the applied content model, or can't be told which field it is there: this host runs an older model than the database's. Deploy the newer model to this host."
                : $"{entryType.Name}.{property.Name} isn't a content field of '{schema.Key}'.");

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

        private static Expression StripConvert(Expression e)
        {
            while (e is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
            {
                e = convert.Operand;
            }
            return e;
        }
    }
}
