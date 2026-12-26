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
        // The documents of one site, or of the shared entries. The type key is a manifest identifier and inlined, so the
        // planner matches the fields' partial indexes. The site is named twice: published_documents_key is on
        // coalesce(site_id, ''), which a join from the app's rows seeks by, and the field indexes on site_id itself.
        string Documents(string sites)
        {
            var where = $"pd.type = {DocumentSql.Literal(type.Key)} AND {sites}";
            // As QuerySql.From: the first locale of the chain that has a document, per entry. An entry is the site's or
            // shared, never both, so the chain can be followed on each side.
            var from = chain.Count == 1
                ? $"SELECT {columns} FROM {table} pd WHERE {where} AND pd.locale = {{0}}"
                : $$"""
                    SELECT {{columns}} FROM (
                        SELECT pd.*, row_number() OVER (PARTITION BY pd.entry_id ORDER BY chain.key) AS chain_rank
                        FROM {{table}} pd JOIN json_each({0}) chain ON chain.value = pd.locale
                        WHERE {{where}}
                    ) pd WHERE pd.chain_rank = 1
                    """;
            // Visibility after the fallback chain, with the read model's own rule.
            return visible is null ? from : $"{from} AND visibility_admits(pd.visibility, {seen})";
        }
        var own = Documents("pd.site_id = {1} AND coalesce(pd.site_id, '') = {1}");
        // A type whose entries may be shared has both, each read from an index: an OR of the two reads the whole table.
        var sql = type.SiteScoped ? own : $"{own}\nUNION ALL\n{Documents("pd.site_id IS NULL AND coalesce(pd.site_id, '') = ''")}";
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
