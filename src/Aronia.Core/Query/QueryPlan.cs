using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Query;

/// <summary>
/// Where documents are read from. Published reads use the read model; a preview stack (M4-B) reads the published
/// documents plus the stack's layers, highest priority per entry (docs/spec/05-storage.md#read-model-query-api). Query
/// plans never depend on the source: storage turns the source into the relation the same SQL reads.
/// </summary>
public abstract record ReadSource
{
    public static ReadSource Published { get; } = new PublishedSource();
}

/// <summary>The published documents and routes.</summary>
public sealed record PublishedSource : ReadSource;

/// <summary>
/// A preview stack (docs/spec/03-content-model.md#preview): the published documents with the stack's layers over them,
/// bottom first (the shared drafts, the nil UUID, then changesets in the token's order). Per (site, entry, locale) the
/// row of the highest layer wins; a tombstone wins like any other row and then hides the entry. Routes follow the same
/// rule per entry and locale (draft routes and the layer's documents over the published routes). Where layers overlap
/// (an entry drafted in more than one, a page under a parent another layer moves), <see cref="Overlay"/> holds the
/// documents and routes publishing the layers in order would give, built per request; they win over the layers' rows.
/// </summary>
public sealed record StackSource(IReadOnlyList<Guid> Layers) : ReadSource
{
    /// <summary>The shared drafts' layer id.</summary>
    public static readonly Guid SharedLayer = Guid.Empty;

    /// <summary>The overlap's merged documents and routes for the request's site; null until the engine builds it.</summary>
    public StackOverlay? Overlay { get; init; }

    /// <summary>
    /// A version overlay (M24-B, ADR 0037): a published changeset's entries at the versions of one side, over what is published
    /// now, with no layers. Its rows are stored (<see cref="StackOverlay.Stored"/>), never built by a read.
    /// </summary>
    public VersionPin? Versions { get; init; }

    public bool Equals(StackSource? other) => other is not null && Layers.SequenceEqual(other.Layers) && Versions == other.Versions;

    public override int GetHashCode() => Layers.Aggregate(Versions?.GetHashCode() ?? 17, (h, l) => (h * 31) ^ l.GetHashCode());
}

/// <summary>
/// What a version overlay reads (M24-B, ADR 0037): a published changeset, the side (after: the versions it published; before: the
/// versions those replaced), and the stored overlay a preview token was made with: its derived layer id and the schema hash it was
/// built for, which a read checks against the one it reads by.
/// </summary>
public sealed record VersionPin(Guid Changeset, string Side, Guid Layer, string SchemaHash)
{
    public const string Before = "before";
    public const string After = "after";

    public bool IsAfter => Side == After;
}

/// <summary>
/// The overlap of a stack's layers, merged for one request (ADR 0013): documents of entries drafted in more than one
/// layer (field by field, as publishing the layers in order merges them) and of pages whose path depends on another
/// layer, and the routes of those pages and of the pages below them. A route with a null path covers its key: the page
/// has no path in the stack.
/// </summary>
public sealed record StackOverlay(IReadOnlyList<OverlayDocument> Documents, IReadOnlyList<OverlayRoute> Routes)
{
    public static StackOverlay Empty { get; } = new([], []);

    /// <summary>
    /// Overlapping entries left out of the merge because there were more than <see cref="QueryOptions.OverlayLimit"/>:
    /// they read as their highest layer has them. Reported as a warning in <c>meta</c> and in the <c>Aronia-Overlay</c> header.
    /// </summary>
    public int LeftOut { get; init; }

    /// <summary>
    /// A stored version overlay's layer id (M24-B, ADR 0037): its documents and routes are rows of <c>overlay_documents</c> and
    /// <c>overlay_routes</c>, which statements join through their indexes, and <see cref="Documents"/> and <see cref="Routes"/> are empty.
    /// </summary>
    public Guid? Stored { get; init; }

    /// <summary>Whether the overlay has documents (rows here, or stored ones).</summary>
    public bool HasDocuments => Documents.Count > 0 || Stored is not null;

    /// <summary>Whether the overlay has routes (rows here, or stored ones).</summary>
    public bool HasRoutes => Routes.Count > 0 || Stored is not null;

    public bool IsEmpty => Documents.Count == 0 && Routes.Count == 0 && Stored is null;

    /// <summary>A stored version overlay, read by its layer id.</summary>
    public static StackOverlay StoredAt(Guid layer) => new([], []) { Stored = layer };
}

/// <summary>A merged document: the columns of a document row, <c>Priority</c> being the highest layer it merges (1-based).</summary>
public sealed record OverlayDocument(string? SiteId, Guid EntryId, string Locale, string Type, string Visibility, bool Tombstone, string DocumentJson,
    DateTimeOffset? PublishedAt, long Priority)
{
    /// <summary>The document's <c>sort_keys</c> JSON: its title key and one key per sortable text field, or null for a tombstone.</summary>
    public string? SortKeysJson { get; init; }
}

/// <summary>A page's canonical route in the stack after merging; a null path means it has none there.</summary>
public sealed record OverlayRoute(string SiteId, string Locale, Guid EntryId, string? Path, string? AnchorKey, Guid? AnchorEntryId, string? AnchorPath);

/// <summary>Builds a stack's overlay for a site (the domain core does: the same merge and projection as publishing).</summary>
public interface IStackOverlayBuilder
{
    /// <param name="stack">The layers.</param>
    /// <param name="site">The site read.</param>
    /// <param name="view">The model the request reads by.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    ValueTask<StackOverlay> BuildAsync(StackSource stack, SiteDefinition site, Schema.SchemaView view, CancellationToken cancellationToken);
}

/// <summary>
/// Where a tree walk stands between pages (docs/spec/06-api.md#trees): the path of (sort key, id) from the walk's root
/// to the last place it reached, whether that place itself is still to be read (<see cref="Inclusive"/>), and, for a
/// page whose children were being read when the page ended (a pending page: not returned yet), how far
/// (<see cref="ScanKey"/>, <see cref="ScanId"/>). A position, not a snapshot: it is compared by value, so the walk
/// resumes whatever changed since.
/// </summary>
public sealed record TreePosition(IReadOnlyList<string> Keys, IReadOnlyList<Guid> Ids, bool Inclusive, string? ScanKey, Guid? ScanId);

/// <summary>
/// A page of a tree walk as storage runs it: the source, site and locale, the walk's root (null: the site's root page),
/// how many levels below it (<see cref="Depth"/>, at most <see cref="QueryEngine.MaxTreeDepth"/>), the most items, the
/// work budget (how many pages hidden from the reader it may step over), the visibilities read (null for all), the
/// tree page types (a stack's rows are read by type), and where to start.
/// </summary>
public sealed record TreeQuery(ReadSource Source, string SiteId, string Locale, Guid? Root, int Depth, int Limit, int Budget,
    IReadOnlyCollection<string>? Visibility, IReadOnlyList<string> TreeTypes)
{
    public TreePosition? After { get; init; }

    /// <summary>How storage cuts each returned tree item's fields for the selection; null returns every document whole.</summary>
    public DocumentFieldCut? Fields { get; init; }
}

