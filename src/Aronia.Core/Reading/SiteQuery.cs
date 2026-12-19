using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Aronia.Plans;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Reading;

/// <summary>How a query compares a field with a value: the Query API's operators that take one.</summary>
public enum Is
{
    /// <summary><c>eq</c>.</summary>
    EqualTo,

    /// <summary><c>ne</c>: another value, or none.</summary>
    NotEqualTo,

    /// <summary><c>gt</c>.</summary>
    GreaterThan,

    /// <summary><c>gte</c>.</summary>
    AtLeast,

    /// <summary><c>lt</c>.</summary>
    LessThan,

    /// <summary><c>lte</c>.</summary>
    AtMost,

    /// <summary><c>startsWith</c>, for text.</summary>
    StartingWith,
}

/// <summary>A page of a list.</summary>
/// <param name="Items">The entries.</param>
/// <param name="Next">
/// What <see cref="SiteQuery{T}.After"/> takes to read the page that follows with the same query, or null on the last one.
/// It is safe in a URL's query string (escaped), and only good for the same filters, sort, site and locale.
/// </param>
public sealed record EntryPage<T>(IReadOnlyList<EntryRead<T>> Items, string? Next) where T : class
{
    /// <summary>How many entries match the query on every page, with <see cref="SiteQuery{T}.WithTotal"/>; null without it.</summary>
    public int? Total { get; init; }
}

/// <summary>A page of a projected typed query: its values, and where the next page starts (see <see cref="EntryValue{TResult}"/>).</summary>
/// <param name="Items">The entries, each with the selector's value and the cut document.</param>
/// <param name="Next">
/// What a projected query's <c>After</c> takes to read the page that follows with the same query, or null on the last one.
/// </param>
public sealed record EntryValuePage<TResult>(IReadOnlyList<EntryValue<TResult>> Items, string? Next)
{
    /// <summary>How many entries match the query on every page, with <see cref="SiteQuery{T}.WithTotal"/>; null without it.</summary>
    public int? Total { get; init; }
}

/// <summary>How many entries have a value.</summary>
/// <param name="Value">The value: for a reference, one with the target's <see cref="Ref{T}.Title"/> and <see cref="Ref{T}.Url"/>.</param>
/// <param name="Count">How many of the query's entries have it.</param>
public sealed record ValueCount<TValue>(TValue Value, int Count);

/// <summary>What <c>CountByAsync</c> reads.</summary>
/// <param name="Items">The values, the largest counts first.</param>
/// <param name="More">Whether there are values beyond the limit, with counts no larger than the last one's.</param>
public sealed record ValueCounts<TValue>(IReadOnlyList<ValueCount<TValue>> Items, bool More);

/// <summary>
/// A list of a site's entries. It says no more than the query engine can do: filters on <c>[Filterable]</c> fields, sorts
/// on <c>[Sortable]</c> ones, each field with its kind's operators, and the engine's limits; anything else is refused with
/// the engine's own <c>usage</c> problem when the list is read (and reported at build time, as ARN0038, where a lambda
/// or a constant names the field). Every filter has to hold. Fields the system keeps
/// (<c>parent</c>, <c>ancestor</c>, <c>publishedAt</c>, <c>updatedAt</c>, …) are named by their key. Make one per read;
/// it isn't safe to share.
/// </summary>
public sealed class SiteQuery<T> where T : class
{
    private readonly SiteReader _reader;
    private readonly IReadOnlyList<ContentTypeSchema> _types;
    private readonly List<(string Key, bool System, string Operator, JsonNode? Operand)> _where = [];
    private readonly List<(string Key, bool System, bool Descending)> _sort = [];
    private readonly List<IReadOnlyList<string>> _include = [];
    private int? _limit;
    private string? _cursor;
    private bool _total;

    internal SiteQuery(SiteReader reader, IReadOnlyList<ContentTypeSchema> types)
    {
        _reader = reader;
        _types = types;
    }

    /// <summary>Entries whose field is the value; null finds those without one.</summary>
    public SiteQuery<T> Where<TValue>(Expression<Func<T, TValue>> field, TValue value) => Where(field, Is.EqualTo, value);

