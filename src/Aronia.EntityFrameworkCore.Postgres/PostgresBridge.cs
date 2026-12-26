using System.Linq.Expressions;
using Aronia.Postgres;
using Aronia.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;
#pragma warning disable EF1001 // The bridge is Npgsql's (Validate): its postprocessor and function expression are the ones it wraps.
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace Aronia.EntityFrameworkCore;

/// <summary>The bridge over Aronia's Postgres schema, which the app's database holds.</summary>
internal sealed class PostgresBridge(string schema) : BridgeProvider
{
    public override string Key => "postgres:" + schema;

    public override (string Sql, object[] Parameters) Published(ContentTypeSchema type, string site, IReadOnlyList<string> chain, IReadOnlyCollection<string>? visible)
    {
        var quoted = $"\"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        var table = $"{quoted}.published_documents";
        const string columns = "pd.entry_id, pd.site_id, pd.locale, pd.visibility, pd.published_at, pd.doc, pd.sort_keys";
        // The schema name (quoted) and the type key (a manifest identifier, ARN0008) are inlined, so the planner matches
        // the fields' partial indexes; the locales and the site are parameters ({0}, {1}). As QuerySql.From: a type whose
        // entries may be shared has the site's own and the shared ones. The OR keeps a join by the entry's id an index
        // lookup, which a UNION ALL of the two loses.
        var where = $"pd.type = {DocumentSql.Literal(type.Key)} AND " + (type.SiteScoped ? "pd.site_id = {1}" : "(pd.site_id = {1} OR pd.site_id IS NULL)");
        var parameters = new List<object> { chain.Count == 1 ? chain[0] : chain.ToArray(), site };
        var sql = chain.Count == 1
            ? $"SELECT {columns} FROM {table} pd WHERE {where} AND pd.locale = {{0}}"
            : $$"""
                SELECT DISTINCT ON (pd.entry_id) {{columns}}
                FROM {{table}} pd JOIN unnest({0}::text[]) WITH ORDINALITY AS chain(locale, n) ON chain.locale = pd.locale
                WHERE {{where}}
                ORDER BY pd.entry_id, chain.n
                """;
        // The read model's own rule (visibility_admits): a combined visibility ("members|staff", "members&staff") is admitted
        // as the Query API admits it, not compared as one name.
        if (visible is not null)
        {
            var seen = $"{{{parameters.Count}}}::text[]";
            parameters.Add(visible.ToArray());
            var admits = $"{quoted}.visibility_admits";
            sql = chain.Count == 1
                ? $"{sql} AND (pd.visibility = ANY({seen}) OR {admits}(pd.visibility, {seen}))"
                : $"SELECT {columns} FROM ({sql}) pd WHERE pd.visibility = ANY({seen}) OR {admits}(pd.visibility, {seen})";
        }
        return (sql, [.. parameters]);
    }

    public override void ApplyServices(IServiceCollection services)
    {
        // The decimal guard wraps Npgsql's postprocessor, whichever extension applied its services first (Npgsql's are
        // TryAdd, so a registration already there is Npgsql's own and goes).
        services.RemoveAll<IQueryTranslationPostprocessorFactory>();
        new EntityFrameworkRelationalServicesBuilder(services)
            .TryAdd<IQueryTranslationPostprocessorFactory, DecimalGuardFactory>()
            .TryAdd<IRelationalTypeMappingSourcePlugin, RefTypeMappingPlugin>()
            .TryAdd<IMethodCallTranslatorPlugin, FieldTranslatorPlugin>();
    }

    public override void CheckServices(DbContext db) =>
        Require<DecimalGuardFactory, IQueryTranslationPostprocessorFactory>(db);

    public override void Validate(IDbContextOptions options)
    {
        // The field expressions are Npgsql's (jsonb traversal): another provider would fail late and obscurely.
        if (options.Extensions.OfType<RelationalOptionsExtension>().FirstOrDefault() is not { } provider
            || provider.GetType().Assembly != typeof(NpgsqlSqlExpressionFactory).Assembly)
        {
            throw new InvalidOperationException("UseAronia() needs Npgsql: call it on UseNpgsql's options.");
        }
    }

