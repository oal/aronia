using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Aronia.Plans;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Reading;

/// <summary>A page of search results, best match first.</summary>
/// <param name="Items">The hits.</param>
/// <param name="Next">What <see cref="SiteSearch{T}.After"/> takes to read the next page of the same search, or null on the last one.</param>
public sealed record SearchPage<T>(IReadOnlyList<SearchHit<T>> Items, string? Next) where T : class
{
    /// <summary>The number of hits a reader can page through, with <see cref="SiteSearch{T}.WithTotal"/>; null without it.</summary>
    public int? Total { get; init; }

    /// <summary>What <see cref="Total"/> counts, with <see cref="SiteSearch{T}.WithTotal"/>; null without it.</summary>
    public SearchTotalKind? TotalKind { get; init; }
}

/// <summary>A page of a projected search's results (<see cref="SiteSearch{T}.Select{TResult}"/>), best match first.</summary>
/// <param name="Items">The hits.</param>
/// <param name="Next">What <see cref="SiteSearch{T, TResult}.After"/> takes to read the next page of the same search, or null on the last one.</param>
public sealed record SearchValuePage<TResult>(IReadOnlyList<SearchValue<TResult>> Items, string? Next)
{
    /// <summary>The number of hits a reader can page through, with <see cref="SiteSearch{T, TResult}.WithTotal"/>; null without it.</summary>
    public int? Total { get; init; }

    /// <summary>What <see cref="Total"/> counts, with <see cref="SiteSearch{T, TResult}.WithTotal"/>; null without it.</summary>
    public SearchTotalKind? TotalKind { get; init; }
}

/// <summary>What matched in a search result, with <see cref="SiteSearch{T}.WithSnippets"/>.</summary>
public abstract class SearchMatch
{
    private protected SearchMatch(JsonObject document)
    {
        var snippet = document["meta"]?["snippet"] as JsonObject;
        if (snippet is null)
        {
            return;
        }
        Snippet = (string?)snippet["text"];
        Matches = [.. (snippet["matches"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new Range((int)m["start"]!, (int)m["end"]!))];
        if (snippet["section"] is JsonObject section)
        {
            Section = new SnippetSection((string)section["field"]!, (int)section["index"]!, (string)section["heading"]!, (int)section["level"]!, (string?)section["id"]);
        }
    }

    /// <summary>An excerpt of the entry's searchable text around the matches; null without snippets, or when it has no searchable text.</summary>
    public string? Snippet { get; }

    /// <summary>Where the matches are in <see cref="Snippet"/>: <c>hit.Snippet[match]</c>.</summary>
    public IReadOnlyList<Range> Matches { get; } = [];

    /// <summary>The heading above the first match, when it is in a rich text field below a heading: where on the page to link to.</summary>
    public SnippetSection? Section { get; }
}

/// <summary>A search result: the entry, and with <see cref="SiteSearch{T}.WithSnippets"/> what matched in it.</summary>
public sealed class SearchHit<T> : SearchMatch where T : class
{
    internal SearchHit(EntryRead<T> entry) : base(entry.Document) => Entry = entry;

    public EntryRead<T> Entry { get; }
}

/// <summary>A projected search's result (<see cref="SiteSearch{T}.Select{TResult}"/>): what the selector made of the entry, and with snippets what matched in it.</summary>
public sealed class SearchValue<TResult> : SearchMatch
{
    internal SearchValue(EntryValue<TResult> entry) : base(entry.Document) => Entry = entry;

    /// <summary>The entry's title, URL and the like, and the selector's <see cref="EntryValue{TResult}.Value"/>.</summary>
    public EntryValue<TResult> Entry { get; }
}

/// <summary>Where a snippet's first match is: under a heading of a rich text field.</summary>
/// <param name="Field">The rich text field's key.</param>
/// <param name="Index">The heading's position among the field's top-level headings, 0 first.</param>
/// <param name="Heading">The heading's text.</param>
/// <param name="Level">The heading's level, 1 to 6.</param>
/// <param name="Id">The heading's own anchor (its <c>attrs.id</c>), when it names one; a renderer uses it before one made from the text.</param>
public sealed record SnippetSection(string Field, int Index, string Heading, int Level, string? Id = null);

/// <summary>
/// A full-text search of a site's entries of a type (or of every type with an interface) in the reader's locale, as the
/// Query API's <c>search</c> (docs/spec/06-api.md#preview-stacks-batch-and-search): <c>q</c> in web-search syntax (words, <c>"phrases"</c>,
/// <c>or</c>, <c>-word</c>), ranked by the title and the <c>[Searchable]</c> fields. Make one per read; it isn't safe to share.
/// </summary>
public sealed class SiteSearch<T> where T : class
{
    private readonly SiteReader _reader;
    private readonly IReadOnlyList<ContentTypeSchema> _types;
    private readonly string _text;
    private readonly TypedWhere _where;
    private readonly List<IReadOnlyList<string>> _include = [];
    private bool _prefix;
    private bool _snippets;
    private int? _limit;
    private int? _offset;
    private string? _cursor;
    private bool _total;