    /// <summary>Entries whose field compares with the value: <c>.Where(a =&gt; a.PublishedOn, Is.AtLeast, from)</c>.</summary>
    public SiteQuery<T> Where<TValue>(Expression<Func<T, TValue>> field, Is comparison, TValue value) => Add(PlanValues.KeyOf(field), false, comparison, value);

    /// <summary>Entries whose system field is the value: <c>.Where("parent", id)</c>.</summary>
    public SiteQuery<T> Where(string systemField, object value) => Where(systemField, Is.EqualTo, value);

    /// <summary>Entries whose system field compares with the value: <c>.Where("publishedAt", Is.AtLeast, from)</c>.</summary>
    public SiteQuery<T> Where(string systemField, Is comparison, object value)
    {
        ArgumentException.ThrowIfNullOrEmpty(systemField);
        ArgumentNullException.ThrowIfNull(value);
        return Add(systemField, true, comparison, value);
    }

    /// <summary>Entries whose field is one of the values (at most 100).</summary>
    public SiteQuery<T> WhereIn<TValue>(Expression<Func<T, TValue>> field, params IEnumerable<TValue> values) => Add(PlanValues.KeyOf(field), false, "in", values);

    /// <summary>Entries whose <c>id</c> or <c>parent</c> is one of the ids (at most 100): <c>.WhereIn("id", ids)</c>.</summary>
    public SiteQuery<T> WhereIn(string systemField, params IEnumerable<Guid> ids) => Add(SystemIn(systemField, "id", "parent"), true, "in", ids);

    /// <summary>Entries whose <c>type</c> or <c>locale</c> is one of the values: <c>.WhereIn("locale", "nb", "nn")</c>.</summary>
    public SiteQuery<T> WhereIn(string systemField, params IEnumerable<string> values) => Add(SystemIn(systemField, "type", "locale"), true, "in", values);

    private static string SystemIn(string systemField, params string[] allowed)
    {
        ArgumentException.ThrowIfNullOrEmpty(systemField);
        return allowed.Contains(systemField, StringComparer.Ordinal) ? systemField
            : throw new ArgumentException($"This WhereIn takes the system field {string.Join(" or ", allowed)}; a content field is named with a lambda.", nameof(systemField));
    }

    /// <summary>Entries whose list holds every one of the values: <c>.WhereContains(a =&gt; a.Tags, tag)</c>.</summary>
    public SiteQuery<T> WhereContains<TItem>(Expression<Func<T, IEnumerable<TItem>>> field, params IEnumerable<TItem> values) => Add(PlanValues.KeyOf(field), false, "contains", values);

    /// <summary>Entries whose field has a value, or with <paramref name="exists"/> false, none.</summary>
    public SiteQuery<T> WhereExists<TValue>(Expression<Func<T, TValue>> field, bool exists = true)
    {
        _where.Add((PlanValues.KeyOf(field), false, "exists", JsonValue.Create(exists)));
        return this;
    }

    /// <summary>Sorts by a field; a further call sorts entries with the same value (at most four). Without one, the newest published come first.</summary>
    public SiteQuery<T> OrderBy<TValue>(Expression<Func<T, TValue>> field) => Sort(PlanValues.KeyOf(field), false, false);

    /// <summary>Sorts by a field, highest or latest first, as <see cref="OrderBy{TValue}"/>.</summary>
    public SiteQuery<T> OrderByDescending<TValue>(Expression<Func<T, TValue>> field) => Sort(PlanValues.KeyOf(field), false, true);

    /// <summary>Sorts by a system field (<c>publishedAt</c>, <c>updatedAt</c>, <c>createdAt</c>, <c>firstPublishedAt</c>, <c>title</c>).</summary>
    public SiteQuery<T> OrderBy(string systemField) => Sort(systemField, true, false);

    /// <summary>Sorts by a system field, highest or latest first.</summary>
    public SiteQuery<T> OrderByDescending(string systemField) => Sort(systemField, true, true);

    /// <summary>
    /// Reads a reference of every entry whole: <c>.Include("Author", "Company")</c> reads the author and the author's
    /// company, as <see cref="IncludeAttribute"/> does on a template.
    /// </summary>
    public SiteQuery<T> Include(params string[] path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _include.Add([.. path]);
        return this;
    }