    public override void MapDocument(IConventionEntityTypeBuilder entity)
    {
        entity.Property(typeof(string), nameof(PublishedDocument<>.Document), fromDataAnnotation: true)?.HasColumnType("jsonb", fromDataAnnotation: true);
        entity.Metadata.FindProperty("SortKeys")?.Builder.HasColumnType("jsonb", fromDataAnnotation: true);
    }

    private sealed class DecimalGuardFactory(
        QueryTranslationPostprocessorDependencies dependencies,
        RelationalQueryTranslationPostprocessorDependencies relationalDependencies) : IQueryTranslationPostprocessorFactory
    {
        private readonly NpgsqlQueryTranslationPostprocessorFactory _inner = new(dependencies, relationalDependencies);

        public QueryTranslationPostprocessor Create(QueryCompilationContext queryCompilationContext)
        {
            // A stored boolean is jsonb; where SQL needs a boolean the guard compares it with jsonb true (the field's
            // own expression, so its index still matches) rather than casting it.
            var converter = JsonScalars.For(typeof(bool))!;
            var jsonb = relationalDependencies.TypeMappingSource.FindMapping(typeof(string), "jsonb")!;
            var booleanMapping = (RelationalTypeMapping)jsonb.WithComposedConverter(converter);
            var nativeBoolean = relationalDependencies.TypeMappingSource.FindMapping(typeof(bool))!;
            return BooleanGuard.Wrap(
                DecimalGuard.Wrap(_inner.Create(queryCompilationContext), dependencies, queryCompilationContext, IsStoredDecimal),
                dependencies, queryCompilationContext, relationalDependencies.SqlExpressionFactory,
                expression => (Nullable.GetUnderlyingType(expression.Type) ?? expression.Type) == typeof(bool)
                    && ReferenceEquals(expression.TypeMapping?.Converter, converter),
                booleanMapping, nativeBoolean,
                storedBooleansAreNative: false,
                extraFunction: (function, rewrite) => function is PgFunctionExpression { AggregatePredicate: { } predicate } aggregate
                    ? new PgFunctionExpression(aggregate.Name, aggregate.Arguments, aggregate.ArgumentNames, aggregate.ArgumentSeparators,
                        aggregate.IsAggregateDistinct, rewrite(predicate), aggregate.AggregateOrderings, aggregate.IsNullable,
                        aggregate.ArgumentsPropagateNullability, aggregate.Type, aggregate.TypeMapping)
                    : function,
                extraExpression: (node, visit, filter, toBoolean) =>
                {
                    if (node is not PgAnyExpression any)
                    {
                        return null;
                    }
                    var item = (SqlExpression)visit(any.Item);
                    var array = (SqlExpression)visit(any.Array);
                    if ((Nullable.GetUnderlyingType(item.Type) ?? item.Type) == typeof(bool))
                    {
                        var itemContent = ReferenceEquals(item.TypeMapping?.Converter, converter);
                        var elementContent = ReferenceEquals(array.TypeMapping?.ElementTypeMapping?.Converter, converter);
                        var itemConverted = item.TypeMapping?.Converter is { } own && !ReferenceEquals(own, converter);
                        var elementConverted = array.TypeMapping?.ElementTypeMapping?.Converter is { } of && !ReferenceEquals(of, converter);
                        if (itemConverted && elementContent || itemContent && elementConverted)
                        {
                            throw BooleanGuard.ConvertedRefusal();
                        }
                        if (!itemContent && elementContent && array is SqlParameterExpression parameter
                            && relationalDependencies.TypeMappingSource.FindMapping(parameter.Type) is { } nativeArray)
                        {
                            // The item became a SQL boolean, so the array parameter must be a boolean array too.
                            array = parameter.ApplyTypeMapping(nativeArray);
                        }
                        else if (itemContent && !elementContent)
                        {
                            item = toBoolean(item);
                        }
                    }
                    return any.Update(item, array);
                });
        }

        /// <summary>A decimal read from the stored <c>jsonb</c>: Field() on a decimal, or anything that took its type mapping.</summary>
        private static bool IsStoredDecimal(SqlExpression operand) => operand.TypeMapping?.Converter is StoredJsonDecimalConverter;
    }
}
