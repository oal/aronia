using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
#pragma warning disable EF1001 // The guard rebuilds EF Core's SQL expression tree in place.

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Makes a stored boolean usable as a SQL boolean. In a filter position (a WHERE, JOIN ON, HAVING, aggregate FILTER
/// or searched CASE test, and its AND/OR operands) a bare stored field is compared plainly with true or false, which
/// keeps the field's index expression. On Postgres, everywhere else SQL needs a boolean (under NOT, beside a computed
/// boolean, in a mixed CASE/COALESCE/IN/set operation, or set into an app column), the stored jsonb value is passed
/// through the built-in <c>jsonb_eq(value, 'true'::jsonb)</c> function, which EF Core sees as nullable and whose
/// arguments do not propagate nullability, so EF Core's own null handling applies. SQLite's stored booleans are already
/// SQLite's 1/0, so only the filter-position rewrite runs there. A node changes, its mapping included, only when a
/// stored boolean goes into it: the app's own columns keep the mapping and converter EF Core gave them, and on Postgres
/// a stored boolean that would meet an app boolean with a converter is refused. A statement that reads no content is
/// left alone.
/// </summary>
internal static class BooleanGuard
{
    public static QueryTranslationPostprocessor Wrap(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, ISqlExpressionFactory sql, Func<SqlExpression, bool> isContentBoolean,
        RelationalTypeMapping contentMapping, RelationalTypeMapping booleanMapping, bool storedBooleansAreNative,
        Func<SqlFunctionExpression, Func<SqlExpression, SqlExpression>, SqlExpression>? extraFunction = null,
        Func<Expression, Func<Expression, Expression>, Func<SqlExpression, SqlExpression>, Func<SqlExpression, SqlExpression>, Expression?>? extraExpression = null) =>
        new Postprocessor(inner, dependencies, context, sql, isContentBoolean, contentMapping, booleanMapping, storedBooleansAreNative, extraFunction, extraExpression);

    /// <summary>A stored boolean and an app boolean with a converter have no SQL that compares or mixes them.</summary>
    public static InvalidOperationException ConvertedRefusal() => new(
        "A stored boolean field can't be compared with, mixed with or set into an app boolean column that has a converter: "
        + "SQL would read the converted value as something else. Read the field first and compare or write it in memory.");

    private sealed class Postprocessor(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, ISqlExpressionFactory sql, Func<SqlExpression, bool> isContentBoolean,
        RelationalTypeMapping contentMapping, RelationalTypeMapping booleanMapping, bool storedBooleansAreNative,
        Func<SqlFunctionExpression, Func<SqlExpression, SqlExpression>, SqlExpression>? extraFunction,
        Func<Expression, Func<Expression, Expression>, Func<SqlExpression, SqlExpression>, Func<SqlExpression, SqlExpression>, Expression?>? extraExpression)
        : QueryTranslationPostprocessor(dependencies, context)
    {
        public override Expression Process(Expression query)
        {
            Expression processed;
            try
            {
                processed = inner.Process(query);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("Conflicting type mappings were inferred for column", StringComparison.Ordinal)
                && Rewriter.ReadsContent(query))
            {
                var boolean = ListScan.HasBooleanList(query);
                throw new InvalidOperationException(
                    $"A list or inline list compared with both a stored {(boolean ? "boolean field and an app boolean column" : "field and an app column")} "
                    + $"can't be typed in SQL. Compare each value {(boolean ? "with '== true' on the field" : "with each side on its own")}, "
                    + "or read the value first and compare them in memory.", ex);
            }
            var rewriter = new Rewriter(sql, isContentBoolean, contentMapping, booleanMapping, storedBooleansAreNative, extraFunction, extraExpression);
            return new StatementRewriter(rewriter).Visit(processed)!;
        }
    }

    /// <summary>Whether a query has a list or inline list of booleans, so a refusal about lists speaks of booleans only then.</summary>
    private sealed class ListScan : ExpressionVisitor
    {
        private bool _found;

        public static bool HasBooleanList(Expression query)
        {
            var scan = new ListScan();
            scan.Visit(query is ShapedQueryExpression shaped ? shaped.QueryExpression : query);
            return scan._found;
        }

        private static bool IsBoolean(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(bool);

        private static bool IsBooleanList(Type type) => type.GetInterfaces().Append(type).Any(i => i.IsGenericType
            && i.GetGenericTypeDefinition() == typeof(IEnumerable<>) && IsBoolean(i.GetGenericArguments()[0]));

        protected override Expression VisitExtension(Expression node)
        {
            _found |= node switch
            {
                ValuesExpression { RowValues: { } rows } => rows.Any(r => r.Values.Any(v => IsBoolean(v.Type))),
                ValuesExpression { ValuesParameter: { } parameter } => IsBooleanList(parameter.Type),
                SqlParameterExpression parameter => IsBooleanList(parameter.Type),
                _ => false,
            };
            return base.VisitExtension(node);
        }
    }

    private sealed class StatementRewriter(Rewriter rewriter) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
        {
            switch (node)
            {
                case ShapedQueryExpression shaped:
                    return shaped.Update(Rewrite(shaped.QueryExpression), new SplitRewriter(rewriter).Visit(shaped.ShaperExpression));
                case SqlExpression or UpdateExpression or DeleteExpression:
                    return Rewrite(node);
                default:
                    return base.Visit(node);
            }
        }

        private Expression Rewrite(Expression statement) => rewriter.RewriteStatement(statement);

        private sealed class SplitRewriter(Rewriter rewriter) : ExpressionVisitor
        {
            protected override Expression VisitExtension(Expression node)
            {
                if (node is RelationalSplitCollectionShaperExpression split)
                {
                    var select = (SelectExpression)rewriter.RewriteStatement(split.SelectExpression);
                    return split.Update(split.ParentIdentifier, split.ChildIdentifier, select, Visit(split.InnerShaper));
                }
                return base.VisitExtension(node);
            }
        }
    }

    private sealed class Rewriter(ISqlExpressionFactory sql, Func<SqlExpression, bool> isContentBoolean, RelationalTypeMapping contentMapping,
        RelationalTypeMapping booleanMapping, bool storedBooleansAreNative,
        Func<SqlFunctionExpression, Func<SqlExpression, SqlExpression>, SqlExpression>? extraFunction,
        Func<Expression, Func<Expression, Expression>, Func<SqlExpression, SqlExpression>, Func<SqlExpression, SqlExpression>, Expression?>? extraExpression) : SqlExpressionVisitor
    {
        private readonly Dictionary<string, TableExpressionBase> _tables = new(StringComparer.Ordinal);

        private static bool IsBooleanType(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(bool);

        protected override Expression VisitExtension(Expression extensionExpression)
        {
            if (extraExpression?.Invoke(extensionExpression, node => Visit(node)!, Filter, VisitBoolean) is { } extra)
            {
                return extra;
            }
            return base.VisitExtension(extensionExpression);
        }

        private sealed class ContentScan : ExpressionVisitor
        {
            public bool Found { get; private set; }

            protected override Expression VisitExtension(Expression node)
            {
                switch (node)
                {
                    case FromSqlExpression from when from.Sql.Contains("published_documents", StringComparison.Ordinal):
                    case SqlFunctionExpression { Name: "aronia_field" or "aronia_reference" or "aronia_sort_key" }:
                        Found = true;
                        break;
                }
                return Found ? node : base.VisitExtension(node);
            }
        }

        public static bool ReadsContent(Expression query)
        {
            if (query is ShapedQueryExpression shaped)
            {
                query = shaped.QueryExpression;
            }
            var scan = new ContentScan();
            scan.Visit(query);
            return scan.Found;
        }

        public Expression RewriteStatement(Expression statement)
        {
            _tables.Clear();
            return ReadsContent(statement) ? Visit(statement) : statement;
        }

        private void Register(TableExpressionBase table)
        {
            var source = table is JoinExpressionBase join ? join.Table : table;
            if (source.Alias is { } alias)
            {
                _tables[alias] = source;
            }
        }

        private bool IsContentMapping(RelationalTypeMapping? mapping) =>
            mapping?.Converter is { } converter && ReferenceEquals(converter, contentMapping.Converter);

        /// <summary>A boolean the app's own converter writes, which no SQL boolean can meet.</summary>
        private bool IsConvertedBoolean(SqlExpression expression) =>
            IsBooleanType(expression.Type) && !IsOperation(expression)
            && expression.TypeMapping?.Converter is { } converter && !ReferenceEquals(converter, contentMapping.Converter);

        /// <summary>On Postgres, refuses a stored boolean meeting an app boolean with a converter.</summary>
        private void RefuseConverted(IReadOnlyList<SqlExpression> meeting)
        {
            if (!storedBooleansAreNative && meeting.Any(IsContentBooleanExpression) && meeting.Any(IsConvertedBoolean))
            {
                throw ConvertedRefusal();
            }
        }

        private bool IsStoredLeaf(SqlExpression expression) =>
            isContentBoolean(expression)
            && expression is ColumnExpression or SqlFunctionExpression { Name: "NULLIF" or "aronia_field" };

        private SqlExpression ToBoolean(SqlExpression expression) => expression switch
        {
            SqlConstantExpression { Value: bool value } => new SqlConstantExpression(value, booleanMapping),
            SqlParameterExpression parameter => parameter.ApplyTypeMapping(booleanMapping),
            _ => JsonbEq(expression),
        };

        /// <summary>The Postgres comparison whose operands are jsonb but whose result is a real SQL boolean.</summary>
        private SqlExpression JsonbEq(SqlExpression expression) =>
            new SqlFunctionExpression(null, null, "jsonb_eq",
                [expression, sql.Constant(true, contentMapping)],
                true, null, [false, false], true, typeof(bool), booleanMapping);

        /// <summary>A plain equality in the field's own stored form, as the field's index has it.</summary>
        private SqlExpression StoredEqual(SqlExpression expression, bool value) =>
            new SqlBinaryExpression(ExpressionType.Equal, expression, sql.Constant(value, contentMapping), typeof(bool), booleanMapping);

        /// <summary>A boolean constant or parameter beside a stored boolean, in the stored boolean's mapping.</summary>
        private SqlExpression StoredConstant(SqlExpression expression) => expression switch
        {
            SqlConstantExpression { Value: bool value } => new SqlConstantExpression(value, contentMapping),
            SqlParameterExpression parameter when parameter.TypeMapping?.Converter is null => parameter.ApplyTypeMapping(contentMapping),
            _ => expression,
        };

        private SqlExpression BooleanBinary(ExpressionType operatorType, SqlExpression left, SqlExpression right) =>
            operatorType == ExpressionType.AndAlso ? sql.AndAlso(left, right)
            : operatorType == ExpressionType.OrElse ? sql.OrElse(left, right)
            : new SqlBinaryExpression(operatorType, left, right, typeof(bool), booleanMapping);

        private SqlExpression BooleanUnary(SqlExpression operand, Type type) =>
            new SqlUnaryExpression(ExpressionType.Not, operand, type, booleanMapping);

        /// <summary>A boolean-valued expression in a context SQL requires a boolean in.</summary>
        private SqlExpression VisitBoolean(SqlExpression expression)
        {
            var visited = (SqlExpression)Visit(expression);
            // SQLite's stored booleans are its booleans already; a cast around one (through object, say) reaches here.
            return !storedBooleansAreNative && IsContentBooleanExpression(visited) ? ToBoolean(visited) : visited;
        }

        /// <summary>
        /// A predicate in filter position: its AND/OR operands are in filter position too; a bare stored field or its
        /// negation is a plain equality; anything else is rewritten as a SQL boolean.
        /// </summary>
        private SqlExpression Filter(SqlExpression expression)
        {
            if (IsStoredLeaf(expression))
            {
                return StoredEqual(expression, true);
            }
            if (expression is SqlUnaryExpression { OperatorType: ExpressionType.Not } negation && IsStoredLeaf(negation.Operand))
            {
                return StoredEqual(negation.Operand, false);
            }
            if (expression is SqlBinaryExpression { OperatorType: ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.And or ExpressionType.Or } binary
                && IsBooleanType(binary.Type))
            {
                var (left, right) = (Filter(binary.Left), Filter(binary.Right));
                return IsUnchanged(binary, left, right) ? binary : BooleanBinary(binary.OperatorType, left, right);
            }
            return VisitBoolean(expression);
        }

        private bool IsContentBooleanExpression(SqlExpression expression)
        {
            if (!IsBooleanType(expression.Type))
            {
                return false;
            }
            return !IsOperation(expression) && isContentBoolean(expression);
        }

        /// <summary>Boolean operations and comparisons are SQL booleans, whatever mapping their result took.</summary>
        private static bool IsOperation(SqlExpression expression) =>
            expression is SqlBinaryExpression { OperatorType: ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan
                or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                or ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.And or ExpressionType.Or or ExpressionType.ExclusiveOr }
            || expression is SqlUnaryExpression { OperatorType: ExpressionType.Not or ExpressionType.Equal or ExpressionType.NotEqual }
            || expression is ExistsExpression or InExpression or LikeExpression;

        /// <summary>Whether no stored boolean goes into a binary node, so it stays as EF Core made it.</summary>
        private bool IsUnchanged(SqlBinaryExpression node, SqlExpression left, SqlExpression right) =>
            ReferenceEquals(left, node.Left) && ReferenceEquals(right, node.Right) && !IsContentMapping(node.TypeMapping)
            && !IsContentBooleanExpression(left) && !IsContentBooleanExpression(right);

        protected override Expression VisitAtTimeZone(AtTimeZoneExpression e) =>
            e.Update((SqlExpression)Visit(e.Operand), (SqlExpression)Visit(e.TimeZone));

        protected override Expression VisitCollate(CollateExpression e) =>
            e.Update((SqlExpression)Visit(e.Operand));

        protected override Expression VisitColumn(ColumnExpression e)
        {
            if (storedBooleansAreNative || !IsBooleanType(e.Type) || !_tables.TryGetValue(e.TableAlias, out var table))
            {
                return e;
            }
            RelationalTypeMapping? mapping = table switch
            {
                SelectExpression select when select.Projection.FirstOrDefault(p => p.Alias == e.Name) is { } projection
                    => projection.Expression.TypeMapping,
                SetOperationBase set => SetProjectionMapping(set, e.Name),
                _ => null,
            };
            return mapping is not null && !ReferenceEquals(mapping, e.TypeMapping)
                && (IsContentMapping(mapping) || IsContentMapping(e.TypeMapping))
                ? new ColumnExpression(e.Name, e.TableAlias, e.Column, e.Type, mapping, e.IsNullable)
                : e;
        }

        /// <summary>A set operation's column reads as its left side does, after <see cref="Reconcile"/>.</summary>
        private static RelationalTypeMapping? SetProjectionMapping(SetOperationBase set, string name)
        {
            var at = set.Source1.Projection.ToList().FindIndex(p => p.Alias == name);
            return set.Source1.Projection[at].Expression.TypeMapping
                ?? (at < set.Source2.Projection.Count ? set.Source2.Projection[at].Expression.TypeMapping : null);
        }

        protected override Expression VisitCrossApply(CrossApplyExpression e) =>
            e.Update((TableExpressionBase)Visit(e.Table));

        protected override Expression VisitCrossJoin(CrossJoinExpression e) =>
            e.Update((TableExpressionBase)Visit(e.Table));

        protected override Expression VisitDelete(DeleteExpression e) =>
            e.Update((TableExpression)Visit(e.Table), (SelectExpression)Visit(e.SelectExpression));

        protected override Expression VisitDistinct(DistinctExpression e) =>
            e.Update((SqlExpression)Visit(e.Operand));

        protected override Expression VisitExcept(ExceptExpression e)
        {
            var (left, right) = Reconcile((SelectExpression)Visit(e.Source1), (SelectExpression)Visit(e.Source2));
            return e.Update(left, right);
        }

        protected override Expression VisitExists(ExistsExpression e) =>
            e.Update((SelectExpression)Visit(e.Subquery));

        protected override Expression VisitFromSql(FromSqlExpression e) =>
            e.Update(Visit(e.Arguments));

        protected override Expression VisitIn(InExpression e)
        {
            var item = (SqlExpression)Visit(e.Item);
            var subquery = e.Subquery is { } s ? (SelectExpression)Visit(s) : null;
            var values = e.Values?.Select(v => (SqlExpression)Visit(v)).ToList();
            var valuesParameter = e.ValuesParameter is { } p ? (SqlParameterExpression)Visit(p) : null;
            if (!storedBooleansAreNative && IsBooleanType(item.Type))
            {
                var itemContent = IsContentBooleanExpression(item);
                var projections = subquery?.Projection.Select(p => p.Expression).ToList() ?? [];
                var projectionContents = projections.Select(IsContentBooleanExpression).ToList();
                var valueContents = values?.Select(v => IsBooleanType(v.Type) && IsContentBooleanExpression(v)).ToList() ?? [];
                RefuseConverted([item, .. projections, .. values ?? []]);
                var anyContent = itemContent || projectionContents.Any(c => c) || valueContents.Any(c => c);
                var anyNative = !itemContent || projectionContents.Any(c => !c) || valueContents.Any(c => !c);
                if (anyContent && anyNative)
                {
                    if (itemContent)
                    {
                        item = ToBoolean(item);
                    }
                    if (values is not null)
                    {
                        values = values.Select((v, i) => valueContents[i] ? ToBoolean(v) : v).ToList();
                    }
                    if (subquery is not null && projectionContents.Any(c => c))
                    {
                        var rewritten = subquery.Projection
                            .Select((p, i) => projectionContents[i] ? p.Update(ToBoolean(p.Expression)) : p)
                            .ToList();
                        subquery = subquery.Update(subquery.Tables, subquery.Predicate, subquery.GroupBy, subquery.Having,
                            rewritten, subquery.Orderings, subquery.Offset, subquery.Limit);
                    }
                }
            }
            return e.Update(item, subquery, values, valuesParameter);
        }

        protected override Expression VisitIntersect(IntersectExpression e)
        {
            var (left, right) = Reconcile((SelectExpression)Visit(e.Source1), (SelectExpression)Visit(e.Source2));
            return e.Update(left, right);
        }

        protected override Expression VisitJsonScalar(JsonScalarExpression e) =>
            e.Update((SqlExpression)Visit(e.Json));

        protected override Expression VisitLike(LikeExpression e) =>
            e.Update((SqlExpression)Visit(e.Match), (SqlExpression)Visit(e.Pattern), e.EscapeChar is { } escape ? (SqlExpression)Visit(escape) : null);

        protected override Expression VisitOrdering(OrderingExpression e) =>
            e.Update((SqlExpression)Visit(e.Expression));

        protected override Expression VisitOuterApply(OuterApplyExpression e) =>
            e.Update((TableExpressionBase)Visit(e.Table));

        protected override Expression VisitProjection(ProjectionExpression e) =>
            e.Update((SqlExpression)Visit(e.Expression));

        protected override Expression VisitRowNumber(RowNumberExpression e) =>
            e.Update(e.Partitions.Select(p => (SqlExpression)Visit(p)).ToList(), e.Orderings.Select(o => (OrderingExpression)Visit(o)).ToList());

        protected override Expression VisitRowValue(RowValueExpression e) =>
            e.Update(e.Values.Select(v => (SqlExpression)Visit(v)).ToList());

        protected override Expression VisitScalarSubquery(ScalarSubqueryExpression e) =>
            e.Update((SelectExpression)Visit(e.Subquery));

        protected override Expression VisitSqlConstant(SqlConstantExpression e) => e;

        protected override Expression VisitSqlFragment(SqlFragmentExpression e) => e;

        protected override Expression VisitSqlParameter(SqlParameterExpression e) => e;

        protected override Expression VisitTable(TableExpression e) => e;

        protected override Expression VisitUnion(UnionExpression e)
        {
            var (left, right) = Reconcile((SelectExpression)Visit(e.Source1), (SelectExpression)Visit(e.Source2));
            return e.Update(left, right);
        }

        protected override Expression VisitUpdate(UpdateExpression e)
        {
            var select = (SelectExpression)Visit(e.SelectExpression);
            var setters = e.ColumnValueSetters.Select(setter =>
            {
                var column = (ColumnExpression)Visit(setter.Column);
                var value = IsBooleanType(setter.Column.Type)
                    ? VisitBooleanForColumn(column, setter.Value)
                    : (SqlExpression)Visit(setter.Value);
                return new ColumnValueSetter(column, value);
            }).ToList();
            return e.Update(select, setters);
        }

        private SqlExpression VisitBooleanForColumn(ColumnExpression column, SqlExpression value)
        {
            var visited = (SqlExpression)Visit(value);
            if (storedBooleansAreNative)
            {
                return visited;
            }
            var content = IsContentBooleanExpression(visited);
            // What the rewrite changed reads a stored boolean, which SQL would write as true or false, unless a converter
            // writes the result: a subquery is rebuilt whatever it reads.
            if (IsConvertedBoolean(column) && (content || !ReferenceEquals(visited, value) && visited.TypeMapping?.Converter is null))
            {
                throw ConvertedRefusal();
            }
            return content ? ToBoolean(visited) : visited;
        }

        protected override Expression VisitValues(ValuesExpression e)
        {
            if (e.RowValues is not { } rowValues)
            {
                return e.ValuesParameter is null ? e : e.Update(null!, (SqlParameterExpression?)Visit(e.ValuesParameter));
            }
            var rows = rowValues.Select(r => (RowValueExpression)Visit(r)).ToList();
            var parameter = e.ValuesParameter is { } p ? (SqlParameterExpression)Visit(p) : null;
            if (!storedBooleansAreNative && rows.Count > 0 && rows[0].Values.Count > 0)
            {
                var width = rows[0].Values.Count;
                var contents = Enumerable.Range(0, width)
                    .Select(c => rows.Select(r => c < r.Values.Count && IsContentBooleanExpression(r.Values[c])).ToList())
                    .ToList();
                for (var c = 0; c < width; c++)
                {
                    RefuseConverted([.. rows.Where(r => c < r.Values.Count).Select(r => r.Values[c])]);
                }
                if (contents.Any(column => column.Any(c => c) && column.Any(c => !c)))
                {
                    rows = rows.Select((row, ri) => row.Update(row.Values.Select((value, ci) =>
                        ci < width && contents[ci][ri] ? ToBoolean(value) : value).ToList())).ToList();
                }
            }
            return e.Update(rows, parameter);
        }

        protected override Expression VisitTableValuedFunction(TableValuedFunctionExpression e) =>
            e.Update(e.Arguments.Select(a => (SqlExpression)Visit(a)).ToList());

        protected override Expression VisitSelect(SelectExpression e)
        {
            var tables = new List<TableExpressionBase>(e.Tables.Count);
            foreach (var table in e.Tables)
            {
                var visitedTable = (TableExpressionBase)Visit(table);
                tables.Add(visitedTable);
                Register(visitedTable);
            }
            var projections = e.Projection.Select(p => (ProjectionExpression)Visit(p)).ToList();
            var groupBy = e.GroupBy.Select(g => (SqlExpression)Visit(g)).ToList();
            var orderings = e.Orderings.Select(o => (OrderingExpression)Visit(o)).ToList();
            var predicate = e.Predicate is { } p ? Filter(p) : null;
            var having = e.Having is { } h ? Filter(h) : null;
            var limit = e.Limit is { } l ? (SqlExpression)Visit(l) : null;
            var offset = e.Offset is { } o ? (SqlExpression)Visit(o) : null;
            return e.Update(tables, predicate, groupBy, having, projections, orderings, offset, limit);
        }

        protected override Expression VisitInnerJoin(InnerJoinExpression e) => Join(e.Table, e.JoinPredicate, (table, predicate) => e.Update(table, predicate));

        protected override Expression VisitLeftJoin(LeftJoinExpression e) => Join(e.Table, e.JoinPredicate, (table, predicate) => e.Update(table, predicate));

        protected override Expression VisitRightJoin(RightJoinExpression e) => Join(e.Table, e.JoinPredicate, (table, predicate) => e.Update(table, predicate));

        private Expression Join(TableExpressionBase table, SqlExpression predicate, Func<TableExpressionBase, SqlExpression, Expression> make)
        {
            var visited = (TableExpressionBase)Visit(table);
            Register(visited);
            if (predicate is SqlConstantExpression { Value: false })
            {
                throw new InvalidOperationException(
                    "A join that compares a stored boolean field with an app boolean column in SQL can't be translated. "
                    + "Compare the field with '== true', or read the value first and join in memory.");
            }
            return make(visited, Filter(predicate));
        }

        protected override Expression VisitSqlUnary(SqlUnaryExpression e)
        {
            switch (e.OperatorType)
            {
                case ExpressionType.Not:
                    if (storedBooleansAreNative)
                    {
                        return e.Update((SqlExpression)Visit(e.Operand));
                    }
                    {
                        var operand = VisitBoolean(e.Operand);
                        return ReferenceEquals(operand, e.Operand) && !IsContentMapping(e.TypeMapping) ? e : BooleanUnary(operand, e.Type);
                    }
                case ExpressionType.Convert when IsBooleanType(e.Type):
                    {
                        var operand = (SqlExpression)Visit(e.Operand);
                        if (IsContentBooleanExpression(operand) || IsContentBooleanExpression(e))
                        {
                            return operand;
                        }
                        return e.Update(operand);
                    }
                default:
                    return e.Update((SqlExpression)Visit(e.Operand));
            }
        }

        protected override Expression VisitSqlBinary(SqlBinaryExpression e)
        {
            switch (e.OperatorType)
            {
                case ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.And or ExpressionType.Or or ExpressionType.ExclusiveOr
                    when IsBooleanType(e.Type):
                    {
                        if (storedBooleansAreNative)
                        {
                            return e.Update((SqlExpression)Visit(e.Left), (SqlExpression)Visit(e.Right));
                        }
                        var (first, second) = (VisitBoolean(e.Left), VisitBoolean(e.Right));
                        return IsUnchanged(e, first, second) ? e : BooleanBinary(e.OperatorType, first, second);
                    }
                case ExpressionType.Equal or ExpressionType.NotEqual:
                    {
                        var left = (SqlExpression)Visit(e.Left);
                        var right = (SqlExpression)Visit(e.Right);
                        if (!storedBooleansAreNative)
                        {
                            RefuseConverted([left, right]);
                            var leftContent = IsContentBooleanExpression(left);
                            var rightContent = IsContentBooleanExpression(right);
                            if (leftContent && !rightContent && IsBooleanType(right.Type))
                            {
                                left = ToBoolean(left);
                            }
                            else if (rightContent && !leftContent && IsBooleanType(left.Type))
                            {
                                right = ToBoolean(right);
                            }
                        }
                        else
                        {
                            // Keep "field = 1" through EF's nullability pass instead of letting it simplify it to "field".
                            if (IsContentBooleanExpression(left) && !IsContentBooleanExpression(right) && IsBooleanType(right.Type))
                            {
                                right = StoredConstant(right);
                            }
                            else if (IsContentBooleanExpression(right) && !IsContentBooleanExpression(left) && IsBooleanType(left.Type))
                            {
                                left = StoredConstant(left);
                            }
                        }
                        return IsUnchanged(e, left, right) ? e
                            : new SqlBinaryExpression(e.OperatorType, left, right, typeof(bool), booleanMapping);
                    }
                default:
                    {
                        var left = (SqlExpression)Visit(e.Left);
                        var right = (SqlExpression)Visit(e.Right);
                        var updated = e.Update(left, right);
                        return IsBooleanType(updated.Type) && !IsUnchanged(e, left, right)
                            ? new SqlBinaryExpression(e.OperatorType, left, right, updated.Type, booleanMapping)
                            : updated;
                    }
            }
        }

        protected override Expression VisitSqlFunction(SqlFunctionExpression e)
        {
            var instance = e.Instance is { } i ? (SqlExpression)Visit(i) : null;
            var arguments = e.Arguments?.Select(a => (SqlExpression)Visit(a)).ToList();
            var visited = e.Update(instance, arguments!);
            if (!storedBooleansAreNative && IsBooleanType(visited.Type)
                && visited.Name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase)
                && visited.Arguments is { } coalesced)
            {
                RefuseConverted(coalesced);
                var contents = coalesced.Select(IsContentBooleanExpression).ToList();
                // Convert every stored argument and let COALESCE itself be a SQL boolean, so what is around it
                // sees its real nullability too.
                if (contents.Any(c => c) || IsContentMapping(visited.TypeMapping))
                {
                    visited = new SqlFunctionExpression(visited.Instance, visited.Schema, visited.Name,
                        coalesced.Select((a, i) => contents[i] ? ToBoolean(a) : a).ToList(),
                        visited.IsNullable, visited.InstancePropagatesNullability, visited.ArgumentsPropagateNullability!,
                        visited.IsBuiltIn, typeof(bool), booleanMapping);
                }
            }
            return extraFunction?.Invoke(visited, Filter) is { } extra ? extra : visited;
        }

        protected override Expression VisitCase(CaseExpression e)
        {
            var operand = e.Operand is { } o ? (SqlExpression)Visit(o) : null;
            var clauses = new List<CaseWhenClause>(e.WhenClauses.Count);
            foreach (var clause in e.WhenClauses)
            {
                var test = e.Operand is null ? Filter(clause.Test) : (SqlExpression)Visit(clause.Test);
                clauses.Add(new CaseWhenClause(test, (SqlExpression)Visit(clause.Result)));
            }
            var elseResult = e.ElseResult is { } other ? (SqlExpression)Visit(other) : null;
            if (!storedBooleansAreNative && IsBooleanType(e.Type))
            {
                var results = new List<SqlExpression>(clauses.Count + (elseResult is null ? 0 : 1));
                results.AddRange(clauses.Select(c => c.Result));
                if (elseResult is not null)
                {
                    results.Add(elseResult);
                }
                RefuseConverted(results);
                if (results.All(r => r is SqlConstantExpression { Value: null } or SqlParameterExpression)
                    && (e.TypeMapping?.Converter is null || IsContentMapping(e.TypeMapping)))
                {
                    // A boolean CASE of only NULL (or null parameters) has no type of its own in Postgres.
                    return sql.Convert(e.Update(operand, clauses, elseResult), typeof(bool), booleanMapping);
                }
                if (results.Any(IsContentBooleanExpression))
                {
                    clauses = clauses.Select(c => new CaseWhenClause(c.Test,
                        IsContentBooleanExpression(c.Result) ? ToBoolean(c.Result) : c.Result)).ToList();
                    if (elseResult is not null && IsContentBooleanExpression(elseResult))
                    {
                        elseResult = ToBoolean(elseResult);
                    }
                }
            }
            return e.Update(operand, clauses, elseResult);
        }

        private (SelectExpression Left, SelectExpression Right) Reconcile(SelectExpression left, SelectExpression right)
        {
            if (storedBooleansAreNative)
            {
                return (left, right);
            }
            for (var i = 0; i < left.Projection.Count && i < right.Projection.Count; i++)
            {
                var l = left.Projection[i].Expression;
                var r = right.Projection[i].Expression;
                if (!IsBooleanType(l.Type) || !IsBooleanType(r.Type))
                {
                    continue;
                }
                RefuseConverted([l, r]);
                var lc = IsContentBooleanExpression(l);
                var rc = IsContentBooleanExpression(r);
                if (lc && !rc)
                {
                    left = ReplaceProjection(left, i, ToBoolean(l));
                }
                else if (rc && !lc)
                {
                    right = ReplaceProjection(right, i, ToBoolean(r));
                }
            }
            return (left, right);
        }

        private static SelectExpression ReplaceProjection(SelectExpression select, int index, SqlExpression expression)
        {
            var projections = select.Projection.ToList();
            projections[index] = projections[index].Update(expression);
            return select.Update(select.Tables, select.Predicate, select.GroupBy, select.Having, projections,
                select.Orderings, select.Offset, select.Limit);
        }
    }
}