/// <summary>
/// How a read cuts each document's stored fields for a selection (docs/spec/06-api.md#paging-selection-filtering): per
/// entry type, the stored field keys kept whole (selected fields' <see cref="FieldSchema.ReadKeys"/>, aliases, earlier
/// and newer keys, and the type's computed values), or <c>null</c> for every field of that type. A document of a type
/// not named keeps no fields. Documents keep every other top-level key (<c>id</c>, <c>type</c>, <c>locale</c>,
/// <c>sys</c>).</summary>
public sealed class DocumentFieldCut : IEquatable<DocumentFieldCut>
{
    public DocumentFieldCut(IReadOnlyDictionary<string, IReadOnlyList<string>?> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        Types = new Dictionary<string, IReadOnlyList<string>?>(types, StringComparer.Ordinal);
    }

    /// <summary>Per entry type, the stored field keys kept whole; <c>null</c> keeps the type's document whole.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>?> Types { get; }

    public bool Equals(DocumentFieldCut? other) =>
        other is not null && Types.Count == other.Types.Count
        && Types.All(p => other.Types.TryGetValue(p.Key, out var keys)
            && (p.Value is null ? keys is null : keys is not null && p.Value.SequenceEqual(keys, StringComparer.Ordinal)));

    public override bool Equals(object? obj) => Equals(obj as DocumentFieldCut);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var (type, keys) in Types.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            hash.Add(type, StringComparer.Ordinal);
            if (keys is null)
            {
                hash.Add(-1);
            }
            else
            {
                hash.Add(keys.Count);
                foreach (var key in keys)
                {
                    hash.Add(key, StringComparer.Ordinal);
                }
            }
        }
        return hash.ToHashCode();
    }
}

/// <summary>A system field queries may filter or sort on (06: <c>id</c>, <c>type</c>, <c>parent</c>, <c>ancestor</c>, <c>folder</c>, timestamps, <c>locale</c>).</summary>
public enum SystemField
{
    Type,
    Parent,
    Ancestor,
    Folder,
    PublishedAt,
    UpdatedAt,
    CreatedAt,
    FirstPublishedAt,
    Locale,
    Title,
    Id,
}

/// <summary>A field a query filters or sorts on: a system field, or a content field (with its schema).</summary>
public sealed record QueryField(string Name, SystemField? System, FieldSchema? Content)
{
    /// <summary>
    /// Per queried type, the key its stored documents hold this field under, when those differ (an older host's
    /// renamed field on one type); null when every type uses <see cref="FieldSchema.AppliedKey"/> of <see cref="Content"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string>? AppliedKeysByType { get; init; }

    public override string ToString() => Name;
}

/// <summary>A <c>where</c> predicate.</summary>
public abstract record Predicate;

public sealed record AllOf(IReadOnlyList<Predicate> Items) : Predicate;

public sealed record AnyOf(IReadOnlyList<Predicate> Items) : Predicate;

public sealed record NotPredicate(Predicate Item) : Predicate;

/// <summary>
/// One comparison. <see cref="Values"/> holds the operand(s), already typed for the field (JSON as stored, or an
/// instant for system timestamps): one for most operators, several for <c>in</c>/<c>nin</c>/<c>contains</c>.
/// </summary>
public sealed record Comparison(QueryField Field, string Operator, IReadOnlyList<JsonNode?> Values) : Predicate;

/// <summary>One sort key; the entry id (ascending) is always the final tie-breaker.</summary>
public sealed record SortKey(QueryField Field, bool Descending)
{
    public override string ToString() => (Descending ? "-" : "") + Field.Name;
}

/// <summary>
/// A listing as storage runs it: documents of a site (site-scoped and shared) in a locale's fallback chain (the first
/// locale with a document wins per entry), filtered, sorted and paged by keyset. Independent of the transport (REST
/// now, GraphQL from v1) and of the source.
/// </summary>
public sealed record DocumentQuery(
    ReadSource Source,
    string SiteId,
    IReadOnlyList<string> Chain,
    IReadOnlyList<string>? Types,
    Predicate? Where,
    IReadOnlyList<SortKey> Sort,
    IReadOnlyCollection<string>? Visibility,
    int Limit)
{
    /// <summary>The sort values of the last row of the previous page (as JSON text, null for SQL NULL) and its entry id.</summary>
    public KeysetPosition? After { get; init; }

    /// <summary>How many of the matches to skip before the page (0 when none).</summary>
    public int Offset { get; init; }

    /// <summary>The most rows a shape reads to fill the page after skipping <see cref="Offset"/>: the page, the row that says there is a next, and the skipped rows.</summary>
    public long Reach => (long)Offset + Limit + 1;

    /// <summary>Count every match too (<c>count=exact</c>, one more query).</summary>
    public bool Count { get; init; }

    /// <summary>Only site-scoped documents of the site (pages, singletons): the listing can use the index on (site, locale, …) as is.</summary>
    public bool SiteScopedOnly { get; init; }

    /// <summary>
    /// The most index ranges (types × locales of the chain × scopes) a page is merged from. Planning grows with each, by about 0.15 ms on
    /// Postgres (more behind a cursor), which a site of a thousand pages or more gets back.
    /// </summary>
    public const int MaxRanges = 8;

    /// <summary>
    /// The most ranges × filter terms (<see cref="FilterTerms"/>) a page is merged with. Every range has its own copy of the filter (on
    /// Postgres up to nine, one for each part of a cursor's order and of a later locale's bound), so this bounds the statement's size.
    /// </summary>
    public const int MaxRangeTerms = 64;

    /// <summary>
    /// The named types whose index ranges a page is merged from: one range per type, locale of the chain and scope (the site's documents, the
    /// shared ones), each in the page's order and cut at its length. A type named twice (or by a former key too) has its ranges once. Null where
    /// storage reads the listing as one statement over all of them: a listing that names no type (it covers types this host doesn't know, and too
    /// many of those it does), a preview stack, named entries, a sort no index gives, more ranges than <see cref="MaxRanges"/>, a filter beyond
    /// <see cref="MaxRangeTerms"/>, or one locale with a filter over both scopes. That one statement names both scopes in one condition, so no
    /// index gives it in order and the planner reads a filter's index where a filter matches little; ranges in order would be read through for it.
    /// On SQLite a non-null list still takes one statement for one type, one locale, site-scoped, with an offset (`QuerySql.Merges`).
    /// </summary>
    public IReadOnlyList<string>? RangeTypes
    {
        get
        {
            if (Source is not PublishedSource || EntryIds is not null || Types is not { Count: > 0 } || Sort is not [var first, ..] || !HasIndex(first)
                || (Chain.Count == 1 && Where is not null && !SiteScopedOnly))
            {
                return null;
            }
            List<string> types = [.. Types.Distinct(StringComparer.Ordinal)];
            var ranges = types.Count * Chain.Count * (SiteScopedOnly ? 1 : 2);
            return ranges <= MaxRanges && (Where is null || (long)ranges * FilterTerms(Where) <= MaxRangeTerms) ? types : null;
        }
    }

    /// <summary>
    /// What a filter adds to a statement, for <see cref="MaxRangeTerms"/>: a term for each value of a comparison and for each <c>and</c>,
    /// <c>or</c> and <c>not</c>, and <see cref="AncestorTerms"/> for an ancestor, which is a walk of the tree.
    /// </summary>
    private static int FilterTerms(Predicate filter)
    {
        var terms = 0;
        var open = new Stack<Predicate>([filter]);
        while (open.TryPop(out var predicate))
        {
            switch (predicate)
            {
                case Comparison comparison:
                    terms += Math.Max(1, comparison.Values.Count) * (comparison.Field.System == SystemField.Ancestor ? AncestorTerms : 1);
                    break;
                case AllOf all:
                    terms++;
                    all.Items.ToList().ForEach(open.Push);
                    break;
                case AnyOf any:
                    terms++;
                    any.Items.ToList().ForEach(open.Push);
                    break;
                case NotPredicate not:
                    terms++;
                    open.Push(not.Item);
                    break;
            }
        }
        return terms;
    }

    private const int AncestorTerms = 8;

    /// <summary>
    /// Whether an index gives a type's documents in the order of a sort: publication time, the title, and a content field (sortable ones have an
    /// index) under one stored key. The other system dates have none, so each range would be read whole and sorted.
    /// </summary>
    private static bool HasIndex(SortKey key) => key.Field.System switch
    {
        SystemField.PublishedAt or SystemField.Title => true,
        null => key.Field.AppliedKeysByType is null,
        _ => false,
    };

    /// <summary>Only these entries' documents (a webhook dispatch's batch, <see cref="QueryEngine.DeliveryDocumentsAsync"/>); null for every entry.</summary>
    public IReadOnlyCollection<Guid>? EntryIds { get; init; }

    /// <summary>How to cut each returned document's fields for the selection; null returns every document whole.</summary>
    public DocumentFieldCut? Fields { get; init; }
}

