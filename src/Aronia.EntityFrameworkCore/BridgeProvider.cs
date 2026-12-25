using Aronia.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// What differs between the storages' bridges: the SQL that reads published documents, the translation of
/// <see cref="AroniaFunctions"/>, the column types and converters, and the refusal of decimal comparisons.
/// </summary>
internal abstract class BridgeProvider
{
    /// <summary>Tells apart what EF Core caches a model and services for (a schema, a file).</summary>
    public abstract string Key { get; }

    /// <summary>
    /// The query that <see cref="AroniaQueryableExtensions.Published{T}"/> composes on, as a <c>FromSqlRaw</c> text with its
    /// parameters. The columns are <c>entry_id, site_id, locale, visibility, published_at, doc, sort_keys</c>.
    /// </summary>
    /// <param name="visible">The names the reader has, or null for one that sees everything.</param>
    public abstract (string Sql, object[] Parameters) Published(ContentTypeSchema type, string site, IReadOnlyList<string> chain, IReadOnlyCollection<string>? visible);

    /// <summary>The services: the translator, the type mappings and the SQL generation this storage needs.</summary>
    public abstract void ApplyServices(IServiceCollection services);

    public abstract void Validate(IDbContextOptions options);

    /// <summary>
    /// That the context's services that write and check the bridge's SQL are still the bridge's: an app's <c>ReplaceService</c>,
    /// or an extension after <c>UseAronia</c>, would otherwise lose the refusals and the null order without a word.
    /// </summary>
    public abstract void CheckServices(DbContext db);

    protected static void Require<TOurs, TService>(DbContext db)
        where TService : class
    {
        if (db.GetService<TService>() is not TOurs)
        {
            throw new InvalidOperationException(
                $"Aronia: this DbContext's {typeof(TService).Name} was replaced (ReplaceService, or an extension after UseAronia), and Published() needs "
                + "the bridge's own: without it queries over content would answer wrongly. Remove that replacement.");
        }
    }

    /// <summary>The column types and converters of a <see cref="PublishedDocument{T}"/>.</summary>
    public abstract void MapDocument(IConventionEntityTypeBuilder entity);

    /// <summary>Puts the bridge on a DbContext's options.</summary>
    public static void Add(DbContextOptionsBuilder builder, SchemaRegistry registry, BridgeProvider provider) =>
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(new AroniaOptionsExtension(registry, provider));
}