    internal SiteSearch(SiteReader reader, IReadOnlyList<ContentTypeSchema> types, string text)
    {
        _reader = reader;
        _types = types;
        _text = text;
        _where = new TypedWhere(reader, types);
    }

    /// <summary>Hits whose field is the value; null finds those without one.</summary>
    public SiteSearch<T> Where<TValue>(Expression<Func<T, TValue>> field, TValue value) => Where(field, Is.EqualTo, value);

    /// <summary>Hits whose field compares with the value: <c>.Where(a =&gt; a.PublishedOn, Is.AtLeast, from)</c>.</summary>
    public SiteSearch<T> Where<TValue>(Expression<Func<T, TValue>> field, Is comparison, TValue value)
    {
        _where.Add(PlanValues.KeyOf(field), false, comparison, value);
        return this;
    }

    /// <summary>Hits whose system field is the value: <c>.Where("parent", id)</c>.</summary>
    public SiteSearch<T> Where(string systemField, object value) => Where(systemField, Is.EqualTo, value);

    /// <summary>Hits whose system field compares with the value: <c>.Where("publishedAt", Is.AtLeast, from)</c>.</summary>
    public SiteSearch<T> Where(string systemField, Is comparison, object value)
    {
        ArgumentException.ThrowIfNullOrEmpty(systemField);
        ArgumentNullException.ThrowIfNull(value);
        _where.Add(systemField, true, comparison, value);
        return this;
    }

    /// <summary>Hits whose field is one of the values (at most 100).</summary>
    public SiteSearch<T> WhereIn<TValue>(Expression<Func<T, TValue>> field, params IEnumerable<TValue> values)
    {
        _where.Add(PlanValues.KeyOf(field), false, "in", values);
        return this;
    }

    /// <summary>Hits whose <c>id</c> or <c>parent</c> is one of the ids (at most 100): <c>.WhereIn("id", ids)</c>.</summary>
    public SiteSearch<T> WhereIn(string systemField, params IEnumerable<Guid> ids)
    {
        _where.Add(SystemIn(systemField, "id", "parent"), true, "in", ids);
        return this;
    }

    /// <summary>Hits whose <c>type</c> or <c>locale</c> is one of the values: <c>.WhereIn("locale", "nb", "nn")</c>.</summary>
    public SiteSearch<T> WhereIn(string systemField, params IEnumerable<string> values)
    {
        _where.Add(SystemIn(systemField, "type", "locale"), true, "in", values);
        return this;
    }

    private static string SystemIn(string systemField, params string[] allowed)
    {
        ArgumentException.ThrowIfNullOrEmpty(systemField);
        return allowed.Contains(systemField, StringComparer.Ordinal) ? systemField
            : throw new ArgumentException($"This WhereIn takes the system field {string.Join(" or ", allowed)}; a content field is named with a lambda.", nameof(systemField));
    }

    /// <summary>Hits whose list holds every one of the values: <c>.WhereContains(a =&gt; a.Tags, tag)</c>.</summary>
    public SiteSearch<T> WhereContains<TItem>(Expression<Func<T, IEnumerable<TItem>>> field, params IEnumerable<TItem> values)
    {
        _where.Add(PlanValues.KeyOf(field), false, "contains", values);
        return this;
    }

    /// <summary>Hits whose field has a value, or with <paramref name="exists"/> false, none.</summary>
    public SiteSearch<T> WhereExists<TValue>(Expression<Func<T, TValue>> field, bool exists = true)
    {
        _where.Exists(PlanValues.KeyOf(field), false, exists);
        return this;
    }

    /// <summary>Search as you type: the last word, when the text doesn't end in a space, also finds the words it begins.</summary>
    public SiteSearch<T> AsYouType()
    {
        _prefix = true;
        return this;
    }

    /// <summary>Each hit carries an excerpt of its searchable text with the matches, and the heading above the first one.</summary>
    public SiteSearch<T> WithSnippets()
    {
        _snippets = true;
        return this;
    }

    /// <summary>Reads a reference of every hit whole, as <see cref="SiteQuery{T}.Include"/>.</summary>
    public SiteSearch<T> Include(params string[] path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _include.Add([.. path]);
        return this;
    }

