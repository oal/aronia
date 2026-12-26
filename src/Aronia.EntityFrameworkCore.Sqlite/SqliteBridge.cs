using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Schema;
using Aronia.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
#pragma warning disable EF1001 // The bridge is SQLite's (Validate): its postprocessor and SQL generator are the ones it wraps.
using Microsoft.EntityFrameworkCore.Sqlite.Query.Internal;

namespace Aronia.EntityFrameworkCore;

/// <summary>The bridge over Aronia's SQLite file, attached to the app's connections (<see cref="AttachedContent"/>).</summary>
internal sealed class SqliteBridge(string file) : BridgeProvider
{
    /// <summary>The name Aronia's file is attached as.</summary>
    public const string Schema = "aronia";

    public override string Key => "sqlite:" + file;

    public override (string Sql, object[] Parameters) Published(ContentTypeSchema type, string site, IReadOnlyList<string> chain, IReadOnlyCollection<string>? visible)
    {
        const string columns = "pd.entry_id, pd.site_id, pd.locale, pd.visibility, pd.published_at, pd.doc, pd.sort_keys";
        var parameters = new List<object> { chain.Count == 1 ? chain[0] : new JsonArray([.. chain.Select(l => (JsonNode)l)]).ToJsonString(), site };
        var seen = "";
        if (visible is not null)
        {
            seen = $"{{{parameters.Count}}}";
            parameters.Add(new JsonArray([.. visible.Select(v => (JsonNode)v)]).ToJsonString());
        }
        var table = Schema + ".published_documents";
        // The site's documents, and the shared entries' where the type may have them. The type key is a manifest identifier and
        // inlined, so the planner matches the fields' partial indexes. published_documents_key is on coalesce(site_id, ''),
        // which a join from the app's rows seeks by in one locale; the field indexes are on site_id itself, so a type that can't be shared
        // names the site twice. For both sets it is one condition on one SELECT: SQLite pushes a join into a UNION ALL in
        // some statements only, and reads both halves in full in the others.
        var sites = type.SiteScoped ? "pd.site_id = {1} AND coalesce(pd.site_id, '') = {1}" : "coalesce(pd.site_id, '') IN ({1}, '')";
        var where = $"pd.type = {DocumentSql.Literal(type.Key)} AND {sites}";
        // As QuerySql.From: the first locale of the chain that has a document, per entry (an entry is the site's or shared,
        // never both). For a type that may be shared the chain is the outer loop (CROSS JOIN keeps SQLite's order), so the
        // documents are sought by type and locale: left to itself SQLite takes published_documents_key, where only the
        // site's part of the condition narrows, and reads every type of the site. A type that can't be shared keeps that
        // plan: it reads in entry order, so a Take stops early where the type is most of the site.
        var chained = type.SiteScoped
            ? $"{table} pd JOIN json_each({{0}}) chain"
            : $"json_each({{0}}) chain CROSS JOIN {table} pd";
        var from = chain.Count == 1
            ? $"SELECT {columns} FROM {table} pd WHERE {where} AND pd.locale = {{0}}"
            : $$"""
                SELECT {{columns}} FROM (
                    SELECT pd.*, row_number() OVER (PARTITION BY pd.entry_id ORDER BY chain.key) AS chain_rank
                    FROM {{chained}} ON chain.value = pd.locale
                    WHERE {{where}}
                ) pd WHERE pd.chain_rank = 1
                """;
        // Visibility after the fallback chain, with the read model's own rule.
        var sql = visible is null ? from : $"{from} AND visibility_admits(pd.visibility, {seen})";
        return (sql, [.. parameters]);
    }

