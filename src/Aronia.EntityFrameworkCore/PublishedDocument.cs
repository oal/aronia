using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// One published document of a <typeparamref name="T"/> entry, read through EF Core: the entry merged for one site and
/// locale, as the Query API reads it from <c>published_documents</c>. Read-only and never tracked. Get them from
/// <see cref="AroniaQueryableExtensions.Published{T}"/>, which applies the site, the locale's fallback chain and the
/// reader's visibility; filter and sort on fields with <see cref="Field{TValue}"/>.
/// </summary>
public sealed class PublishedDocument<T> where T : class, IEntry
{
    private readonly ContentTypes _types;
    private T? _entry;

    // EF Core binds the context and sets the columns. Only the bridge's content types are kept, never the context: a
    // document outlives its DbContext (returned from a scope, cached) and must not keep it alive.
    private PublishedDocument(DbContext context) =>
        _types = context.GetService<IDbContextOptions>().FindExtension<AroniaOptionsExtension>()?.Types
            ?? throw new InvalidOperationException("The DbContext isn't configured with UseAronia().");

    /// <summary>The entry, as a reference: join on it from a <see cref="Ref{T}"/> column of your own entities.</summary>
    [Column("entry_id")]
    public Ref<T> Id { get; private set; } = null!;

    /// <summary>The site, or null for a shared entry (one document per locale serves every site).</summary>
    [Column("site_id")]
    public string? SiteId { get; private set; }

    /// <summary>The document's locale: the requested one, or the first of its fallback chain the entry is live in.</summary>
    [Column("locale")]
    public string Locale { get; private set; } = "";

    /// <summary>Who may see it (<c>public</c>, <c>signedIn</c> or a group).</summary>
    [Column("visibility")]
    public string Visibility { get; private set; } = "";

    /// <summary>When it was published (<c>sys.publishedAt</c>).</summary>
    [Column("published_at")]
    public DateTimeOffset PublishedAt { get; private set; }

    /// <summary>The document as stored (JSON: <c>sys</c> and <c>fields</c>). Prefer <see cref="Entry"/> or <see cref="Field{TValue}"/>.</summary>
    [Column("doc", TypeName = "jsonb")]
    public string Document { get; private set; } = "";

    /// <summary>
    /// The stored sort keys of the document's title and <c>[Sortable]</c> text fields, read only by a direct
    /// <c>OrderBy</c> on them (never exposed as a column to the app's queries).
    /// </summary>
    [Column("sort_keys", TypeName = "jsonb")]
    internal string? SortKeys { get; private set; }

    /// <summary>
    /// The entry as its C# type, read from <see cref="Document"/> with the model's generated reader after bringing the
    /// stored fields to the current manifest's shape (renamed fields, defaults), as the Query API does. Materialized in
    /// memory: selecting it reads the whole document, so select <see cref="Field{TValue}"/>s for lists that need a few.
    /// </summary>
    [NotMapped]
    public T Entry => _entry ??= Materialize();

    /// <summary>
    /// A field of the entry in a query, translated to the read model's own expression
    /// (<c>NULLIF(doc -&gt; 'fields' -&gt; 'key', 'null'::jsonb)</c>) for filters, comparisons and every sort except a direct
    /// <c>OrderBy</c> on a <c>[Sortable]</c> text field, which uses its stored language key
    /// (<c>nullif(sort_keys -&gt;&gt; 'key', '!!') COLLATE "C"</c>); both are the expressions the schema plan's value and key
    /// indexes use. Takes a property of <typeparamref name="T"/>:
    /// <c>d.Field(a =&gt; a.PublishedOn)</c>. Scalars (text, slug, number, boolean, date, time, instant) compare
    /// as the Query API's <c>where</c> does, and sort as the Query API's <c>sort</c> where it uses keys; a decimal compares
    /// for equality only (it is stored as a JSON string; range comparisons and sorts on it are refused). The value is the
    /// stored JSON, not text: compare it, test it for null or with <c>Contains</c> on a collection, but string functions
    /// (<c>StartsWith</c>, <c>Like</c>) are refused. A <see cref="Ref{T}"/> field reads as the target's id (for joins; not
    /// indexed). Enums, lists, components, assets and rich text aren't read: select <see cref="Entry"/>. Only inside a
    /// query.
    /// </summary>
    public TValue Field<TValue>(Expression<Func<T, TValue>> field) =>
        throw new InvalidOperationException("PublishedDocument.Field can only be used inside an EF Core query.");

    private T Materialize()
    {
        // The generated reader reads the code's shape: upgrade to the code's schema, even while a plan is pending and
        // queries read with the applied one.
        var (info, schema) = _types.Current(typeof(T));
        var stored = JsonNode.Parse(Document)?["fields"] as JsonObject;
        return (T)info.FromFields(schema.Upgrade(stored));
    }
}