    /// <summary>How many entries to read: 1 to the Query API's largest page (500). Without it, its default page (50).</summary>
    public SiteQuery<T> Take(int count)
    {
        _limit = count;
        return this;
    }

    /// <summary>
    /// Counts every entry the query matches into <see cref="EntryPage{T}.Total"/>, for a list that says how many there are
    /// (the Query API's <c>count=exact</c>: one more query).
    /// </summary>
    public SiteQuery<T> WithTotal()
    {
        _total = true;
        return this;
    }

    /// <summary>
    /// Reads from where an earlier page ended: its <see cref="EntryPage{T}.Next"/>; null or empty reads the first page. A
    /// cursor of another query, or one that was changed, is refused with the engine's <c>badCursor</c> problem when the
    /// list is read.
    /// </summary>
    public SiteQuery<T> After(string? cursor)
    {
        _cursor = string.IsNullOrEmpty(cursor) ? null : cursor;
        return this;
    }

    /// <summary>
    /// Projects each entry to only the members the selector touches: <c>.Select(d =&gt; new { d.Summary, d.Heading })</c>
    /// returns <see cref="EntryValue{TResult}"/>s whose <see cref="EntryValue{TResult}.Document"/> is the cut document and
    /// whose <see cref="EntryValue{TResult}.Value"/> is the selector's value. References stay stubs unless the selector
    /// reads through <c>Entry</c> or <see cref="Include"/> asks for one whole. The selector may not pass the entry on or
    /// call a method on it; it may call methods of field values (<c>d.Body.ToPlainText()</c>). Filters and sorts still run
    /// on the whole document, so they needn't be selected.
    /// </summary>
    public SiteQuery<T, TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new SiteQuery<T, TResult>(this, _reader.Model.Projection<T, TResult>(selector, _types));
    }

    /// <summary>Reads the entries.</summary>
    public async Task<IReadOnlyList<EntryRead<T>>> ToListAsync(CancellationToken cancellationToken = default) =>
        (await ToPageAsync(cancellationToken).ConfigureAwait(false)).Items;

    /// <summary>Reads the entries, and where the next page starts.</summary>
    public async Task<EntryPage<T>> ToPageAsync(CancellationToken cancellationToken = default)
    {
        var types = Types();
        if (types.Count == 0)
        {
            _reader.TrackList(_types);
            return new EntryPage<T>([], null) { Total = _total ? 0 : null };
        }
        var request = Request(types);
        try
        {
            return await _reader.ListAsync<T>(request, _types, _include, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reader.TrackList(_types);
        }
    }

    internal async Task<EntryValuePage<TResult>> ProjectedPageAsync<TResult>(TypedProjection<T, TResult> projection, CancellationToken cancellationToken)
    {
        var types = Types();
        if (types.Count == 0)
        {
            _reader.TrackList(_types);
            return new EntryValuePage<TResult>([], null) { Total = _total ? 0 : null };
        }
        var request = Request(types);
        try
        {
            return await _reader.ListProjectedAsync<T, TResult>(request, _types, _include, projection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reader.TrackList(_types);
        }
    }

    private EntriesRequest Request(List<string> types) => new()
    {
        Type = string.Join(",", types),
        Where = WhereOf(),
        Sort = _sort.Count == 0 ? null : string.Join(",", _sort.Select(s => (s.Descending ? "-" : "") + Key(s.Key, s.System))),
        Limit = _limit,
        Cursor = _cursor,
        Count = _total,
    };

    /// <summary>
    /// How many of the query's entries have each target of a reference list, the largest counts first:
    /// <c>.CountByAsync(p =&gt; p.Tags)</c>, for a tag cloud or a menu with numbers. The filters hold; the sort, <see cref="Take"/>,
    /// <see cref="After"/> and <see cref="Include"/> don't count. Targets the reader can't see, or that aren't live in the
    /// locale, are left out. It reads every entry the query matches, in one query.
    /// </summary>
    /// <param name="field">A <c>[Filterable]</c> field.</param>
    /// <param name="limit">The most values: 1 to the Query API's largest page (500). Null reads its default page (50).</param>
    /// <param name="cancellationToken">Stops the read.</param>
    public Task<ValueCounts<Ref<TTarget>>> CountByAsync<TTarget>(Expression<Func<T, Refs<TTarget>>> field, int? limit = null, CancellationToken cancellationToken = default)
        where TTarget : IEntry => CountAsync(PlanValues.KeyOf(field), limit, ReadReference<TTarget>, cancellationToken);

    /// <summary>How many of the query's entries have each target of a reference, the largest counts first: <c>.CountByAsync(p =&gt; p.Category)</c>.</summary>
    /// <inheritdoc cref="CountByAsync{TTarget}(Expression{Func{T, Refs{TTarget}}}, int?, CancellationToken)"/>
    public Task<ValueCounts<Ref<TTarget>>> CountByAsync<TTarget>(Expression<Func<T, Ref<TTarget>?>> field, int? limit = null, CancellationToken cancellationToken = default)
        where TTarget : IEntry => CountAsync(PlanValues.KeyOf(field), limit, ReadReference<TTarget>, cancellationToken);

    /// <summary>How many of the query's entries have each item of a list, the largest counts first. An entry counts once per item.</summary>
    /// <inheritdoc cref="CountByAsync{TTarget}(Expression{Func{T, Refs{TTarget}}}, int?, CancellationToken)"/>
    public Task<ValueCounts<TItem>> CountByAsync<TItem>(Expression<Func<T, IReadOnlyList<TItem>>> field, int? limit = null, CancellationToken cancellationToken = default)
        where TItem : notnull => CountAsync(PlanValues.KeyOf(field), limit, ReadValue<TItem>, cancellationToken);

    /// <summary>How many of the query's entries have each value of an enum or boolean, the largest counts first.</summary>
    /// <inheritdoc cref="CountByAsync{TTarget}(Expression{Func{T, Refs{TTarget}}}, int?, CancellationToken)"/>
    public Task<ValueCounts<TValue>> CountByAsync<TValue>(Expression<Func<T, TValue>> field, int? limit = null, CancellationToken cancellationToken = default)
        where TValue : struct => CountAsync(PlanValues.KeyOf(field), limit, ReadValue<TValue>, cancellationToken);

    /// <summary>How many of the query's entries have each value of an optional enum or boolean, the largest counts first; those without one aren't counted.</summary>
    /// <inheritdoc cref="CountByAsync{TTarget}(Expression{Func{T, Refs{TTarget}}}, int?, CancellationToken)"/>
    public Task<ValueCounts<TValue>> CountByAsync<TValue>(Expression<Func<T, TValue?>> field, int? limit = null, CancellationToken cancellationToken = default)
        where TValue : struct => CountAsync(PlanValues.KeyOf(field), limit, ReadValue<TValue>, cancellationToken);

    private async Task<ValueCounts<TValue>> CountAsync<TValue>(string field, int? limit, Func<string, JsonNode, (bool Known, TValue Value)> read, CancellationToken cancellationToken)
        where TValue : notnull
    {
        try
        {
            // A field a pending schema plan hasn't made yet has no values to count.
            if (Types() is not { Count: > 0 } types || (_types.Any(t => t.FindField(field) is not null) && !_types.Any(t => t.FindField(field) is { } f && _reader.Model.ReadKey(t, f) is not null)))
            {
                return new ValueCounts<TValue>([], false);
            }
            var body = await _reader.CountsAsync(new CountsRequest { Type = string.Join(",", types), By = Key(field, false), Where = WhereOf(), Limit = limit }, cancellationToken).ConfigureAwait(false);
            var items = new List<ValueCount<TValue>>();
            foreach (var item in body["items"]!.AsArray())
            {
                // Content may still hold a member the code's enum no longer has: a typed read leaves it out.
                if (read(field, item!["value"]!) is (true, var value))
                {
                    items.Add(new ValueCount<TValue>(value, (int)(long)item["count"]!));
                }
            }
            return new ValueCounts<TValue>(items, (bool)body["more"]!);
        }
        finally
        {
            _reader.TrackList(_types);
        }
    }

    private (bool Known, Ref<TTarget> Value) ReadReference<TTarget>(string field, JsonNode value) where TTarget : IEntry => (true, _reader.Model.ReadStub<TTarget>(field, (JsonObject)value));

    private static (bool Known, TValue Value) ReadValue<TValue>(string field, JsonNode value) where TValue : notnull =>
        PlanValues.TryRead(value, out TValue? read) ? (true, read!) : (false, default!);

    /// <summary>The keys the engine reads the types by; none for a type a pending schema plan hasn't made yet, which has no entries to read.</summary>
    private List<string> Types() => [.. _types.Select(_reader.Model.ReadKey).OfType<string>()];

    private string Key(string key, bool system) =>
        system ? key : _types.Select(t => t.FindField(key) is { } f ? _reader.Model.ReadKey(t, f) : null).FirstOrDefault(k => k is not null) ?? key;

    private JsonObject? WhereOf()
    {
        var where = _where.Select(w => new JsonObject { [Key(w.Key, w.System)] = new JsonObject { [w.Operator] = w.Operand?.DeepClone() } }).ToList();
        return where.Count switch { 0 => null, 1 => where[0], _ => new JsonObject { ["and"] = new JsonArray([.. where]) } };
    }

    private SiteQuery<T> Add(string key, bool system, Is comparison, object? value)
    {
        if (value is null && comparison is Is.EqualTo or Is.NotEqualTo)
        {
            _where.Add((key, system, "exists", JsonValue.Create(comparison == Is.NotEqualTo)));
            return this;
        }
        ArgumentNullException.ThrowIfNull(value);
        _where.Add((key, system, comparison switch
        {
            Is.EqualTo => "eq",
            Is.NotEqualTo => "ne",
            Is.GreaterThan => "gt",
            Is.AtLeast => "gte",
            Is.LessThan => "lt",
            Is.AtMost => "lte",
            Is.StartingWith => "startsWith",
            _ => throw new ArgumentOutOfRangeException(nameof(comparison), comparison, null),
        }, ToJson(value)));
        return this;
    }

    private SiteQuery<T> Add<TValue>(string key, bool system, string op, IEnumerable<TValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _where.Add((key, system, op, new JsonArray([.. values.Select(v => ToJson(v))])));
        return this;
    }

    private JsonNode? ToJson(object? value) => value switch
    {
        // A system field compares by id.
        Guid id => JsonValue.Create(id.ToString()),
        IEntryReference reference => JsonValue.Create(reference.Id.ToString()),
        _ => PlanValues.ToJson(value, _reader.Registry.Model),
    };

    private SiteQuery<T> Sort(string key, bool system, bool descending)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        _sort.Add((key, system, descending));
        return this;
    }
}

