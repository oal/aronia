using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Reading;

/// <summary>A page of search results, best match first.</summary>
/// <param name="Items">The hits.</param>
/// <param name="Next">What <see cref="SiteSearch{T}.After"/> takes to read the next page of the same search, or null on the last one.</param>
public sealed record SearchPage<T>(IReadOnlyList<SearchHit<T>> Items, string? Next) where T : class;

/// <summary>A search result: the entry, and with <see cref="SiteSearch{T}.WithSnippets"/> what matched in it.</summary>
public sealed class SearchHit<T> where T : class
{
    internal SearchHit(EntryRead<T> entry, JsonObject? snippet)
    {
        Entry = entry;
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

    public EntryRead<T> Entry { get; }

    /// <summary>An excerpt of the entry's searchable text around the matches; null without snippets, or when it has no searchable text.</summary>
    public string? Snippet { get; }

    /// <summary>Where the matches are in <see cref="Snippet"/>: <c>hit.Snippet[match]</c>.</summary>
    public IReadOnlyList<Range> Matches { get; } = [];

    /// <summary>The heading above the first match, when it is in a rich text field below a heading: where on the page to link to.</summary>
    public SnippetSection? Section { get; }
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
/// Query API's <c>search</c> (docs/spec/06-api.md#search): <c>q</c> in web-search syntax (words, <c>"phrases"</c>,
/// <c>or</c>, <c>-word</c>), ranked by the title and the <c>[Searchable]</c> fields. Make one per read; it isn't safe to share.
/// </summary>
public sealed class SiteSearch<T> where T : class
{
    private readonly SiteReader _reader;
    private readonly IReadOnlyList<ContentTypeSchema> _types;
    private readonly string _text;
    private readonly List<IReadOnlyList<string>> _include = [];
    private bool _prefix;
    private bool _snippets;
    private int? _limit;
    private string? _cursor;

    internal SiteSearch(SiteReader reader, IReadOnlyList<ContentTypeSchema> types, string text)
    {
        _reader = reader;
        _types = types;
        _text = text;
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

    /// <summary>Reads from where an earlier page ended: its <see cref="SearchPage{T}.Next"/>; null or empty reads the first page.</summary>
    public SiteSearch<T> After(string? cursor)
    {
        _cursor = string.IsNullOrEmpty(cursor) ? null : cursor;
        return this;
    }

    /// <summary>Reads the hits.</summary>
    public async Task<IReadOnlyList<SearchHit<T>>> ToListAsync(CancellationToken cancellationToken = default) =>
        (await ToPageAsync(cancellationToken).ConfigureAwait(false)).Items;

    /// <summary>
    /// Reads the hits, and where the next page starts. Text that isn't a query (empty, or longer than 256 characters) is
    /// refused with the engine's <c>usage</c> problem.
    /// </summary>
    public async Task<SearchPage<T>> ToPageAsync(CancellationToken cancellationToken = default)
    {
        // A type a pending schema plan hasn't made yet has nothing to find.
        var keys = _types.Select(t => _reader.Model.ReadKey(t)).OfType<string>().ToList();
        if (keys.Count == 0)
        {
            _reader.TrackList(_types);
            return new SearchPage<T>([], null);
        }
        var request = new SearchRequest
        {
            Q = _text,
            Type = string.Join(",", keys),
            Prefix = _prefix,
            Snippet = _snippets,
            Limit = _limit,
            Cursor = _cursor,
        };
        try
        {
            return await _reader.SearchAsync<T>(request, _types, _include, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reader.TrackList(_types);
        }
    }
}
