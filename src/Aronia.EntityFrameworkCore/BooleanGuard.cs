using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
#pragma warning disable EF1001 // The guard rebuilds a SQL function expression with metadata only; its SQL is unchanged.

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Turns a boolean field read from a JSON document into a real SQL boolean wherever SQL needs one (a condition,
/// <c>NOT</c>, <c>AND</c>/<c>OR</c>, the test or result of a <c>CASE</c>, and the side of a comparison with a
/// computed boolean). On Postgres <c>Field()</c> gives <c>jsonb</c>, which a boolean operator or condition refuses
/// (42804) or compares with a boolean (42883): the pass writes <c>&lt;value&gt; = 'true'::jsonb</c> instead of a cast, so
/// the read still matches the field's index expression. Comparisons between two stored booleans, projections of a
/// plain stored boolean, sorts and groupings are left as they are.
/// </summary>
internal static class BooleanGuard
{
    public static QueryTranslationPostprocessor Wrap(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, ISqlExpressionFactory sql, ValueConverter contentConverter, RelationalTypeMapping contentMapping,
        RelationalTypeMapping booleanMapping, bool storedBooleansAreNative,
        Func<SqlFunctionExpression, Func<SqlExpression, SqlExpression>, SqlExpression>? extraFunction = null) =>
        new Postprocessor(inner, dependencies, context, sql, contentConverter, contentMapping, booleanMapping, storedBooleansAreNative, extraFunction);

    private sealed class Postprocessor(QueryTranslationPostprocessor inner, QueryTranslationPostprocessorDependencies dependencies,
        QueryCompilationContext context, ISqlExpressionFactory sql, ValueConverter contentConverter, RelationalTypeMapping contentMapping,
        RelationalTypeMapping booleanMapping, bool storedBooleansAreNative,
        Func<SqlFunctionExpression, Func<SqlExpression, SqlExpression>, SqlExpression>? extraFunction)
        : QueryTranslationPostprocessor(dependencies, context)
    {
        public override Expression Process(Expression query)
        {
            var processed = inner.Process(query);
            return new Rewriter(sql, contentConverter, contentMapping, booleanMapping, storedBooleansAreNative, extraFunction).Visit(processed);
        }
    }

    private sealed class Rewriter(ISqlExpressionFactory sql, ValueConverter contentConverter, RelationalTypeMapping contentMapping,
        RelationalTypeMapping booleanMapping, bool storedBooleansAreNative,
        Func<SqlFunctionExpression, Func<SqlExpression, SqlExpression>, SqlExpression>? extraFunction) : SqlExpressionVisitor
    {
        private static bool IsBooleanType(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(bool);

        private bool IsContentBoolean(SqlExpression expression)
        {
            if (!IsBooleanType(expression.Type))
            {
                return false;
            }
            // Boolean operations and comparisons are SQL booleans, whatever mapping their result took.
            if (expression is SqlBinaryExpression { OperatorType: ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan
                or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                or ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.And or ExpressionType.Or }
                || expression is SqlUnaryExpression { OperatorType: ExpressionType.Not or ExpressionType.Equal or ExpressionType.NotEqual }
                || expression is ExistsExpression or InExpression or LikeExpression)
            {
                return false;
            }
            return ReferenceEquals(expression.TypeMapping?.Converter, contentConverter);
        }

        /// <summary>A SQL boolean expression with EF's own boolean type mapping, whatever it was built from.</summary>
        private SqlExpression Boolean(SqlExpression expression) => sql.ApplyTypeMapping(expression, booleanMapping);

        /// <summary>
        /// The same expression with EF Core told it is never null, so its nullability processor keeps SQL's three-valued
        /// result for the comparison instead of compensating a missing value to false or true in a projection or order.
        /// The SQL is unchanged, and the field's index expression still matches.
        /// </summary>
        private static SqlExpression NonNull(SqlExpression expression) => expression switch
        {
            SqlFunctionExpression { IsNullable: true } function => new SqlFunctionExpression(function.Instance, function.Schema, function.Name,
                function.Arguments!, false, function.InstancePropagatesNullability, function.ArgumentsPropagateNullability!,
                function.IsBuiltIn, function.Type, function.TypeMapping),
            SqlFunctionExpression function => function,
            CaseExpression choice => choice.Update(choice.Operand,
                choice.WhenClauses.Select(w => new CaseWhenClause(w.Test, NonNull(w.Result))).ToList(),
                choice.ElseResult is { } other ? NonNull(other) : null),
            _ => expression,
        };

        /// <summary>A stored JSON boolean compared with <paramref name="value"/>, a SQL boolean in the field's own form.</summary>
        private SqlExpression StoredComparison(SqlExpression expression, bool value) =>
            Boolean(sql.Equal(NonNull(expression), sql.Constant(value, contentMapping)));

        /// <summary>A value where SQL needs a boolean: a stored JSON boolean becomes <c>value = 'true'::jsonb</c>.</summary>
        private SqlExpression Condition(SqlExpression expression) =>
            IsContentBoolean(expression) ? StoredComparison(expression, true) : expression;

        /// <summary>The branches of a boolean CASE or COALESCE, in one type: if any is a SQL boolean, all are.</summary>
        private bool NeedsBooleanResults(IReadOnlyList<SqlExpression> results) =>
            results.Any(IsContentBoolean) && results.Any(r => IsBooleanType(r.Type) && !IsContentBoolean(r));

        protected override Expression VisitAtTimeZone(AtTimeZoneExpression atTimeZoneExpression) =>
            atTimeZoneExpression.Update((SqlExpression)Visit(atTimeZoneExpression.Operand), (SqlExpression)Visit(atTimeZoneExpression.TimeZone));

        protected override Expression VisitCollate(CollateExpression collateExpression) =>
            collateExpression.Update((SqlExpression)Visit(collateExpression.Operand));

        protected override Expression VisitColumn(ColumnExpression columnExpression) => columnExpression;

        protected override Expression VisitCrossApply(CrossApplyExpression crossApplyExpression) =>
            crossApplyExpression.Update((TableExpressionBase)Visit(crossApplyExpression.Table));

        protected override Expression VisitCrossJoin(CrossJoinExpression crossJoinExpression) =>
            crossJoinExpression.Update((TableExpressionBase)Visit(crossJoinExpression.Table));

        protected override Expression VisitDelete(DeleteExpression deleteExpression) =>
            deleteExpression.Update((TableExpression)Visit(deleteExpression.Table), (SelectExpression)Visit(deleteExpression.SelectExpression));

        protected override Expression VisitDistinct(DistinctExpression distinctExpression) =>
            distinctExpression.Update((SqlExpression)Visit(distinctExpression.Operand));

        protected override Expression VisitExcept(ExceptExpression exceptExpression) =>
            exceptExpression.Update((SelectExpression)Visit(exceptExpression.Source1), (SelectExpression)Visit(exceptExpression.Source2));

        protected override Expression VisitExists(ExistsExpression existsExpression) =>
            existsExpression.Update((SelectExpression)Visit(existsExpression.Subquery));

        protected override Expression VisitFromSql(FromSqlExpression fromSqlExpression) =>
            fromSqlExpression.Update(Visit(fromSqlExpression.Arguments));

        protected override Expression VisitIn(InExpression inExpression)
        {
            var item = (SqlExpression)Visit(inExpression.Item);
            var subquery = inExpression.Subquery is { } s ? (SelectExpression)Visit(s) : null;
            var values = inExpression.Values?.Select(v => (SqlExpression)Visit(v)).ToList();
            var valuesParameter = inExpression.ValuesParameter is { } p ? (SqlParameterExpression)Visit(p) : null;
            return inExpression.Update(item, subquery, values, valuesParameter);
        }

        protected override Expression VisitIntersect(IntersectExpression intersectExpression) =>
            intersectExpression.Update((SelectExpression)Visit(intersectExpression.Source1), (SelectExpression)Visit(intersectExpression.Source2));

        protected override Expression VisitJsonScalar(JsonScalarExpression jsonScalarExpression) =>
            jsonScalarExpression.Update((SqlExpression)Visit(jsonScalarExpression.Json));

        protected override Expression VisitLike(LikeExpression likeExpression) =>
            likeExpression.Update(
                (SqlExpression)Visit(likeExpression.Match),
                (SqlExpression)Visit(likeExpression.Pattern),
                likeExpression.EscapeChar is { } escape ? (SqlExpression)Visit(escape) : null);

        protected override Expression VisitOrdering(OrderingExpression orderingExpression) =>
            orderingExpression.Update((SqlExpression)Visit(orderingExpression.Expression));

        protected override Expression VisitOuterApply(OuterApplyExpression outerApplyExpression) =>
            outerApplyExpression.Update((TableExpressionBase)Visit(outerApplyExpression.Table));

        protected override Expression VisitProjection(ProjectionExpression projectionExpression) =>
            projectionExpression.Update((SqlExpression)Visit(projectionExpression.Expression));

        protected override Expression VisitRowNumber(RowNumberExpression rowNumberExpression) =>
            rowNumberExpression.Update(
                rowNumberExpression.Partitions.Select(p => (SqlExpression)Visit(p)).ToList(),
                rowNumberExpression.Orderings.Select(o => (OrderingExpression)Visit(o)).ToList());

        protected override Expression VisitRowValue(RowValueExpression rowValueExpression) =>
            rowValueExpression.Update(rowValueExpression.Values.Select(v => (SqlExpression)Visit(v)).ToList());

        protected override Expression VisitScalarSubquery(ScalarSubqueryExpression scalarSubqueryExpression) =>
            scalarSubqueryExpression.Update((SelectExpression)Visit(scalarSubqueryExpression.Subquery));

        protected override Expression VisitSqlConstant(SqlConstantExpression sqlConstantExpression) => sqlConstantExpression;

        protected override Expression VisitSqlFragment(SqlFragmentExpression sqlFragmentExpression) => sqlFragmentExpression;

        protected override Expression VisitSqlParameter(SqlParameterExpression sqlParameterExpression) => sqlParameterExpression;

        protected override Expression VisitTable(TableExpression tableExpression) => tableExpression;

        protected override Expression VisitUnion(UnionExpression unionExpression) =>
            unionExpression.Update((SelectExpression)Visit(unionExpression.Source1), (SelectExpression)Visit(unionExpression.Source2));

        protected override Expression VisitUpdate(UpdateExpression updateExpression)
        {
            var select = (SelectExpression)Visit(updateExpression.SelectExpression);
            var setters = updateExpression.ColumnValueSetters
                .Select(s => new ColumnValueSetter((ColumnExpression)Visit(s.Column), (SqlExpression)Visit(s.Value)))
                .ToList();
            return updateExpression.Update(select, setters);
        }

        protected override Expression VisitValues(ValuesExpression valuesExpression)
        {
            var rows = (valuesExpression.RowValues ?? []).Select(r => (RowValueExpression)Visit(r)).ToList();
            var parameter = valuesExpression.ValuesParameter is { } p ? (SqlParameterExpression)Visit(p) : null;
            return valuesExpression.Update(rows, parameter);
        }

        protected override Expression VisitTableValuedFunction(TableValuedFunctionExpression tableValuedFunctionExpression) =>
            tableValuedFunctionExpression.Update(tableValuedFunctionExpression.Arguments.Select(a => (SqlExpression)Visit(a)).ToList());

        protected override Expression VisitSelect(SelectExpression selectExpression)
        {
            var tables = selectExpression.Tables.Select(t => (TableExpressionBase)Visit(t)).ToList();
            var projections = selectExpression.Projection.Select(p => (ProjectionExpression)Visit(p)).ToList();
            var groupBy = selectExpression.GroupBy.Select(g => (SqlExpression)Visit(g)).ToList();
            var orderings = selectExpression.Orderings.Select(o => (OrderingExpression)Visit(o)).ToList();
            var predicate = selectExpression.Predicate is { } p ? Condition((SqlExpression)Visit(p)) : null;
            var having = selectExpression.Having is { } h ? Condition((SqlExpression)Visit(h)) : null;
            var limit = selectExpression.Limit is { } l ? (SqlExpression)Visit(l) : null;
            var offset = selectExpression.Offset is { } o ? (SqlExpression)Visit(o) : null;
            return selectExpression.Update(tables, predicate, groupBy, having, projections, orderings, offset, limit);
        }

        protected override Expression VisitInnerJoin(InnerJoinExpression innerJoinExpression)
        {
            var table = (TableExpressionBase)Visit(innerJoinExpression.Table);
            var predicate = Condition((SqlExpression)Visit(innerJoinExpression.JoinPredicate));
            return innerJoinExpression.Update(table, predicate);
        }

        protected override Expression VisitLeftJoin(LeftJoinExpression leftJoinExpression)
        {
            var table = (TableExpressionBase)Visit(leftJoinExpression.Table);
            var predicate = Condition((SqlExpression)Visit(leftJoinExpression.JoinPredicate));
            return leftJoinExpression.Update(table, predicate);
        }

        protected override Expression VisitRightJoin(RightJoinExpression rightJoinExpression)
        {
            var table = (TableExpressionBase)Visit(rightJoinExpression.Table);
            var predicate = Condition((SqlExpression)Visit(rightJoinExpression.JoinPredicate));
            return rightJoinExpression.Update(table, predicate);
        }

        protected override Expression VisitSqlUnary(SqlUnaryExpression sqlUnaryExpression)
        {
            var operand = (SqlExpression)Visit(sqlUnaryExpression.Operand);
            switch (sqlUnaryExpression.OperatorType)
            {
                case ExpressionType.Not:
                    // NOT of a stored boolean is "= false": NULL stays NULL, so a missing value is left out as in
                    // "f == false", while a SQL NOTEqual would compensate NULL to true under EF's null semantics.
                    return IsContentBoolean(operand)
                        ? StoredComparison(operand, false)
                        : Boolean(sqlUnaryExpression.Update(operand));
                case ExpressionType.Convert when IsBooleanType(sqlUnaryExpression.Type) && IsContentBoolean(operand):
                    // A lift to bool? is the same stored boolean: dropping EF's type annotation keeps it jsonb.
                    return operand;
                default:
                    return sqlUnaryExpression.Update(operand);
            }
        }

        protected override Expression VisitSqlBinary(SqlBinaryExpression sqlBinaryExpression)
        {
            switch (sqlBinaryExpression.OperatorType)
            {
                case ExpressionType.AndAlso or ExpressionType.OrElse
                    or ExpressionType.And or ExpressionType.Or when IsBooleanType(sqlBinaryExpression.Type):
                    {
                        var left = Condition((SqlExpression)Visit(sqlBinaryExpression.Left));
                        var right = Condition((SqlExpression)Visit(sqlBinaryExpression.Right));
                        return Boolean(sqlBinaryExpression.Update(left, right));
                    }
                case ExpressionType.Equal or ExpressionType.NotEqual:
                    {
                        var left = (SqlExpression)Visit(sqlBinaryExpression.Left);
                        var right = (SqlExpression)Visit(sqlBinaryExpression.Right);
                        var leftContent = IsContentBoolean(left);
                        var rightContent = IsContentBoolean(right);
                        // A stored boolean compared with a computed one has to become a SQL boolean too.
                        if (leftContent && !rightContent && IsBooleanType(right.Type))
                        {
                            left = Condition(left);
                        }
                        else if (rightContent && !leftContent && IsBooleanType(left.Type))
                        {
                            right = Condition(right);
                        }
                        return Boolean(sqlBinaryExpression.Update(left, right));
                    }
                default:
                    {
                        var left = (SqlExpression)Visit(sqlBinaryExpression.Left);
                        var right = (SqlExpression)Visit(sqlBinaryExpression.Right);
                        var updated = sqlBinaryExpression.Update(left, right);
                        return IsBooleanType(updated.Type) ? Boolean(updated) : updated;
                    }
            }
        }

        protected override Expression VisitSqlFunction(SqlFunctionExpression sqlFunctionExpression)
        {
            var instance = sqlFunctionExpression.Instance is { } i ? (SqlExpression)Visit(i) : null;
            var arguments = (sqlFunctionExpression.Arguments ?? []).Select(a => (SqlExpression)Visit(a)).ToList();
            var visited = sqlFunctionExpression.Update(instance, arguments);
            if (!storedBooleansAreNative && IsBooleanType(visited.Type) && visited.Name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase)
                && visited.Arguments is { } coalesced && NeedsBooleanResults(coalesced))
            {
                visited = visited.Update(visited.Instance, coalesced.Select(a => IsContentBoolean(a) ? Condition(a) : a).ToList());
            }
            return extraFunction?.Invoke(visited, e => Condition((SqlExpression)Visit(e))) is { } extra ? extra : visited;
        }

        protected override Expression VisitCase(CaseExpression caseExpression)
        {
            var operand = caseExpression.Operand is { } o ? (SqlExpression)Visit(o) : null;
            var clauses = new List<CaseWhenClause>(caseExpression.WhenClauses.Count);
            foreach (var clause in caseExpression.WhenClauses)
            {
                var test = (SqlExpression)Visit(clause.Test);
                // A searched CASE (no operand) tests a condition; a simple one compares its operand with each test.
                if (operand is null)
                {
                    test = Condition(test);
                }
                else if (IsBooleanType(operand.Type))
                {
                    var operandContent = IsContentBoolean(operand);
                    var testContent = IsContentBoolean(test);
                    if (operandContent && !testContent && IsBooleanType(test.Type))
                    {
                        operand = Condition(operand);
                    }
                    else if (testContent && !operandContent && IsBooleanType(operand.Type))
                    {
                        test = Condition(test);
                    }
                }
                clauses.Add(new CaseWhenClause(test, (SqlExpression)Visit(clause.Result)));
            }
            var elseResult = caseExpression.ElseResult is { } e ? (SqlExpression)Visit(e) : null;
            if (!storedBooleansAreNative && IsBooleanType(caseExpression.Type))
            {
                var results = new List<SqlExpression>(clauses.Count + (elseResult is null ? 0 : 1));
                results.AddRange(clauses.Select(c => c.Result));
                if (elseResult is not null)
                {
                    results.Add(elseResult);
                }
                if (NeedsBooleanResults(results))
                {
                    clauses = clauses.Select(c => new CaseWhenClause(c.Test, IsContentBoolean(c.Result) ? Condition(c.Result) : c.Result)).ToList();
                    if (elseResult is not null && IsContentBoolean(elseResult))
                    {
                        elseResult = Condition(elseResult);
                    }
                    return Boolean(caseExpression.Update(operand, clauses, elseResult));
                }
            }
            return caseExpression.Update(operand, clauses, elseResult);
        }
    }
}
