using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Aronia.Serialization;
using Aronia.Sqlite;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Refuses SQL in which a value of content would be compared with other text. SQLite holds instants, decimals, times, booleans,
/// dates, strings and ids as text (or as numbers with a form), and compares them as they are: content has Aronia's forms, the
/// app's columns EF Core's, so <c>==</c> between them would silently miss. It is checked on the translated SQL of every
/// statement, not by LINQ shapes. A value is content when it comes from a published document (a field, or a column traced
/// through subqueries, unions and inline tables to <c>published_documents</c>), or when where it comes from can't be told;
/// what it is compared with must be written as it is, as the two type mappings say for the same values. A parameter list
/// (a <c>VALUES</c> or <c>json_each</c> column) has one form for all its values, so it may not meet both content and an
/// app's column of another form either. A cast, <c>ToString()</c> or a function on such a value of content is refused too,
/// except that an id's text is the same whether it is read as a reference or as a string. An app's <see cref="Ref{T}"/>
/// holds an id of content, so another form of id can't meet it either. Two values of the app's own compare only when the
/// same converter, or none, writes both: what a converter does to sample values proves nothing about the others (a bool
/// has only two, so there it does). <c>??</c> and <c>?:</c> have a form only when every result has the same one. A bool
/// that a converter writes as text can't be a condition or be negated, since SQLite reads its text as false. A statement
/// that reads no content is left alone, as plain EF Core has it.
/// </summary>
internal static class ContentTextGuard
{
    public static QueryTranslationPostprocessor Wrap(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, RelationalTypeMapping textMapping, RelationalTypeMapping decimalMapping,
        RelationalTypeMapping boolMapping, RelationalTypeMapping dateMapping) =>
        new Postprocessor(inner, dependencies, context, textMapping, decimalMapping, boolMapping, dateMapping);