    /// <summary>How many hits to read: 1 to 50. Without it, 20.</summary>
    public SiteSearch<T> Take(int count)
    {
        _limit = count;
        return this;
    }

    /// <summary>
    /// How many ranked hits to skip before the page (default 0), for numbered pages with <see cref="Take"/>: at most the Query API's
    /// largest offset (10 000, <c>Aronia:Query:MaxOffset</c>). Not with <see cref="After"/>: the engine refuses both together.
    /// </summary>
    public SiteSearch<T> Skip(int count)
    {
        _offset = count;
        return this;
    }

    /// <summary>
    /// Counts the hits a reader can page through into <see cref="SearchPage{T}.Total"/> and their kind into
    /// <see cref="SearchPage{T}.TotalKind"/> (the Query API's <c>count=exact</c>: one more query for full text).
    /// </summary>
    public SiteSearch<T> WithTotal()
    {
        _total = true;
        return this;
    }

    /// <summary>Reads from where an earlier page ended: its <see cref="SearchPage{T}.Next"/>; null or empty reads the first page.</summary>
    public SiteSearch<T> After(string? cursor)
    {
        _cursor = string.IsNullOrEmpty(cursor) ? null : cursor;
        return this;
    }

    /// <summary>
    /// Projects each hit to only the members the selector touches, as <see cref="SiteQuery{T}.Select{TResult}"/> does a list's
    /// entries: <c>.Select(d =&gt; new { d.Summary })</c>. A result list shows a title, a URL and a snippet, which every hit has whatever
    /// is selected, so this leaves the hits' long texts unread. Matching, ranking and snippets still go by the whole document.
    /// </summary>
    public SiteSearch<T, TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new SiteSearch<T, TResult>(this, _reader.Model.Projection<T, TResult>(selector, _types));
    }

    /// <summary>Reads the hits.</summary>
    public async Task<IReadOnlyList<SearchHit<T>>> ToListAsync(CancellationToken cancellationToken = default) =>
        (await ToPageAsync(cancellationToken).ConfigureAwait(false)).Items;

    /// <summary>
    /// Reads the hits, and where the next page starts. Text that isn't a query (empty, or longer than 256 characters) is
    /// refused with the engine's <c>usage</c> problem.
    /// </summary>
    public Task<SearchPage<T>> ToPageAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(request => _reader.SearchAsync<T>(request, _types, _include, cancellationToken),
            new SearchPage<T>([], null) { Total = _total ? 0 : null, TotalKind = _total ? SearchTotalKind.Exact : null });

    internal Task<SearchValuePage<TResult>> ProjectedPageAsync<TResult>(TypedProjection<T, TResult> projection, CancellationToken cancellationToken) =>
        ReadAsync(request => _reader.SearchProjectedAsync(request, _types, _include, projection, cancellationToken),
            new SearchValuePage<TResult>([], null) { Total = _total ? 0 : null, TotalKind = _total ? SearchTotalKind.Exact : null });

    private async Task<TPage> ReadAsync<TPage>(Func<SearchRequest, Task<TPage>> read, TPage nothing)
    {
        // A type a pending schema plan hasn't made yet has nothing to find.
        var keys = _types.Select(t => _reader.Model.ReadKey(t)).OfType<string>().ToList();
        if (keys.Count == 0)
        {
            _reader.TrackList(_types);
            return nothing;
        }
        var request = new SearchRequest
        {
            Q = _text,
            Type = string.Join(",", keys),
            Where = _where.WhereOf(),
            Prefix = _prefix,
            Snippet = _snippets,
            Limit = _limit,
            Offset = _offset,
            Cursor = _cursor,
            Count = _total,
        };
        try
        {
            return await read(request).ConfigureAwait(false);
        }
        finally
        {
            _reader.TrackList(_types);
        }
    }
}

/// <summary>
/// A search projected by a selector (<see cref="SiteSearch{T}.Select{TResult}"/>): the same search, options and paging, returning
/// <see cref="SearchValue{TResult}"/>s with the cut document and the selector's value.
/// </summary>
public sealed class SiteSearch<T, TResult> where T : class
{
    private readonly SiteSearch<T> _search;
    private readonly TypedProjection<T, TResult> _projection;

    internal SiteSearch(SiteSearch<T> search, TypedProjection<T, TResult> projection)
    {
        _search = search;
        _projection = projection;
    }

    /// <summary>Hits whose field is the value; null finds those without one.</summary>
    public SiteSearch<T, TResult> Where<TValue>(Expression<Func<T, TValue>> field, TValue value)
    {
        _search.Where(field, value);
        return this;
    }