/// <summary>
/// A typed query projected by a selector (<see cref="SiteQuery{T}.Select{TResult}"/>): the same filters, sorts, includes
/// and paging as the query it came from, returning <see cref="EntryValue{TResult}"/>s with the cut document and the
/// selector's value.
/// </summary>
public sealed class SiteQuery<T, TResult> where T : class
{
    private readonly SiteQuery<T> _query;
    private readonly TypedProjection<T, TResult> _projection;

    internal SiteQuery(SiteQuery<T> query, TypedProjection<T, TResult> projection)
    {
        _query = query;
        _projection = projection;
    }

    /// <summary>Entries whose field is the value; null finds those without one.</summary>
    public SiteQuery<T, TResult> Where<TValue>(Expression<Func<T, TValue>> field, TValue value)
    {
        _query.Where(field, value);
        return this;
    }

    /// <summary>Entries whose field compares with the value: <c>.Where(a =&gt; a.PublishedOn, Is.AtLeast, from)</c>.</summary>
    public SiteQuery<T, TResult> Where<TValue>(Expression<Func<T, TValue>> field, Is comparison, TValue value)
    {
        _query.Where(field, comparison, value);
        return this;
    }

    /// <summary>Entries whose system field is the value: <c>.Where("parent", id)</c>.</summary>
    public SiteQuery<T, TResult> Where(string systemField, object value)
    {
        _query.Where(systemField, value);
        return this;
    }

