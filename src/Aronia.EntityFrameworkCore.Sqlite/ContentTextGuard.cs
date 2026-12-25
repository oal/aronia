using System.Globalization;
using System.Linq.Expressions;
using Aronia.Serialization;
using Aronia.Sqlite;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Refuses SQL in which a value of content would be compared with other text. SQLite holds instants, decimals, times and ids
/// as text, and compares them as text: content has Aronia's forms, the app's columns EF Core's, so <c>==</c> between them
/// would silently miss. It is checked on the translated SQL and by type mappings, not by LINQ shapes: every mapping of the
/// four kinds of value is asked what it writes for the same values, and wherever two expressions meet (a comparison, a join,
/// <c>IN</c>, a set operation, <c>??</c>, <c>?:</c>, an update's setter) they must write the same when either writes as content
/// does. Anything else done to such a value of content in SQL (a cast, <c>ToString()</c>, a function) is refused too, except
/// that an id's text is the same whether it is read as a reference or as a string.
/// </summary>
internal static class ContentTextGuard
{
    public static QueryTranslationPostprocessor Wrap(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, IQuerySqlGeneratorFactory generators) =>
        new Postprocessor(inner, dependencies, context, generators);

    private sealed class Postprocessor(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, IQuerySqlGeneratorFactory generators) : QueryTranslationPostprocessor(dependencies, context)
    {
        public override Expression Process(Expression query)
        {
            var processed = inner.Process(query);
            var root = processed is ShapedQueryExpression shaped ? shaped.QueryExpression : processed;
            var tables = new Tables();
            tables.Visit(root);
            // The field functions are written by the bridge's generator only: any other would send their names to SQLite.
            if (tables.ReadsFields && generators.Create() is not AroniaSqlGenerator)
            {
                throw new InvalidOperationException(
                    "Aronia: PublishedDocument.Field() needs the bridge's own SQL generator, and this DbContext's IQuerySqlGeneratorFactory was replaced "
                    + "(ReplaceService or an extension after UseAronia). Remove that replacement.");
            }
            new Checker(tables.ByAlias).Visit(root);
            return processed;
        }
    }

    private enum Kind
    {
        Instant,
        Decimal,
        Time,
        Id,
    }

    /// <param name="Text">What a mapping writes for the probe values; null for a value computed in SQL.</param>
    /// <param name="Content">Whether that is how content is stored.</param>
    private sealed record Form(Kind Kind, string? Text, bool Content, SqlExpression From);

