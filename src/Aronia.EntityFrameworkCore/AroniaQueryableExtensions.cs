using System.Security.Cryptography;
using System.Text;
using Aronia.Postgres;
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
    /// documents (or the shared ones, for a shared type), each entry in the first locale of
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
        var chain = definition.FallbackChain(locale);
        var table = $"\"{bridge.Schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\".published_documents";
        const string columns = "pd.entry_id, pd.site_id, pd.locale, pd.visibility, pd.published_at, pd.doc, pd.sort_keys";
        // The schema name (quoted) and the type key (a manifest identifier, ARN0008) are inlined, so the planner matches
        // the fields' partial indexes; the site and the locales are parameters ({0}, {1}). A shared type's documents
        // have no site.
        var where = $"pd.type = {DocumentSql.Literal(type.Key)} AND " + (type.SiteScoped ? "pd.site_id = {1}" : "pd.site_id IS NULL");
        var parameters = new List<object> { chain.Count == 1 ? chain[0] : chain.ToArray() };
        if (type.SiteScoped)
        {
            parameters.Add(site);
        }
        var sql = chain.Count == 1
            ? $"SELECT {columns} FROM {table} pd WHERE {where} AND pd.locale = {{0}}"
            : $$"""
                SELECT DISTINCT ON (pd.entry_id) {{columns}}
                FROM {{table}} pd JOIN unnest({0}::text[]) WITH ORDINALITY AS chain(locale, n) ON chain.locale = pd.locale
                WHERE {{where}}
                ORDER BY pd.entry_id, chain.n
                """;
        // The reader's visibility after the fallback chain (as QuerySql.From reads it), with the read model's own rule
        // (visibility_admits): a combined visibility ("members|staff", "members&staff") is admitted as the Query API
        // admits it, not compared as one name.
        reader ??= Reader.Anonymous;
        if (reader.Filter is { } visible)
        {
            var seen = $"{{{parameters.Count}}}::text[]";
            parameters.Add(visible.ToArray());
            var admits = $"\"{bridge.Schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\".visibility_admits";
            sql = chain.Count == 1
                ? $"{sql} AND (pd.visibility = ANY({seen}) OR {admits}(pd.visibility, {seen}))"
                : $"SELECT {columns} FROM ({sql}) pd WHERE pd.visibility = ANY({seen}) OR {admits}(pd.visibility, {seen})";
        }
        // EF Core caches a compiled query by its expression, which doesn't include what the bridge read from the schema
        // (the field keys and whether a text field sorts by its stored key). The applied schema's hash, hashed again to
        // a fixed hex text, makes the cache key change when the applied or followed schema changes, as a schema plan
        // applied while the app runs does. A compiled query (EF.CompileAsyncQuery) keeps the SQL it was built with until
        // the process restarts; a compiled model (dotnet ef dbcontext optimize) caches only the EF model, not query SQL.
        var schemaHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{view.Schema.Hash}\n{view.StoredSchema.Hash}")));
        sql = $"{sql}\n/* aronia:schema:{schemaHash} */";
#pragma warning disable EF1002
        var documents = db.Set<PublishedDocument<T>>().FromSqlRaw(sql, [.. parameters]);
#pragma warning restore EF1002
        return documents.AsNoTracking();
    }
}
