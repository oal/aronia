using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Reading;

/// <summary>
/// Opens a site for reading in process, as the model's C# types: the query engine the Query API uses, without HTTP. Resolve
/// it from the services and open a <see cref="SiteReader"/> per request.
/// </summary>
public sealed class SiteReaders(QueryEngine engine, SchemaRegistry registry, ReadScopes scopes, TimeProvider clock, ILogger<SiteReaders>? logger = null)
{
    private ReadModel _model = new(registry.View, registry.Model, logger ?? NullLogger<SiteReaders>.Instance);

    /// <summary>The read model of a view: the one before is dropped, with what was worked out for it, when another model is applied.</summary>
    private ReadModel ModelOf(SchemaView view)
    {
        var model = Volatile.Read(ref _model);
        if (!ReferenceEquals(model.View, view))
        {
            model = new ReadModel(view, registry.Model, logger ?? NullLogger<SiteReaders>.Instance);
            Volatile.Write(ref _model, model);
        }
        return model;
    }

    /// <summary>A reader for a request: its site, locale and visitor, or its preview.</summary>
    /// <param name="request">What to read and for whom; null for the host's only site as anyone sees it.</param>
    /// <param name="includes">What the front end's templates and component views declare.</param>
    public async ValueTask<SiteReader> OpenAsync(ReadRequest? request = null, ReadIncludes? includes = null, CancellationToken cancellationToken = default)
    {
        request ??= new ReadRequest();
        return Open(await scopes.CreateAsync(request, cancellationToken).ConfigureAwait(false), request.Locale, includes);
    }

    /// <summary>A reader in a scope made already.</summary>
    /// <param name="scope">The site, source and reader.</param>
    /// <param name="locale">The locale the reads are in; null for the path's own.</param>
    /// <param name="includes">What the front end's templates and component views declare.</param>
    /// <param name="cancellationToken">
    /// The most the reader's reads may take (a page view's time limit, for one): a read still waiting when it is
    /// cancelled stops waiting at once with a <see cref="PageTimeoutException"/>, and a read that starts after it fails
    /// the same way without starting. What the read started goes on without this reader.
    /// </param>
    /// <param name="limit">The limit behind <paramref name="cancellationToken"/>, for the <see cref="PageTimeoutException"/>'s message; default when unknown.</param>
    /// <param name="requestAborted">The visitor's own cancellation (the request was aborted): it stops the reader's waits too, as a plain cancellation, never as a timeout.</param>
    public SiteReader Open(ReadScope scope, string? locale = null, ReadIncludes? includes = null, CancellationToken cancellationToken = default, TimeSpan limit = default, CancellationToken requestAborted = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var view = scope.View ?? registry.View;
        return new SiteReader(engine, ModelOf(view), registry, clock, scope with { View = view, Typed = true }, locale, includes ?? ReadIncludes.None, cancellationToken, limit, requestAborted);
    }

    /// <summary>Checks declared includes against the model: throws for one that names no reference. For startup; reads check what they use too.</summary>
    public void Check(ReadIncludes includes)
    {
        ArgumentNullException.ThrowIfNull(includes);
        ModelOf(registry.View).Check(includes);
    }
}

/// <summary>
/// One request's reads of a site, as instances of the model's C# types. Every read goes through the query engine in the
/// request's <see cref="Scope"/>, so it sees what the Query API would return to the same visitor or preview, and the cache
/// tags of everything read collect in <see cref="CacheTags"/>.
/// </summary>
/// <remarks>
/// Reads may run at once: start those that don't need each other's answers and await them together
/// (<c>Task.WhenAll</c>), as a layout does with its settings and menus. <see cref="ResolveAsync"/> decides the locale of
/// the reads after it, so await it before starting others. <c>Task.WhenAll</c> also waits for the other reads when one fails;
/// a read that was started must be awaited, or it may run on after the request.
/// </remarks>
public sealed class SiteReader
{
    private readonly QueryEngine _engine;
    private readonly TimeProvider _clock;
    private readonly ReadIncludes _includes;
    private readonly string? _requested;
    private readonly CancellationToken _cancellation;
    private readonly TimeSpan _limit;
    private readonly CancellationToken _requestAborted;

    private readonly HashSet<string> _tags = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private bool _restricted;
    private bool _failed;
    private bool _cacheable = true;