    /// <summary>Entries whose system field compares with the value: <c>.Where("publishedAt", Is.AtLeast, from)</c>.</summary>
    public SiteQuery<T, TResult> Where(string systemField, Is comparison, object value)
    {
        _query.Where(systemField, comparison, value);
        return this;
    }

    /// <summary>Entries whose field is one of the values (at most 100).</summary>
    public SiteQuery<T, TResult> WhereIn<TValue>(Expression<Func<T, TValue>> field, params IEnumerable<TValue> values)
    {
        _query.WhereIn(field, values);
        return this;
    }

    /// <summary>Entries whose <c>id</c> or <c>parent</c> is one of the ids (at most 100).</summary>
    public SiteQuery<T, TResult> WhereIn(string systemField, params IEnumerable<Guid> ids)
    {
        _query.WhereIn(systemField, ids);
        return this;
    }

    /// <summary>Entries whose <c>type</c> or <c>locale</c> is one of the values.</summary>
    public SiteQuery<T, TResult> WhereIn(string systemField, params IEnumerable<string> values)
    {
        _query.WhereIn(systemField, values);
        return this;
    }

    /// <summary>Entries whose list holds every one of the values: <c>.WhereContains(a =&gt; a.Tags, tag)</c>.</summary>
    public SiteQuery<T, TResult> WhereContains<TItem>(Expression<Func<T, IEnumerable<TItem>>> field, params IEnumerable<TItem> values)
    {
        _query.WhereContains(field, values);
        return this;
    }

