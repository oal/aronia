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
        // The chain's locales are the first parameters, then the site and what the reader sees.
        var parameters = new List<object>(chain) { site };
        var siteParameter = $"{{{chain.Count}}}";
        var seen = "";
        if (visible is not null)
        {
            seen = $"{{{parameters.Count}}}";
            parameters.Add(new JsonArray([.. visible.Select(v => (JsonNode)v)]).ToJsonString());
        }
        var table = Schema + ".published_documents";
        // The type key is a manifest identifier and inlined, so the planner matches the fields' partial indexes. The result
        // is one SELECT on one table, however long the chain: SQLite then merges it into the app's statement, so a join
        // seeks each entry, a left join too.
        var typed = $"pd.type = {DocumentSql.Literal(type.Key)}";
        var from = chain.Count == 1 ? OneLocale() : Chain();
        // Visibility after the fallback chain, with the read model's own rule.
        var sql = $"SELECT {columns} FROM {table} pd WHERE {from}" + (visible is null ? "" : $" AND visibility_admits(pd.visibility, {seen})");
        return (sql, [.. parameters]);

        // published_documents_key is on coalesce(site_id, ''), which a join from the app's rows seeks by, and the field
        // indexes are on site_id itself, so a type that can't be shared names the site twice. For the site's and the shared
        // entries it is one condition: SQLite pushes a join into a UNION ALL in some statements only, and reads both halves
        // in full in the others.
        string OneLocale() => typed + " AND " + (type.SiteScoped
            ? $"pd.site_id = {siteParameter} AND coalesce(pd.site_id, '') = {siteParameter}"
            : $"coalesce(pd.site_id, '') IN ({siteParameter}, '')") + " AND pd.locale = {0}";

        // As QuerySql.From: the first locale of the chain that has a document, per entry (an entry is the site's or shared,
        // never both). A locale's documents are those no earlier locale of the chain has one for, asked per document, so
        // nothing is ranked over the type before a join. Each locale of the site's and of the shared is a branch of an OR
        // with all three equalities, so a listing seeks each in an index and reads no other type's or site's documents.
        // unlikely() is what keeps it so: it changes no row, and tells SQLite that a branch matches few. Without it, SQLite
        // estimates eight branches, or a sort by id, to cost more than reading the whole table, and two branches of a type
        // that can't be shared to cost more than walking the site. A condition in front of the OR would do it too, but
        // then SQLite skips through every site's documents of the type instead.
        string Chain()
        {
            var branches = new List<string>();
            for (var i = 0; i < chain.Count; i++)
            {
                var first = i == 0 ? "" :
                    $" AND NOT EXISTS (SELECT 1 FROM {table} earlier WHERE coalesce(earlier.site_id, '') = coalesce(pd.site_id, '')" +
                    $" AND earlier.entry_id = pd.entry_id AND earlier.locale IN ({string.Join(", ", Enumerable.Range(0, i).Select(j => $"{{{j}}}"))}))";
                foreach (var owner in type.SiteScoped ? [$"= {siteParameter}"] : new[] { $"= {siteParameter}", "IS NULL" })
                {
                    branches.Add($"(pd.site_id {owner} AND {typed} AND unlikely(pd.locale = {{{i}}}){first})");
                }
            }
            var anyOf = $"({string.Join(" OR ", branches)})";
            // A join of a type that can't be shared seeks published_documents_key by the site too.
            return type.SiteScoped ? $"coalesce(pd.site_id, '') = {siteParameter} AND {anyOf}" : anyOf;
        }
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