/// <summary>
/// How many of a listing's entries have each value of one field, as storage runs it: the documents of <see cref="Documents"/>
/// (its source, site, locale chain, types, filter and visibility; its sort and paging don't count), grouped by the field's
/// value, or by each item of a list. An entry counts once per value, and one without a value isn't counted. Groups come
/// largest first and then by value, one more than the limit. For references, a target the same reader wouldn't read in the
/// same source and the reading chain of the documents' reader is left out before the limit: its id is never told, and
/// it takes no other value's place.
/// </summary>
public sealed record ValueCountQuery(DocumentQuery Documents, FieldSchema Field)
{
    /// <summary>The per-type applied keys of <see cref="Field"/> when they differ between the queried types (see <see cref="QueryField.AppliedKeysByType"/>).</summary>
    public IReadOnlyDictionary<string, string>? AppliedKeysByType { get; init; }

    /// <summary>Whether the field holds several values, each counted.</summary>
    public bool IsList => Field.Kind is FieldKind.Refs or FieldKind.List;

    public bool IsReference => Field.Kind is FieldKind.Ref or FieldKind.Refs;

    /// <summary>
    /// The locales a reference's target is resolved in: the reading locale's fallback closure, which can reach farther
    /// than the documents' own fallback chain (a listing in nn reads documents in nb, and their references through en
    /// too). Null uses <see cref="DocumentQuery.Chain"/>.
    /// </summary>
    public IReadOnlyList<string>? ReferenceChain { get; init; }
}

/// <summary>A value (a reference's target id as a JSON string) and how many entries have it.</summary>
public sealed record ValueCountRow(string ValueJson, long Count);

public sealed record KeysetPosition(IReadOnlyList<string?> Values, Guid EntryId);

/// <summary>A document a query found, with the values of its sort keys (for the next cursor).</summary>
public sealed record DocumentHit(Guid EntryId, string? SiteId, string Locale, string Type, string Visibility)
{
    private string? _json;

    public DocumentHit(Guid entryId, string? siteId, string locale, string type, string visibility, string documentJson)
        : this(entryId, siteId, locale, type, visibility) =>
        _json = documentJson;

    /// <summary>A hit with the document's JSON as storage read it. The bytes can be a buffer that is used again.</summary>
    public DocumentHit(Guid entryId, string? siteId, string locale, string type, string visibility, ReadOnlySpan<byte> documentUtf8)
        : this(entryId, siteId, locale, type, visibility)
    {
        try
        {
            Document = StoredJson.ParseElement(documentUtf8);
        }
        catch (JsonException)
        {
            // Nested deeper than the parser goes: whoever reads this document fails, not the query that found it among others.
            _json = Encoding.UTF8.GetString(documentUtf8);
        }
    }

    /// <summary>
    /// The document as storage read it, parsed from its bytes: a document can be long, and as a text it takes twice the memory
    /// and is turned into bytes again to be parsed. Undefined when the hit was made with a text, when it can't be parsed, and for a search's hit past the page,
    /// which only says there is another.
    /// </summary>
    public JsonElement Document
    {
        get;
        init
        {
            field = value;
            // A copy of a hit whose text was read would answer with that one.
            _json = null;
        }
    }

    /// <summary>The document's JSON as text, made when it is asked for; empty for a hit without one.</summary>
    public string DocumentJson => _json ??= Document.ValueKind == JsonValueKind.Undefined ? "" : Document.GetRawText();

    /// <summary>
    /// Two hits are equal when they are the same entry's document and their documents are the same. The text made from the document
    /// is kept as it is read, so it stays out of the hash code, which is the same before and after it is read.
    /// </summary>
    public bool Equals(DocumentHit? other) =>
        other is not null && EntryId == other.EntryId && SiteId == other.SiteId && Locale == other.Locale && Type == other.Type
        && Visibility == other.Visibility && DocumentJson == other.DocumentJson;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(EntryId, SiteId, Locale, Type, Visibility);

    public IReadOnlyList<string?> SortValues { get; init; } = [];

    /// <summary>A search hit's excerpt when <see cref="SearchQuery.Snippet"/> asked for one: matches between <see cref="SearchSnippets.Start"/> and <see cref="SearchSnippets.Stop"/>.</summary>
    public string? Snippet { get; init; }