    /// <summary>Entries whose field has a value, or with <paramref name="exists"/> false, none.</summary>
    public SiteQuery<T, TResult> WhereExists<TValue>(Expression<Func<T, TValue>> field, bool exists = true)
    {
        _query.WhereExists(field, exists);
        return this;
    }

    /// <summary>Sorts by a field; a further call sorts entries with the same value (at most four).</summary>
    public SiteQuery<T, TResult> OrderBy<TValue>(Expression<Func<T, TValue>> field)
    {
        _query.OrderBy(field);
        return this;
    }

    /// <summary>Sorts by a field, highest or latest first, as <see cref="OrderBy{TValue}(Expression{Func{T,TValue}})"/>.</summary>
    public SiteQuery<T, TResult> OrderByDescending<TValue>(Expression<Func<T, TValue>> field)
    {
        _query.OrderByDescending(field);
        return this;
    }

    /// <summary>Sorts by a system field (<c>publishedAt</c>, <c>updatedAt</c>, <c>createdAt</c>, <c>firstPublishedAt</c>, <c>title</c>).</summary>
    public SiteQuery<T, TResult> OrderBy(string systemField)
    {
        _query.OrderBy(systemField);
        return this;
    }

    /// <summary>Sorts by a system field, highest or latest first.</summary>
    public SiteQuery<T, TResult> OrderByDescending(string systemField)
    {
        _query.OrderByDescending(systemField);
        return this;
    }

    /// <summary>Reads a reference whole too, even when the selector didn't name it (like <see cref="IncludeAttribute"/>).</summary>
    public SiteQuery<T, TResult> Include(params string[] path)
    {
        _query.Include(path);
        return this;
    }

    /// <summary>How many entries to read: 1 to the Query API's largest page (500).</summary>
    public SiteQuery<T, TResult> Take(int count)
    {
        _query.Take(count);
        return this;
    }

    /// <summary>Counts every entry the query matches into <see cref="EntryValuePage{TResult}.Total"/>.</summary>
    public SiteQuery<T, TResult> WithTotal()
    {
        _query.WithTotal();
        return this;
    }

    /// <summary>Reads from where an earlier page ended: its <see cref="EntryValuePage{TResult}.Next"/>.</summary>
    public SiteQuery<T, TResult> After(string? cursor)
    {
        _query.After(cursor);
        return this;
    }

    /// <summary>Reads the projected entries.</summary>
    public async Task<IReadOnlyList<EntryValue<TResult>>> ToListAsync(CancellationToken cancellationToken = default) =>
        (await ToPageAsync(cancellationToken).ConfigureAwait(false)).Items;

    /// <summary>Reads the projected entries, and where the next page starts.</summary>
    public Task<EntryValuePage<TResult>> ToPageAsync(CancellationToken cancellationToken = default) =>
        _query.ProjectedPageAsync(_projection, cancellationToken);
}
