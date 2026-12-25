using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Aronia.Serialization;
using Aronia.Sqlite;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Refuses SQL in which a value of content would be compared with other text. SQLite holds instants, decimals, times and ids
/// as text, and compares them as text: content has Aronia's forms, the app's columns EF Core's, so <c>==</c> between them
/// would silently miss. It is checked on the translated SQL of every statement, not by LINQ shapes. A value is content when it
/// comes from a published document (a field, or a column traced through subqueries, unions and inline tables to
/// <c>published_documents</c>), or when where it comes from can't be told; what it is compared with must be written as it is,
/// as the two type mappings say for the same values. A cast, <c>ToString()</c> or a function on such a value of content is
/// refused too, except that an id's text is the same whether it is read as a reference or as a string. An app's
/// <see cref="Ref{T}"/> holds an id of content, so another form of id can't meet it either. A statement that reads
/// no content is left alone, as plain EF Core has it.
/// </summary>
internal static class ContentTextGuard
{
    public static QueryTranslationPostprocessor Wrap(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context) =>
        new Postprocessor(inner, dependencies, context);

    private sealed class Postprocessor(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context) : QueryTranslationPostprocessor(dependencies, context)
    {
        public override Expression Process(Expression query)
        {
            var processed = inner.Process(query);
            foreach (var statement in TranslatedStatements.Of(processed))
            {
                // Aliases are a statement's own: a split query's selects use the same ones again.
                var tables = new Tables();
                tables.Visit(statement);
                if (tables.ReadsContent)
                {
                    new Checker(tables.ByAlias).Visit(statement);
                }
            }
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

    /// <summary>Where a value comes from, weakest first: a computed value takes the strongest of its operands'.</summary>
    private enum Origin
    {
        /// <summary>A constant or a parameter, written as whatever it meets.</summary>
        Variable,
        App,

        /// <summary>A published document, or unknown.</summary>
        Content,
    }

    /// <param name="Kind">The kind of value SQLite holds as text of a form; null for any other.</param>
    /// <param name="Mapping">What writes the value's text; null for a value computed in SQL.</param>
    /// <param name="JsonId">A reference in a JSON column, whose text there is the id as content has it.</param>
    /// <param name="Either">The values this is one of, none of them content's: each may be written its own way.</param>
    private sealed record Value(Kind? Kind, Origin Origin, SqlExpression From, RelationalTypeMapping? Mapping = null, bool JsonId = false,
        IReadOnlyList<Value>? Either = null)
    {
        /// <summary>What the value is written as; null when it is computed, or not always the same way.</summary>
        public string? Text => Either is not null ? Either.Select(v => v.Text).Distinct().ToList() is [var one] ? one : null
            : JsonId ? Quoted([Probe.ToString()]) : Mapping is null ? null : Written(Mapping);

        /// <summary>A reference of the app's own holds an id of content, as content writes it.</summary>
        public bool IsReference => Either?.Any(v => v.IsReference) == true || JsonId
            || Mapping is not null && IsRef(Nullable.GetUnderlyingType(Mapping.ClrType) ?? Mapping.ClrType);
    }

    private static Kind? KindOf(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(DateTimeOffset) || type == typeof(DateTime) ? Kind.Instant
            : type == typeof(decimal) ? Kind.Decimal
            : type == typeof(TimeOnly) ? Kind.Time
            : type == typeof(Guid) || IsRef(type) ? Kind.Id
            : null;
    }

    private static bool IsRef(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Ref<>);

    // With and without a fraction, and with a trailing zero: where the forms differ.
    private static readonly DateTimeOffset[] Instants =
        [new(2027, 3, 4, 5, 6, 7, TimeSpan.Zero), new(new DateTime(2027, 3, 4, 5, 6, 7, 500, DateTimeKind.Utc))];

    private static readonly decimal[] Decimals = [20.0m, 19.900m];
    private static readonly TimeOnly[] Times = [new(5, 6, 7), new(5, 6, 7, 500)];
    private static readonly Guid Probe = new("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    private static string Quoted(IEnumerable<string> values) => string.Join(",", values.Select(v => $"'{v}'"));

    /// <summary>What each mapping writes, asked once: it runs the app's converters.</summary>
    private static readonly ConditionalWeakTable<RelationalTypeMapping, Box> Forms = [];

    private sealed record Box(string? Text);

    private static string? Written(RelationalTypeMapping mapping) => Forms.GetValue(mapping, m => new Box(Write(m))).Text;

    /// <summary>What the mapping writes for the probe values, by its own word: a converter's and a provider type's both show.</summary>
    private static string? Write(RelationalTypeMapping mapping)
    {
        if (KindOf(mapping.ClrType) is not { } kind)
        {
            return null;
        }
        var type = Nullable.GetUnderlyingType(mapping.ClrType) ?? mapping.ClrType;
        try
        {
            IEnumerable<object> values = kind switch
            {
                Kind.Instant => Instants.Select(i => type == typeof(DateTime) ? (object)i.UtcDateTime : i),
                Kind.Decimal => Decimals.Cast<object>(),
                Kind.Time => Times.Cast<object>(),
                _ => [type == typeof(Guid) ? Probe : Activator.CreateInstance(type, Probe)!],
            };
            return string.Join(",", values.Select(mapping.GenerateSqlLiteral));
        }
#pragma warning disable CA1031 // A converter of the app's that doesn't take these values writes another form than content's.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>Every table of a statement by its alias (unique within it after EF Core's postprocessing), and whether content is read.</summary>
    private sealed class Tables : StatementVisitor
    {
        public Dictionary<string, TableExpressionBase> ByAlias { get; } = new(StringComparer.Ordinal);

        public bool ReadsContent { get; private set; }

        protected override Expression VisitExtension(Expression node)
        {
            switch (node)
            {
                case JoinExpressionBase:
                    break;
                case TableExpressionBase { Alias: { } alias } table:
                    ByAlias[alias] = table;
                    ReadsContent |= table is FromSqlExpression from && IsPublished(from);
                    break;
                case SqlFunctionExpression { Name: AroniaSqlGenerator.Field or AroniaSqlGenerator.Reference or AroniaSqlGenerator.SortKey }:
                    ReadsContent = true;
                    break;
            }
            return base.VisitExtension(node);
        }
    }

    private static bool IsPublished(FromSqlExpression from) => from.Sql.Contains(SqliteBridge.Schema + ".published_documents", StringComparison.Ordinal);

    private sealed class Checker(Dictionary<string, TableExpressionBase> tables) : StatementVisitor
    {
        private readonly Dictionary<SqlExpression, Value> _values = new(ReferenceEqualityComparer.Instance);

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
                    Together(Results(choice));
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
                    foreach (var setter in update.ColumnValueSetters)
                    {
                        Meet(setter.Column, setter.Value);
                    }
                    break;
            }
            return base.VisitExtension(node);
        }

        private static SqlExpression[] Results(CaseExpression choice) =>
            [.. choice.WhenClauses.Select(w => w.Result), .. choice.ElseResult is { } other ? [other] : Array.Empty<SqlExpression>()];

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
            if (expressions.FirstOrDefault(e => Of(e) is { Origin: Origin.Content, Kind: not null }) is not { } anchor)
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
            var content = a is { Origin: Origin.Content, Kind: not null } ? a : b is { Origin: Origin.Content, Kind: not null } ? b : null;
            // The app's references too: a Guid of the app's beside one, or set on one, is other text.
            content ??= a.Kind == Kind.Id && b.Kind == Kind.Id ? a.IsReference ? a : b.IsReference ? b : null : null;
            if (content is null)
            {
                return;
            }
            var other = ReferenceEquals(content, a) ? b : a;
            // A reference's id beside a plain string is the same text.
            if (content.Kind == Kind.Id && other.Kind is null)
            {
                return;
            }
            if (content.Kind == other.Kind && content.Text is { } text && text == other.Text)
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
                var value = Of(operand);
                if (value is { Origin: Origin.Content, Kind: not null } && (value.Mapping is not null || value.JsonId)
                    && !(value.Kind == Kind.Id && node is SqlUnaryExpression))
                {
                    throw new NotSupportedException(
                        $"A value of content ({Print(value.From)}) can't be cast or computed with in SQL: SQLite holds it as text of its own, so the result would "
                        + "silently be wrong. Read it and compute or format it in memory.");
                }
            }
        }