    /// <summary>
    /// What the locale's text-search parser read as tags in the text the snippet is excerpted from, in order: <c>ts_headline</c>
    /// gives each back as a space (<see cref="SearchSections"/>). Null when the text has none.
    /// </summary>
    public IReadOnlyList<string>? SnippetTags { get; init; }

    /// <summary>
    /// The text the snippet was excerpted from, when storage has it (kept with the search document, or built from the document in
    /// process); null when it must be made from the document again to place the snippet (<see cref="SnippetDocumentJson"/>).
    /// </summary>
    public SnippetSource? SnippetSource { get; init; }

    /// <summary>
    /// Without a <see cref="SnippetSource"/>, when <see cref="DocumentJson"/> is cut to a selection: the document cut to its
    /// searchable fields (and <c>sys</c>), for placing the snippet; null when <see cref="DocumentJson"/> has everything that needs.
    /// </summary>
    public string? SnippetDocumentJson { get; init; }
}

/// <summary>
/// An entry as the change feed reports it: its type, site, its documents' visibility by locale, and the part locales
/// that were ever published (empty when none; null when its parts can't be read, so the feed keeps the removes).
/// <see cref="LastVisibility"/> is the entry's effective visibility while it is live, and the one it was last live with after it went.
/// </summary>
public sealed record FeedState(Guid EntryId, string Type, string? EntrySiteId, IReadOnlyDictionary<string, string> Visibility, IReadOnlySet<string>? PublishedLocales, string LastVisibility);

public sealed record DocumentPage(IReadOnlyList<DocumentHit> Items, long? Total)
{
    /// <summary>The search returned what its approximate vector scan found because the exact ranking ran out of time.</summary>
    public bool Approximate { get; init; }

    /// <summary>A counted full-text search found more matches than <see cref="Total"/>, which is then the ranked cap.</summary>
    public bool MoreThanTotal { get; init; }
}

/// <summary>
/// A full-text search as storage runs it: the documents of a site (site-scoped and shared) in one locale whose search
/// document matches <see cref="Text"/> (web-search syntax: words, "phrases", or, -word), ranked, paged by keyset on
/// (rank, id). Published documents are matched through <c>search_documents</c>; a stack's drafted documents get their
/// search vector computed when read, from <see cref="Fields"/>.
/// </summary>
public sealed record SearchQuery(
    ReadSource Source,
    string SiteId,
    string Locale,
    IReadOnlyList<string>? Types,
    string Text,
    IReadOnlyCollection<string>? Visibility,
    int Limit,
    SearchRules Fields)
{
    /// <summary>The most matches a full-text search ranks (docs/spec/06-api.md#preview-stacks-batch-and-search).</summary>
    public const int MaxRanked = 1_000;

    /// <summary>The rank (as text) and id of the last hit of the previous page.</summary>
    public KeysetPosition? After { get; init; }

    /// <summary>How many ranked hits to skip before the page (default 0); not with <see cref="After"/>.</summary>
    public int Offset { get; init; }

    /// <summary>Whether the page carries the total number of hits (<see cref="DocumentPage.Total"/>) and whether more exist.</summary>
    public bool Count { get; init; }

    /// <summary>How hits are found and ranked: full text (the default), by vector, or both fused (M10-A).</summary>
    public SearchMode Mode { get; init; } = SearchMode.Fts;

    /// <summary>The query's embedding, for <see cref="SearchMode.Semantic"/> and <see cref="SearchMode.Hybrid"/>.</summary>
    public VectorQuery? Vector { get; init; }

    /// <summary>Whether each hit carries an excerpt of its searchable text with the matches marked (<see cref="DocumentHit.Snippet"/>).</summary>
    public bool Snippet { get; init; }

    /// <summary>How to cut each returned hit's document's fields for the selection; null returns every document whole.</summary>
    public DocumentFieldCut? Cut { get; init; }

    /// <summary>
    /// Search as you type: the last word of <see cref="Text"/> also finds the words it begins (<see cref="SearchPrefix"/>);
    /// null to match it as a whole word.
    /// </summary>
    public SearchPrefix.Split? Prefix { get; init; }

    /// <summary>
    /// A listing's filter, applied to the document before candidates are ranked, in every search mode: a hit outside it
    /// isn't chosen as a candidate.
    /// </summary>
    public Predicate? Where { get; init; }
}

/// <summary>What a search's total counts (docs/spec/06-api.md#preview-stacks-batch-and-search).</summary>
public enum SearchTotalKind
{
    /// <summary><c>total</c> is every match.</summary>
    Exact,

    /// <summary>There are more matches than <c>total</c>, which is the full-text ranked cap.</summary>
    MoreThan,

    /// <summary><c>total</c> is how many documents were ranked (semantic and hybrid search), not how many match.</summary>
    Ranked,
}

/// <summary>How a search finds and ranks its hits (docs/spec/06-api.md#preview-stacks-batch-and-search).</summary>
public enum SearchMode
{
    /// <summary>Full text: <c>search_documents</c>, ranked by <c>ts_rank_cd</c>.</summary>
    Fts,

    /// <summary>By meaning: the nearest chunks of the published documents' embeddings (cosine), ranked by similarity.</summary>
    Semantic,

    /// <summary>Both, fused by reciprocal rank: each list's rank r contributes 1 / (60 + r).</summary>
    Hybrid,
}

/// <summary>
/// A vector search's query: the text's embedding, the schema the <c>vector</c> extension lives in (its type and operators
/// are named through it), and how many nearest documents are ranked at most.
/// </summary>
public sealed record VectorQuery(float[] Embedding, string ExtensionSchema, int Candidates);

/// <summary>
/// Embeds search text for vector search (docs/spec/10-platform.md#search): implemented by <c>Aronia.Search.Vector</c>
/// (<c>AddVectorSearch()</c>). Without one, <c>mode=semantic</c> and <c>mode=hybrid</c> are <c>notSupported</c>.
/// </summary>
public interface IQueryEmbedder
{
    /// <summary>Whether the vector index exists and was built for the configured model (false until startup made it).</summary>
    bool Ready { get; }

    /// <summary>The schema the <c>vector</c> extension is installed in.</summary>
    string ExtensionSchema { get; }

    /// <summary>The most documents a vector search ranks.</summary>
    int Candidates { get; }

    /// <summary>The query text's embedding when this replica has it cached (no provider call, no budget spent).</summary>
    bool TryGetCached(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out float[]? embedding);

    /// <summary>
    /// The query text's embedding from the provider, within this replica's query-embedding budget (a rate and a number at
    /// once, apart from the indexer's): null when the budget has no room now, so the search falls back to full text;
    /// throws <c>unavailable</c>/<c>embeddingsUnavailable</c> when the provider fails.
    /// </summary>
    ValueTask<float[]?> EmbedQueryAsync(string text, CancellationToken cancellationToken);
}