    private static Kind? KindOf(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(DateTimeOffset) || type == typeof(DateTime) ? Kind.Instant
            : type == typeof(decimal) ? Kind.Decimal
            : type == typeof(TimeOnly) ? Kind.Time
            : type == typeof(Guid) || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Ref<>) ? Kind.Id
            : null;
    }

    // With and without a fraction, and with a trailing zero: where the forms differ.
    private static readonly DateTimeOffset[] Instants =
        [new(2027, 3, 4, 5, 6, 7, TimeSpan.Zero), new(new DateTime(2027, 3, 4, 5, 6, 7, 500, DateTimeKind.Utc))];

    private static readonly decimal[] Decimals = [20.0m, 19.900m];
    private static readonly TimeOnly[] Times = [new(5, 6, 7), new(5, 6, 7, 500)];
    private static readonly Guid Probe = new("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    private static string Quoted(IEnumerable<string> values) => string.Join(",", values.Select(v => $"'{v}'"));

    private static readonly Dictionary<Kind, string[]> ContentForms = new()
    {
        [Kind.Instant] = [Quoted(Instants.Select(FieldJson.FormatInstant)), Quoted(Instants.Select(Sql.TimeText))],
        [Kind.Decimal] = [Quoted(Decimals.Select(FieldJson.FormatDecimal))],
        [Kind.Time] = [Quoted(Times.Select(FieldJson.FormatTime))],
        [Kind.Id] = [Quoted([Probe.ToString()])],
    };

    private static Form? OfMapping(RelationalTypeMapping? mapping, SqlExpression from)
    {
        if (mapping is null || KindOf(mapping.ClrType) is not { } kind)
        {
            return null;
        }
        var type = Nullable.GetUnderlyingType(mapping.ClrType) ?? mapping.ClrType;
        IEnumerable<object> values = kind switch
        {
            Kind.Instant => Instants.Select(i => type == typeof(DateTime) ? (object)i.UtcDateTime : i),
            Kind.Decimal => Decimals.Cast<object>(),
            Kind.Time => Times.Cast<object>(),
            _ => [type == typeof(Guid) ? Probe : Activator.CreateInstance(type, Probe)!],
        };
        // What the mapping writes, by its own word: a converter's and a provider type's both show.
        var text = string.Join(",", values.Select(mapping.GenerateSqlLiteral));
        return new Form(kind, text, ContentForms[kind].Contains(text, StringComparer.Ordinal), from);
    }

    /// <summary>Every table of the query by its alias (unique after EF Core's postprocessing), and whether a field is read.</summary>
    private sealed class Tables : ExpressionVisitor
    {
        public Dictionary<string, TableExpressionBase> ByAlias { get; } = new(StringComparer.Ordinal);

        public bool ReadsFields { get; private set; }

        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case JoinExpressionBase:
                    break;
                case TableExpressionBase { Alias: { } alias } table:
                    ByAlias[alias] = table;
                    break;
                case SqlFunctionExpression { Name: AroniaSqlGenerator.Field or AroniaSqlGenerator.Reference or AroniaSqlGenerator.SortKey }:
                    ReadsFields = true;
                    break;
                case UpdateExpression update:
                    foreach (var setter in update.ColumnValueSetters)
                    {
                        Visit(setter.Value);
                    }
                    break;
            }
            return base.VisitExtension(node);
        }
    }

    private sealed class Checker(Dictionary<string, TableExpressionBase> tables) : ExpressionVisitor
    {
        private readonly Dictionary<SqlExpression, Form?> _forms = new(ReferenceEqualityComparer.Instance);

        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case SqlBinaryExpression { OperatorType: ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan
                    or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual } comparison:
                    Meet(comparison.Left, comparison.Right);
                    break;
                case SqlBinaryExpression binary:
                    Computed(binary, binary.Left, binary.Right);
                    break;
                case SqlUnaryExpression { OperatorType: not (ExpressionType.Equal or ExpressionType.NotEqual) } unary:
                    // An id's text is the same however it is read.
                    Computed(unary, unary.Operand);
                    break;
                case LikeExpression like:
                    Computed(like, like.Match, like.Pattern);
                    break;
                case InExpression { Subquery: { Projection: [var only] } } inSubquery:
                    Meet(inSubquery.Item, only.Expression);
                    break;
                case InExpression { Values: { } values } inValues:
                    foreach (var value in values)
                    {
                        Meet(inValues.Item, value);
                    }
                    break;
                case CaseExpression choice:
                    if (choice.Operand is { } operand)
                    {
                        foreach (var when in choice.WhenClauses)
                        {
                            Meet(operand, when.Test);
                        }
                    }
                    Together([.. choice.WhenClauses.Select(w => w.Result), .. choice.ElseResult is { } other ? [other] : Array.Empty<SqlExpression>()]);
                    break;
                case SqlFunctionExpression function:
                    Function(function);
                    break;
                case SetOperationBase set:
                    for (var i = 0; i < set.Source1.Projection.Count && i < set.Source2.Projection.Count; i++)
                    {
                        Meet(set.Source1.Projection[i].Expression, set.Source2.Projection[i].Expression);
                    }
                    break;
                case ValuesExpression { RowValues: { } rows }:
                    for (var i = 0; rows.Count > 0 && i < rows[0].Values.Count; i++)
                    {
                        Together([.. rows.Select(r => r.Values[i])]);
                    }
                    break;
                case UpdateExpression update:
                    Visit(update.SelectExpression);
                    foreach (var setter in update.ColumnValueSetters)
                    {
                        Meet(setter.Column, setter.Value);
                        Visit(setter.Value);
                    }
                    return node;
            }
            return base.VisitExtension(node);
        }

        private void Function(SqlFunctionExpression function)
        {
            var name = function.Name;
            if (name is AroniaSqlGenerator.Field or AroniaSqlGenerator.Reference or AroniaSqlGenerator.SortKey
                || name.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase))
            {
                Together(function.Arguments!);
            }
            else if (function.Arguments is not [_] || !(name.Equals("MIN", StringComparison.OrdinalIgnoreCase) || name.Equals("MAX", StringComparison.OrdinalIgnoreCase)))
            {
                Computed(function, [.. function.Arguments ?? [], .. function.Instance is { } instance ? [instance] : Array.Empty<SqlExpression>()]);
            }
        }

        private void Together(IReadOnlyList<SqlExpression> expressions)
        {
            // Against the first value of content, when there is one: each other must be written as it is.
            var anchor = expressions.FirstOrDefault(e => Of(e) is { Content: true }) ?? expressions.FirstOrDefault(e => Of(e) is not null);
            if (anchor is null)
            {
                return;
            }
            foreach (var expression in expressions)
            {
                if (!ReferenceEquals(expression, anchor))
                {
                    Meet(anchor, expression);
                }
            }
        }

        private void Meet(SqlExpression left, SqlExpression right)
        {
            if (left is SqlConstantExpression { Value: null } || right is SqlConstantExpression { Value: null })
            {
                return;
            }
            var (a, b) = (Of(left), Of(right));
            var content = a is { Content: true } ? a : b is { Content: true } ? b : null;
            if (content is null || (a is not null && b is not null && a.Kind == b.Kind && a.Text == b.Text))
            {
                return;
            }
            // A reference's id beside a plain string is the same text.
            if (content.Kind == Kind.Id && (a is null || b is null))
            {
                return;
            }
            throw new NotSupportedException(
                $"A value of content ({Print(content.From)}) can't meet {Print(ReferenceEquals(content, a) ? right : left)} in SQL: SQLite holds the two as different "
                + "text, so the comparison would silently miss. Read the content value first and pass it to the query as a variable, or read both and compare them in memory.");
        }

        /// <summary>A cast, a function or arithmetic over a value of content would leave its form behind.</summary>
        private void Computed(SqlExpression node, params SqlExpression[] operands)
        {
            foreach (var operand in operands)
            {
                if (Of(operand) is { Content: true } form && !(form.Kind == Kind.Id && node is SqlUnaryExpression))
                {
                    throw new NotSupportedException(
                        $"A value of content ({Print(form.From)}) can't be cast or computed with in SQL: SQLite holds it as text of its own, so the result would "
                        + "silently be wrong. Read it and compute or format it in memory.");
                }
            }
        }

        private static string Print(Expression expression) => new ExpressionPrinter().PrintExpression(expression);

        private Form? Of(SqlExpression expression, int depth = 0)
        {
            if (_forms.TryGetValue(expression, out var known))
            {
                return known;
            }
            // Deeper than EF Core nests anything: taken as computed, which meets no content.
            var form = depth > 256 ? null : Find(expression, depth + 1);
            _forms[expression] = form;
            return form;
        }

        private Form? Join(IEnumerable<SqlExpression> expressions, int depth)
        {
            var forms = expressions.Select(e => Of(e, depth)).OfType<Form>().ToList();
            return forms.FirstOrDefault(f => f.Content) ?? forms.FirstOrDefault();
        }

        private Form? Find(SqlExpression expression, int depth)
        {
            switch (expression)
            {
                case ColumnExpression column:
                    return Column(column, depth);
                case SqlConstantExpression { Value: null }:
                    return null;
                case SqlFunctionExpression { Name: var name, Arguments: { } arguments } when name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase):
                    return Join(arguments, depth);
                case SqlFunctionExpression { Name: var name, Arguments: [var only] }
                    when name.Equals("MIN", StringComparison.OrdinalIgnoreCase) || name.Equals("MAX", StringComparison.OrdinalIgnoreCase):
                    return Of(only, depth);
                case CaseExpression choice:
                    return Join([.. choice.WhenClauses.Select(w => w.Result), .. choice.ElseResult is { } other ? [other] : Array.Empty<SqlExpression>()], depth);
                case ScalarSubqueryExpression { Subquery.Projection: [var projected] }:
                    return Of(projected.Expression, depth);
                case CollateExpression collate:
                    return Of(collate.Operand, depth);
                case DistinctExpression distinct:
                    return Of(distinct.Operand, depth);
                case SqlParameterExpression or SqlConstantExpression:
                case SqlFunctionExpression { Name: AroniaSqlGenerator.Field or AroniaSqlGenerator.Reference or AroniaSqlGenerator.SortKey }:
                    return OfMapping(expression.TypeMapping, expression);
                case SqlUnaryExpression unary:
                    var operand = Of(unary.Operand, depth);
                    if (operand is { Kind: Kind.Id })
                    {
                        return operand;
                    }
                    // A cast to a kind of value is that kind, computed; a cast to text keeps what it was.
                    return KindOf(unary.Type) is { } target ? new Form(target, null, false, unary) : operand;
                default:
                    return KindOf(expression.Type) is { } kind ? new Form(kind, null, false, expression) : null;
            }
        }

        private Form? Column(ColumnExpression column, int depth)
        {
            if (tables.TryGetValue(column.TableAlias, out var table))
            {
                switch (table)
                {
                    case SelectExpression select when select.Projection.FirstOrDefault(p => p.Alias == column.Name) is { } projection:
                        return Of(projection.Expression, depth);
                    case TableValuedFunctionExpression { Arguments: [var source, ..] } when source is not SqlParameterExpression and not SqlConstantExpression:
                        // A value of a JSON array in a column (the app's collections): EF Core gives it the type mapping of what
                        // it is compared with, but it is text as the JSON holds it. An id's is what its own mapping writes.
                        return source.TypeMapping?.ElementTypeMapping is RelationalTypeMapping element && KindOf(element.ClrType) is Kind.Id
                            ? OfMapping(element, column)
                            : KindOf(column.Type) is { } kind ? new Form(kind, null, false, column) : null;
                    // A VALUES table made of the query's own expressions is what they are, whatever mapping its column was given.
                    case ValuesExpression { RowValues: { } rows } values when values.ColumnNames.ToList().IndexOf(column.Name) is var at and >= 0
                        && rows.Any(r => r.Values[at] is not (SqlParameterExpression or SqlConstantExpression)):
                        return Join(rows.Select(r => r.Values[at]), depth);
                    case SetOperationBase set:
                        for (var i = 0; i < set.Source1.Projection.Count; i++)
                        {
                            if (set.Source1.Projection[i].Alias == column.Name)
                            {
                                return Join([set.Source1.Projection[i].Expression, set.Source2.Projection[i].Expression], depth);
                            }
                        }
                        break;
                }
            }
            return OfMapping(column.TypeMapping, column);
        }
    }
}