        private static string Print(Expression expression) => new ExpressionPrinter().PrintExpression(expression);

        private Value Of(SqlExpression expression, int depth = 0)
        {
            if (_values.TryGetValue(expression, out var known))
            {
                return known;
            }
            // Deeper than EF Core nests anything: unknown.
            var value = depth > 256 ? Unknown(expression) : Find(expression, depth + 1);
            _values[expression] = value;
            return value;
        }

        private static Value Unknown(SqlExpression expression) => new(KindOf(expression.Type), Origin.Content, expression);

        /// <summary>One of several values: content if any is, in that one's form.</summary>
        private Value Join(IEnumerable<SqlExpression> expressions, SqlExpression whole, int depth)
        {
            var values = expressions.Select(e => Of(e, depth)).ToList();
            if (values.FirstOrDefault(v => v is { Origin: Origin.Content, Kind: not null }) is { } content)
            {
                return content;
            }
            var kinded = values.Where(v => v.Kind is not null && v.From is not SqlConstantExpression { Value: null }).ToList();
            var origin = values.Count == 0 ? Origin.Content : values.Max(v => v.Origin);
            return kinded.Count == 0 ? new(null, origin, whole) : new(kinded[0].Kind, origin, whole, Either: kinded);
        }

        private Value Find(SqlExpression expression, int depth)
        {
            switch (expression)
            {
                case ColumnExpression column:
                    return Column(column, depth);
                case SqlParameterExpression or SqlConstantExpression:
                    return new(KindOf(expression.TypeMapping?.ClrType ?? expression.Type), Origin.Variable, expression, expression.TypeMapping);
                case SqlFunctionExpression { Name: AroniaSqlGenerator.Field or AroniaSqlGenerator.Reference or AroniaSqlGenerator.SortKey }:
                    return new(KindOf(expression.Type), Origin.Content, expression, expression.TypeMapping);
                case SqlFunctionExpression { Name: var name, Arguments: { } arguments } when name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase):
                    return Join(arguments, expression, depth);
                case SqlFunctionExpression { Name: var name, Arguments: [var only] }
                    when name.Equals("MIN", StringComparison.OrdinalIgnoreCase) || name.Equals("MAX", StringComparison.OrdinalIgnoreCase):
                    return Of(only, depth);
                case SqlFunctionExpression { Name: var name } when name.Equals("COUNT", StringComparison.OrdinalIgnoreCase):
                    return new(null, Origin.Variable, expression);
                case CaseExpression choice:
                    return Join(Results(choice), expression, depth);
                case ScalarSubqueryExpression { Subquery.Projection: [var projected] }:
                    return Of(projected.Expression, depth);
                case CollateExpression collate:
                    return Of(collate.Operand, depth);
                case DistinctExpression distinct:
                    return Of(distinct.Operand, depth);
                // A value inside a JSON column: the column's origin, in the JSON's own text.
                case JsonScalarExpression json:
                    return InJson(Of(json.Json, depth).Origin, json.Type, json.TypeMapping, json);
                case SqlUnaryExpression unary:
                    var operand = Of(unary.Operand, depth);
                    var target = KindOf(unary.Type);
                    // An id's text is the same however it is read, and a conversion to the type it has changes nothing.
                    if (operand.Kind == Kind.Id || (Nullable.GetUnderlyingType(unary.Type) ?? unary.Type) == (Nullable.GetUnderlyingType(unary.Operand.Type) ?? unary.Operand.Type))
                    {
                        return operand;
                    }
                    // A cast to a kind of value is that kind, computed; a cast to text keeps what it was.
                    return target is null ? operand : new(target, operand.Origin, unary);
                default:
                    var operands = new Operands();
                    operands.Gather(expression);
                    var origin = operands.Found.Count == 0 ? Origin.Variable : operands.Found.Max(o => Of(o, depth).Origin);
                    return new(KindOf(expression.Type), origin, expression);
            }
        }

