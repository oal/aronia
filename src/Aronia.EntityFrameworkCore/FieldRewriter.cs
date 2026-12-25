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
/// string functions on text fields (on Postgres the expression is <c>jsonb</c>, not <c>text</c>, and every storage answers alike); range comparisons and sorts on
/// decimals are refused on the translated SQL (<see cref="DecimalGuard"/>), which every LINQ shape reaches.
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
        private static readonly HashSet<Type> ScalarTypes =
        [
            typeof(string), typeof(Slug), typeof(bool), typeof(int), typeof(long), typeof(double), typeof(decimal), typeof(DateOnly),
            typeof(TimeOnly), typeof(DateTimeOffset),
        ];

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
            if (method == ScalarMethod && !ScalarTypes.Contains(underlying))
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

        /// <summary>A text's length is a string function too: refused whether or not the storage could answer it.</summary>
        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Member.DeclaringType == typeof(string) && node.Expression is { } operand
                && Resolve(StripConvert(operand)) is { Field.Kind: FieldKind.Text or FieldKind.Slug } r)
            {
                throw new NotSupportedException(
                    $"{r.EntryType.Name}.{r.Property.Name}: {node.Member.Name} doesn't apply to Field(), which reads the stored JSON value.");
            }
            return base.VisitMember(node);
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
            var own = schema.FindField(codeField.Key);
            if (_view.IsOlder)
            {
                var history = _view.StoredSchema.History;
                var revision = history.RevisionOf(_view.Schema.Hash);
                var reading = history.Data.Taken?.GetValueOrDefault(schema.Key)?.GetValueOrDefault(codeField.Key)
                    ?.FirstOrDefault(r => revision < r.Until);
                if (own is not null && (reading is null || (reading.Fields.Count == 0 && !KeyHistory.AnotherRenamedInto(history.Data.Fields?.GetValueOrDefault(schema.Key), codeField.Key, codeField.RenamedFrom)) || reading.Fields.Contains(codeField.Key)))
                {
                    // The field's own key in the applied model wins while the key hasn't gone to another field; a key
                    // removed and added back (the empty reading) is the older model's field again, unless the history
                    // says another field was renamed into it.
                    stored = own;
                }
                else if (reading is { Fields.Count: > 0 } && !reading.Fields.Contains(codeField.Key))
                {
                    // The key's older values belong to another field now: read that one when the history says which.
                    if (reading.Fields.Count == 1)
                    {
                        stored = schema.FindField(reading.Fields[0]);
                    }
                }
                else if (own is null && reading is not { Fields.Count: 0 })
                {
                    stored = ByNewerKey(codeField, schema) ?? ByHistory(codeField, schema, history) ?? ByEarlierKey(codeField, schema);
                }
            }
            else
            {
                stored = own ?? ByEarlierKey(codeField, schema);
            }
            if (stored is null)
            {
                throw Unresolved(entryType, property, key, schema);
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

        private static FieldSchema? ByNewerKey(FieldSchema codeField, ContentTypeSchema schema)
        {
            var candidates = codeField.NewerKeys.Select(schema.FindField).OfType<FieldSchema>().DistinctBy(f => f.Key).ToList();
            return candidates.Count == 1 ? candidates[0] : null;
        }

        private static FieldSchema? ByHistory(FieldSchema codeField, ContentTypeSchema schema, SchemaHistory history) =>
            history.Data.Fields?.GetValueOrDefault(schema.Key) is { } renames && renames.TryGetValue(codeField.Key, out var renamed) && renamed != codeField.Key
                ? schema.FindField(renamed)
                : null;

        /// <summary>
        /// An earlier key of the code's field, under which the applied model still holds it. Keys the applied model's
        /// fields have taken (<see cref="FieldSchema.ReadKeys"/> leaves them out) are another field's now.
        /// </summary>
        private static FieldSchema? ByEarlierKey(FieldSchema codeField, ContentTypeSchema schema)
        {
            var earlier = codeField.ReadKeys.Where(k => k != codeField.Key && !codeField.NewerKeys.Contains(k))
                .Select(schema.FindField).OfType<FieldSchema>().DistinctBy(f => f.Key).ToList();
            if (earlier.Count == 1)
            {
                return earlier[0];
            }
            if (earlier.Count > 0)
            {
                return null;
            }
            var owners = schema.Fields.Where(f => f.EarlierKeys.Contains(codeField.Key)).ToList();
            return owners.Count == 1 ? owners[0] : null;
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