    private sealed class Postprocessor(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, RelationalTypeMapping textMapping, RelationalTypeMapping decimalMapping,
        RelationalTypeMapping boolMapping, RelationalTypeMapping dateMapping) : QueryTranslationPostprocessor(dependencies, context)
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
                    var checker = new Checker(tables.ByAlias, textMapping, decimalMapping, boolMapping, dateMapping);
                    checker.Visit(statement);
                    checker.CheckLists();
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
        Bool,
        Date,
        Text,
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
        IReadOnlyList<Value>? Either = null, bool Fixed = false, bool Converted = false)
    {
        /// <summary>What the value is written as; null when it is computed, or not always the same way.</summary>
        public string? Text => Either is not null ? Either.Select(v => v.Text).Distinct().ToList() is [var one] ? one : null
            : JsonId ? Quoted([Probe.ToString()]) : Mapping is null ? null : Written(Mapping);

        /// <summary>A reference of the app's own holds an id of content, as content writes it.</summary>
        public bool IsReference => Either?.Any(v => v.IsReference) == true || JsonId
            || Mapping is not null && IsRef(Nullable.GetUnderlyingType(Mapping.ClrType) ?? Mapping.ClrType);

        /// <summary>Whether this value's form is fixed, so meeting another value has to agree with it.</summary>
        public bool Constrained => Origin == Origin.Content || Fixed || Converted;
    }

    private static Kind? KindOf(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(DateTimeOffset) || type == typeof(DateTime) ? Kind.Instant
            : type == typeof(decimal) ? Kind.Decimal
            : type == typeof(TimeOnly) ? Kind.Time
            : type == typeof(bool) ? Kind.Bool
            : type == typeof(DateOnly) ? Kind.Date
            : type == typeof(string) ? Kind.Text
            : type == typeof(Guid) || IsRef(type) ? Kind.Id
            : null;
    }

    private static bool IsRef(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Ref<>);

    // With and without a fraction, and with a trailing zero: where the forms differ.
    private static readonly DateTimeOffset[] Instants =
        [new(2027, 3, 4, 5, 6, 7, TimeSpan.Zero), new(new DateTime(2027, 3, 4, 5, 6, 7, 500, DateTimeKind.Utc))];

    // The tiny and the largest show a converter with a second notation for some values (exponents).
    private static readonly decimal[] Decimals = [20.0m, 19.900m, -0.0000001m, decimal.MaxValue];
    private static readonly TimeOnly[] Times = [new(5, 6, 7), new(5, 6, 7, 500)];
    private static readonly bool[] Bools = [true, false];
    private static readonly DateOnly[] Dates = [new(2027, 3, 4), new(2027, 12, 31)];
    private static readonly string[] Texts = ["Full", "Mixed Case", " padded "];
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
                Kind.Bool => Bools.Cast<object>(),
                Kind.Date => Dates.Cast<object>(),
                Kind.Text => Texts.Cast<object>(),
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

    private sealed class Checker(Dictionary<string, TableExpressionBase> tables, RelationalTypeMapping textMapping, RelationalTypeMapping decimalMapping,
        RelationalTypeMapping boolMapping, RelationalTypeMapping dateMapping) : StatementVisitor
    {
        private readonly Dictionary<SqlExpression, Value> _values = new(ReferenceEqualityComparer.Instance);

        // A list beside a value computed from an app column is right unless the same list also meets content.
        private readonly HashSet<string> _listsMeetingContent = new(StringComparer.Ordinal);
        private readonly List<(string List, SqlExpression Left, SqlExpression Right)> _listsMeetingComputed = [];
        private readonly RelationalTypeMapping _textMapping = textMapping;
        private readonly RelationalTypeMapping _decimalMapping = decimalMapping;
        private readonly RelationalTypeMapping _boolMapping = boolMapping;
        private readonly RelationalTypeMapping _dateMapping = dateMapping;

        private RelationalTypeMapping? Ordinary(Kind? kind) => kind switch
        {
            Kind.Text => _textMapping,
            Kind.Decimal => _decimalMapping,
            Kind.Bool => _boolMapping,
            Kind.Date => _dateMapping,
            _ => null,
        };

        private bool IsConvertedMapping(RelationalTypeMapping? mapping, Kind? kind)
        {
            if (mapping is null || mapping.Converter is null || kind is not (Kind.Bool or Kind.Date or Kind.Text or Kind.Decimal))
            {
                return false;
            }
            if (kind == Kind.Text)
            {
                return true;
            }
            if (Ordinary(kind) is { } ordinary)
            {
                var text = Written(mapping);
                return text is null || text != Written(ordinary);
            }
            return true;
        }

        protected override Expression VisitExtension(Expression node)
        {
            Conditions(node);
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

        /// <summary>
        /// SQL reads a condition's operand as a number. EF Core compares a converted bool column with its true value, but
        /// not a <c>??</c>, <c>?:</c> or negation of one.
        /// </summary>
        private void Conditions(Expression node)
        {
            IEnumerable<SqlExpression?> conditions = node switch
            {
                SelectExpression select => new[] { select.Predicate, select.Having },
                PredicateJoinExpressionBase join => [join.JoinPredicate],
                CaseExpression { Operand: null } choice => choice.WhenClauses.Select(w => (SqlExpression?)w.Test),
                SqlBinaryExpression { OperatorType: ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.And or ExpressionType.Or } logical
                    when (Nullable.GetUnderlyingType(logical.Type) ?? logical.Type) == typeof(bool) => [logical.Left, logical.Right],
                SqlUnaryExpression { OperatorType: ExpressionType.Not } not => [not.Operand],
                _ => [],
            };
            foreach (var condition in conditions)
            {
                if (condition is not null && Of(condition) is { Kind: Kind.Bool, Converted: true } value && value.Text != Written(_boolMapping))
                {
                    throw new NotSupportedException(
                        $"A boolean that a converter of the app's writes as other than 1 or 0 ({Print(condition)}) can't be a condition or be negated in SQL: "
                        + "SQLite would read its text as false. Compare it with true or false, or read the value first and test it in memory.");
                }
            }
        }

        public void CheckLists()
        {
            foreach (var (list, left, right) in _listsMeetingComputed)
            {
                if (_listsMeetingContent.Contains(list))
                {
                    throw Mismatch(left, right);
                }
            }
        }

        private static string? ListOf(Value value) => value is { Fixed: true, From: ColumnExpression column } ? column.TableAlias : null;

        private static NotSupportedException Mismatch(SqlExpression left, SqlExpression right) => new(
            $"A value ({Print(left)}) can't meet {Print(right)} in SQL: SQLite writes them in different forms, so the comparison could read different rows. "
            + "Write both values in the same form, or read them and compare them in memory.");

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
            var values = expressions.Select(Of).ToList();
            for (var i = 0; i < values.Count; i++)
            {
                for (var j = 0; values[i].Kind is not null && j < expressions.Count; j++)
                {
                    if (i != j && values[j].Kind is not null && (values[i].Constrained || OwnForms(values[i], values[j])))
                    {
                        Meet(expressions[i], expressions[j]);
                    }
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
            if (ListOf(a) is { } first && b.Origin == Origin.Content)
            {
                _listsMeetingContent.Add(first);
            }
            if (ListOf(b) is { } second && a.Origin == Origin.Content)
            {
                _listsMeetingContent.Add(second);
            }
            var anchor = a is { Constrained: true, Kind: not null } ? a
                : b is { Constrained: true, Kind: not null } ? b
                : null;
            // The app's references too: a Guid of the app's beside one, or set on one, is other text.
            anchor ??= a.Kind == Kind.Id && b.Kind == Kind.Id ? a.IsReference ? a : b.IsReference ? b : null : null;
            anchor ??= OwnForms(a, b) ? a : null;
            // In a list with content the variable looked for takes content's form, but the app's own columns, what is computed
            // and a choice of variables there keep EF Core's.
            if (anchor is null && a.Kind == b.Kind && (a.Origin == Origin.Variable || b.Origin == Origin.Variable)
                && a.Text is { } one && b.Text is { } two && one != two)
            {
                throw Mismatch(left, right);
            }
            if (anchor is null)
            {
                return;
            }
            var other = ReferenceEquals(anchor, a) ? b : a;
            // A reference's id beside a plain string is the same text.
            if (anchor.Kind == Kind.Id && other.Kind is null)
            {
                return;
            }
            // Content's forms are told apart by what each side writes; two of the app's own by what writes them.
            var sameForm = anchor.Kind == other.Kind
                && (anchor.Origin == Origin.Content || other.Origin == Origin.Content
                    ? anchor.Text is { } text && text == other.Text
                    : SameWriter(anchor, other));
            // An app-converted string may write its stored form for the probe values but still change
            // another value, so it never meets content in SQL.
            var convertedAgainstContent = anchor.Kind == Kind.Text
                && ((anchor.Origin == Origin.Content && other.Converted)
                    || (other.Origin == Origin.Content && anchor.Converted));
            if (sameForm && !convertedAgainstContent)
            {
                return;
            }
            // A value computed from an unconverted app column keeps the provider's ordinary form, which a list not
            // compared with content has too.
            if (!convertedAgainstContent && ListOf(anchor) is { } list && anchor.Origin != Origin.Content && anchor.Mapping is not null
                && other is { Origin: Origin.App, Mapping: null, Either: null, Converted: false })
            {
                _listsMeetingComputed.Add((list, left, right));
                return;
            }
            throw Mismatch(left, right);
        }

        /// <summary>
        /// Two instants, times or ids of the app's own that a converter writes, one way or the other. What is computed from
        /// one isn't counted: only the two meeting as they are.
        /// </summary>
        private static bool OwnForms(Value a, Value b) => a.Kind == b.Kind && a.Kind is Kind.Instant or Kind.Time or Kind.Id
            && !a.IsReference && !b.IsReference && a.Mapping is not null && b.Mapping is not null
            && (a.Mapping.Converter is not null || b.Mapping.Converter is not null);

        /// <summary>
        /// Whether the same converter, or none, writes both of two values of the app's own. A converter is the same when it
        /// is the same code, so one class or one lambda declared on two columns is.
        /// </summary>
        private bool SameWriter(Value a, Value b)
        {
            if (a.Kind != b.Kind)
            {
                return false;
            }
            if (a.Either is { } first)
            {
                return first.All(v => SameWriter(v, b));
            }
            if (b.Either is { } second)
            {
                return second.All(v => SameWriter(a, v));
            }
            // A bool has two values, so what is written for them is all there is to know; a reference in JSON is its id.
            if (a.Kind == Kind.Bool || a.JsonId || b.JsonId)
            {
                return a.Text is { } text && text == b.Text;
            }
            if (a.Mapping is null || b.Mapping is null)
            {
                return false;
            }
            // Converters that only set a DateTime's kind, or differ in taking null, write the same: only forms that show
            // a difference are told apart.
            if (a.Kind is Kind.Instant or Kind.Time or Kind.Id && a.Text is { } form && form == b.Text)
            {
                return true;
            }
            var (x, y) = (a.Mapping.Converter, b.Mapping.Converter);
            if (x is null || y is null)
            {
                return x is null && y is null && a.Text is { } own && own == b.Text;
            }
            return ReferenceEquals(x, y)
                || x.ProviderClrType == y.ProviderClrType
                && ExpressionEqualityComparer.Instance.Equals(Code(x), Code(y));
        }

        /// <summary>
        /// What a converter runs to write a value, without a test for null: EF Core never gives it null (a converter that
        /// takes nulls is left as it is).
        /// </summary>
        private static LambdaExpression Code(ValueConverter converter)
        {
            var code = converter.ConvertToProviderExpression;
            return !converter.ConvertsNulls && code.Body is ConditionalExpression
            {
                Test: BinaryExpression { NodeType: ExpressionType.Equal, Left: var tested, Right: ConstantExpression { Value: null } },
                IfTrue: ConstantExpression { Value: null } or DefaultExpression,
                IfFalse: var written,
            } && ReferenceEquals(tested, code.Parameters[0])
                ? Expression.Lambda(written, code.Parameters)
                : code;
        }

        /// <summary>A cast, a function or arithmetic over a value of content would leave its form behind.</summary>
        private void Computed(SqlExpression node, params SqlExpression[] operands)
        {
            foreach (var operand in operands)
            {
                var value = Of(operand);
                if (value is { Origin: Origin.Content, Kind: Kind.Instant or Kind.Decimal or Kind.Time or Kind.Id }
                    && (value.Mapping is not null || value.JsonId)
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

        private static Value Unknown(SqlExpression expression)
        {
            var kind = KindOf(expression.Type);
            return new(kind is Kind.Bool or Kind.Date or Kind.Text ? null : kind, Origin.Content, expression);
        }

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
            if (kinded.Count == 0)
            {
                return new(null, origin, whole);
            }
            var (isFixed, converted) = (kinded.Any(v => v.Fixed), kinded.Any(v => v.Converted));
            // Written one way, the whole has that form and keeps it; otherwise it is one of several.
            return kinded.All(v => SameWriter(kinded[0], v))
                ? kinded[0] with { Origin = origin, From = whole, Fixed = isFixed, Converted = converted }
                : new(kinded[0].Kind, origin, whole, Either: kinded, Fixed: isFixed, Converted: converted);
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
                // EF Core's own decimal arithmetic (ef_multiply, ef_sum, ...) writes EF Core's decimal form, not content's.
                case SqlFunctionExpression { Name: var name } when name.StartsWith("ef_", StringComparison.OrdinalIgnoreCase)
                    && (Nullable.GetUnderlyingType(expression.Type) ?? expression.Type) == typeof(decimal):
                    // From a converted column it computes with the converter's values, which have no form here.
                    var computed = ((SqlFunctionExpression)expression).Arguments!.Any(argument => Of(argument, depth).Converted);
                    return new(Kind.Decimal, Origin.App, expression, computed ? null : _decimalMapping, Converted: computed);
                case CaseExpression choice:
                    return Join(Results(choice), expression, depth);
                // A comparison's, a logical operation's and a negation's result is SQL's own 1 or 0, whatever they read.
                case SqlBinaryExpression { OperatorType: ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan
                    or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                    or ExpressionType.AndAlso or ExpressionType.OrElse } comparison:
                    return Condition(comparison, [comparison.Left, comparison.Right], depth);
                case SqlUnaryExpression { OperatorType: ExpressionType.Not or ExpressionType.Equal or ExpressionType.NotEqual } test
                    when (Nullable.GetUnderlyingType(test.Type) ?? test.Type) == typeof(bool):
                    return Condition(test, [test.Operand], depth);
                case ExistsExpression or InExpression or LikeExpression:
                    return new(Kind.Bool, Origin.Content, expression, _boolMapping);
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
                    // A number cast to a decimal that EF Core keeps as a number is that number.
                    if (target == Kind.Decimal && operand.Kind is null && IsDouble(unary.TypeMapping))
                    {
                        return new(target, Origin.App, unary, unary.TypeMapping, Converted: true);
                    }
                    // And cast to another type of number, such a decimal is a plain number.
                    if (target is null && operand.Kind == Kind.Decimal && IsDouble(operand.Mapping))
                    {
                        return new(null, operand.Origin, unary);
                    }
                    // An id's text is the same however it is read, and a conversion to the type it has changes nothing.
                    // A fixed list of ids cast to text is computed text, not the list's own form.
                    if ((operand.Kind == Kind.Id && !operand.Fixed)
                        || (Nullable.GetUnderlyingType(unary.Type) ?? unary.Type) == (Nullable.GetUnderlyingType(unary.Operand.Type) ?? unary.Operand.Type))
                    {
                        return operand;
                    }
                    if (target is Kind.Bool or Kind.Date or Kind.Text)
                    {
                        var influenced = operand.Kind == target && (operand.Converted || operand.Fixed);
                        return new(target, operand.Origin, unary, influenced ? null : Ordinary(target), Converted: influenced);
                    }
                    // A cast to a kind of value is that kind, computed; a cast to text keeps what it was.
                    return target is null ? operand : new(target, operand.Origin, unary);
                default:
                    var operands = new Operands();
                    operands.Gather(expression);
                    var operandValues = operands.Found.Select(o => Of(o, depth)).ToList();
                    var origin = operandValues.Count == 0 ? Origin.Variable : operandValues.Max(v => v.Origin);
                    var computedKind = KindOf(expression.Type);
                    if (computedKind is Kind.Bool or Kind.Date or Kind.Text)
                    {
                        // A computed string, date or bool has the provider's ordinary form unless it comes
                        // from a converted column, whose stored form can be anything.
                        var converted = operandValues.Any(v => v.Kind == computedKind && v.Converted);
                        return new(computedKind, origin, expression, converted ? null : Ordinary(computedKind), Converted: converted);
                    }
                    // SQL adds, multiplies and sums doubles as doubles, and the result reads through the same converter.
                    if (computedKind == Kind.Decimal && IsArithmetic(expression) && IsDouble(expression.TypeMapping)
                        && operandValues.All(v => v.Kind is null || IsDouble(v.Mapping)))
                    {
                        return new(computedKind, Origin.App, expression, expression.TypeMapping, Converted: true);
                    }
                    return new(computedKind, origin, expression, Converted: operandValues.Any(v => v.Converted));
            }
        }

        /// <summary>
        /// A decimal that EF Core's own cast keeps as a double in a REAL column (<c>HasConversion&lt;double&gt;()</c>).
        /// Whole numbers and <c>float</c> round otherwise than the values read back.
        /// </summary>
        private static bool IsDouble(RelationalTypeMapping? mapping) => mapping?.Converter is { } converter
            && converter.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(CastingConverter<,>)
            && (Nullable.GetUnderlyingType(converter.ProviderClrType) ?? converter.ProviderClrType) == typeof(double)
            && mapping.StoreType.Equals("REAL", StringComparison.OrdinalIgnoreCase);

        // Not %, which SQLite computes on whole numbers.
        private static bool IsArithmetic(SqlExpression expression) => expression
            is SqlBinaryExpression { OperatorType: ExpressionType.Add or ExpressionType.Subtract or ExpressionType.Multiply or ExpressionType.Divide }
            || expression is SqlFunctionExpression { Name: var name }
                && (name.Equals("SUM", StringComparison.OrdinalIgnoreCase) || name.Equals("AVG", StringComparison.OrdinalIgnoreCase));

        private Value Condition(SqlExpression whole, SqlExpression[] operands, int depth) =>
            new(Kind.Bool, operands.Max(o => Of(o, depth).Origin), whole, _boolMapping);

        private Value InJson(Origin origin, Type type, RelationalTypeMapping? mapping, SqlExpression from)
        {
            var kind = KindOf(type);
            type = Nullable.GetUnderlyingType(type) ?? type;
            var asContent = IsRef(type)
                && mapping?.JsonValueReaderWriter?.ToJsonString(Activator.CreateInstance(type, Probe)!) == $"\"{Probe}\"";
            if (kind is Kind.Bool or Kind.Date or Kind.Text)
            {
                var fixedForm = mapping is not null && (mapping.Converter is not null || IsConvertedMapping(mapping, kind));
                return new(kind, origin, from, mapping ?? Ordinary(kind), Converted: fixedForm);
            }
            return new(kind, origin, from, JsonId: asContent);
        }

        private static bool IsInlineValue(SqlExpression expression)
        {
            while (expression is SqlUnaryExpression { OperatorType: ExpressionType.Convert } convert)
            {
                expression = convert.Operand;
            }
            return expression is SqlParameterExpression or SqlConstantExpression;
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
                    {
                        var kind = KindOf(column.Type);
                        return new(kind, Origin.App, column, column.TypeMapping, Converted: IsConvertedMapping(column.TypeMapping, kind));
                    }
                case FromSqlExpression from:
                    {
                        var kind = KindOf(column.Type);
                        return IsPublished(from)
                            ? new(kind, Origin.Content, column, column.TypeMapping)
                            : new(kind, Origin.App, column, column.TypeMapping, Converted: IsConvertedMapping(column.TypeMapping, kind));
                    }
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
                // A collection parameter or inline list has one form for all its values, given by the parameter's
                // element mapping (or the values' own); it is fixed, not written as whatever it meets.
                case ValuesExpression values:
                    if (values.ColumnNames.ToList().IndexOf(column.Name) is var at && at >= 0)
                    {
                        var kind = KindOf(column.Type);
                        if (values.ValuesParameter is { } parameter)
                        {
                            var mapping = parameter.TypeMapping?.ElementTypeMapping as RelationalTypeMapping
                                ?? column.TypeMapping ?? Ordinary(kind);
                            return new(kind, Origin.Variable, column, mapping, Fixed: true, Converted: IsConvertedMapping(mapping, kind));
                        }
                        if (values.RowValues is { Count: > 0 } rows)
                        {
                            if (rows.All(r => IsInlineValue(r.Values[at])))
                            {
                                var value = rows.Select(r => r.Values[at]).FirstOrDefault(v => v is not SqlConstantExpression { Value: null }) ?? rows[0].Values[at];
                                var mapping = value.TypeMapping ?? column.TypeMapping ?? Ordinary(kind);
                                return new(kind, Origin.Variable, column, mapping, Fixed: true, Converted: IsConvertedMapping(mapping, kind));
                            }
                            return Join(rows.Select(r => r.Values[at]), column, depth);
                        }
                    }
                    return new(KindOf(column.Type), Origin.Variable, column, column.TypeMapping);
                // The values of a JSON array: a collection parameter's, or a column's.
                case TableValuedFunctionExpression { Arguments: [var source, ..] }:
                    if (source is SqlParameterExpression or SqlConstantExpression)
                    {
                        var kind = KindOf(column.Type);
                        var mapping = source.TypeMapping?.ElementTypeMapping as RelationalTypeMapping
                            ?? column.TypeMapping ?? Ordinary(kind);
                        return new(kind, Origin.Variable, column, mapping, Fixed: true, Converted: IsConvertedMapping(mapping, kind));
                    }
                    var held = Of(source, depth).Origin;
                    // EF Core gives such a column the type mapping of what it is compared with, but it is text as the JSON
                    // holds it. An id's is what its own mapping writes.
                    return source.TypeMapping?.ElementTypeMapping is RelationalTypeMapping existing && KindOf(existing.ClrType) is Kind.Id
                        ? new(Kind.Id, held, column, existing)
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