    internal SiteReader(QueryEngine engine, ReadModel model, SchemaRegistry registry, TimeProvider clock, ReadScope scope, string? locale, ReadIncludes includes, CancellationToken cancellationToken = default, TimeSpan limit = default, CancellationToken requestAborted = default)
    {
        _engine = engine;
        _clock = clock;
        _includes = includes;
        _cancellation = cancellationToken;
        _limit = limit;
        _requestAborted = requestAborted;
        Model = model;
        Registry = registry;
        Scope = scope;
        _requested = locale;
        Locale = locale;
    }

    internal ReadModel Model { get; }

    internal SchemaRegistry Registry { get; }

    /// <summary>What the request reads: its site, source and reader.</summary>
    public ReadScope Scope { get; }

    /// <summary>The locale reads are in: the one asked for, or the resolved path's once there is one; null reads the site's default.</summary>
    public string? Locale { get; private set; }

    /// <summary>
    /// The cache tags of everything read so far, also of what wasn't found (it may be published later). A response made
    /// from the reads carries them, in this order (ordinal, whichever read ended first) and within <see cref="QueryOptions.Budget(IEnumerable{string}, string)"/>.
    /// </summary>
    public IReadOnlyList<string> CacheTags
    {
        get
        {
            lock (_lock)
            {
                return [.. _tags.Order(StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>
    /// Whether anything was searched for. The search index follows a publish a moment after its cache tags are purged, so a cache that keeps
    /// what is read just then would keep the old results.
    /// </summary>
    public bool Searched { get; private set; }

    /// <summary>
    /// Whether a read threw something other than the engine's <c>badCursor</c> refusal. What was read may be
    /// incomplete, with no tag that a later publish would purge, so no cache should keep it.
    /// </summary>
    public bool Failed
    {
        get
        {
            lock (_lock)
            {
                return _failed;
            }
        }
    }

    /// <summary>
    /// Whether every read so far may be shared by caches (<see cref="QueryResult.Cacheable"/>): a vector search that
    /// ranked by full text instead, or returned its approximate scan, makes the answer uncacheable.
    /// </summary>
    public bool Cacheable
    {
        get
        {
            lock (_lock)
            {
                return _cacheable;
            }
        }
    }

    /// <summary>
    /// Whether a response made from the reads is for this visitor only, never for shared caches: a preview, a visitor with
    /// groups, a private site, or content that isn't public.
    /// </summary>
    public bool Personal
    {
        get
        {
            lock (_lock)
            {
                return _restricted || Scope.Personal || Scope.Preview;
            }
        }
    }

    /// <summary>
    /// What is at a path: a page with the includes its template declares, a redirect, gone for good (410), or nothing. Later
    /// reads are in the path's locale (also when nothing is there, so a not-found page reads its menus in the right one),
    /// unless the request named one. A type the code no longer has (a schema plan removing it is pending) is nothing.
    /// </summary>
    public Task<ResolvedPath> ResolveAsync(string path, CancellationToken cancellationToken = default) => ResolveAsync(RequestedPath.AsGiven(path), cancellationToken);

    /// <summary>What is at a path whose form in the URL is known: what a prefix redirect keeps of it is as it was written there.</summary>
    public async Task<ResolvedPath> ResolveAsync(RequestedPath requested, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requested);
        var path = requested.Path;
        // The language the path starts with, until what is there says better: a not-found page is in one too, and so is the page
        // that says the read failed.
        Locale = _requested ?? (Scope.Site.PathsNameLocale ? Scope.Site.LocaleOfPath(path) : null);
        var types = Model.EntryTypes(typeof(IPage), Scope.Site);
        var selection = Model.Select(Scope.Site, typeof(IPage), types, _includes, template: true, own: []);
        var result = await Track(() => _engine.ResolveAsync(Scope, requested, _requested, selection, _clock.GetUtcNow(), cancellationToken), cancellationToken).ConfigureAwait(false);
        if (result.Problem is { } problem)
        {
            return problem.Reason == "restricted" ? new ResolvedRestricted(problem) : new ResolvedNothing(problem);
        }
        var body = result.Body!;
        if ((string?)body["kind"] == "redirect")
        {
            return new ResolvedRedirect((string)body["location"]!, (int)body["status"]!, (string?)body["locale"]);
        }
        if ((string?)body["kind"] == "gone")
        {
            return new ResolvedGone((string)body["locale"]!);
        }
        var route = body["route"]!;
        var locale = (string)route["locale"]!;
        if (Model.ReadEntry((JsonObject)body["entry"]!, selection, query: false, template: true, _includes, Scope.Reader) is not IPage page)
        {
            return new ResolvedNothing(Fail.NotFound(NotFoundReason.Route, $"What is at '{path}' is of a type this host's model doesn't have.").Problem);
        }
        Locale = _requested ?? locale;
        var crumbs = body["breadcrumbs"]!.AsArray().OfType<JsonObject>()
            .Select(c => new Breadcrumb(Guid.Parse((string)c["id"]!), (string)c["type"]!, (string?)c["sys"]?["title"], (string?)c["sys"]?["url"], (string?)c["sys"]?["locale"]));
        return new ResolvedPage(new EntryRead<IPage>((JsonObject)body["entry"]!, page), (string)route["path"]!, locale, [.. crumbs])
        {
            Canonical = (string?)route["canonical"],
            CanonicalLocale = (string?)route["canonicalLocale"],
        };
    }

    /// <summary>
    /// An entry by id, or null when there is no live one of type <typeparamref name="T"/> (a content type, or an
    /// interface several have) in the locale or its fallbacks. A live one the reader isn't admitted to throws a
    /// <see cref="ProblemException"/> with the reason <c>restricted</c>.
    /// </summary>
    /// <param name="id">The entry's id.</param>
    /// <param name="include">References to read whole, each a path of property names joined with dots: <c>["Author.Company", "Tags"]</c>.</param>
    public async Task<EntryRead<T>?> EntryAsync<T>(Guid id, IReadOnlyCollection<string>? include = null, CancellationToken cancellationToken = default) where T : class
    {
        var types = Model.EntryTypes(typeof(T), Scope.Site);
        var selection = Model.Select(Scope.Site, typeof(T), types, _includes, template: false, Paths(include));
        var result = await Track(() => _engine.EntryAsync(Scope, id, Locale, selection, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (result.Problem is { Reason: "restricted" } restricted)
        {
            // Live, but not for this reader: the caller can ask the visitor to sign in (docs/spec/09-security.md#visibility-m20).
            throw new ProblemException(restricted);
        }
        // Another type's entry isn't a T: not found, as the id of nothing.
        return result.Body is { } body && types.Any(t => Model.ReadKey(t) == (string?)body["type"]) ? Read<T>(body, selection, query: false) : null;
    }

    /// <summary>
    /// Entries by id, in the order given: those of type <typeparamref name="T"/> live in the locale or its fallbacks that the
    /// reader is admitted to. The rest are left out, as a list leaves them out (<see cref="EntryAsync{T}"/> says
    /// <c>restricted</c> instead), and an id given twice comes once. A query per 100 ids (the engine's <c>in</c>), up to the
    /// Query API's largest page (500, a whole page of <see cref="TreeAsync"/>); more are refused with a <c>usage</c> problem.
    /// For pages a <see cref="TreeAsync"/> found, or entries chosen elsewhere.
    /// </summary>
    /// <param name="ids">The entries' ids.</param>
    /// <param name="include">References to read whole, as for <see cref="EntryAsync{T}"/>.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    public async Task<IReadOnlyList<EntryRead<T>>> EntriesAsync<T>(IEnumerable<Guid> ids, IReadOnlyCollection<string>? include = null, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.Distinct().ToList();
        // Each id's own tag, also of one not found: publishing it purges what was made without it.
        Track(wanted.Select(id => $"e:{id}"));
        if (wanted.Count == 0)
        {
            return [];
        }
        var max = _engine.Options.MaxLimit;
        if (wanted.Count > max)
        {
            throw Fail.Usage(UsageReason.BadInput, $"EntriesAsync reads 1 to {max} ids at a time.", "Read them in parts.",
                [new ProblemError("/ids", "badInput", $"{wanted.Count} ids")]);
        }
        // A chunk is one page: never more ids than the engine's 'in' takes, nor than a page holds.
        var found = new Dictionary<Guid, EntryRead<T>>();
        foreach (var chunk in wanted.Chunk(Math.Min(MaxIdsPerRead, max)))
        {
            var query = Query<T>().WhereIn("id", chunk).Take(chunk.Length);
            foreach (var path in Paths(include))
            {
                query.Include([.. path]);
            }
            foreach (var entry in (await query.ToPageAsync(cancellationToken).ConfigureAwait(false)).Items)
            {
                found[entry.Id] = entry;
            }
        }
        return [.. wanted.Where(found.ContainsKey).Select(id => found[id])];
    }

    /// <summary>The site's singleton of a type, or null when none is live in the locale or its fallbacks.</summary>
    /// <param name="key">A keyed singleton's key (a menu's <c>main</c>).</param>
    /// <param name="include">References to read whole, as for <see cref="EntryAsync{T}"/>.</param>
    public async Task<EntryRead<T>?> SingletonAsync<T>(string? key = null, IReadOnlyCollection<string>? include = null, CancellationToken cancellationToken = default) where T : class
    {
        var types = Model.EntryTypes(typeof(T), Scope.Site);
        if (types is not [{ IsSingleton: true } type])
        {
            throw new InvalidOperationException($"{typeof(T).Name} isn't a singleton type of the model.");
        }
        if (Model.ReadKey(type) is not { } typeKey)
        {
            // A pending schema plan hasn't made the type yet, so nothing is shown. The response carries x:{site} as well
            // as s:{site}: the first publish of an entry of the type emits x:{site}, which purges what showed none.
            Track([$"s:{Scope.Site.Id}", $"x:{Scope.Site.Id}"]);
            return null;
        }
        var selection = Model.Select(Scope.Site, typeof(T), types, _includes, template: false, Paths(include));
        var result = await Track(() => _engine.SingletonAsync(Scope, typeKey, key, Locale, selection, cancellationToken), cancellationToken).ConfigureAwait(false);
        return result.Body is { } body ? Read<T>(body, selection, query: false) : null;
    }

    /// <summary>A list of the site's entries of a type (or of every type with an interface), with the Query API's filters, sorts and limits.</summary>
    public SiteQuery<T> Query<T>() where T : class => new(this, Model.EntryTypes(typeof(T), Scope.Site));

    /// <summary>
    /// A full-text search of the site's entries of a type (or of every type with an interface) in the locale:
    /// <c>reader.Search&lt;DocPage&gt;(q).AsYouType().WithSnippets().Take(8).ToListAsync()</c>.
    /// </summary>
    /// <param name="text">What to search for, in web-search syntax: words, <c>"phrases"</c>, <c>or</c>, <c>-word</c>.</param>
    public SiteSearch<T> Search<T>(string text) where T : class
    {
        ArgumentNullException.ThrowIfNull(text);
        return new(this, Model.EntryTypes(typeof(T), Scope.Site), text);
    }

    /// <summary>
    /// Pages in the order the editors gave them: a page and those below it, depth first (docs/spec/06-api.md#trees). For
    /// navigation that follows the tree; a menu that editors choose is a <c>Menu</c> singleton, and a listing by date a
    /// <see cref="Query{T}"/>. Pages that aren't live in the locale are left out with what is below them.
    /// </summary>
    /// <param name="root">The page to start from, which comes first; null for the site's root page.</param>
    /// <param name="depth">How many levels below it to read: 1 for its children. Null reads every level.</param>
    /// <param name="limit">How many pages to read at most: 1 to the Query API's largest page (500); null for its default page (50).</param>
    /// <param name="after">An earlier page's <see cref="TreePage.Next"/>, to read on from where it ended.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>The pages; none when there is no such page in the locale.</returns>
    public async Task<TreePage> TreeAsync(Guid? root = null, int? depth = null, int? limit = null, string? after = null, CancellationToken cancellationToken = default)
    {
        var request = new TreeRequest { Root = root, Depth = depth, Limit = limit, Locale = Locale, Cursor = string.IsNullOrEmpty(after) ? null : after, Selection = s_sysOnly };
        var result = await Track(() => _engine.TreeAsync(Scope, request, cancellationToken), cancellationToken).ConfigureAwait(false);
        return result.Body is not { } body ? new TreePage([], null)
            : new TreePage([.. body["items"]!.AsArray().OfType<JsonObject>().Select(item => new TreeItem(item))], (string?)body["next"]);
    }

    internal async Task<EntryPage<T>> ListAsync<T>(EntriesRequest request, IReadOnlyList<ContentTypeSchema> types, IReadOnlyList<IReadOnlyList<string>> include,
        CancellationToken cancellationToken) where T : class
    {
        var selection = Model.Select(Scope.Site, typeof(T), types, _includes, template: false, include);
        var result = await Track(() => _engine.EntriesAsync(Scope, request with { Locale = Locale, Selection = selection }, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new EntryPage<T>([.. result.Body!["items"]!.AsArray().OfType<JsonObject>().Select(item => Read<T>(item, selection, query: true))], (string?)result.Body["next"])
        {
            Total = (int?)(long?)result.Body["total"],
        };
    }

    internal async Task<EntryValuePage<TResult>> ListProjectedAsync<T, TResult>(EntriesRequest request, IReadOnlyList<ContentTypeSchema> types,
        IReadOnlyList<IReadOnlyList<string>> include, TypedProjection<T, TResult> projection, CancellationToken cancellationToken) where T : class
    {
        var selection = Model.SelectionForProjection<T, TResult>(Scope.Site, typeof(T), types, include, _includes, projection, Scope.Reader);
        var result = await Track(() => _engine.EntriesAsync(Scope, request with { Locale = Locale, Selection = selection }, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new EntryValuePage<TResult>(Project(result, types, selection, projection), (string?)result.Body!["next"])
        {
            Total = (int?)(long?)result.Body["total"],
        };
    }

    /// <summary>A projected read's items: each document cut to the selection, with the selector's value.</summary>
    private List<EntryValue<TResult>> Project<T, TResult>(QueryResult result, IReadOnlyList<ContentTypeSchema> types, Selection selection, TypedProjection<T, TResult> projection)
        where T : class
    {
        var items = new List<EntryValue<TResult>>();
        foreach (var item in result.Body!["items"]!.AsArray().OfType<JsonObject>())
        {
            var entry = (T)Model.ReadEntry(item, selection, query: true, template: false, _includes, Scope.Reader, projected: true)!;
            var value = projection.Read(entry);
            if (projection.HasComputed)
            {
                Model.TrimProjectedDocument(item, types, selection, Scope.Reader);
            }
            items.Add(new EntryValue<TResult>(item, value));
        }
        return items;
    }

    internal async Task<JsonObject> CountsAsync(CountsRequest request, CancellationToken cancellationToken) =>
        (await Track(() => _engine.CountsAsync(Scope, request with { Locale = Locale }, cancellationToken), cancellationToken).ConfigureAwait(false)).Body!;

    internal async Task<SearchPage<T>> SearchAsync<T>(SearchRequest request, IReadOnlyList<ContentTypeSchema> types, IReadOnlyList<IReadOnlyList<string>> include,
        CancellationToken cancellationToken) where T : class
    {
        var selection = Model.Select(Scope.Site, typeof(T), types, _includes, template: false, include);
        Searched = true;
        var result = await Track(() => _engine.SearchAsync(Scope, request with { Locale = Locale, Selection = selection }, cancellationToken), cancellationToken).ConfigureAwait(false);
        var items = result.Body!["items"]!.AsArray().OfType<JsonObject>()
            .Select(item => new SearchHit<T>(Read<T>(item, selection, query: true)));
        return new SearchPage<T>([.. items], (string?)result.Body["next"])
        {
            Total = (int?)(long?)result.Body["total"],
            TotalKind = SearchTotalKindOf(result.Body["totalKind"]),
        };
    }

    internal async Task<SearchValuePage<TResult>> SearchProjectedAsync<T, TResult>(SearchRequest request, IReadOnlyList<ContentTypeSchema> types,
        IReadOnlyList<IReadOnlyList<string>> include, TypedProjection<T, TResult> projection, CancellationToken cancellationToken) where T : class
    {
        var selection = Model.SelectionForProjection<T, TResult>(Scope.Site, typeof(T), types, include, _includes, projection, Scope.Reader);
        Searched = true;
        var result = await Track(() => _engine.SearchAsync(Scope, request with { Locale = Locale, Selection = selection }, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new SearchValuePage<TResult>([.. Project(result, types, selection, projection).Select(e => new SearchValue<TResult>(e))], (string?)result.Body!["next"])
        {
            Total = (int?)(long?)result.Body["total"],
            TotalKind = SearchTotalKindOf(result.Body["totalKind"]),
        };
    }

    private static SearchTotalKind? SearchTotalKindOf(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text switch
        {
            "exact" => SearchTotalKind.Exact,
            "moreThan" => SearchTotalKind.MoreThan,
            "ranked" => SearchTotalKind.Ranked,
            _ => throw new InvalidOperationException($"The search's totalKind '{text}' isn't known."),
        },
        _ => throw new InvalidOperationException("The search's totalKind isn't a string."),
    };

    /// <summary>The most values the engine's <c>in</c> takes.</summary>
    private const int MaxIdsPerRead = 100;

    /// <summary>What every entry carries (its title, its URL), and no fields.</summary>
    private static readonly Selection s_sysOnly = SelectParser.Parse("sys");

    private EntryRead<T> Read<T>(JsonObject document, Selection selection, bool query) where T : class =>
        new(document, (T)Model.ReadEntry(document, selection, query, template: false, _includes, Scope.Reader)!);

    private static IReadOnlyList<IReadOnlyList<string>> Paths(IReadOnlyCollection<string>? include) =>
        include is null ? [] : [.. include.Select(p => p.Split('.'))];

    /// <summary>
    /// The tags of a list of these types, by the names the code gives them: also when the list can't be read, and while a
    /// pending schema plan hasn't made a type yet, or has it under another name. Publishing one of them purges what showed the list.
    /// </summary>
    internal void TrackList(IEnumerable<ContentTypeSchema> types) => Track(types.Select(t => $"l:{Scope.Site.Id}:{t.Key}:{Locale ?? Scope.Site.DefaultLocale}"));

    private void Track(IEnumerable<string> tags)
    {
        lock (_lock)
        {
            _tags.UnionWith(tags);
        }
    }

    /// <summary>
    /// Waits for a read until the reader's own cancellation (a page view's time limit) or the caller's token is
    /// cancelled, or the read ends. A read that starts after either is cancelled fails at once without starting; one
    /// still waiting is given up on, and what it started goes on without this reader. When the reader's own time limit
    /// is what stopped it, it throws <see cref="PageTimeoutException"/> (not a cancellation Blazor would ignore).
    /// </summary>
    private async ValueTask<QueryResult> Limited(Func<ValueTask<QueryResult>> read, CancellationToken cancellationToken)
    {
        using var linked = _cancellation.CanBeCanceled || _requestAborted.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellation, _requestAborted)
            : null;
        var token = linked?.Token ?? cancellationToken;
        if (!token.CanBeCanceled)
        {
            return await read().ConfigureAwait(false);
        }
        if (token.IsCancellationRequested)
        {
            throw Stopped(token);
        }
        var task = read().AsTask();
        try
        {
            return await task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (token.IsCancellationRequested && !task.IsCompleted)
        {
            // The database call goes on in the background; its failure must not surface as unobserved.
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw Stopped(token, exception);
        }
    }

    /// <summary>
    /// What a stopped read throws: a <see cref="PageTimeoutException"/> when the reader's own limit ended it, else
    /// the cancellation (the visitor left, or the caller's token was cancelled).
    /// </summary>
    private Exception Stopped(CancellationToken token, Exception? inner = null) =>
        _cancellation.IsCancellationRequested && !_requestAborted.IsCancellationRequested
            ? new PageTimeoutException(_limit, inner ?? new OperationCanceledException(token))
            : new OperationCanceledException("The read was cancelled.", inner, token);

    /// <summary>A read's answer, once its tags are kept.</summary>
    private async Task<QueryResult> Track(Func<ValueTask<QueryResult>> read, CancellationToken cancellationToken = default)
    {
        QueryResult result;
        try
        {
            result = await Limited(read, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not ProblemException { Problem: { Code: ProblemCode.Usage, Reason: "badCursor" } })
        {
            lock (_lock)
            {
                _failed = true;
            }
            throw;
        }
        lock (_lock)
        {
            _tags.UnionWith(result.CacheTags);
            _restricted |= result.Restricted;
            _cacheable &= result.Cacheable;
        }
        return result;
    }
}
