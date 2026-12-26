using System.Security.Cryptography;
using System.Text;
using Aronia.Query;
using Aronia.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Aronia.EntityFrameworkCore;

public static class AroniaQueryableExtensions
{
    /// <summary>
    /// The published documents of <typeparamref name="T"/> entries for a site and locale, as a query to compose with
    /// your own tables (join on <see cref="PublishedDocument{T}.Id"/>, filter and sort with
    /// <see cref="PublishedDocument{T}.Field{TValue}"/>). It reads what the Query API's listings read: the site's
    /// documents, and for a type whose entries may be shared the shared entries' too (<see cref="PublishedDocument{T}.SiteId"/>
    /// is null on those), each entry in the first locale of
    /// <paramref name="locale"/>'s fallback chain it is live in, and only what <paramref name="reader"/> may see
    /// (public documents by default). Published content only: previews, routes, reference expansion and cache tags are
    /// the Query API's (<c>QueryEngine</c>). The reader filters entries, not fields: a document carries every field, those
    /// with a <c>[Visibility]</c> included, so code that shows one to a visitor checks the visitor itself. Name the site by its class's generated definition
    /// (<c>db.Published&lt;Article&gt;(MainSite.Definition, "en")</c>); it must be a site this host serves.
    /// </summary>
    public static IQueryable<PublishedDocument<T>> Published<T>(this DbContext db, SiteDefinition site, string locale, Reader? reader = null)
        where T : class, IEntry
    {
        ArgumentNullException.ThrowIfNull(site);
        return db.Published<T>(site.Id, locale, reader);
    }

    /// <summary>
    /// <see cref="Published{T}(DbContext, SiteDefinition, string, Reader?)"/> for a site whose id is known only at
    /// runtime (taken from the request, say). Prefer the site's definition when the code names one site: the compiler
    /// and find-references follow it, and a mistyped id throws only here, at runtime.
    /// </summary>
    public static IQueryable<PublishedDocument<T>> Published<T>(this DbContext db, string site, string locale, Reader? reader = null)
        where T : class, IEntry
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrEmpty(site);
        ArgumentException.ThrowIfNullOrEmpty(locale);
        var bridge = db.GetService<IDbContextOptions>().FindExtension<AroniaOptionsExtension>()
            ?? throw new InvalidOperationException("The DbContext isn't configured with UseAronia().");
        bridge.Provider.CheckServices(db);
        // As every read of content: not by a model this version of Aronia can't read (docs/spec/02-architecture.md#hosts-on-an-older-model).
        var view = bridge.Registry.View;
        view.EnsureReadable();
        var (_, code) = bridge.Types.Current(typeof(T), view);
        var type = bridge.Types.Stored(code, view);
        var definition = bridge.Registry.FindServedSite(site)
            ?? throw new ArgumentException($"'{site}' isn't a site this host serves.", nameof(site));
        if (!definition.Locales.Contains(locale))
        {
            throw new ArgumentException($"'{locale}' isn't a locale of the site '{site}'.", nameof(locale));
        }
        if ((type.AllowedSites ?? code.AllowedSites) is { } sites && !sites.Contains(site))
        {
            throw new ArgumentException($"'{type.Key}' isn't allowed in the site '{site}'.", nameof(site));
        }
        // The reader's visibility applies after the fallback chain, as the Query API reads it.
        var (sql, parameters) = bridge.Provider.Published(type, site, definition.FallbackChain(locale), (reader ?? Reader.Anonymous).Filter);
        // EF Core caches a compiled query by its expression, which doesn't include what the bridge read from the schema
        // (the field keys and whether a text field sorts by its stored key). The applied schema's hash, hashed again to
        // a fixed hex text, makes the cache key change when the applied or followed schema changes, as a schema plan
        // applied while the app runs does. A compiled query (EF.CompileAsyncQuery) keeps the SQL it was built with until
        // the process restarts; a compiled model (dotnet ef dbcontext optimize) caches only the EF model, not query SQL.
        var schemaHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{view.Schema.Hash}\n{view.StoredSchema.Hash}")));
        sql = $"{sql}\n/* aronia:schema:{schemaHash} */";
#pragma warning disable EF1002
        var documents = db.Set<PublishedDocument<T>>().FromSqlRaw(sql, parameters);
#pragma warning restore EF1002
        return documents.AsNoTracking();
    }
}