    /// <summary>Hits whose field compares with the value: <c>.Where(a =&gt; a.PublishedOn, Is.AtLeast, from)</c>.</summary>
    public SiteSearch<T, TResult> Where<TValue>(Expression<Func<T, TValue>> field, Is comparison, TValue value)
    {
        _search.Where(field, comparison, value);
        return this;
    }

    /// <summary>Hits whose system field is the value: <c>.Where("parent", id)</c>.</summary>
    public SiteSearch<T, TResult> Where(string systemField, object value)
    {
        _search.Where(systemField, value);
        return this;
    }

    /// <summary>Hits whose system field compares with the value: <c>.Where("publishedAt", Is.AtLeast, from)</c>.</summary>
    public SiteSearch<T, TResult> Where(string systemField, Is comparison, object value)
    {
        _search.Where(systemField, comparison, value);
        return this;
    }

    /// <summary>Hits whose field is one of the values (at most 100).</summary>
    public SiteSearch<T, TResult> WhereIn<TValue>(Expression<Func<T, TValue>> field, params IEnumerable<TValue> values)
    {
        _search.WhereIn(field, values);
        return this;
    }

    /// <summary>Hits whose <c>id</c> or <c>parent</c> is one of the ids (at most 100).</summary>
    public SiteSearch<T, TResult> WhereIn(string systemField, params IEnumerable<Guid> ids)
    {
        _search.WhereIn(systemField, ids);
        return this;
    }

    /// <summary>Hits whose <c>type</c> or <c>locale</c> is one of the values.</summary>
    public SiteSearch<T, TResult> WhereIn(string systemField, params IEnumerable<string> values)
    {
        _search.WhereIn(systemField, values);
        return this;
    }

    /// <summary>Hits whose list holds every one of the values: <c>.WhereContains(a =&gt; a.Tags, tag)</c>.</summary>
    public SiteSearch<T, TResult> WhereContains<TItem>(Expression<Func<T, IEnumerable<TItem>>> field, params IEnumerable<TItem> values)
    {
        _search.WhereContains(field, values);
        return this;
    }

    /// <summary>Hits whose field has a value, or with <paramref name="exists"/> false, none.</summary>
    public SiteSearch<T, TResult> WhereExists<TValue>(Expression<Func<T, TValue>> field, bool exists = true)
    {
        _search.WhereExists(field, exists);
        return this;
    }

    /// <summary>Search as you type, as <see cref="SiteSearch{T}.AsYouType"/>.</summary>
    public SiteSearch<T, TResult> AsYouType()
    {
        _search.AsYouType();
        return this;
    }

    /// <summary>Each hit carries an excerpt of its searchable text, as <see cref="SiteSearch{T}.WithSnippets"/>: of all of it, whatever is selected.</summary>
    public SiteSearch<T, TResult> WithSnippets()
    {
        _search.WithSnippets();
        return this;
    }

    /// <summary>Reads a reference whole too, even when the selector didn't name it, as <see cref="SiteQuery{T, TResult}.Include"/>.</summary>
    public SiteSearch<T, TResult> Include(params string[] path)
    {
        _search.Include(path);
        return this;
    }

    /// <summary>How many hits to read: 1 to 50. Without it, 20.</summary>
    public SiteSearch<T, TResult> Take(int count)
    {
        _search.Take(count);
        return this;
    }

    /// <summary>How many ranked hits to skip before the page, as <see cref="SiteSearch{T}.Skip"/>.</summary>
    public SiteSearch<T, TResult> Skip(int count)
    {
        _search.Skip(count);
        return this;
    }

    /// <summary>Counts the hits into <see cref="SearchValuePage{TResult}.Total"/> and their kind, as <see cref="SiteSearch{T}.WithTotal"/>.</summary>
    public SiteSearch<T, TResult> WithTotal()
    {
        _search.WithTotal();
        return this;
    }

    /// <summary>Reads from where an earlier page ended: its <see cref="SearchValuePage{TResult}.Next"/>; null or empty reads the first page.</summary>
    public SiteSearch<T, TResult> After(string? cursor)
    {
        _search.After(cursor);
        return this;
    }

    /// <summary>Reads the projected hits.</summary>
    public async Task<IReadOnlyList<SearchValue<TResult>>> ToListAsync(CancellationToken cancellationToken = default) =>
        (await ToPageAsync(cancellationToken).ConfigureAwait(false)).Items;

    /// <summary>Reads the projected hits, and where the next page starts, as <see cref="SiteSearch{T}.ToPageAsync"/>.</summary>
    public Task<SearchValuePage<TResult>> ToPageAsync(CancellationToken cancellationToken = default) => _search.ProjectedPageAsync(_projection, cancellationToken);
}