/// <summary>Parses and checks <c>where</c> and <c>sort</c> against the manifest (06), with typed errors.</summary>
public static class QueryParser
{
    private static readonly string[] SystemFilterable = ["id", "type", "parent", "ancestor", "folder", "publishedAt", "updatedAt", "createdAt", "firstPublishedAt", "locale"];
    private static readonly string[] SystemSortable = ["publishedAt", "updatedAt", "createdAt", "firstPublishedAt", "title"];

    /// <summary>
    /// Turns bracket query parameters (<c>where[publishedOn][gte]=2027-01-01&amp;where[or][0][type]=article</c>) into the
    /// JSON form batch sub-queries send (<c>{ "publishedOn": { "gte": "2027-01-01" }, "or": [{ "type": "article" }] }</c>).
    /// Repeated parameters become lists. Values stay strings; <see cref="ParseWhere"/> types them by field.
    /// </summary>
    public static JsonObject? BracketsToJson(IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> parameters, string root = "where")
    {
        JsonObject? result = null;
        foreach (var (name, values) in parameters)
        {
            if (!name.StartsWith(root + "[", StringComparison.Ordinal) && name != root)
            {
                continue;
            }
            if (name == root)
            {
                throw Fail.Usage(UsageReason.NotFilterable, "where needs a field in brackets: where[field]=value or where[field][operator]=value.",
                    "Write where[publishedOn][gte]=2027-01-01.", [new ProblemError("/where", "notFilterable", "no field")]);
            }
            var segments = new List<string>();
            var rest = name[root.Length..];
            while (rest.Length > 0)
            {
                var close = rest.IndexOf(']', StringComparison.Ordinal);
                if (rest[0] != '[' || close < 2)
                {
                    throw Fail.Usage(UsageReason.NotFilterable, $"'{name}' isn't bracket syntax.", "Write where[field][operator]=value.",
                        [new ProblemError("/where", "notFilterable", name)]);
                }
                segments.Add(rest[1..close]);
                rest = rest[(close + 1)..];
            }
            result ??= [];
            JsonNode current = result;
            for (var i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];
                var last = i == segments.Count - 1;
                JsonNode? value = last ? (values.Count == 1 ? JsonValue.Create(values[0]) : new JsonArray([.. values.Select(v => (JsonNode?)JsonValue.Create(v))])) : null;
                if (current is JsonObject obj)
                {
                    if (last)
                    {
                        obj[segment] = value;
                    }
                    else
                    {
                        var nextIsIndex = int.TryParse(segments[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out _);
                        current = obj[segment] ??= nextIsIndex ? new JsonArray() : new JsonObject();
                    }
                }
                else if (current is JsonArray array && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < 64)
                {
                    while (array.Count <= index)
                    {
                        array.Add((JsonNode)new JsonObject());
                    }
                    if (last)
                    {
                        array[index] = value;
                    }
                    else
                    {
                        current = array[index]!;
                    }
                }
                else
                {
                    throw Fail.Usage(UsageReason.NotFilterable, $"'{name}' mixes lists and fields.", "Write where[or][0][field]=value.",
                        [new ProblemError("/where", "notFilterable", name)]);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Parses the JSON form of <c>where</c> against the queried types. A field maps to a value (equality) or to operators;
    /// <c>and</c>, <c>or</c> take lists, <c>not</c> an object. Content fields must be <c>[Filterable]</c> in every queried
    /// type; system fields are always allowed.
    /// </summary>
    public static Predicate? ParseWhere(JsonObject? where, IReadOnlyList<ContentTypeSchema> types, int maxTerms = QueryOptions.DefaultMaxWhereTerms)
    {
        if (where is null || where.Count == 0)
        {
            return null;
        }
        // Counted before anything is parsed: the conditions, the and/or/not that hold them and the values of in, nin and
        // contains (each becomes an SQL parameter), so neither a long list nor a wide tree costs more than the cap,
        // whichever surface sent it (REST, batch, GraphQL's variables).
        var terms = CountTerms(where, maxTerms);
        if (terms > maxTerms)
        {
            throw Fail.Usage(UsageReason.TooComplex, $"where has more than {maxTerms} conditions and values (Aronia:Query:MaxWhereTerms).",
                "Filter with fewer conditions, or split the query.", [new ProblemError("/where", "tooComplex", $"more than {maxTerms} terms")]);
        }
        return ParseObject(where, types, "/where", 0);
    }

    /// <summary>The terms in a where tree, counted up to just past <paramref name="cap"/> (iteratively: no recursion depth to exhaust).</summary>
    private static int CountTerms(JsonNode root, int cap)
    {
        var count = 0;
        var stack = new Stack<JsonNode?>();
        stack.Push(root);
        while (stack.Count > 0 && count <= cap)
        {
            switch (stack.Pop())
            {
                case JsonObject obj:
                    foreach (var (_, value) in obj)
                    {
                        count++;
                        stack.Push(value);
                    }
                    break;
                case JsonArray list:
                    foreach (var item in list)
                    {
                        count++;
                        stack.Push(item);
                    }
                    break;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    // REST sends in/nin/contains lists comma-separated.
                    count += text.AsSpan().Count(',');
                    break;
            }
        }
        return count;
    }

    private static Predicate ParseObject(JsonObject where, IReadOnlyList<ContentTypeSchema> types, string pointer, int depth)
    {
        if (depth > 8)
        {
            throw NotFilterable(pointer, "where nests too deeply", types);
        }
        var items = new List<Predicate>();
        foreach (var (key, value) in where)
        {
            var at = pointer + "/" + key;
            switch (key)
            {
                case "and" or "or":
                {
                    var list = value as JsonArray ?? (value is JsonObject single ? new JsonArray(single.DeepClone()) : null)
                        ?? throw NotFilterable(at, $"'{key}' takes a list of conditions", types);
                    var parts = list.Select((item, i) => item is JsonObject o ? ParseObject(o, types, $"{at}/{i}", depth + 1)
                        : throw NotFilterable($"{at}/{i}", $"each item of '{key}' is an object of conditions", types)).ToList();
                    items.Add(key == "and" ? new AllOf(parts) : new AnyOf(parts));
                    break;
                }
                case "not":
                    items.Add(new NotPredicate(value is JsonObject inner ? ParseObject(inner, types, at, depth + 1) : throw NotFilterable(at, "'not' takes an object of conditions", types)));
                    break;
                default:
                {
                    var field = ResolveFilterField(key, types, at);
                    if (value is JsonObject operators && !IsReferenceObject(field, operators))
                    {
                        foreach (var (op, operand) in operators)
                        {
                            items.Add(Compare(field, op, operand, at + "/" + op, types));
                        }
                    }
                    else
                    {
                        items.Add(Compare(field, "eq", value, at, types));
                    }
                    break;
                }
            }
        }
        return items.Count == 1 ? items[0] : new AllOf(items);
    }

    private static bool IsReferenceObject(QueryField field, JsonObject value) => field.Content?.Kind is FieldKind.Ref && value.ContainsKey("id");

    private static QueryField ResolveFilterField(string key, IReadOnlyList<ContentTypeSchema> types, string pointer)
    {
        var content = ContentField(key, types);
        if (content is not null)
        {
            if (!content.Value.All)
            {
                throw NotFilterable(pointer, $"'{key}' isn't a field of every queried type", types);
            }
            if (!content.Value.Field.Manifest.Filterable)
            {
                throw NotFilterable(pointer, $"'{key}' isn't [Filterable]", types);
            }
            return new QueryField(key, null, content.Value.Field) { AppliedKeysByType = AppliedKeysByType(key, types) };
        }
        if (SystemFilterable.Contains(key))
        {
            return new QueryField(key, Enum.Parse<SystemField>(key, ignoreCase: true), null);
        }
        throw NotFilterable(pointer, types.Count == 0 && !SystemFilterable.Contains(key)
            ? $"'{key}' isn't a system field, and content fields need a type (type=…)"
            : $"'{key}' isn't a field you can filter on", types);
    }

    /// <summary>
    /// The field a count goes by: <c>[Filterable]</c> in every queried type, and of a kind whose values make groups
    /// (<see cref="CountableFields"/>: references, enums, booleans, and lists, except of points).
    /// </summary>
    public static QueryField ParseCountBy(string? by, IReadOnlyList<ContentTypeSchema> types)
    {
        static bool Groups(FieldSchema f) => CountableFields.Contains(f.Manifest.Filterable, f.Manifest.Kind, f.Manifest.Item?.Kind);
        bool SameItems(FieldSchema f) => types.All(t => t.FindField(f.Key)?.Item?.Kind == f.Item?.Kind);
        var allowed = types.Count == 0 ? [] : types[0].Fields.Where(f => Groups(f) && SameItems(f) && ContentField(f.Key, types) is { All: true }).Select(f => f.Key).Order(StringComparer.Ordinal).ToList();
        var hint = allowed.Count == 0 ? "None of these types' fields can be counted by: mark a reference, list, enum or boolean field [Filterable]." : $"Fields to count by here: {string.Join(", ", allowed)}.";
        if (string.IsNullOrWhiteSpace(by))
        {
            throw Fail.Usage(UsageReason.BadInput, "Counting needs by: the field whose values are counted.", hint, [new ProblemError("/by", "badInput", "missing")]);
        }
        var content = ContentField(by, types);
        var why = content is not { } found ? $"'{by}' isn't a content field of these types"
            : !found.All || !SameItems(found.Field) ? $"'{by}' isn't the same kind of field in every queried type"
            : !found.Field.Manifest.Filterable ? $"'{by}' isn't [Filterable]"
            : CountableFields.IsListOfPoints(found.Field.Manifest.Kind, found.Field.Manifest.Item?.Kind) ? $"'{by}' is a list of points"
            : !Groups(found.Field) ? $"'{by}' isn't a reference, list, enum or boolean field"
            : null;
        return why is null ? new QueryField(by, null, content!.Value.Field) { AppliedKeysByType = AppliedKeysByType(by, types) }
            : throw Fail.Usage(UsageReason.NotFilterable, $"Entries can't be counted by that field: {why}.", hint, [new ProblemError("/by", "notFilterable", by)]);
    }

    /// <summary>A field of the same kind that every queried type marks <c>[Sortable]</c>; visibility or filterability may differ.</summary>
    private static bool SortableInEvery(FieldSchema field, IReadOnlyList<ContentTypeSchema> types) =>
        types.All(t => t.FindField(field.Key) is { Manifest.Sortable: true } other && other.Kind == field.Kind);

    private static (FieldSchema Field, bool All)? ContentField(string key, IReadOnlyList<ContentTypeSchema> types)
    {
        var found = types.Select(t => t.FindField(key)).ToList();
        var first = found.FirstOrDefault(f => f is not null);
        return first is null ? null : (first, found.All(f => f is not null && f.Kind == first.Kind && f.Manifest.Filterable == first.Manifest.Filterable && f.Manifest.Sortable == first.Manifest.Sortable));
    }

    /// <summary>The per-type applied keys of a field when they differ between the queried types; null when all agree.</summary>
    private static IReadOnlyDictionary<string, string>? AppliedKeysByType(string key, IReadOnlyList<ContentTypeSchema> types)
    {
        Dictionary<string, string>? keys = null;
        var first = types[0].FindField(key)!.AppliedKey;
        for (var i = 0; i < types.Count; i++)
        {
            var applied = types[i].FindField(key)!.AppliedKey;
            if (keys is null && applied != first)
            {
                keys = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var before = 0; before < i; before++)
                {
                    keys[types[before].Key] = first;
                }
            }
            if (keys is not null)
            {
                keys[types[i].Key] = applied;
            }
        }
        return keys;
    }

    private static readonly string[] ScalarOperators = ["eq", "ne", "in", "nin", "gt", "gte", "lt", "lte", "exists"];

    /// <summary>The operators a field takes.</summary>
    public static IReadOnlyList<string> OperatorsOf(QueryField field) => field.System switch
    {
        SystemField.Id or SystemField.Type or SystemField.Locale => ["eq", "ne", "in", "nin"],
        SystemField.Parent => ["eq", "ne", "in", "nin", "exists"],
        SystemField.Ancestor => ["eq"],
        SystemField.Folder => [],
        SystemField.PublishedAt or SystemField.UpdatedAt or SystemField.CreatedAt or SystemField.FirstPublishedAt => ["eq", "ne", "gt", "gte", "lt", "lte"],
        SystemField.Title => [],
        _ => field.Content!.Kind switch
        {
            FieldKind.Text or FieldKind.Slug => [.. ScalarOperators, "startsWith", "containsText", "match"],
            FieldKind.Decimal => ["eq", "ne", "in", "nin", "exists"],
            FieldKind.Number or FieldKind.Date or FieldKind.Time or FieldKind.Instant or FieldKind.Enum => ScalarOperators,
            FieldKind.Boolean => ["eq", "ne", "exists"],
            FieldKind.Ref or FieldKind.Asset => ["eq", "ne", "in", "nin", "exists"],
            FieldKind.Refs or FieldKind.List => ["contains", "exists"],
            _ => [],
        },
    };

    private static Comparison Compare(QueryField field, string op, JsonNode? operand, string pointer, IReadOnlyList<ContentTypeSchema> types)
    {
        if (field.System == SystemField.Folder)
        {
            throw Fail.Usage(UsageReason.NotSupported, "Filtering on folder comes with the library's folders.", "Filter on parent or ancestor for tree pages.",
                [new ProblemError(pointer, "notSupported", "folder")]);
        }
        var allowed = OperatorsOf(field);
        if (!allowed.Contains(op))
        {
            throw Fail.Usage(UsageReason.NotFilterable, $"'{field.Name}' doesn't take the operator '{op}'.",
                allowed.Count == 0 ? $"'{field.Name}' can't be filtered on." : $"Its operators: {string.Join(", ", allowed)}.",
                [new ProblemError(pointer, "notFilterable", $"'{op}' isn't an operator of '{field.Name}'")]);
        }
        if (op == "exists")
        {
            var flag = operand switch
            {
                JsonValue v when v.TryGetValue<bool>(out var b) => b,
                JsonValue v when v.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed) => parsed,
                _ => throw BadValue(field, pointer, "exists takes true or false"),
            };
            return new Comparison(field, "exists", [JsonValue.Create(flag)]);
        }
        var raw = operand is JsonArray list ? list.ToList() : [operand];
        if (op is "in" or "nin" or "contains" && raw.Count == 1 && raw[0] is JsonValue textValue && textValue.TryGetValue<string>(out var csv) && csv.Contains(',', StringComparison.Ordinal))
        {
            raw = [.. csv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => (JsonNode?)JsonValue.Create(s))];
        }
        if (op is not ("in" or "nin" or "contains") && raw.Count != 1)
        {
            throw BadValue(field, pointer, $"'{op}' takes one value");
        }
        if (raw.Count is 0 or > 100)
        {
            throw BadValue(field, pointer, $"'{op}' takes 1 to 100 values");
        }
        if (op == "containsText")
        {
            if (raw[0] is not JsonValue given || !given.TryGetValue<string>(out var text))
            {
                throw BadValue(field, pointer, "a text");
            }
            if (text.Length == 0)
            {
                throw BadValue(field, pointer, "a non-empty text");
            }
            if (text.Length > QueryEngine.MaxSearchLength)
            {
                throw BadValue(field, pointer, $"at most {QueryEngine.MaxSearchLength} characters of text, as q is");
            }
        }
        if (op == "match" && raw[0] is JsonValue asked && asked.TryGetValue<string>(out var search) && search.Length > QueryEngine.MaxSearchLength)
        {
            throw BadValue(field, pointer, $"at most {QueryEngine.MaxSearchLength} characters of search text, as q is");
        }
        return new Comparison(field, op, [.. raw.Select(v => Coerce(field, v, pointer))]);
    }

    /// <summary>Types a value for comparison with what documents store (REST values arrive as strings).</summary>
    private static JsonNode? Coerce(QueryField field, JsonNode? value, string pointer)
    {
        var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (text?.Contains('\0', StringComparison.Ordinal) == true)
        {
            // Postgres text can't hold it, so nothing stored matches it.
            throw BadValue(field, pointer, "text without the NUL character (U+0000)");
        }
        if (field.System is { } system)
        {
            switch (system)
            {
                case SystemField.PublishedAt or SystemField.UpdatedAt or SystemField.CreatedAt or SystemField.FirstPublishedAt:
                    if (text is null || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant))
                    {
                        throw BadValue(field, pointer, "an instant (2027-03-01T09:30:00Z) or a date (2027-03-01)");
                    }
                    return JsonValue.Create(instant.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                case SystemField.Id or SystemField.Parent or SystemField.Ancestor:
                    return text is not null && Guid.TryParse(text, out var id) ? JsonValue.Create(id.ToString()) : throw BadValue(field, pointer, "an entry id");
                default:
                    return text is not null ? JsonValue.Create(text) : throw BadValue(field, pointer, "a string");
            }
        }
        var kind = field.Content!.Kind;
        switch (kind)
        {
            case FieldKind.Number:
                // Any JSON number: parsed JSON, or a value a caller built (GraphQL's coerced Int is a 32-bit integer).
                if (value is JsonValue n && n.GetValueKind() == System.Text.Json.JsonValueKind.Number)
                {
                    return FitsStorage(value.ToJsonString()) ? value.DeepClone()
                        : throw BadValue(field, pointer, $"a number with at most {MaxWholeDigits} digits before the decimal point and {MaxDecimals} after it");
                }
                return text is not null && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    ? JsonValue.Create(number)
                    : throw BadValue(field, pointer, "a number");
            case FieldKind.Boolean:
                if (value is JsonValue b && b.TryGetValue<bool>(out var flag))
                {
                    return JsonValue.Create(flag);
                }
                return text is not null && bool.TryParse(text, out var parsed) ? JsonValue.Create(parsed) : throw BadValue(field, pointer, "true or false");
            case FieldKind.Decimal:
                return text is not null && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec)
                    ? JsonValue.Create(dec.ToString(CultureInfo.InvariantCulture).Contains('.', StringComparison.Ordinal) ? dec.ToString(CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.') : dec.ToString(CultureInfo.InvariantCulture))
                    : value is JsonValue dv && dv.TryGetValue<decimal>(out var dd) ? JsonValue.Create(dd.ToString(CultureInfo.InvariantCulture)) : throw BadValue(field, pointer, "a decimal");
            case FieldKind.Ref or FieldKind.Refs or FieldKind.Asset:
            {
                var idText = text ?? (value is JsonObject reference && reference["id"] is JsonValue given && given.TryGetValue<string>(out var inner) ? inner : null);
                return idText is not null && Guid.TryParse(idText, out var refId) ? JsonValue.Create(refId.ToString()) : throw BadValue(field, pointer, "an entry id");
            }
            case FieldKind.Instant:
                // Stored instants are UTC in one format (FieldJson.FormatInstant), so values compare as stored.
                return text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                    ? JsonValue.Create(Serialization.FieldJson.FormatInstant(at)) : throw BadValue(field, pointer, "an instant (2027-03-01T09:30:00Z)");
            case FieldKind.Date:
                return text is not null && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? JsonValue.Create(text) : throw BadValue(field, pointer, "a date (2027-03-01)");
            case FieldKind.Enum:
                return text is not null && field.Content.EnumValues.Contains(text)
                    ? JsonValue.Create(text) : throw BadValue(field, pointer, $"one of {string.Join(", ", field.Content.EnumValues)}");
            case FieldKind.List when field.Content.Item is { } item:
                return Coerce(new QueryField(field.Name, null, item), value, pointer);
            case FieldKind.Text or FieldKind.Slug or FieldKind.Time when value is not null && text is null:
                // Storage reads these as strings; a null it compares itself.
                throw BadValue(field, pointer, "a string");
            default:
                return text is not null ? JsonValue.Create(text) : value?.DeepClone();
        }
    }

    /// <summary>The most digits Postgres's <c>numeric</c>, and so <c>jsonb</c>, holds on each side of the decimal point.</summary>
    private const int MaxWholeDigits = 131072, MaxDecimals = 16383;

    /// <summary>Whether Postgres can read a JSON number, judged by its digits and exponent as written: <c>1e400</c> fits, <c>1e131072</c> and <c>1e-16384</c> don't.</summary>
    private static bool FitsStorage(ReadOnlySpan<char> number)
    {
        number = number.TrimStart('-');
        var exponent = 0;
        if (number.IndexOfAny('e', 'E') is >= 0 and var e)
        {
            // Postgres also refuses an exponent this large on a zero.
            if (!int.TryParse(number[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) || exponent is > int.MaxValue / 2 or < -(int.MaxValue / 2))
            {
                return false;
            }
            number = number[..e];
        }
        var point = number.IndexOf('.');
        var whole = point < 0 ? number.Length : point;
        if (number.Length - whole - (point < 0 ? 0 : 1) - exponent > MaxDecimals)
        {
            return false;
        }
        // Counted from the first digit that isn't 0: 0.001e3 has one digit before the point.
        var first = number.IndexOfAnyExcept('0', '.');
        return first < 0 || whole - first + (first > whole ? 1 : 0) + exponent <= MaxWholeDigits;
    }

    /// <summary>
    /// Parses <c>sort</c> (<c>-publishedOn,title</c>): a name is a content field when that field is <c>[Sortable]</c> in
    /// every queried type; otherwise it is the system field of that name when there is one. Null or empty sorts newest
    /// published first.
    /// </summary>
    public static IReadOnlyList<SortKey> ParseSort(string? sort, IReadOnlyList<ContentTypeSchema> types)
    {
        if (string.IsNullOrWhiteSpace(sort))
        {
            return [new SortKey(new QueryField("publishedAt", SystemField.PublishedAt, null), true)];
        }
        var keys = new List<SortKey>();
        foreach (var part in sort.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var descending = part.StartsWith('-');
            var name = part.TrimStart('-', '+');
            var content = ContentField(name, types);
            QueryField field;
            if (content is { } c && c.Field.Manifest.Sortable && SortableInEvery(c.Field, types) && c.Field.Kind is not (FieldKind.Decimal or FieldKind.Ref or FieldKind.Refs or FieldKind.List))
            {
                field = new QueryField(name, null, c.Field) { AppliedKeysByType = AppliedKeysByType(name, types) };
            }
            else if (SystemSortable.Contains(name))
            {
                field = new QueryField(name, Enum.Parse<SystemField>(name, ignoreCase: true), null);
            }
            else
            {
                var sortable = types.SelectMany(t => t.Fields.Where(f => f.Manifest.Sortable).Select(f => f.Key)).Distinct().Concat(SystemSortable).Order(StringComparer.Ordinal);
                throw Fail.Usage(UsageReason.NotSortable,
                    content is null ? $"'{name}' isn't a field you can sort on." : $"'{name}' isn't [Sortable]{(content.Value.All ? "" : " in every queried type")}.",
                    $"Sortable here: {string.Join(", ", sortable)}.", [new ProblemError("/sort", "notSortable", name)]);
            }
            if (keys.Any(k => k.Field.Name == name))
            {
                throw Fail.Usage(UsageReason.NotSortable, $"'{name}' is in the sort twice.", "Name each field once.", [new ProblemError("/sort", "notSortable", name)]);
            }
            keys.Add(new SortKey(field, descending));
        }
        if (keys.Count is 0 or > 4)
        {
            throw Fail.Usage(UsageReason.NotSortable, "sort takes 1 to 4 fields.", "Write sort=-publishedOn,title.", [new ProblemError("/sort", "notSortable", sort)]);
        }
        return keys;
    }

    /// <summary>Whether a cursor's value fits its sort key (a timestamp, any text, or a JSON value), so a decoded cursor never reaches SQL malformed.</summary>
    public static bool IsSortValue(SortKey key, string? value)
    {
        if (value is null)
        {
            return true;
        }
        switch (key.Field.System)
        {
            case SystemField.Title:
                return value is null || SortKeys.IsKey(value);
            case not null:
                return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _);
            case null when key.Field.Content is { SortsByKey: true }:
                return SortKeys.IsKey(value);
            default:
                try
                {
                    using var document = System.Text.Json.JsonDocument.Parse(value, StoredJson.Options);
                    return document.RootElement.ValueKind is not (System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array);
                }
                catch (System.Text.Json.JsonException)
                {
                    return false;
                }
        }
    }

    /// <summary>Whether a sort compares language sort keys (system <c>title</c> or a <c>[Sortable]</c> text field).</summary>
    public static bool UsesSortKeys(SortKey key) =>
        key.Field.System == SystemField.Title || key.Field.Content is { SortsByKey: true };

    private static ProblemException NotFilterable(string pointer, string message, IReadOnlyList<ContentTypeSchema> types)
    {
        var allowed = types.SelectMany(t => t.Fields.Where(f => f.Manifest.Filterable).Select(f => f.Key)).Distinct()
            .Concat(SystemFilterable.Where(f => f != "folder" && ContentField(f, types) is null))
            .Order(StringComparer.Ordinal);
        return Fail.Usage(UsageReason.NotFilterable, $"The where can't be applied: {message}.", $"Filterable here: {string.Join(", ", allowed)}.",
            [new ProblemError(pointer, "notFilterable", message)]);
    }

    private static ProblemException BadValue(QueryField field, string pointer, string expected) =>
        Fail.Usage(UsageReason.BadInput, $"The where value for '{field.Name}' must be {expected}.", null, [new ProblemError(pointer, "badInput", expected)]);
}

/// <summary>
/// A search hit's snippet (docs/spec/06-api.md#preview-stacks-batch-and-search): storage marks each match in the excerpt between two private-use
/// characters (removed from the text before it is excerpted, so a document can't fake a match); the Query API returns
/// the plain text with the matches as UTF-16 offsets, <c>{ "text", "matches": [{ "start", "end" }] }</c>.
/// </summary>
public static class SearchSnippets
{
    /// <summary>What storage writes before a match.</summary>
    public const char Start = '';

    /// <summary>What storage writes after a match.</summary>
    public const char Stop = '';

    /// <summary>The snippet as the Query API returns it.</summary>
    public static JsonObject ToJson(string marked)
    {
        ArgumentNullException.ThrowIfNull(marked);
        var text = new System.Text.StringBuilder(marked.Length);
        var matches = new JsonArray();
        var start = -1;
        foreach (var c in marked)
        {
            if (c == Start)
            {
                start = text.Length;
            }
            else if (c == Stop)
            {
                if (start >= 0 && text.Length > start)
                {
                    matches.Add((JsonNode)new JsonObject { ["start"] = start, ["end"] = text.Length });
                }
                start = -1;
            }
            else
            {
                text.Append(c);
            }
        }
        return new JsonObject { ["text"] = text.ToString(), ["matches"] = matches };
    }
}