    public override void ApplyServices(IServiceCollection services)
    {
        services.RemoveAll<IQueryTranslationPostprocessorFactory>();
        services.RemoveAll<IQuerySqlGeneratorFactory>();
        new EntityFrameworkRelationalServicesBuilder(services)
            .TryAdd<IQueryTranslationPostprocessorFactory, DecimalGuardFactory>()
            .TryAdd<IQuerySqlGeneratorFactory, AroniaSqlGeneratorFactory>()
            .TryAdd<IRelationalTypeMappingSourcePlugin, SqliteRefMappingPlugin>()
            .TryAdd<IMethodCallTranslatorPlugin, SqliteFieldTranslatorPlugin>();
    }

    public override void CheckServices(DbContext db)
    {
        Require<DecimalGuardFactory, IQueryTranslationPostprocessorFactory>(db);
        Require<AroniaSqlGeneratorFactory, IQuerySqlGeneratorFactory>(db);
    }

    public override void Validate(IDbContextOptions options)
    {
        if (options.Extensions.OfType<RelationalOptionsExtension>().FirstOrDefault()?.GetType().Assembly != typeof(SqliteQuerySqlGenerator).Assembly)
        {
            throw new InvalidOperationException("UseAronia() needs EF Core's SQLite provider: call it on UseSqlite's options.");
        }
    }

    public override void MapDocument(IConventionEntityTypeBuilder entity)
    {
        entity.Property(typeof(string), nameof(PublishedDocument<>.Document), fromDataAnnotation: true)?.HasColumnType("TEXT", fromDataAnnotation: true);
        entity.Metadata.FindProperty("SortKeys")?.Builder.HasColumnType("TEXT", fromDataAnnotation: true);
        // Aronia's time text, so comparisons and sorts on it hold; EF Core's own DateTimeOffset text is another. Inline
        // expressions over public members only, so a compiled model (dbcontext optimize) can write them out.
        entity.Property(typeof(DateTimeOffset), nameof(PublishedDocument<>.PublishedAt), fromDataAnnotation: true)?.HasConversion(
            new ValueConverter<DateTimeOffset, string>(
                v => v.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture),
                s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)),
            fromDataAnnotation: true);
    }

    private sealed class DecimalGuardFactory(
        QueryTranslationPostprocessorDependencies dependencies,
        RelationalQueryTranslationPostprocessorDependencies relationalDependencies) : IQueryTranslationPostprocessorFactory
    {
        public QueryTranslationPostprocessor Create(QueryCompilationContext queryCompilationContext)
        {
            // The decimal guard first, so that what it names is said before what the text of the forms would say.
            var guarded = ContentTextGuard.Wrap(
                DecimalGuard.Wrap(
                    new SqliteQueryTranslationPostprocessor(dependencies, relationalDependencies, (RelationalQueryCompilationContext)queryCompilationContext),
                    dependencies, queryCompilationContext, o => o.TypeMapping?.Converter is StoredDecimalConverter),
                dependencies, queryCompilationContext,
                relationalDependencies.TypeMappingSource.FindMapping(typeof(string))!,
                relationalDependencies.TypeMappingSource.FindMapping(typeof(decimal))!,
                relationalDependencies.TypeMappingSource.FindMapping(typeof(bool))!,
                relationalDependencies.TypeMappingSource.FindMapping(typeof(DateOnly))!);
            // SQLite's stored booleans are already 1/0, so only a bare stored field in filter position is written as
            // an equality, which makes the field's index match it.
            var booleanMapping = relationalDependencies.TypeMappingSource.FindMapping(typeof(bool))!;
            // EF's nullability pass simplifies "field = true" to "field" when the true constant has no
            // converter, which would drop the field's equality from the index condition. The identity converter
            // keeps the plain equality and writes the same 1 and 0.
            var storedBooleanMapping = (RelationalTypeMapping)booleanMapping.WithComposedConverter(new ValueConverter<bool, bool>(v => v, v => v));
            return BooleanGuard.Wrap(
                guarded,
                dependencies, queryCompilationContext, relationalDependencies.SqlExpressionFactory,
                expression => expression is SqlFunctionExpression { Name: AroniaSqlGenerator.Field },
                storedBooleanMapping, booleanMapping,
                storedBooleansAreNative: true);
        }
    }
}