        private static Value InJson(Origin origin, Type type, RelationalTypeMapping? mapping, SqlExpression from)
        {
            var kind = KindOf(type);
            type = Nullable.GetUnderlyingType(type) ?? type;
            var asContent = IsRef(type)
                && mapping?.JsonValueReaderWriter?.ToJsonString(Activator.CreateInstance(type, Probe)!) == $"\"{Probe}\"";
            return new(kind, origin, from, JsonId: asContent);
        }

        private Value Column(ColumnExpression column, int depth)
        {
            if (!tables.TryGetValue(column.TableAlias, out var table))
            {
                return Unknown(column);
            }
            switch (table)
            {
                case TableExpression:
                    return new(KindOf(column.Type), Origin.App, column, column.TypeMapping);
                case FromSqlExpression from:
                    return new(KindOf(column.Type), IsPublished(from) ? Origin.Content : Origin.App, column, column.TypeMapping);
                case SelectExpression select:
                    return select.Projection.FirstOrDefault(p => p.Alias == column.Name) is { } projection
                        ? Of(projection.Expression, depth)
                        : Unknown(column);
                case SetOperationBase set:
                    for (var i = 0; i < set.Source1.Projection.Count && i < set.Source2.Projection.Count; i++)
                    {
                        if (set.Source1.Projection[i].Alias == column.Name)
                        {
                            return Join([set.Source1.Projection[i].Expression, set.Source2.Projection[i].Expression], column, depth);
                        }
                    }
                    return Unknown(column);
                // A VALUES table made of the query's own expressions is what they are, whatever mapping its column was given.
                case ValuesExpression values:
                    if (values.ColumnNames.ToList().IndexOf(column.Name) is var at && at >= 0 && values.RowValues is { } rows
                        && rows.Any(r => r.Values[at] is not (SqlParameterExpression or SqlConstantExpression)))
                    {
                        return Join(rows.Select(r => r.Values[at]), column, depth);
                    }
                    return new(KindOf(column.Type), Origin.Variable, column, column.TypeMapping);
                // The values of a JSON array: a collection parameter's, or a column's.
                case TableValuedFunctionExpression { Arguments: [var source, ..] }:
                    if (source is SqlParameterExpression or SqlConstantExpression)
                    {
                        return new(KindOf(column.Type), Origin.Variable, column, column.TypeMapping);
                    }
                    var held = Of(source, depth).Origin;
                    // EF Core gives such a column the type mapping of what it is compared with, but it is text as the JSON
                    // holds it. An id's is what its own mapping writes.
                    return source.TypeMapping?.ElementTypeMapping is RelationalTypeMapping element && KindOf(element.ClrType) is Kind.Id
                        ? new(Kind.Id, held, column, element)
                        : InJson(held, column.Type, column.TypeMapping, column);
                default:
                    return Unknown(column);
            }
        }
    }

    /// <summary>The expressions an expression is computed from, whatever it is: its direct SQL children.</summary>
    private sealed class Operands : ExpressionVisitor
    {
        private SqlExpression? _root;

        public List<SqlExpression> Found { get; } = [];

        public void Gather(SqlExpression root)
        {
            _root = root;
            Visit(root);
        }

        protected override Expression VisitExtension(Expression node)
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
