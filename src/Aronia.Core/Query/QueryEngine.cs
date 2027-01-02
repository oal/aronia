using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Query;

/// <summary>What a Query API reader may see: the visibilities it unlocks (<c>public</c>; a read token adds <c>signedIn</c> and its groups).</summary>
public sealed record Reader(IReadOnlySet<string> Visibility)
{
    public const string PublicVisibility = "public";
    public const string SignedInVisibility = "signedIn";

    /// <summary>A preview token's reader: it sees every visibility (a preview shows what the stack would publish).</summary>
    public bool SeesEverything { get; init; }

    /// <summary>The visibilities to filter on in SQL, or null for every one.</summary>
    public IReadOnlyCollection<string>? Filter => SeesEverything ? null : Visibility;

    /// <summary>
    /// Whether the reader gets fields for authoring only (<c>[Visibility(Visibility.Nobody)]</c>) too: a webhook's reader,
    /// who reads as an authoring actor (docs/spec/10-platform.md#documents-in-deliveries-m18-b). Never a Query API reader.
    /// </summary>
    public bool SeesAuthoringFields { get; init; }

    /// <summary>The preview reader.</summary>
    public static Reader Preview { get; } = new(new HashSet<string>(StringComparer.Ordinal) { PublicVisibility, SignedInVisibility }) { SeesEverything = true };

    /// <summary>A request without a token: public entries only.</summary>
    public static Reader Anonymous { get; } = new(new HashSet<string>(StringComparer.Ordinal) { PublicVisibility });

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Reader, string> Keys = new();

    /// <summary>
    /// A stable key for caches of a reader's field visibility (the groups and the two flags), derived from this
    /// instance's immutable members. A record copy (<c>with</c>) gets its own key; the table doesn't keep readers alive.
    /// </summary>
    internal string Key => Keys.GetValue(this, static reader =>
    {
        // Length-prefixed groups so no group name can collide with the separators.
        var key = new StringBuilder();
        key.Append(reader.SeesEverything ? 'E' : 'e').Append(reader.SeesAuthoringFields ? 'A' : 'a');
        foreach (var group in reader.Visibility.Order(StringComparer.Ordinal))
        {
            key.Append('|').Append(group.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(group);
        }
        return key.ToString();
    });

    /// <summary>A read token's reader: public, signed-in and the token's groups.</summary>
    public static Reader WithGroups(IEnumerable<string> groups) =>
        new(new HashSet<string>([PublicVisibility, SignedInVisibility, .. groups], StringComparer.Ordinal));

    /// <summary>
    /// Whether the reader is admitted by a stored (effective) visibility: a single name it unlocks, or every requirement of
    /// a combined one (<see cref="VisibilityRule.Admits"/>; <c>visibility_admits</c> in SQL is the same rule).
    /// </summary>
    public bool Sees(string visibility) => SeesEverything || Visibility.Contains(visibility) ||
        (visibility.AsSpan().IndexOfAny('|', '&') >= 0 && VisibilityRule.Parse(visibility).Admits(Visibility));

    /// <summary>Whether the reader is signed in (holds more than <c>public</c>): who a restricted read refuses with 403, not 401.</summary>
    public bool SignedIn => SeesEverything || Visibility.Contains(SignedInVisibility);
}

/// <summary>What answers at an address of a site: a page, a redirect, something gone, or nothing.</summary>
/// <param name="Locale">The locale the path was looked up in.</param>
/// <param name="Path">The path as it is matched, or null for one no route can have.</param>
public sealed record AddressAnswer(string Locale, string? Path)
{
    /// <summary>The route that matched; null when nothing answers.</summary>
    public RouteRow? Route { get; init; }

    /// <summary>The canonical route of the page served (another locale's, at a fallback route).</summary>
    public RouteRow? Page { get; init; }

    /// <summary>The page's visibility, in its stored form (<see cref="QueryEngine.AnswersAsync"/> reads it).</summary>
    public string? Visibility { get; init; }

    /// <summary>Where a redirect sends the visitor: a path of the site, a URL, or what a person wrote. Null at a page, and where what the route led to is gone.</summary>
    public string? Location { get; init; }

    /// <summary>The redirect's status (301, 302, …).</summary>
    public int Status { get; init; }

    /// <summary>The locale <see cref="Location"/> is a URL of, when it is a path of the site's.</summary>
    public string? LocationLocale { get; init; }

    /// <summary>A route matched, and what it led to isn't live any more.</summary>
    public bool Gone => Route is not null && Page is null && Location is null;

    /// <summary>
    /// This answer was found by looking the path up a second time lower-cased (docs/spec/06-api.md#endpoints): it is a redirect
    /// because the address differs only in letter case from the one that answered. <see cref="Route"/> is then the route at the
    /// lower-cased path, or a 301 to a page's canonical address when the page's own route answered.
    /// </summary>
    public bool LetterCase { get; init; }

    internal IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The tags of an answer that finds nothing there.</summary>
    internal IReadOnlyList<string> Miss { get; init; } = [];
}

/// <summary>
/// One request's reading context: where documents come from (published, or a preview token's stack), the site, and
/// who reads. <see cref="Cache"/> is shared by the sub-queries of a batch.
/// </summary>
public sealed record ReadScope(ReadSource Source, SiteDefinition Site, Reader Reader)
{
    /// <summary>
    /// Whether the request reads as a preview (responses are <c>private, no-store</c>, and may carry stega marks): through a
    /// preview token, of a stack or of what is published only (M24). The scope says so itself: a published-only preview reads
    /// the published source.
    /// </summary>
    public bool Preview { get; init; }

    /// <summary>Whether the response depends on who asks (a token, or a site that needs one): never stored by shared caches.</summary>
    public bool Personal { get; init; }

    /// <summary>
    /// The host's model beside the applied one that the whole request reads by, though another is applied meanwhile. Null
    /// takes the one there is when the read begins.
    /// </summary>
    public SchemaView? View { get; init; }

    /// <summary>The schema a read that has begun goes by.</summary>
    internal ContentSchema Schema => View!.ReadSchema;

    /// <summary>
    /// Whether the site's own code asks, with queries written against this host's model (typed reads, Razor pages): one that names
    /// a field only the applied model restricts waits for a deploy, and isn't the caller's mistake (<see cref="QueryEngine.CheckHidden"/>).
    /// </summary>
    internal bool Typed { get; init; }

    /// <summary>The request's reference cache: stubs and expansions loaded once per request, across a batch's sub-queries.</summary>
    public QueryCache Cache { get; init; } = new();

    /// <summary>What the reads of one request may expand together (a batch's, a GraphQL operation's). Null gives each read its own.</summary>
    public ExpansionBudget? Budget { get; init; }

    /// <summary>
    /// What the request was counted against by the rate limits (its read or preview token, or its network), when it was:
    /// a vector search that needs a new query embedding also counts against the <c>search</c> policy with them.
    /// </summary>
    public IReadOnlyList<RateLimits.RateLimitKey>? RateKeys { get; init; }

    /// <summary>
    /// The asset URLs this read makes, when not the engine's: a read through a preview token binds them to the token
    /// (<see cref="Media.PreviewAssetUrls"/>), so the preview shows assets that aren't published.
    /// </summary>
    public Media.IAssetUrls? AssetUrls { get; init; }

    /// <summary>
    /// Signs the file URLs of restricted assets this read returns (M20-C, <see cref="Media.RestrictedAssetSigner"/>): only
    /// assets the reader sees reach the answer, so only they are signed. Null for a preview (its URLs are bound to its
    /// token) and where the host serves no assets.
    /// </summary>
    public Media.RestrictedAssetSigner? RestrictedAssets { get; init; }

    private readonly bool _stega;

    /// <summary>
    /// Whether the values a person reads carry stega marks (docs/spec/07-frontend.md#stega): asked for by the admin's
    /// preview pane, and only ever for a preview (set on a read that isn't one, it stays off).
    /// </summary>
    public bool Stega
    {
        get => _stega && Preview;
        init => _stega = value;
    }

    private readonly bool _hints;

    /// <summary>
    /// Whether the shaped documents carry <c>sys.hints</c> (docs/spec/06-api.md#field-hints): asked for with
    /// <c>Aronia-Hints: 1</c>, and only ever for a preview (set on a read that isn't one, it stays off).
    /// </summary>
    public bool Hints
    {
        get => _hints && Preview;
        init => _hints = value;
    }

    /// <summary>The language preview hints use (the preview token creator's, else the model's own), or null.</summary>
    public string? PreviewLanguage { get; init; }
}

/// <summary>What a request may read: who reads, from which source, and whether the response is personal (never in shared caches).</summary>
public sealed record QueryAccess(Reader Reader, ReadSource Source, bool Personal)
{
    /// <summary>Whether the access reads as a preview (a preview token's: of its stack, or of what is published only).</summary>
    public bool Preview { get; init; }

    /// <summary>The preview token the request reads through (its stack's asset URLs are bound to it), else null.</summary>
    public Media.PreviewTokenGrant? PreviewToken { get; init; }

    /// <summary>The language a preview token's hints and labels use, when its creator's is known; null for the model's own.</summary>
    public string? PreviewLanguage { get; init; }
}

/// <summary>Referenced documents loaded during one request (keyed by source, site, locale chain and id), so a batch's sub-queries load each once.</summary>
public sealed class QueryCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Chain, Guid Id), ReferencedRow> _referenced = new();

    /// <summary>The row loaded for an entry; with <paramref name="whole"/> only one with its whole document.</summary>
    internal bool TryGet(string chain, Guid id, bool whole, out ReferencedRow row) => _referenced.TryGetValue((chain, id), out row!) && (row.Whole || !whole);

    /// <summary>Keeps a row; one cut to what a stub shows never takes a whole one's place.</summary>
    internal void Add(string chain, ReferencedRow row) => _referenced.AddOrUpdate((chain, row.Id), row, (_, kept) => kept.Whole && !row.Whole ? kept : row);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Site, StackSource Stack), Lazy<Task<StackOverlay>>> _overlays = new();

    /// <summary>How many overlapping entries the request's overlays left out (more than <see cref="QueryOptions.OverlayLimit"/>), 0 when none.</summary>
    public int OverlayLeftOut => _overlays.Values.Sum(o => o.IsValueCreated && o.Value.IsCompletedSuccessfully ? o.Value.Result.LeftOut : 0);

    /// <summary>
    /// A stack's overlay for a site, built by the first caller and shared by the request's other reads. When the first one is
    /// cancelled and this one isn't, this one builds it again.
    /// </summary>
    internal async ValueTask<StackOverlay> OverlayAsync(string site, StackSource stack, Func<ValueTask<StackOverlay>> build, CancellationToken ct)
    {
        while (true)
        {
            var own = false;
            var overlay = _overlays.GetOrAdd((site, stack), _ => new Lazy<Task<StackOverlay>>(() =>
            {
                own = true;
                return build().AsTask();
            }));
            try
            {
                return await overlay.Value.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!own && !ct.IsCancellationRequested)
            {
                _overlays.TryRemove(new((site, stack), overlay));
            }
        }
    }
}

public sealed record EntriesRequest
{
    /// <summary>One type key, or several separated by commas; null lists every type.</summary>
    public string? Type { get; init; }

    public string? Locale { get; init; }

    /// <summary>The JSON form of <c>where</c> (REST brackets are converted with <see cref="QueryParser.BracketsToJson"/>).</summary>
    public JsonObject? Where { get; init; }

    public string? Sort { get; init; }

    public int? Limit { get; init; }

    /// <summary>How many entries to skip before the page (default 0); not with <see cref="Cursor"/>.</summary>
    public int? Offset { get; init; }

    public string? Cursor { get; init; }

    public string? Select { get; init; }

    /// <summary>The selection already parsed (GraphQL compiles to it; M9-A): used instead of <see cref="Select"/> when set.</summary>
    public Selection? Selection { get; init; }

    /// <summary><c>count=exact</c>: add <c>total</c>.</summary>
    public bool Count { get; init; }
}

/// <summary><c>GET /entries/counts</c>'s parameters (docs/spec/06-api.md#counts).</summary>
public sealed record CountsRequest
{
    /// <summary>One type key, or several separated by commas; required.</summary>
    public string? Type { get; init; }

    /// <summary>The field whose values are counted.</summary>
    public string? By { get; init; }

    public string? Locale { get; init; }

    /// <summary>A listing's <c>where</c>: which entries are counted.</summary>
    public JsonObject? Where { get; init; }

    /// <summary>How many values to return, the largest counts first.</summary>
    public int? Limit { get; init; }
}

/// <summary><c>GET /sites/{site}/tree</c>'s parameters (docs/spec/06-api.md#trees).</summary>
public sealed record TreeRequest
{
    /// <summary>The page to start from; null for the site's root page.</summary>
    public Guid? Root { get; init; }

    /// <summary>Levels below the root, 0 to <see cref="QueryEngine.MaxTreeDepth"/>; null for every level (up to that).</summary>
    public int? Depth { get; init; }

    public string? Locale { get; init; }

    public string? Select { get; init; }

    /// <summary>The selection already parsed (GraphQL compiles to it): used instead of <see cref="Select"/> when set.</summary>
    public Selection? Selection { get; init; }

    public int? Limit { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>
/// The result of a query: the body (or the problem) and what caching needs. Cache tags are complete here; the budget is
/// applied where the response is written (a batch merges its sub-queries' tags first).
/// </summary>
public sealed record QueryResult(JsonObject? Body, IReadOnlyList<string> CacheTags, bool Restricted)
{
    public Problem? Problem { get; init; }

    /// <summary>Whether the response may be stored by shared caches (the feed may not: it moves on by itself).</summary>
    public bool Cacheable { get; init; } = true;

    /// <summary>A vector search that ranked by full text instead: no query embedding within the search policy or the replica's budget (never cacheable).</summary>
    public bool SearchFallback { get; init; }

    /// <summary>A vector search that returned its approximate HNSW scan because the exact ranking ran out of time (never cacheable).</summary>
    public bool SearchApproximate { get; init; }

    /// <summary>
    /// Entries the endpoint adds to the response's <c>meta</c> (REST's and a batch's sub-query's): a tree page's
    /// <c>treeVersion</c>.
    /// </summary>
    public JsonObject? Meta { get; init; }

    public static QueryResult Failed(Problem problem, IReadOnlyList<string> tags) => new(null, tags, false) { Problem = problem };

    /// <summary>A direct read of live content the reader isn't admitted to: <c>restricted</c>, never stored by shared caches.</summary>
    public static QueryResult RestrictedRead(Reader reader, string visibility, string detail, IReadOnlyList<string> tags) =>
        new(null, tags, true) { Problem = Fail.Restricted(reader.SignedIn, VisibilityRule.Parse(visibility).Requirements, detail).Problem };
}

/// <summary>The warning a response carries when a vector search ranked by full text instead (REST's and batch's <c>meta.warnings</c>, GraphQL's <c>extensions.warnings</c>).</summary>
public static class SearchFallbackWarning
{
    public const string Code = "searchFallback";

    public const string Message = "This search ranked by full text: no query embedding was available within the search rate limit or this replica's embedding budget. Try again later for ranking by meaning.";
}

/// <summary>The warning a response carries when a vector search returned its approximate scan because the exact ranking ran out of time (REST's and batch's <c>meta.warnings</c>, GraphQL's <c>extensions.warnings</c>).</summary>
public static class SearchApproximateWarning
{
    public const string Code = "searchApproximate";

    public const string Message = "This search returned the nearest chunks the vector index scan found: ranking every matching chunk exactly ran out of time.";
}

/// <summary>
/// The query engine (ADR 0017): every Query API read goes through it. Requests are checked against the manifest, turned
/// into a plan (<see cref="DocumentQuery"/>) that storage compiles to SQL over the scope's source, and the documents are
/// shaped: upgraded to the current manifest, field fallback applied, projected by <c>select</c>, references expanded
/// (one batched lookup per depth), with the cache tags and visibility of everything returned. REST is one transport;
/// batch and GraphQL (v1) compose the same calls.
/// </summary>
public sealed class QueryEngine(IStorage storage, SchemaRegistry registry, QueryOptions options, IStackOverlayBuilder? overlays = null, Media.IAssetUrls? assets = null,
    IQueryEmbedder? embedder = null, RateLimits.RateLimiter? limiter = null, IUrlSites? urlSites = null)
{
    /// <summary>Builds asset URLs for stubs and asset entries.</summary>
    public Media.IAssetUrls? AssetUrls => assets;

    private IQueryStore Store => storage.Query;

    /// <summary>The scope with the view it reads by, refused as <c>unavailable</c> while the host can't read content.</summary>
    private ReadScope Pin(ReadScope scope)
    {
        if (scope.View is null)
        {
            scope = scope with { View = View };
        }
        scope.View!.EnsureReadable();
        return scope;
    }

    /// <summary>
    /// A stack's overlay for the scope's site, built once per request (a batch's sub-queries share it through the
    /// request's cache): reads then see the overlap merged as publishing the layers in order would (ADR 0013).
    /// </summary>
    private async ValueTask<ReadScope> PrepareAsync(ReadScope scope, CancellationToken ct)
    {
        scope = Pin(scope);
        if (scope.Source is StackSource { Overlay: null, Versions: { } pin } versioned)
        {
            // A version overlay is stored, never built by a read (ADR 0037): one built for another model than the one read by is
            // refused, and a new token builds it again.
            if (pin.SchemaHash != scope.Schema.Hash)
            {
                throw Fail.Conflict(ConflictReason.PreviewOutdated,
                    "The preview token reads a version overlay built for a model that is no longer applied.",
                    "Make a new preview token with the same versions: it builds the overlay again.");
            }
            return scope with { Source = versioned with { Overlay = StackOverlay.StoredAt(pin.Layer) } };
        }
        if (overlays is null || scope.Source is not StackSource { Overlay: null, Layers.Count: > 1 } stack)
        {
            return scope;
        }
        var overlay = await scope.Cache.OverlayAsync(scope.Site.Id, stack, () => overlays.BuildAsync(stack, scope.Site, scope.View!, ct), ct).ConfigureAwait(false);
        return scope with { Source = stack with { Overlay = overlay } };
    }

    /// <summary>The merged stacks that checks of preview files share, each with the cursor of the events it was built after.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Site, StackSource Stack, SchemaView View), (string Cursor, QueryCache Cache)> _fileChecks = new();

    /// <summary>How many merged stacks are held for <see cref="ShowsAssetFileAsync"/>: one may be as large as <see cref="QueryOptions.OverlayLimit"/> documents.</summary>
    private const int MaxFileChecks = 16;

    /// <summary>
    /// Whether a preview still shows a file as an asset's (docs/spec/07-frontend.md#images-in-a-preview). A page asks this once per
    /// image, so a stack whose layers are merged keeps its overlay between the checks, until an event of the stack is newer than it.
    /// </summary>
    public async ValueTask<bool> ShowsAssetFileAsync(ReadScope scope, Guid assetId, string sha256, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope = Pin(scope);
        if (scope.Source is StackSource { Versions: { } pin } && pin.SchemaHash != scope.Schema.Hash)
        {
            // The preview itself is refused by now (previewOutdated), so it shows nothing.
            return false;
        }
        if (overlays is null || scope.Source is not StackSource { Overlay: null, Versions: null, Layers.Count: > 1 } stack)
        {
            scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
            return await Store.ShowsAssetFileAsync(scope.Source, scope.Site.Id, assetId, sha256, ct).ConfigureAwait(false);
        }
        var key = (scope.Site.Id, stack, scope.View!);
        var held = _fileChecks.TryGetValue(key, out var found);
        StackEvents events;
        await using (var session = await storage.BeginReadAsync(ct).ConfigureAwait(false))
        {
            events = await session.Platform.GetStackEventsAsync([.. stack.Layers.Where(l => l != StackSource.SharedLayer)], held ? found.Cursor : null, ct).ConfigureAwait(false);
        }
        if (!held || events.Changed)
        {
            // The cursor was read before the overlay is built: what is committed meanwhile is new to the next check.
            found = (events.Exact, new QueryCache());
            if (_fileChecks.Count >= MaxFileChecks)
            {
                _fileChecks.Clear();
            }
            _fileChecks[key] = found;
        }
        try
        {
            scope = await PrepareAsync(scope with { Cache = found.Cache }, ct).ConfigureAwait(false);
        }
        catch
        {
            // A build that failed isn't kept: the next check builds again.
            _fileChecks.TryRemove(new(key, found));
            throw;
        }
        return await Store.ShowsAssetFileAsync(scope.Source, scope.Site.Id, assetId, sha256, ct).ConfigureAwait(false);
    }

    /// <summary>The host's model beside the applied one, as they are now: what a request that makes several reads gives them all (<see cref="ReadScope.View"/>).</summary>
    public SchemaView View => registry.View;

    /// <summary>The schema reads use now: the code's, or while a plan is pending the applied one (docs/spec/04-schema.md#applying-plans).</summary>
    public ContentSchema Schema => View.ReadSchema;

    public QueryOptions Options => options;

    /// <summary>
    /// The key cursors are sealed with: <c>Aronia:Query:CursorKey</c> when configured, else a random key made once and kept
    /// in the system schema (<c>system_keys</c>), so every replica seals alike and cursors can't be read or forged.
    /// </summary>
    private async ValueTask<byte[]> CursorKeyAsync(CancellationToken ct) =>
        _cursorKey ??= options.CursorKey is { Length: > 0 } configured
            ? System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(configured))
            : await Store.GetSystemKeyAsync(SystemKeys.QueryCursor, ct).ConfigureAwait(false);

    private byte[]? _cursorKey;

    private string Locale(SiteDefinition site, string? locale)
    {
        if (locale is null)
        {
            return site.DefaultLocale;
        }
        return site.Locales.Contains(locale)
            ? locale
            : throw Fail.Usage(UsageReason.BadInput, $"'{locale}' isn't a locale of the site '{site.Id}'.", $"Its locales: {string.Join(", ", site.Locales)}.",
                [new ProblemError("/locale", "badInput", locale)]);
    }

    private int Limit(int? limit) =>
        limit is null ? options.DefaultLimit
        : limit is >= 1 && limit <= options.MaxLimit ? limit.Value
        : throw Fail.Usage(UsageReason.BadInput, $"limit must be 1 to {options.MaxLimit}.", null, [new ProblemError("/limit", "badInput", "out of range")]);

    private int Offset(int? offset, string? cursor)
    {
        var value = offset ?? 0;
        if (value < 0)
        {
            throw Fail.Usage(UsageReason.BadInput, "offset must be 0 or more.", null, [new ProblemError("/offset", "badInput", "out of range")]);
        }
        if (value > options.MaxOffset)
        {
            throw Fail.Usage(UsageReason.BadInput, $"offset must be 0 to {options.MaxOffset} (Aronia:Query:MaxOffset).", "Continue with next as cursor instead.",
                [new ProblemError("/offset", "badInput", "out of range")]);
        }
        if (offset is not null && cursor is { Length: > 0 })
        {
            throw Fail.Usage(UsageReason.BadInput, "offset and cursor can't be used together.", "Send offset for a page without a cursor, or cursor without offset; continue any page with next as cursor.",
                [new ProblemError("/offset", "badInput", "with cursor")]);
        }
        return value;
    }

    /// <summary>
    /// What a valid offset costs beside a listing's page; 0 when the offset or cursor would be refused, so the cost budget never preempts the
    /// <c>badInput</c> problem the engine answers with.
    /// </summary>
    public int OffsetCost(int? offset, string? cursor) =>
        offset is { } value && (value < 0 || value > options.MaxOffset) ? 0
        : offset is not null && cursor is { Length: > 0 } ? 0
        : QueryCost.Offset(offset);

    /// <summary>
    /// Refuses a read that would cost more than <see cref="QueryOptions.CostBudget"/>. The site's own code
    /// (<see cref="Reading.SiteReader"/>) isn't a request, and what its templates include is its own to say.
    /// </summary>
    private void CheckCost(ReadScope scope, Selection selection, IReadOnlyList<ContentTypeSchema> types, int items, int weight = 0)
    {
        if (!scope.Typed && QueryCost.Over(options, [("", QueryCost.Of(scope.Schema, selection, types, items, weight))]) is { } over)
        {
            throw over;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Listings and single entries
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary><c>GET /entries</c>: a listing of a site's entries in a locale (entry fallback through the chain), filtered, sorted and paged.</summary>
    public async ValueTask<QueryResult> EntriesAsync(ReadScope scope, EntriesRequest request, CancellationToken ct)
    {
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var schema = scope.Schema;
        var site = scope.Site;
        var locale = Locale(site, request.Locale);
        var types = ResolveTypes(schema, request.Type, site);
        var where = QueryParser.ParseWhere(request.Where, types, Options.MaxWhereTerms);
        var sort = QueryParser.ParseSort(request.Sort, types);
        CheckHidden(where, sort, types, scope);
        var restricted = UsesRestrictedField(where, sort, types);
        var selection = CheckSelection(request.Selection ?? SelectParser.Parse(request.Select), schema, types);
        var limit = Limit(request.Limit);
        var offset = Offset(request.Offset, request.Cursor);
        CheckCost(scope, selection, types, limit, (request.Count ? QueryCost.Count : 0) + QueryCost.Offset(offset));
        var typeKeys = request.Type is null ? null : types.Select(t => t.Key).ToList();
        var cursor = request.Cursor is { Length: > 0 } supplied ? supplied : null;
        string? fingerprint = null;
        byte[]? key = null;
        string GetFingerprint()
        {
            if (fingerprint is not null)
            {
                return fingerprint;
            }
            var fingerprintParts = new List<string?> { site.Id, locale, string.Join(",", typeKeys ?? []), QueryCursor.CanonicalWhere(request.Where), string.Join(",", sort) };
            if (sort.Any(QueryParser.UsesSortKeys))
            {
                fingerprintParts.Add("keys:" + SortKeys.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return fingerprint = QueryCursor.Fingerprint([.. fingerprintParts]);
        }
        async ValueTask<byte[]> KeyAsync()
        {
            if (key is not null)
            {
                return key;
            }
            return key = await CursorKeyAsync(ct).ConfigureAwait(false);
        }
        KeysetPosition? after = cursor is null
            ? null
            : QueryCursor.Decode(cursor, GetFingerprint(), await KeyAsync(), sort.Count, (i, value) => QueryParser.IsSortValue(sort[i], value));
        var query = new DocumentQuery(scope.Source, site.Id, site.FallbackChain(locale), typeKeys, where, sort, scope.Reader.Filter, limit)
        {
            After = after,
            Offset = offset,
            Count = request.Count,
            SiteScopedOnly = types.Count > 0 && types.All(t => t.SiteScoped),
            Fields = StoredFields(selection, types.Count > 0 ? types : AllEntryTypes(schema), schema, scope.Reader),
        };
        var page = await Store.QueryDocumentsAsync(query, ct).ConfigureAwait(false);
        var hits = page.Items.Take(limit).ToList();
        string? next = page.Items.Count > limit
            ? QueryCursor.Encode(new KeysetPosition(hits[^1].SortValues, hits[^1].EntryId), GetFingerprint(), await KeyAsync())
            : null;

        var shaper = new DocumentShaper(this, scope, ct);
        var items = await shaper.ShapeAsync([.. hits.Select(h => new ShapeRequest(h, selection, locale))]).ConfigureAwait(false);
        var tags = new List<string>(shaper.Tags);
        foreach (var type in typeKeys ?? [.. schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key)])
        {
            tags.Add($"l:{site.Id}:{type}:{locale}");
        }
        var body = new JsonObject
        {
            ["items"] = new JsonArray([.. items]),
            ["next"] = next,
        };
        if (page.Total is { } total)
        {
            body["total"] = total;
        }
        return new QueryResult(body, tags, shaper.Restricted || restricted);
    }

    /// <summary>
    /// <c>GET /entries/counts</c>: how many of a listing's entries have each value of one field, the largest counts first
    /// (docs/spec/06-api.md#counts). It counts what <see cref="EntriesAsync"/> with the same site, types, locale and
    /// <c>where</c> lists. A reference's value is its stub, in the requested locale; a target that isn't live there, or that
    /// the reader doesn't see, is left out.
    /// </summary>
    public async ValueTask<QueryResult> CountsAsync(ReadScope scope, CountsRequest request, CancellationToken ct)
    {
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var site = scope.Site;
        var locale = Locale(site, request.Locale);
        var types = ResolveTypes(scope.Schema, request.Type, site);
        if (types.Count == 0)
        {
            throw Fail.Usage(UsageReason.BadInput, "Counting needs a type: the one whose entries are counted.", "Write type=article&by=tags.", [new ProblemError("/type", "badInput", "missing")]);
        }
        var by = QueryParser.ParseCountBy(request.By, types);
        var where = QueryParser.ParseWhere(request.Where, types, Options.MaxWhereTerms);
        CheckHidden(where, [], types, scope, by);
        var limit = Limit(request.Limit);
        var field = by.Content!;
        var rows = await Store.CountValuesAsync(new ValueCountQuery(
            new DocumentQuery(scope.Source, site.Id, site.FallbackChain(locale), [.. types.Select(t => t.Key)], where, [], scope.Reader.Filter, limit)
            {
                SiteScopedOnly = types.All(t => t.SiteScoped),
            }, field)
            {
                ReferenceChain = scope.Schema.ReadingChain(site, locale),
                AppliedKeysByType = by.AppliedKeysByType,
            }, ct).ConfigureAwait(false);
        var page = rows.Take(limit).Select(r => (Value: StoredJson.Parse(r.ValueJson)!, r.Count)).ToList();

        var tags = types.Select(t => $"l:{site.Id}:{t.Key}:{locale}").ToList();
        var restricted = UsesRestrictedField(where, [], types, by);
        var items = new JsonArray();
        if (field.Kind is FieldKind.Ref or FieldKind.Refs)
        {
            // A target that comes live, goes, or changes who sees it changes the answer without a publish of what refers to it.
            tags.AddRange(types.SelectMany(t => t.FindField(by.Name)!.Targets).Distinct(StringComparer.Ordinal).Select(t => $"l:{site.Id}:{t}:{locale}"));
            var shaper = new DocumentShaper(this, scope, ct);
            var stubs = await shaper.StubsAsync(types[0], types[0].FindField(by.Name)!, [.. page.Select(p => Guid.Parse((string)p.Value!))], locale).ConfigureAwait(false);
            foreach (var (value, count) in page)
            {
                // One that went between the two reads is left out.
                if (stubs.TryGetValue(Guid.Parse((string)value!), out var stub))
                {
                    items.Add((JsonNode)new JsonObject { ["value"] = stub, ["count"] = count });
                }
            }
            tags.AddRange(shaper.Tags);
            restricted |= shaper.Restricted;
        }
        else
        {
            foreach (var (value, count) in page)
            {
                items.Add((JsonNode)new JsonObject { ["value"] = value, ["count"] = count });
            }
        }
        return new QueryResult(new JsonObject { ["items"] = items, ["more"] = rows.Count > limit }, tags, restricted);
    }

    /// <summary><c>GET /entries/{id}</c>: one entry in a locale of the site (or the first locale of its chain where it is live).</summary>
    public ValueTask<QueryResult> EntryAsync(ReadScope scope, Guid id, string? locale, string? select, CancellationToken ct) =>
        EntryAsync(scope, id, locale, SelectParser.Parse(select), ct);

    /// <summary><c>GET /entries/{id}</c> with the selection already parsed (GraphQL compiles to it).</summary>
    public async ValueTask<QueryResult> EntryAsync(ReadScope scope, Guid id, string? locale, Selection select, CancellationToken ct)
    {
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var site = scope.Site;
        var requested = Locale(site, locale);
        var fields = StoredFields(select, AllEntryTypes(scope.Schema), scope.Schema, scope.Reader);
        var rows = await Store.GetReferencedAsync(scope.Source, site.Id, site.FallbackChain(requested), [id], null, null, ct, fields).ConfigureAwait(false);
        var row = rows.FirstOrDefault();
        if (row is { DocumentJson: not null, Locale: not null } && !scope.Reader.Sees(row.Visibility) && scope.Schema.FindType(row.Type) is not null)
        {
            // Live, but not for this reader: a direct read says so (docs/spec/09-security.md#visibility-m20).
            return QueryResult.RestrictedRead(scope.Reader, row.Visibility, $"Entry '{id}' in '{site.Id}' ({row.Locale}) is restricted.", [$"e:{id}"]);
        }
        if (row?.DocumentJson is null || row.Locale is null || !scope.Reader.Sees(row.Visibility) || scope.Schema.FindType(row.Type) is not { } type)
        {
            // Content that doesn't exist is not found.
            return QueryResult.Failed(Fail.NotFound(NotFoundReason.Entry, $"No entry '{id}' is published in '{site.Id}' ({requested}).").Problem, [$"e:{id}"]);
        }
        // By id, any entry can come back, a standalone component's too.
        var selection = CheckSelection(select, scope.Schema, [type], [.. scope.Schema.Types.Where(t => t.CanBeEntry)]);
        CheckCost(scope, selection, [type], 1);
        var shaper = new DocumentShaper(this, scope, ct);
        var hit = new DocumentHit(row.Id, row.SiteId, row.Locale, row.Type, row.Visibility, row.DocumentJson);
        var shaped = await shaper.ShapeAsync([new ShapeRequest(hit, selection, requested)]).ConfigureAwait(false);
        return new QueryResult(shaped[0], shaper.Tags, shaper.Restricted);
    }

    /// <summary><c>GET /sites/{site}/singletons/{type}</c>: the site's singleton of a type (and key), in the locale's chain.</summary>
    public ValueTask<QueryResult> SingletonAsync(ReadScope scope, string typeKey, string? key, string? locale, string? select, CancellationToken ct) =>
        SingletonAsync(scope, typeKey, key, locale, SelectParser.Parse(select), ct);

    /// <summary><c>GET /sites/{site}/singletons/{type}</c> with the selection already parsed (GraphQL compiles to it).</summary>
    public async ValueTask<QueryResult> SingletonAsync(ReadScope scope, string typeKey, string? key, string? locale, Selection select, CancellationToken ct)
    {
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var site = scope.Site;
        var requested = Locale(site, locale);
        var type = scope.Schema.FindType(typeKey);
        if (type is not { IsSingleton: true })
        {
            throw Fail.Usage(UsageReason.UnknownType, $"'{typeKey}' isn't a singleton type.",
                $"Singleton types: {string.Join(", ", scope.Schema.Types.Where(t => t.IsSingleton).Select(t => t.Key))}.", [new ProblemError("/type", "unknownType", typeKey)]);
        }
        if (type.AllowedSites is { } allowed && !allowed.Contains(site.Id))
        {
            // As a listing of the type in the site answers: the site can never have one.
            throw Fail.Usage(UsageReason.UnknownType, $"'{typeKey}' isn't allowed in the site '{site.Id}'.", null, [new ProblemError("/type", "unknownType", typeKey)]);
        }
        NoNul(key, "key", UsageReason.BadInput);
        if (type.SingletonKey is not null && key is null)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{typeKey}' is a keyed singleton; name it with key.", null, [new ProblemError("/key", "badInput", "missing")]);
        }
        var selection = CheckSelection(select, scope.Schema, [type]);
        CheckCost(scope, selection, [type], 1);
        var fields = StoredFields(selection, [type], scope.Schema, scope.Reader);
        var hit = await Store.GetSingletonAsync(scope.Source, site.Id, type.Key, key ?? "", site.FallbackChain(requested), ct, fields).ConfigureAwait(false);
        // A miss when the singleton is first published is purged by the publish's listing tag for the type.
        var tags = new List<string> { $"s:{site.Id}", $"l:{site.Id}:{type.Key}:{requested}" };
        if (hit is null || !scope.Reader.Sees(hit.Visibility))
        {
            return QueryResult.Failed(Fail.NotFound(NotFoundReason.Singleton, $"No '{typeKey}'{(key is null ? "" : $" '{key}'")} is published in '{site.Id}' ({requested}).").Problem, tags);
        }
        var shaper = new DocumentShaper(this, scope, ct);
        var shaped = await shaper.ShapeAsync([new ShapeRequest(hit, selection, requested)]).ConfigureAwait(false);
        tags.AddRange(shaper.Tags);
        return new QueryResult(shaped[0], tags, shaper.Restricted);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Trees, routes and the feed
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The deepest tree a request may ask for, and how deep it reads without <c>depth</c>.</summary>
    public const int MaxTreeDepth = 64;

    /// <summary>
    /// <c>GET /sites/{site}/tree</c>: a page of a tree walk (docs/spec/06-api.md#trees). The root page (the site's first
    /// top-level page live in the locale, or <c>root</c>) and its descendants down to <c>depth</c> levels come as a flat
    /// list in depth-first pre-order, siblings by sort key and then id, each item an entry with its <c>depth</c> below
    /// the root and whether it has children (<c>hasChildren</c>: a child live in the locale that the reader sees), its
    /// parent in <c>sys.parent</c>. Pages not live in the locale, or hidden from the reader, drop out with their
    /// descendants. A page holds at most <c>limit</c> items, fewer when the work budget (<see cref="QueryOptions.TreeBudget"/>
    /// pages hidden from the reader stepped over) runs out first; only <c>next: null</c> ends the walk. <c>next</c> is a
    /// sealed position (<see cref="TreeCursor"/>), not a snapshot: <c>meta.treeVersion</c> changes when the locale's tree
    /// may have changed, so a client paging through can tell.
    /// </summary>
    public async ValueTask<QueryResult> TreeAsync(ReadScope scope, TreeRequest request, CancellationToken ct)
    {
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var site = scope.Site;
        var locale = Locale(site, request.Locale);
        var depth = request.Depth ?? MaxTreeDepth;
        if (depth is < 0 or > MaxTreeDepth)
        {
            throw Fail.Usage(UsageReason.BadInput, $"depth must be 0 to {MaxTreeDepth}.", null, [new ProblemError("/depth", "badInput", "out of range")]);
        }
        var limit = Limit(request.Limit);
        var treeTypes = scope.Schema.Types.Where(t => t.IsTreePage).ToList();
        var selection = CheckSelection(request.Selection ?? SelectParser.Parse(request.Select), scope.Schema, treeTypes);
        CheckCost(scope, selection, treeTypes, limit, QueryCost.Tree);
        var cursor = request.Cursor is { Length: > 0 } supplied ? supplied : null;
        byte[]? key = null;
        async ValueTask<byte[]> KeyAsync()
        {
            if (key is not null)
            {
                return key;
            }
            return key = await CursorKeyAsync(ct).ConfigureAwait(false);
        }
        var fingerprint = cursor is null ? null : TreeCursor.Fingerprint(site.Id, locale, request.Root, depth);
        var after = cursor is null ? null : TreeCursor.Decode(cursor, fingerprint!, await KeyAsync().ConfigureAwait(false), depth);
        var page = await Store.GetTreePageAsync(new TreeQuery(scope.Source, site.Id, locale, request.Root, depth, limit, Math.Max(1, options.TreeBudget), scope.Reader.Filter,
            [.. treeTypes.Select(t => t.Key)]) { After = after, Fields = StoredFields(selection, treeTypes, scope.Schema, scope.Reader) }, ct).ConfigureAwait(false);
        var tags = new List<string> { $"r:{site.Id}:{locale}" };
        if (after is null && page.Items.Count == 0 && page.Next is null)
        {
            return QueryResult.Failed(Fail.NotFound(request.Root is null ? NotFoundReason.Route : NotFoundReason.Entry,
                request.Root is null ? $"'{site.Id}' has no root page live in {locale}." : $"No page '{request.Root}' is live in '{site.Id}' ({locale}).").Problem, tags);
        }
        // One snapshot reads the walk and its documents, so every item has one.
        var items = page.Items.Where(i => i.Document is not null).ToList();
        var shaper = new DocumentShaper(this, scope, ct);
        var shaped = await shaper.ShapeAsync([.. items.Select(i => new ShapeRequest(i.Document!, selection, locale))]).ConfigureAwait(false);
        for (var i = 0; i < items.Count; i++)
        {
            shaped[i]["depth"] = items[i].Depth;
            shaped[i]["hasChildren"] = items[i].HasChildren;
        }
        tags.AddRange(shaper.Tags);
        var body = new JsonObject
        {
            ["items"] = new JsonArray([.. shaped]),
            ["next"] = page.Next is { } next ? TreeCursor.Encode(next, fingerprint ??= TreeCursor.Fingerprint(site.Id, locale, request.Root, depth), await KeyAsync().ConfigureAwait(false)) : null,
        };
        return new QueryResult(body, tags, shaper.Restricted) { Meta = new JsonObject { ["treeVersion"] = page.Version } };
    }

    /// <summary>
    /// How storage cuts documents of these types for a selection: per type, its stored read keys and computed values,
    /// leaving out fields whose visibility doesn't admit the reader; null when the selection includes every field.
    /// </summary>
    private static DocumentFieldCut? StoredFields(Selection selection, IReadOnlyList<ContentTypeSchema> types, ContentSchema schema, Reader reader) =>
        selection.IncludesAll ? null : selection.CutFields(schema, types, reader);

    private static readonly ConditionalWeakTable<ContentSchema, List<ContentTypeSchema>> AllEntryTypeCache = new();

    private static readonly ConditionalWeakTable<ContentSchema, List<ContentTypeSchema>> EntryTypeCache = new();

    private static readonly ConditionalWeakTable<ContentSchema, string[]> PresetCache = new();

    /// <summary>Every type that can be an entry (for a read whose type is learned from the document).</summary>
    private static List<ContentTypeSchema> AllEntryTypes(ContentSchema schema) =>
        AllEntryTypeCache.GetValue(schema, static s => [.. s.Types.Where(t => t.CanBeEntry)]);

    /// <summary>
    /// <c>GET /sites/{site}/routes</c>: every canonical route of the site (a locale, or all) with <c>lastModified</c> and
    /// the page's <c>alternates</c>, for sitemaps and static builds, by locale and then entry id (one index range, so a
    /// page costs the same at any site size). Fallback routes are left out.
    /// </summary>
    public async ValueTask<QueryResult> RoutesAsync(ReadScope scope, string? locale, int? limit, string? cursor, CancellationToken ct)
    {
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var site = scope.Site;
        var only = locale is null ? null : Locale(site, locale);
        var size = Limit(limit);
        var fingerprint = QueryCursor.Fingerprint(site.Id, only, "routes", "entry");
        var key = await CursorKeyAsync(ct).ConfigureAwait(false);
        (string, Guid)? after = null;
        if (cursor is { Length: > 0 })
        {
            var position = QueryCursor.Decode(cursor, fingerprint, key, 1, (_, value) => value is not null && (only is null ? site.Locales.Contains(value) : value == only));
            after = (position.Values[0]!, position.EntryId);
        }
        var rows = await Store.ListRoutesAsync(scope.Source, site.Id, only, after, size + 1, scope.Reader.Filter, ct).ConfigureAwait(false);
        var page = rows.Take(size).ToList();
        var routes = await Store.GetCanonicalRoutesAsync(scope.Source, site.Id, [.. page.Select(r => r.EntryId).Distinct()], ct).ConfigureAwait(false);
        var byEntry = routes.ToLookup(r => r.EntryId);
        var restricted = false;
        var items = new JsonArray();
        foreach (var row in page)
        {
            var alternates = new JsonObject();
            foreach (var other in byEntry[row.EntryId].Where(r => r.Locale != row.Locale && scope.Reader.Sees(r.Visibility ?? Reader.PublicVisibility)))
            {
                alternates[other.Locale] = other.Path;
                restricted |= other.Visibility is { } v && v != Reader.PublicVisibility;
            }
            restricted |= byEntry[row.EntryId].Any(r => r.Locale == row.Locale && r.Visibility is { } v && v != Reader.PublicVisibility);
            items.Add((JsonNode)new JsonObject
            {
                ["path"] = row.Path,
                ["locale"] = row.Locale,
                ["id"] = row.EntryId.ToString(),
                ["type"] = row.Type,
                ["lastModified"] = Serialization.FieldJson.FormatInstant(row.LastModified),
                ["alternates"] = alternates,
            });
        }
        string? next = rows.Count > size ? QueryCursor.Encode(new KeysetPosition([page[^1].Locale], page[^1].EntryId), fingerprint, key) : null;
        var tags = (only is null ? site.Locales : [only]).Select(l => $"r:{site.Id}:{l}").ToList();
        return new QueryResult(new JsonObject { ["items"] = items, ["next"] = next }, tags, restricted);
    }

    private static readonly HashSet<string> FeedEvents = new(StringComparer.Ordinal)
    {
        EventTypes.EntryPublished.Name, EventTypes.EntryUnpublished.Name, EventTypes.EntryDeleted.Name, EventTypes.EntryMoved.Name, EventTypes.ChangesetPublished.Name,
        // A schema plan that moves reference prefixes (a pattern's literals changed) moves the pages below them.
        EventTypes.SchemaApplied.Name,
        // Who may read an entry changed (its own, or above it in the tree): an upsert or a remove, as the reader sees it.
        EventTypes.EntryVisibilityChanged.Name,
    };

    /// <summary>
    /// <c>GET /feed</c>: the change feed. It reads the event log after the cursor (never skipping a transaction that
    /// commits late) and reports, for each entry of the site (or shared and allowed in it) whose published state changed,
    /// its state now in the site: an <c>upsert</c> per locale where it is live (and the reader may see it), a
    /// <c>remove</c> per site locale where it isn't, was ever published and the reader could read it. <c>since=latest</c> starts at the end of the
    /// log now (empty items, <c>more</c> false). An event names its entry, the descendants whose URLs moved with it,
    /// a changeset's entries, every page below an anchor it moved, and the entries that refer to it when its title or URL
    /// changed (including going live), so a reader refreshes their answers too. A response names at most <c>limit</c>
    /// entries: an event naming more is reported over several responses (the cursor resumes inside it, after the last
    /// entry named, in id order). <c>next</c> is where to continue; <c>more</c> says whether there is more already. A
    /// cursor read before a <c>content.reset</c> (<c>system.reset</c>), or before the database moved to another Postgres server, is refused with <c>badCursor</c>: the reader starts
    /// over. A preview stack has no feed (it lists published changes).
    /// </summary>
    public async ValueTask<QueryResult> FeedAsync(ReadScope scope, string? since, int? limit, CancellationToken ct)
    {
        if (scope.Preview)
        {
            throw Fail.Usage(UsageReason.NotSupported, "The feed lists published changes; a preview token has none.", "Read the feed without the preview token.");
        }
        scope = Pin(scope);
        var site = scope.Site;
        var size = Limit(limit);
        var fingerprint = QueryCursor.Fingerprint(site.Id, "feed");
        var key = await CursorKeyAsync(ct).ConfigureAwait(false);
        var cursor = EventCursor.Start;
        if (since == "latest")
        {
            var end = await storage.EventLog.GetEndAsync(ct).ConfigureAwait(false);
            var start = QueryCursor.Encode(new KeysetPosition([end.TxId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                end.Position.ToString(System.Globalization.CultureInfo.InvariantCulture)], Guid.Empty), fingerprint, key);
            return new QueryResult(new JsonObject { ["items"] = new JsonArray(), ["next"] = start, ["more"] = false }, [], false) { Cacheable = false };
        }
        // Inside an event: its entries up to this id (in id order) were named already.
        Guid? resume = null;
        if (since is { Length: > 0 })
        {
            var position = QueryCursor.Decode(since, fingerprint, key, 2, (i, value) => i == 0
                ? ulong.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
                : long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _));
            cursor = new EventCursor(ulong.Parse(position.Values[0]!, System.Globalization.CultureInfo.InvariantCulture),
                long.Parse(position.Values[1]!, System.Globalization.CultureInfo.InvariantCulture));
            resume = position.EntryId == Guid.Empty ? null : position.EntryId;
            if (!await storage.EventLog.KnowsAsync(cursor, ct).ConfigureAwait(false))
            {
                throw Fail.Usage(UsageReason.BadCursor, "This cursor is from before the CMS's database moved to another server, so the feed can't go on from it.",
                    "Read every route again (GET /sites/{site}/routes) and then the feed from the start (leave since out).", [new ProblemError("/since", "badCursor", "database moved")]);
            }
        }
        var events = await storage.EventLog.ReadAsync(cursor, size, ct).ConfigureAwait(false);
        var changed = new Dictionary<Guid, DateTimeOffset>();
        // Entries whose earlier visibility, as these events give it, let the reader in.
        var seenBefore = new HashSet<Guid>();
        var last = cursor;
        Guid? stoppedAfter = null;
        var stopped = false;
        for (var e = 0; e < events.Count && !stopped; e++)
        {
            var logged = events[e];
            if (logged.Event.Type == EventTypes.ContentReset.Name && cursor != EventCursor.Start)
            {
                // system.reset deleted the content this cursor was read over, and names none of it: a reader going on
                // would keep what went. It reads everything again instead (the refusal is its signal).
                throw Fail.Usage(UsageReason.BadCursor, "The content was reset (system.reset) after this cursor, so the feed can't go on from it: it doesn't name what the reset deleted.",
                    "Read every route again (GET /sites/{site}/routes) and then the feed from the start (leave since out).", [new ProblemError("/since", "badCursor", "content reset")]);
            }
            var after = e == 0 ? resume : null;
            if (FeedEvents.Contains(logged.Event.Type))
            {
                var (ids, through) = await FeedEntriesAsync(site, logged.Event, after, size - changed.Count, ct).ConfigureAwait(false);
                Guid? walked = after;
                foreach (var id in ids)
                {
                    if (!changed.ContainsKey(id) && changed.Count >= size)
                    {
                        stopped = true;
                        break;
                    }
                    changed[id] = changed.TryGetValue(id, out var at) && at > logged.Event.At ? at : logged.Event.At;
                    walked = id;
                    if (id == logged.Event.EntryId && logged.Event.Type == EventTypes.EntryVisibilityChanged.Name && CouldReadBefore(logged.Event, scope.Reader))
                    {
                        seenBefore.Add(id);
                    }
                }
                // The anchors' pages were read only so far: the rest come next time.
                if (!stopped && through is { } bound)
                {
                    stopped = true;
                    walked = bound;
                }
                if (stopped)
                {
                    stoppedAfter = walked;
                    break;
                }
            }
            last = logged.Cursor;
        }
        var items = new JsonArray();
        if (changed.Count > 0)
        {
            var states = await Store.GetFeedStatesAsync(scope.Source, site.Id, changed.Keys, site.Locales, ct).ConfigureAwait(false);
            foreach (var (id, at) in changed.OrderBy(c => c.Value).ThenBy(c => c.Key))
            {
                // Another site's entries (and shared ones its types don't allow here) were never in this site's feed.
                if (!states.TryGetValue(id, out var state) || (state.EntrySiteId is { } owner && owner != site.Id)
                    || (state.EntrySiteId is null && scope.Schema.FindType(state.Type) is { AllowedSites: { } allowed } && !allowed.Contains(site.Id)))
                {
                    continue;
                }
                var type = scope.Schema.FindTypeOrAlias(state.Type);
                // What the reader never saw can't go for them: naming it would only tell them it is there.
                var seen = scope.Reader.Sees(state.LastVisibility) || seenBefore.Contains(id);
                foreach (var siteLocale in site.Locales)
                {
                    var live = state.Visibility.TryGetValue(siteLocale, out var visibility) && scope.Reader.Sees(visibility);
                    if (!live && !seen)
                    {
                        continue;
                    }
                    if (!live && !WasEverPublished(state, type, siteLocale))
                    {
                        continue;
                    }
                    items.Add((JsonNode)new JsonObject
                    {
                        ["kind"] = live ? "upsert" : "remove",
                        ["id"] = id.ToString(),
                        ["type"] = state.Type,
                        ["locale"] = siteLocale,
                        ["at"] = Serialization.FieldJson.FormatInstant(at),
                    });
                }
            }
        }
        var next = QueryCursor.Encode(new KeysetPosition([last.TxId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            last.Position.ToString(System.Globalization.CultureInfo.InvariantCulture)], stoppedAfter ?? Guid.Empty), fingerprint, key);
        return new QueryResult(new JsonObject { ["items"] = items, ["next"] = next, ["more"] = stopped || events.Count >= size }, [], false) { Cacheable = false };
    }

    /// <summary>
    /// Whether an <c>entry.visibilityChanged</c> says the reader could read the entry before it: by the effective visibility it was last
    /// live with. An explicit null is an entry that never was live; without the property (an older host wrote the event) it can't be
    /// told, and the remove is kept.
    /// </summary>
    private static bool CouldReadBefore(EventRecord logged, Reader reader)
    {
        if (!logged.Payload.TryGetPropertyValue("previous", out var previous))
        {
            return true;
        }
        if (previous is null)
        {
            return false;
        }
        if (previous is not JsonArray requirements)
        {
            return true;
        }
        var names = requirements.OfType<JsonArray>().Select(r => string.Join('|', r.Select(EventPayloads.Text).OfType<string>()));
        return reader.Sees(VisibilityRule.Parse(string.Join('&', names)).Encoded);
    }

    /// <summary>
    /// Whether a locale's variant (or, for a type without variants, its invariant part) was ever published: a remove is
    /// reported only where it means something. When it can't be told (the entry's parts can't be read, or the host
    /// doesn't know its type) it keeps the remove.
    /// </summary>
    private static bool WasEverPublished(FeedState state, ContentTypeSchema? type, string locale)
    {
        if (state.PublishedLocales is not { } published || type is null)
        {
            return true;
        }
        return type.HasVariants ? published.Contains(locale) : published.Contains(PartRow.Invariant);
    }

    /// <summary>
    /// The entries a feed event names after <paramref name="after"/>, in id order: its entry, the descendants whose URLs
    /// moved with it, a changeset's entries, the pages below the anchors it moved, and the entries that refer to it whose
    /// stub it changed (its <c>e:</c> tags). Those are read at most <paramref name="room"/> + 1 at a time; when more
    /// remain, <c>Through</c> is the last one read (the entries past it are left out, for the next response).
    /// </summary>
    private async ValueTask<(List<Guid> Ids, Guid? Through)> FeedEntriesAsync(SiteDefinition site, EventRecord logged, Guid? after, int room, CancellationToken ct)
    {
        var named = new SortedSet<Guid>();
        if (logged.Type == EventTypes.ChangesetPublished.Name)
        {
            foreach (var entry in EventPayloads.Items(logged.Payload["entries"]).OfType<JsonObject>())
            {
                if (EventPayloads.Id(entry["entry"]) is { } id)
                {
                    named.Add(id);
                }
            }
        }
        else if (logged.EntryId is { } entryId)
        {
            named.Add(entryId);
            // A tree page's descendants whose URLs moved with it (a parent's slug changed, or it moved).
            foreach (var descendant in EventPayloads.Items(logged.Payload["moved"]))
            {
                if (EventPayloads.Id(descendant) is { } id)
                {
                    named.Add(id);
                }
            }
        }
        // An anchor that moved (a mount page or a reference prefix): every page below it has a new URL.
        var anchors = logged.CacheTags
            .Where(t => t.StartsWith("a:", StringComparison.Ordinal))
            .Select(t => Guid.TryParse(t.AsSpan(2), out var anchor) ? anchor : Guid.Empty)
            .Where(a => a != Guid.Empty)
            .Distinct()
            .ToList();
        // The entries whose published answer showed this entry's stub or URL: a title or URL change (or going live) changed how they read.
        named.UnionWith(logged.CacheTags
            .Where(t => t.StartsWith("e:", StringComparison.Ordinal))
            .Select(t => Guid.TryParse(t.AsSpan(2), out var referrer) ? referrer : Guid.Empty)
            .Where(id => id != Guid.Empty));
        Guid? through = null;
        if (anchors.Count > 0)
        {
            var take = Math.Max(room, 0) + 1;
            var below = await Store.GetEntriesBelowAnchorsAsync(site.Id, anchors, after, take, ct).ConfigureAwait(false);
            named.UnionWith(below);
            if (below.Count == take)
            {
                through = below[^1];
            }
        }
        var ids = named.Where(id => (after is not { } a || id.CompareTo(a) > 0) && (through is not { } t || id.CompareTo(t) <= 0)).ToList();
        return (ids, through);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Resolve
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The catch-all route: <c>{ kind: "entry", entry, route, breadcrumbs }</c> for a page (its canonical route, or a
    /// fallback route in the site's <c>canonical</c> mode, with <c>route.canonical</c>), <c>{ kind: "redirect", location,
    /// status, locale }</c> for a redirect, <c>{ kind: "gone", locale }</c> for a manual redirect with status 410, or a
    /// 404 problem (<c>route</c>, or <c>gone</c> when the path redirects to a page that isn't live any more). Resolve is
    /// one route lookup plus one for the document (references add one per depth). In a preview stack, draft routes come
    /// first, and a published path whose page has another path (or none) in the stack redirects (or is gone), as it would
    /// once the stack is published.
    /// </summary>
    public ValueTask<QueryResult> ResolveAsync(ReadScope scope, string requested, string? select, DateTimeOffset now, CancellationToken ct) =>
        ResolveAsync(scope, requested, null, SelectParser.Parse(select), now, ct);

    /// <summary>
    /// Resolve in a locale: <paramref name="locale"/> names it (required on a site with a host per locale, where a path
    /// doesn't say its locale; elsewhere the path's own locale when left out, and a locale given is the one looked in).
    /// </summary>
    public ValueTask<QueryResult> ResolveAsync(ReadScope scope, string requested, string? locale, string? select, DateTimeOffset now, CancellationToken ct) =>
        ResolveAsync(scope, requested, locale, SelectParser.Parse(select), now, ct);

    /// <summary>Resolve with the selection already parsed (GraphQL compiles to it).</summary>
    public ValueTask<QueryResult> ResolveAsync(ReadScope scope, string requested, string? requestedLocale, Selection select, DateTimeOffset now, CancellationToken ct) =>
        ResolveAsync(scope, RequestedPath.AsGiven(requested), requestedLocale, select, now, ct);

    /// <summary>Resolve a path whose form in the URL is known: what a prefix redirect keeps of it is as it was written there.</summary>
    public async ValueTask<QueryResult> ResolveAsync(ReadScope scope, RequestedPath written, string? requestedLocale, Selection select, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(written);
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var site = scope.Site;
        var answer = await AnswerAsync(scope, written, requestedLocale, now, ct).ConfigureAwait(false);
        var (locale, path, tags, miss) = (answer.Locale, answer.Path, answer.Tags, answer.Miss);
        if (answer.Route is not { } route || path is null)
        {
            return QueryResult.Failed(Fail.NotFound(NotFoundReason.Route,
                path is null ? $"Nothing is published at '{written.Path}'." : $"Nothing is published at '{path}' in '{site.Id}'.").Problem, miss);
        }
        if (answer.Page is { } page)
        {
            return await ResolvedEntryAsync(scope, page, locale, path, page == route ? null : page.Path, select, [.. tags], [.. miss], ct).ConfigureAwait(false);
        }
        if (answer.Location is { } location)
        {
            return Redirect(location, answer.Status, [.. tags], answer.LocationLocale);
        }
        if (route.IsGone)
        {
            return Gone(route.Locale, [.. tags]);
        }
        return route.Kind == RouteRow.Fallback
            ? QueryResult.Failed(Fail.NotFound(NotFoundReason.Gone, $"'{path}' falls back to a page that isn't live in '{site.Id}'.").Problem, miss)
            : QueryResult.Failed(Fail.NotFound(NotFoundReason.Gone, $"'{path}' in '{site.Id}' was published once; what was there isn't live any more.").Problem, [.. miss, .. tags]);
    }

    /// <summary>
    /// What answers at an address of the site, by the rules of <see cref="ResolveAsync(ReadScope, RequestedPath, string?, Selection, DateTimeOffset, CancellationToken)"/>
    /// (which goes by the same answer), without the page's document: the route that matched, and the page it serves or
    /// where it sends the visitor. A page whose document is gone meanwhile is nothing, as resolve says it.
    /// </summary>
    public async ValueTask<AddressAnswer> AnswersAsync(ReadScope scope, RequestedPath written, string? requestedLocale, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(written);
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var answer = await AnswerAsync(scope, written, requestedLocale, now, ct).ConfigureAwait(false);
        if (answer.Page is not { } page)
        {
            return answer;
        }
        var row = (await Store.GetReferencedAsync(scope.Source, scope.Site.Id, [page.Locale], [page.EntryId], [], null, ct).ConfigureAwait(false)).FirstOrDefault();
        return row is { DocumentJson: not null, Locale: not null } ? answer with { Visibility = row.Visibility } : answer with { Route = null, Page = null };
    }

    /// <summary>The one place that says what a requested path leads to: a page, a redirect, something gone or nothing.</summary>
    private async ValueTask<AddressAnswer> AnswerAsync(ReadScope scope, RequestedPath written, string? requestedLocale, DateTimeOffset now, CancellationToken ct)
    {
        var site = scope.Site;
        if (written.Path.Length == 0)
        {
            throw Fail.Usage(UsageReason.BadPath, "Resolve needs a path.", "Send ?path=/your/page.");
        }
        if (requestedLocale is null && !site.PathsNameLocale)
        {
            throw Fail.Usage(UsageReason.MissingLocale, $"'{site.Id}' serves each locale on its own host, so a path doesn't say its locale: name it.",
                $"Send ?locale= ({string.Join(", ", site.Locales)}) with the path, or resolve the full URL with GET /resolve?url=.",
                [new ProblemError("/locale", "missingLocale", "missing")]);
        }
        var normalized = written.Normalized;
        var (match, locale, path, miss) = await LookUpAsync(scope, normalized, requestedLocale, now, ct).ConfigureAwait(false);
        var askedLocale = locale;
        var letterCase = false;
        if (match is null && path is not null && RoutePaths.FoldedPath(site, path) is { } foldedPath)
        {
            // Only a miss is looked up again, lower-cased, through the same indexed lookup: a hit costs nothing more. The
            // retry sends its own route statements together where the store can (docs/spec/06-api.md#endpoints).
            var folded = await LookUpAsync(scope, foldedPath, requestedLocale, now, ct, together: true).ConfigureAwait(false);
            miss = [.. miss.Concat(folded.Miss).Distinct(StringComparer.Ordinal)];
            if (folded.Match is not null)
            {
                match = folded.Match;
                locale = folded.Locale;
                letterCase = true;
            }
        }
        var tags = new List<string>();
        var answer = new AddressAnswer(locale, path) { Tags = tags, Miss = miss, LetterCase = letterCase };
        if (match is null || path is null)
        {
            return answer;
        }
        var route = match.Route;
        answer = answer with { Route = route };
        if (letterCase && askedLocale != locale && askedLocale != route.Locale)
        {
            tags.Add($"r:{site.Id}:{askedLocale}");
        }
        if (letterCase && route.Kind is RouteRow.Canonical or RouteRow.Fallback)
        {
            if (route.Kind == RouteRow.Canonical)
            {
                tags.Add($"r:{site.Id}:{locale}");
                tags.Add($"e:{route.EntryId}");
                var redirect = new RouteRow(site.Id, locale, route.Path, route.EntryId, RouteRow.Redirect, now) { Status = 301, Location = route.Path };
                return Done(answer with { Route = redirect, Location = route.Path, Status = 301, LocationLocale = route.Locale });
            }
            // A fallback route is temporary. In redirect mode keep its status and target; in canonical mode go to the
            // fallback route's own address, never permanently to the fallback locale's.
            var target = FallbackTarget(site, locale, await LiveRoutesAsync(scope, route.EntryId, ct).ConfigureAwait(false));
            if (target is null)
            {
                return Done(answer);
            }
            var (location, status, targetLocale) = route.Status is { } fallbackStatus
                ? (target.Path, fallbackStatus, target.Locale)
                : (route.Path, 301, route.Locale);
            tags.Add($"r:{site.Id}:{locale}");
            if (route.Locale != locale)
            {
                tags.Add($"r:{site.Id}:{route.Locale}");
            }
            if (target.Locale != locale)
            {
                tags.Add($"r:{site.Id}:{target.Locale}");
            }
            tags.Add($"e:{route.EntryId}");
            var fallbackRedirect = new RouteRow(site.Id, locale, route.Path, route.EntryId, RouteRow.Redirect, now) { Status = status, Location = location };
            return Done(answer with { Route = fallbackRedirect, Location = location, Status = status, LocationLocale = targetLocale });
        }
        switch (route.Kind)
        {
            case RouteRow.Canonical:
            {
                if (route.AnchorRouteId is { } anchor)
                {
                    // The URL hangs off an anchor: a publish that moves the anchor purges this response without touching the entry.
                    tags.Add($"a:{anchor}");
                }
                return answer with { Page = route };
            }
            case RouteRow.Fallback:
            {
                // The page isn't live in this locale; its route serves (or redirects to) the first live locale of the chain.
                var target = FallbackTarget(site, locale, await LiveRoutesAsync(scope, route.EntryId, ct).ConfigureAwait(false));
                if (target is null)
                {
                    return answer;
                }
                tags.Add($"e:{route.EntryId}");
                return route.Status is { } status
                    ? Done(answer with { Location = target.Path, Status = status, LocationLocale = target.Locale })
                    : answer with { Page = target };
            }
            default:
            {
                if (route.IsGone)
                {
                    if (route.SourceEntryId is { } goneEntry)
                    {
                        tags.Add($"e:{goneEntry}");
                    }
                    tags.Add($"r:{site.Id}:{locale}");
                    if (route.Locale != locale)
                    {
                        tags.Add($"r:{site.Id}:{route.Locale}");
                    }
                    return answer with { Status = route.Status ?? 410 };
                }
                var needsTargetRoutes = !(route.Kind == RouteRow.PrefixRedirect && match.TargetPrefix is not null)
                    && route.Location is null && route.EntryId != route.SourceEntryId;
                var targetRoutes = needsTargetRoutes ? await LiveRoutesAsync(scope, route.EntryId, ct).ConfigureAwait(false) : [];
                var (location, targetLocale, tagEntry) = RedirectLocation(site, route, match, written, askedLocale, letterCase, targetRoutes);
                if (tagEntry)
                {
                    tags.Add($"e:{route.EntryId}");
                }
                if (location is null)
                {
                    return answer;
                }
                tags.Add($"r:{site.Id}:{locale}");
                if (route.Locale != locale)
                {
                    tags.Add($"r:{site.Id}:{route.Locale}");
                }
                if (route.SourceEntryId is { } source)
                {
                    tags.Add($"e:{source}");
                }
                return Done(answer with { Location = location, Status = route.Status ?? 301, LocationLocale = targetLocale },
                    PrefixTargetsAsked(site, route, match, written, askedLocale, targetRoutes));
            }
        }

        AddressAnswer Done(AddressAnswer candidate, bool prefixMiss = false) =>
            prefixMiss || (letterCase && ReturnsTo(site, written, askedLocale, candidate.Location, candidate.LocationLocale))
                ? Missed()
                : candidate;
        AddressAnswer Missed() => new(askedLocale, path)
        {
            Tags = tags,
            Miss = [.. miss, .. tags.Where(t => !miss.Contains(t, StringComparer.Ordinal))],
        };
    }

    /// <summary>The redirect another locale has at a path of <paramref name="locale"/>'s that counts there (see its use in resolve).</summary>
    private static RouteMatch? OfAnotherLocale(SiteDefinition site, string locale, IReadOnlyList<RouteMatch> redirects) =>
        redirects.FirstOrDefault(m => site.LocaleOfPath(m.Route.Path) == locale && (m.Route.Kind == RouteRow.Redirect || m.Route.Path != "/"));

    /// <summary>What a fallback route serves: the page in the first locale of the chain where it is live.</summary>
    private static RouteRow? FallbackTarget(SiteDefinition site, string locale, IReadOnlyCollection<RouteRow> routes) =>
        site.Fallbacks(locale).Select(l => routes.FirstOrDefault(r => r.Kind == RouteRow.Canonical && r.Locale == l)).FirstOrDefault(r => r is not null);

    /// <summary>
    /// The page a redirect without a location leads to. Route history redirects within the locale; a page that isn't live there any
    /// more is gone. A manual redirect goes to the target's URL in the first locale of the chain where it is live, as planned.
    /// </summary>
    internal static RouteRow? RedirectTarget(SiteDefinition site, RouteRow redirect, IReadOnlyCollection<RouteRow> routes) => redirect.SourceEntryId is null
        ? routes.FirstOrDefault(r => r.Locale == redirect.Locale)
        : site.FallbackChain(redirect.Locale).Select(l => routes.FirstOrDefault(r => r.Kind == RouteRow.Canonical && r.Locale == l)).FirstOrDefault(r => r is not null);

    /// <summary>
    /// Whether each of many addresses leads somewhere for the reader, by the rules of <see cref="ResolveAsync(ReadScope, string, string?, Selection, DateTimeOffset, CancellationToken)"/>
    /// but in a constant number of reads: true for a page (one that is restricted to the reader too), a redirect and a gone answer
    /// (410), false for nothing or a path whose page is gone from route history, and null for what this doesn't decide, which resolve
    /// then does: anything in a preview stack, and a page of a type this host doesn't know.
    /// </summary>
    public async ValueTask<IReadOnlyList<bool?>> LeadsSomewhereAsync(ReadScope scope, IReadOnlyList<(string? Locale, string Path)> addresses, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var leads = new bool?[addresses.Count];
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        if (scope.Source is StackSource)
        {
            return leads;
        }
        var site = scope.Site;
        var asked = new List<(int Index, string Locale, string Path, bool Named, RequestedPath Written)>();
        for (var i = 0; i < leads.Length; i++)
        {
            var (locale, path) = addresses[i];
            // What resolve refuses, no page can have.
            if (path.Length == 0 || (locale is null ? !site.PathsNameLocale : !site.Locales.Contains(locale)) || RequestedPath.AsGiven(path).Normalized is not { } normalized)
            {
                leads[i] = false;
                continue;
            }
            asked.Add((i, locale ?? site.LocaleOfPath(normalized), normalized, locale is not null, RequestedPath.AsGiven(path)));
        }
        var found = asked.Count == 0 ? [] : (await Store.FindRoutesAsync(site.Id, [.. asked.Select(a => (a.Locale, a.Path))], now, ct).ConfigureAwait(false)).ToArray();
        var locales = asked.Select(a => a.Locale).ToArray();
        var caseFound = new bool[asked.Count];
        var missed = !site.PathsNameLocale || site.Locales.Count == 1 ? [] : Enumerable.Range(0, asked.Count).Where(i => found[i] is null && !asked[i].Named).ToList();
        if (missed.Count > 0)
        {
            var redirects = await Store.FindRedirectsAsync(site.Id, [.. missed.Select(i => ((IReadOnlyList<string>)[.. site.Locales.Where(l => l != asked[i].Locale)], asked[i].Path))], now, ct).ConfigureAwait(false);
            for (var i = 0; i < missed.Count; i++)
            {
                found[missed[i]] = OfAnotherLocale(site, asked[missed[i]].Locale, redirects[i]);
            }
        }
        // A miss with an upper-case letter is looked up again lower-cased, as resolve does, in the same few statements for all.
        var folded = new List<(int Index, string Locale, string Path, bool Named)>();
        for (var i = 0; i < asked.Count; i++)
        {
            if (found[i] is null && RoutePaths.FoldedPath(site, asked[i].Path) is { } lower)
            {
                var locale = asked[i].Named ? asked[i].Locale : site.LocaleOfPath(lower);
                folded.Add((i, locale, lower, asked[i].Named));
            }
        }
        if (folded.Count > 0)
        {
            var foldedFound = (await Store.FindRoutesAsync(site.Id, [.. folded.Select(a => (a.Locale, a.Path))], now, ct).ConfigureAwait(false)).ToArray();
            var foldedMissed = !site.PathsNameLocale || site.Locales.Count == 1 ? [] : Enumerable.Range(0, folded.Count).Where(i => foldedFound[i] is null && !folded[i].Named).ToList();
            if (foldedMissed.Count > 0)
            {
                var redirects = await Store.FindRedirectsAsync(site.Id, [.. foldedMissed.Select(i => ((IReadOnlyList<string>)[.. site.Locales.Where(l => l != folded[i].Locale)], folded[i].Path))], now, ct).ConfigureAwait(false);
                for (var i = 0; i < foldedMissed.Count; i++)
                {
                    foldedFound[foldedMissed[i]] = OfAnotherLocale(site, folded[foldedMissed[i]].Locale, redirects[i]);
                }
            }
            for (var i = 0; i < folded.Count; i++)
            {
                if (foldedFound[i] is { } match)
                {
                    found[folded[i].Index] = match;
                    caseFound[folded[i].Index] = true;
                    locales[folded[i].Index] = folded[i].Locale;
                }
            }
        }
        var matches = new List<(int Index, string Locale, RouteMatch Match, bool Case, RequestedPath Written, string AskedLocale)>();
        for (var i = 0; i < asked.Count; i++)
        {
            if (found[i] is { } match)
            {
                matches.Add((asked[i].Index, locales[i], match, caseFound[i], asked[i].Written, asked[i].Locale));
            }
            else
            {
                leads[asked[i].Index] = false;
            }
        }

        // Where a redirect or a fallback route goes depends on the page's own routes.
        static bool ByEntry(RouteMatch match) => match.Route is { Kind: RouteRow.Fallback }
            || match is { TargetPrefix: null, Route: { Kind: not RouteRow.Canonical, Location: null } route } && route.EntryId != route.SourceEntryId;
        var entries = matches.Select(m => m.Match).Where(ByEntry).Select(m => m.Route.EntryId).Distinct().ToList();
        var routes = (entries.Count == 0 ? [] : await Store.GetRoutesAsync(scope.Source, site.Id, entries, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var pages = new List<(int Index, string Locale, Guid Entry)>();
        foreach (var (index, locale, match, wasCase, written, askedLocale) in matches)
        {
            switch (match)
            {
                case { Route: { Kind: RouteRow.Canonical } route } when wasCase:
                    // Resolve sends a wrong-case path to the page's canonical address with a permanent redirect, unless it
                    // would lead back to the asked path.
                    leads[index] = !ReturnsTo(site, written, askedLocale, route.Path, route.Locale);
                    break;
                case { Route: { Kind: RouteRow.Canonical } route }:
                    pages.Add((index, route.Locale, route.EntryId));
                    break;
                case { Route: { Kind: RouteRow.Fallback } route }:
                    var target = FallbackTarget(site, locale, [.. routes[route.EntryId]]);
                    if (wasCase)
                    {
                        // Redirect mode keeps its status and goes to the fallback locale's URL; canonical mode goes to the
                        // fallback route's own address. Either way the fallback route must be live.
                        var (location, locationLocale) = target is null ? (null, null)
                            : route.Status is not null ? (target.Path, target.Locale)
                            : (route.Path, route.Locale);
                        leads[index] = location is not null && !ReturnsTo(site, written, askedLocale, location, locationLocale);
                        break;
                    }
                    if (target is null || route.Status is not null)
                    {
                        leads[index] = target is not null;
                        break;
                    }
                    pages.Add((index, target.Locale, target.EntryId));
                    break;
                case { } redirect:
                    var leadsSomewhere = redirect.Route.IsGone || (ByEntry(redirect) ? RedirectTarget(site, redirect.Route, [.. routes[redirect.Route.EntryId]]) is not null
                        : redirect.TargetPrefix is not null || redirect.Route.Location is not null);
                    if (leadsSomewhere && !redirect.Route.IsGone && (wasCase || redirect.Route.Kind == RouteRow.PrefixRedirect))
                    {
                        var needsTargetRoutes = !(redirect.Route.Kind == RouteRow.PrefixRedirect && redirect.TargetPrefix is not null)
                            && redirect.Route.Location is null && redirect.Route.EntryId != redirect.Route.SourceEntryId;
                        IReadOnlyList<RouteRow> targetRoutes = needsTargetRoutes ? [.. routes[redirect.Route.EntryId]] : [];
                        if (PrefixTargetsAsked(site, redirect.Route, redirect, written, askedLocale, targetRoutes))
                        {
                            leadsSomewhere = false;
                        }
                        else if (wasCase)
                        {
                            var (location, targetLocale, _) = RedirectLocation(site, redirect.Route, redirect, written, askedLocale, true, targetRoutes);
                            if (location is not null && ReturnsTo(site, written, askedLocale, location, targetLocale))
                            {
                                leadsSomewhere = false;
                            }
                        }
                    }
                    leads[index] = leadsSomewhere;
                    break;
            }
        }
        foreach (var locale in pages.GroupBy(p => p.Locale, StringComparer.Ordinal))
        {
            // As stubs: only whether there is a document, and of which type, is asked.
            var rows = (await Store.GetReferencedAsync(scope.Source, site.Id, [locale.Key], [.. locale.Select(p => p.Entry).Distinct()], [], null, ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
            foreach (var page in locale)
            {
                leads[page.Index] = rows.GetValueOrDefault(page.Entry) is not { DocumentJson: not null, Locale: not null } row ? false
                    : scope.Schema.FindType(row.Type) is not null ? true : null;
            }
        }
        return leads;
    }

    /// <summary>
    /// A redirect target as a path of this site when it is relative, on the visitor's own host, or an absolute URL on one
    /// of the site's own origins; null on another host or when no address resolves.
    /// </summary>
    private RequestedPath? OnSitePath(SiteDefinition site, RequestedPath from, string target, string? askedLocale)
    {
        if (from.Follow(target) is not { } url)
        {
            return null;
        }
        if (url.Host == RequestedPath.OwnHost)
        {
            return RequestedPath.OfUrl(url);
        }
        return url.Scheme is "http" or "https" && urlSites?.Match(url) is { } match && match.Site.Id == site.Id
            && (site.PathsNameLocale || match.Locale is null || match.Locale == askedLocale)
            ? RequestedPath.OfUrl(url)
            : null;
    }

    /// <summary>Whether a redirect target is a path of this site: relative, on its own host, or an absolute URL on one of its origins.</summary>
    private bool OnSiteTarget(SiteDefinition site, RequestedPath from, string target, string? askedLocale) =>
        OnSitePath(site, from, target, askedLocale) is not null;

    /// <summary>
    /// Whether a redirect location leads back to the path that was asked, compared as it was asked after decoding (and as
    /// an absolute URL on one of this site's own origins).
    /// </summary>
    private bool ReturnsTo(SiteDefinition site, RequestedPath asked, string? askedLocale, string? location, string? locationLocale)
    {
        if (location is null || asked.Normalized is not { } queried)
        {
            return false;
        }
        if (!site.PathsNameLocale && locationLocale is not null && askedLocale is not null && locationLocale != askedLocale)
        {
            return false;
        }
        return OnSitePath(site, asked, location, askedLocale)?.Normalized is { } normalized
            && string.Equals(normalized, queried, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether a prefix redirect found for the asked path doesn't apply because the path as written is at or below the
    /// redirect's target, as the SQL rule does for exact paths, and with an absolute URL on one of the site's own origins:
    /// a target at or below the redirect's own path tells the visitor they are already where it would send them.
    /// </summary>
    private bool PrefixTargetsAsked(SiteDefinition site, RouteRow route, RouteMatch match, RequestedPath asked, string? askedLocale,
        IReadOnlyList<RouteRow> targetRoutes)
    {
        if (route.Kind != RouteRow.PrefixRedirect || asked.Normalized is not { } queried)
        {
            return false;
        }
        var (target, _, _) = RedirectLocationTarget(site, route, match, targetRoutes);
        if (target is null || OnSitePath(site, asked, target, askedLocale)?.Normalized is not { } targetPath)
        {
            return false;
        }
        var prefix = RoutePaths.Normalize(route.Path) ?? route.Path;
        return AtOrBelow(targetPath, prefix, StringComparison.OrdinalIgnoreCase) && AtOrBelow(queried, targetPath, StringComparison.Ordinal);
    }

    private static bool AtOrBelow(string path, string at, StringComparison comparison) =>
        at == "/" ? path.StartsWith('/') : path.Equals(at, comparison) || path.StartsWith(at + "/", comparison);

    /// <summary>
    /// Where a redirect route points, its locale, and whether its target is an entry's live route. A prefix redirect
    /// found by the letter-case retry lower-cases the rest of the path on this site and keeps it as asked on another host.
    /// </summary>
    private (string? Location, string? Locale, bool TagEntry) RedirectLocation(SiteDefinition site, RouteRow route, RouteMatch match, RequestedPath written,
        string? askedLocale, bool letterCase, IReadOnlyList<RouteRow> targetRoutes)
    {
        var (target, targetLocale, entryTarget) = RedirectLocationTarget(site, route, match, targetRoutes);
        if (target is null)
        {
            return (null, null, entryTarget);
        }
        var anchor = route.Kind == RouteRow.PrefixRedirect ? match.TargetPrefix : null;
        var rest = "";
        if (route.Kind == RouteRow.PrefixRedirect && match.Rest is { Length: > 0 })
        {
            rest = letterCase && OnSiteTarget(site, written, target, askedLocale) ? written.BelowLower(route.Path) : written.Below(route.Path);
        }
        var location = anchor is not null ? RouteRow.Join(anchor, rest)
            : rest.Length > 0 ? target.TrimEnd('/') + "/" + rest : target;
        return (location, targetLocale, entryTarget);
    }

    /// <summary>Where a redirect route points (before a prefix redirect's rest is added), its locale, and whether its target is an entry's live route.</summary>
    private static (string? Target, string? Locale, bool EntryTarget) RedirectLocationTarget(SiteDefinition site, RouteRow route, RouteMatch match,
        IReadOnlyList<RouteRow> targetRoutes)
    {
        var targetLocale = route.Locale;
        var entryTarget = false;
        var anchor = route.Kind == RouteRow.PrefixRedirect ? match.TargetPrefix : null;
        string? target;
        if (anchor is not null)
        {
            target = anchor;
        }
        else
        {
            target = RouteRow.CleanLocation(route.Location);
            if (target is null && route.EntryId != route.SourceEntryId)
            {
                var targetRoute = RedirectTarget(site, route, targetRoutes);
                target = targetRoute?.Path;
                targetLocale = targetRoute?.Locale;
                entryTarget = true;
            }
            else if (target is not null && !target.StartsWith('/'))
            {
                targetLocale = null;
            }
        }
        return (target, targetLocale, entryTarget);
    }

    /// <summary>What was found for a path, in which locale, and the tags an answer that finds nothing there carries.</summary>
    private sealed record PathLookup(RouteMatch? Match, string Locale, string? Path, List<string> Miss);

    /// <summary>Looks one normalised path up, in the locale named or the path's own; null, a path that can never match, finds nothing.</summary>
    private async ValueTask<PathLookup> LookUpAsync(ReadScope scope, string? path, string? requestedLocale, DateTimeOffset now, CancellationToken ct, bool together = false)
    {
        var site = scope.Site;
        var locale = requestedLocale is not null ? Locale(site, requestedLocale) : path is null ? site.DefaultLocale : site.LocaleOfPath(path);
        var miss = new List<string> { $"r:{site.Id}:{locale}" };
        if (path is null)
        {
            return new PathLookup(null, locale, null, miss);
        }
        var match = await FindAsync(scope, locale, path, now, ct, together).ConfigureAwait(false);
        if (match is null && requestedLocale is null && site.PathsNameLocale)
        {
            // A path that was another locale's before the site's default locale or URL strategy changed: its redirects stay
            // that locale's (and lead to its URLs) while nothing of the path's own locale is there. Only a redirect at a path
            // in the path's own locale's space counts, never a prefix redirect at the root (another locale's old root would
            // catch every miss), and the first locale in the site's order wins.
            var others = site.Locales.Where(l => l != locale).ToList();
            if (others.Count > 0)
            {
                miss.AddRange(others.Select(other => $"r:{site.Id}:{other}"));
                match = OfAnotherLocale(site, locale, await Store.FindRedirectsAsync(site.Id, others, path, now, ct).ConfigureAwait(false));
            }
        }
        return new PathLookup(match, locale, path, miss);
    }

    /// <summary>
    /// An entry's canonical routes in the scope, members-only ones included (M20): a fallback route or a redirect leads to
    /// the page, which then answers <c>restricted</c> to a reader it doesn't admit, as at its own path.
    /// </summary>
    private async ValueTask<List<RouteRow>> LiveRoutesAsync(ReadScope scope, Guid entryId, CancellationToken ct) =>
        [.. await Store.GetRoutesAsync(scope.Source, scope.Site.Id, [entryId], ct).ConfigureAwait(false)];

    /// <summary>
    /// What a path matches in the scope. Published reads match the routes table. A stack first looks for draft routes
    /// at the path (the highest layer whose route is still the entry's route in the stack wins); a published canonical
    /// route then counts only while it is still its page's route in the stack: a page the stack moves gets a redirect to
    /// its new path, and one the stack takes down (a tombstone, no path in its layer) is gone. The same goes for a page
    /// that a prefix redirect leads to.
    /// </summary>
    private async ValueTask<RouteMatch?> FindAsync(ReadScope scope, string locale, string path, DateTimeOffset now, CancellationToken ct, bool together = false)
    {
        var site = scope.Site;
        if (scope.Source is StackSource stack)
        {
            // The overlay's routes first: a merged page's path may be one no layer has on its own.
            var holders = (stack.Overlay?.Routes ?? []).Where(r => r.Locale == locale && r.Path == path && r.SiteId == site.Id).Select(r => r.EntryId)
                .Concat(await Store.FindDraftRouteHoldersAsync(stack, site.Id, locale, path, ct).ConfigureAwait(false)).ToList();
            if (holders.Count > 0)
            {
                var routes = await Store.GetCanonicalRoutesAsync(scope.Source, site.Id, [.. holders.Distinct()], ct).ConfigureAwait(false);
                foreach (var id in holders)
                {
                    if (routes.FirstOrDefault(r => r.EntryId == id && r.Locale == locale && r.Path == path) is { } route)
                    {
                        return new RouteMatch(route, null, null);
                    }
                }
            }
        }
        var match = await Store.FindRouteAsync(site.Id, locale, path, now, ct, together && scope.Source is PublishedSource).ConfigureAwait(false);
        if (scope.Source is StackSource && match is { Route.Kind: RouteRow.PrefixRedirect, TargetPrefix: { } target })
        {
            // It leads below the anchor's published path, where another page may be in the stack: the page meant is the one published there.
            var below = await Store.FindRouteAsync(site.Id, locale, RouteRow.Join(target, match.Rest ?? ""), now, ct).ConfigureAwait(false);
            if (below?.Route is { Kind: RouteRow.Canonical } page)
            {
                return new RouteMatch(new RouteRow(site.Id, locale, path, page.EntryId, RouteRow.Redirect, now) { Status = 301 }, null, null);
            }
        }
        if (scope.Source is StackSource && match?.Route is { Kind: RouteRow.Canonical } published)
        {
            var routes = await Store.GetCanonicalRoutesAsync(scope.Source, site.Id, [published.EntryId], ct).ConfigureAwait(false);
            if (routes.FirstOrDefault(r => r.Locale == locale) is not { } current || current.Path != path)
            {
                // As route history would after publishing the stack: a redirect to the page's path in the stack, or gone.
                return new RouteMatch(new RouteRow(site.Id, locale, path, published.EntryId, RouteRow.Redirect, now) { Status = 301 }, null, null);
            }
        }
        return match;
    }

    /// <summary>
    /// A redirect: its location, status and, when the location is a path of the site, the locale it is a URL of (with a
    /// host per locale, the host to put in front of it is that locale's origin).
    /// </summary>
    private static QueryResult Redirect(string location, int status, List<string> tags, string? locale)
    {
        var body = new JsonObject { ["kind"] = "redirect", ["location"] = location, ["status"] = status };
        if (locale is not null && location.StartsWith('/'))
        {
            body["locale"] = locale;
        }
        return new QueryResult(body, tags, false);
    }

    /// <summary>A manual redirect with status 410: the path is gone for good, in a locale.</summary>
    private static QueryResult Gone(string locale, List<string> tags) =>
        new(new JsonObject { ["kind"] = "gone", ["locale"] = locale }, tags, false);

    /// <summary>A resolved page: its document shaped like any other entry, the route and the breadcrumbs.</summary>
    private async ValueTask<QueryResult> ResolvedEntryAsync(ReadScope scope, RouteRow route, string requestedLocale, string path, string? canonical, Selection selection,
        List<string> tags, List<string> miss, CancellationToken ct)
    {
        var site = scope.Site;
        var fields = StoredFields(selection, AllEntryTypes(scope.Schema), scope.Schema, scope.Reader);
        // What the route alone says is needed goes with the document, in one round trip: the page's routes (its URL and
        // alternates) and the page it is mounted on (a stack finds that one in several steps, below).
        var mountPath = route.AnchorKey is { } key && key.StartsWith("mount:", StringComparison.Ordinal) ? route.AnchorPath : null;
        var published = scope.Source is not StackSource;
        ReferencedRow? row = null;
        IReadOnlyList<RouteRow> routes = [];
        RouteMatch? mount = null;
        List<Func<IQueryStore, Task>> reads =
        [
            async store => row = (await store.GetReferencedAsync(scope.Source, site.Id, [route.Locale], [route.EntryId], null, null, ct, fields).ConfigureAwait(false)).FirstOrDefault(),
            async store => routes = await store.GetCanonicalRoutesAsync(scope.Source, site.Id, [route.EntryId], ct).ConfigureAwait(false),
        ];
        if (mountPath is not null && published)
        {
            reads.Add(async store => mount = await store.FindRouteAsync(site.Id, route.Locale, mountPath, DateTimeOffset.MinValue, ct).ConfigureAwait(false));
        }
        await Store.TogetherAsync(reads, ct).ConfigureAwait(false);
        if (row is { DocumentJson: not null } && scope.View!.IsOlder && scope.Reader.Sees(row.Visibility) && scope.Schema.FindType(row.Type) is null)
        {
            // A cache would keep a 404 past the deploy that brings the type.
            throw Fail.Unavailable(UnavailableReason.SchemaAhead, $"What is at '{path}' is a '{row.Type}', a type the database's newer model has and this host's doesn't.", "Deploy the newer model to this host.");
        }
        if (row is { DocumentJson: not null, Locale: not null } && !scope.Reader.Sees(row.Visibility) && scope.Schema.FindType(row.Type) is not null)
        {
            // Live at the path, but not for this reader: the visitor had the URL, so it says so (and what it needs).
            return QueryResult.RestrictedRead(scope.Reader, row.Visibility, $"What is at '{path}' in '{site.Id}' is restricted.", [.. tags, $"e:{route.EntryId}", .. miss]);
        }
        if (row?.DocumentJson is null || row.Locale is null || !scope.Reader.Sees(row.Visibility) || scope.Schema.FindType(row.Type) is not { } type)
        {
            return QueryResult.Failed(Fail.NotFound(NotFoundReason.Route, $"Nothing is published at '{path}' in '{site.Id}'.").Problem, miss);
        }
        selection = CheckSelection(selection, scope.Schema, [type], EntryTypesOf(scope.Schema));
        CheckCost(scope, selection, [type], 1);
        var shaper = new DocumentShaper(this, scope, ct);
        var hit = new DocumentHit(row.Id, row.SiteId, row.Locale, row.Type, row.Visibility, row.DocumentJson);
        shaper.KnowRoutes(route.EntryId, routes);

        // Breadcrumbs: a tree page's ancestors; a mounted page's mount page and its ancestors. They are resolved in the
        // reading locale's reading chain (a page served from a fallback's content has its ancestors read in the locale
        // being read), each with its own locale's URL, or on a site with a host per locale the URL that locale's host
        // serves. They go with the first read of what the page references.
        IReadOnlyList<string> crumbLocales = Schema.ReadingChain(site, requestedLocale);
        IReadOnlyList<BreadcrumbRow> breadcrumbs = [];
        if (!type.IsTreePage && mountPath is not null && !published)
        {
            mount = await FindAsync(scope, route.Locale, mountPath, DateTimeOffset.MinValue, ct).ConfigureAwait(false);
        }
        var below = type.IsTreePage ? route.EntryId : mount?.Route is { Kind: RouteRow.Canonical } page ? page.EntryId : (Guid?)null;
        if (below is { } trail)
        {
            shaper.Alongside(async store =>
                breadcrumbs = await store.GetBreadcrumbsAsync(scope.Source, site.Id, crumbLocales, trail, includeSelf: !type.IsTreePage, hostUrls: !site.PathsNameLocale, ct).ConfigureAwait(false));
        }
        var entry = (await shaper.ShapeAsync([new ShapeRequest(hit, selection, requestedLocale)]).ConfigureAwait(false))[0];
        await shaper.ReadWaitingAsync().ConfigureAwait(false);
        // Ancestors the reader can't see are left out, like references it can't see.
        var crumbs = breadcrumbs.Where(c => scope.Reader.Sees(c.Visibility)).ToList();
        // Their titles are in the answer: renaming one purges the pages below it.
        tags.AddRange(crumbs.Select(c => $"e:{c.EntryId}"));
        if (crumbs.Count < breadcrumbs.Count)
        {
            // One is left out: when more may see it, its event purges the locale's routes. Its own tag would tell its id.
            tags.Add($"r:{site.Id}:{crumbLocales[0]}");
        }
        var restricted = shaper.Restricted || crumbs.Any(c => c.Visibility != Reader.PublicVisibility);
        var routeJson = new JsonObject { ["site"] = site.Id, ["locale"] = requestedLocale, ["path"] = path };
        if (canonical is not null)
        {
            // The canonical URL is the fallback locale's: its locale says which origin it is on (a host per locale).
            routeJson["canonical"] = canonical;
            routeJson["canonicalLocale"] = route.Locale;
        }
        var body = new JsonObject
        {
            ["kind"] = "entry",
            ["entry"] = entry,
            ["route"] = routeJson,
            ["breadcrumbs"] = new JsonArray([.. crumbs.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.EntryId.ToString(),
                ["type"] = c.Type,
                ["sys"] = new JsonObject { ["title"] = c.Title, ["url"] = c.Url, ["locale"] = c.Url is null ? null : c.UrlLocale },
            })]),
        };
        tags.AddRange(shaper.Tags);
        return new QueryResult(body, tags.Distinct(StringComparer.Ordinal).ToList(), restricted);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Search
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The longest search query accepted.</summary>
    public const int MaxSearchLength = 256;

    /// <summary>
    /// <c>GET /search</c>: full-text search in a locale of the site, best match first (<c>ts_rank_cd</c> over the title at
    /// weight A and the <c>[Searchable]</c> fields at theirs), with the same <c>where</c>, <c>select</c>, visibility,
    /// <c>offset</c> and <c>count</c> as a listing. <c>where</c> filters the documents before candidates are chosen. <c>q</c> takes web-search syntax: words, <c>"phrases"</c>, <c>or</c>, <c>-word</c>. Published documents are
    /// matched through <c>search_documents</c>, which an event consumer keeps current (so a publish shows up after the
    /// indexer's next pass); a preview stack also matches its drafted documents, read as they are now. <c>mode=semantic</c>
    /// ranks by the nearest embeddings of the published documents' chunks, <c>mode=hybrid</c> fuses both lists by
    /// reciprocal rank (M10-A, <c>Aronia.Search.Vector</c>); in a preview stack, drafted documents rank by full text only
    /// (their embeddings aren't computed per request), so semantic search shows the stack's published documents it doesn't
    /// replace.
    /// </summary>
    /// <summary>
    /// Text that reaches storage as a value can't hold U+0000 (Postgres text can't), so it is a usage problem, as it is for
    /// writes (FieldValues), whatever surface sent it: REST, batch or GraphQL.
    /// </summary>
    private static void NoNul(string? value, string name, UsageReason reason)
    {
        if (value is not null && value.Contains('\0', StringComparison.Ordinal))
        {
            throw Fail.Usage(reason, $"{name} can't contain the NUL character (U+0000).", null, [new ProblemError($"/{name}", ReasonRef.From(reason).Reason, "contains U+0000")]);
        }
    }

    public async ValueTask<QueryResult> SearchAsync(ReadScope scope, SearchRequest request, CancellationToken ct)
    {
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var mode = request.Mode switch
        {
            null or "fts" => SearchMode.Fts,
            "semantic" => SearchMode.Semantic,
            "hybrid" => SearchMode.Hybrid,
            _ => throw Fail.Usage(UsageReason.BadInput, "mode takes fts, semantic or hybrid.", null, [new ProblemError("/mode", "badInput", request.Mode)]),
        };
        if (mode != SearchMode.Fts && embedder is not { Ready: true })
        {
            throw Fail.Usage(UsageReason.NotSupported,
                embedder is null ? $"mode={request.Mode} needs vector search, which this host doesn't have (Aronia.Search.Vector, AddVectorSearch())." : $"mode={request.Mode}: the vector index isn't ready yet.",
                "Use mode=fts (the default).", [new ProblemError("/mode", "notSupported", request.Mode ?? "")]);
        }
        if (request.Q is not { Length: > 0 } text || string.IsNullOrWhiteSpace(text) || text.Length > MaxSearchLength)
        {
            throw Fail.Usage(UsageReason.BadInput, $"q takes the words to search for (1 to {MaxSearchLength} characters).", "Send ?q=hello.", [new ProblemError("/q", "badInput", "missing or too long")]);
        }
        NoNul(text, "q", UsageReason.BadInput);
        var schema = scope.Schema;
        var site = scope.Site;
        var locale = Locale(site, request.Locale);
        var types = ResolveTypes(schema, request.Type, site);
        var where = QueryParser.ParseWhere(request.Where, types, Options.MaxWhereTerms);
        CheckHidden(where, [], types, scope);
        var restricted = UsesRestrictedField(where, [], types);
        var selection = CheckSelection(request.Selection ?? SelectParser.Parse(request.Select), schema, types);
        var limit = Limit(request.Limit);
        var offset = Offset(request.Offset, request.Cursor);
        CheckCost(scope, selection, types, limit, QueryCost.Search + (request.Count ? QueryCost.SearchCount : 0));
        var typeKeys = request.Type is null ? null : types.Select(t => t.Key).ToList();
        var fields = StoredFields(selection, types.Count > 0 ? types : AllEntryTypes(schema), schema, scope.Reader);
        // The query text's embedding (vector modes): from this replica's cache, else from the provider within the budgets
        // (the request's own search policy, then the replica's query-embedding rate and concurrency). Without room the
        // search ranks by full text, uncached, with a warning: anonymous searches can't spend the provider without bound.
        float[]? embedding = null;
        var fallback = false;
        var cursor = request.Cursor is { Length: > 0 } supplied ? supplied : null;
        byte[]? key = null;
        async ValueTask<byte[]> KeyAsync()
        {
            if (key is not null)
            {
                return key;
            }
            return key = await CursorKeyAsync(ct).ConfigureAwait(false);
        }
        // A prefix search finds more than a whole-word one: its cursors are its own.
        var prefix = request.Prefix == true ? SearchPrefix.Of(text) : null;
        var kind = prefix is null ? "search" : "search+prefix";
        string? canonicalWhere = null;
        Dictionary<SearchMode, string>? fingerprints = null;
        string FingerprintOf(SearchMode m)
        {
            if (fingerprints is not null && fingerprints.TryGetValue(m, out var known))
            {
                return known;
            }
            var parts = new List<string?> { site.Id, locale, string.Join(",", typeKeys ?? []), text, kind };
            if (m != SearchMode.Fts)
            {
                parts.Add(m.ToString());
            }
            if (where is not null && (canonicalWhere ??= QueryCursor.CanonicalWhere(request.Where)) is not null)
            {
                parts.Add(canonicalWhere);
            }
            var value = QueryCursor.Fingerprint([.. parts]);
            (fingerprints ??= new Dictionary<SearchMode, string>())[m] = value;
            return value;
        }
        if (mode != SearchMode.Fts && cursor is not null && QueryCursor.Matches(cursor, FingerprintOf(SearchMode.Fts), await KeyAsync()))
        {
            // The next page of a search that fell back to full text goes on in full text (its cursor is full text's).
            fallback = true;
            mode = SearchMode.Fts;
        }
        if (mode != SearchMode.Fts && !embedder!.TryGetCached(text, out embedding))
        {
            var allowed = limiter is null || scope.RateKeys is not { Count: > 0 } rateKeys || limiter.TryAcquire(RateLimits.RateLimitPolicies.Search, rateKeys).Allowed;
            embedding = allowed ? await embedder.EmbedQueryAsync(text, ct).ConfigureAwait(false) : null;
            if (embedding is null)
            {
                fallback = true;
                mode = SearchMode.Fts;
            }
        }
        string? fingerprint = null;
        KeysetPosition? after = null;
        if (cursor is not null)
        {
            fingerprint = FingerprintOf(mode);
            after = QueryCursor.Decode(cursor, fingerprint, await KeyAsync(), 1, (_, value) => float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float _));
        }
        var vector = mode == SearchMode.Fts ? null : new VectorQuery(embedding!, embedder!.ExtensionSchema, embedder.Candidates);
        var query = new SearchQuery(scope.Source, site.Id, locale, typeKeys, text, scope.Reader.Filter, limit, SearchFields(schema))
        {
            Mode = mode,
            Vector = vector,
            After = after,
            Offset = offset,
            Count = request.Count,
            Snippet = request.Snippet == true,
            Prefix = prefix,
            Cut = fields,
            Where = where,
        };
        var page = await Store.SearchAsync(query, ct).ConfigureAwait(false);
        var hits = page.Items.Take(limit).ToList();
        string? next = page.Items.Count > limit
            ? QueryCursor.Encode(new KeysetPosition(hits[^1].SortValues, hits[^1].EntryId), fingerprint ??= FingerprintOf(mode), await KeyAsync())
            : null;
        var shaper = new DocumentShaper(this, scope, ct);
        var items = await shaper.ShapeAsync([.. hits.Select(h => new ShapeRequest(h, selection, locale))]).ConfigureAwait(false);
        if (query.Snippet)
        {
            for (var i = 0; i < items.Count; i++)
            {
                items[i]["meta"] = new JsonObject { ["snippet"] = hits[i].Snippet is { } marked ? SnippetOf(hits[i], marked, query.Fields) : null };
            }
        }
        var tags = new List<string>(shaper.Tags);
        foreach (var type in typeKeys ?? [.. schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key)])
        {
            tags.Add($"l:{site.Id}:{type}:{locale}");
        }
        var body = new JsonObject { ["items"] = new JsonArray([.. items]), ["next"] = next };
        if (request.Count && page.Total is { } total)
        {
            var totalKind = mode != SearchMode.Fts ? SearchTotalKind.Ranked
                : page.MoreThanTotal ? SearchTotalKind.MoreThan
                : SearchTotalKind.Exact;
            body["total"] = total;
            body["totalKind"] = totalKind switch
            {
                SearchTotalKind.Exact => "exact",
                SearchTotalKind.MoreThan => "moreThan",
                _ => "ranked",
            };
        }
        return new QueryResult(body, tags, shaper.Restricted || restricted)
        {
            Cacheable = !fallback && !page.Approximate,
            SearchFallback = fallback,
            SearchApproximate = page.Approximate,
        };
    }

    /// <summary>A hit's snippet as the Query API returns it, with the section its first match is in when it has one (<see cref="SearchSections"/>).</summary>
    private static JsonObject SnippetOf(DocumentHit hit, string marked, SearchRules fields)
    {
        var snippet = SearchSnippets.ToJson(marked);
        if (fields.HasRichText(hit.Type))
        {
            var source = hit.SnippetSource ?? SearchSections.SourceOf(hit.SnippetDocumentJson ?? hit.DocumentJson, fields, hit.Type);
            if (SearchSections.Find(source, snippet, hit.SnippetTags ?? []) is { } section)
            {
                snippet["section"] = section;
            }
        }
        return snippet;
    }

    /// <summary>
    /// The search rules of each entry type: its own <c>[Searchable]</c> fields with their weights, and those of its
    /// embedded components and plain objects at any depth (a shared component is not followed). The rules are keyed by
    /// type and field, not by path, so a document is read once whatever combinations of components its type allows.
    /// </summary>
    /// <remarks>
    /// A field with a visibility is never indexed (M20-B), and nor is anything below one: a search can't find a public
    /// entry by a hidden value. An entry's own searchable field that asks for a permission is still indexed; below a field
    /// that asks for one in a component or plain object nothing is. Personal data is left out for an actor that withholds it,
    /// at any depth.
    /// </remarks>
    /// <param name="personal">Whether <c>[PersonalData]</c> fields are among them: not for the snippets of an actor that withholds their values, nor for an embedding provider.</param>
    public static SearchRules SearchFields(ContentSchema schema, bool personal = true) => SearchRules.Build(schema, personal);

    // ---------------------------------------------------------------------------------------------------------------
    // Batch
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The most sub-queries a batch may hold (ADR 0018).</summary>
    public const int MaxBatch = 10;

    private static readonly System.Text.RegularExpressions.Regex BatchKey = new(@"^[A-Za-z][A-Za-z0-9_-]{0,63}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// <c>batch</c> (ADR 0018): up to <see cref="MaxBatch"/> named sub-queries, each <c>{ kind: { arguments } }</c> with a
    /// kind of <c>resolve</c>, <c>resolveUrl</c> (its site picked by the URL's host, as <c>resolve.url</c> does), <c>entries</c>, <c>counts</c>, <c>entry</c>, <c>tree</c>, <c>singleton</c>, <c>routes</c> or <c>search</c> and
    /// the single endpoint's parameters (<c>where</c> as JSON, <c>sort</c> as a string or a list). Each runs as its own
    /// engine call, concurrently, with one reference cache for the request, and yields exactly what the single endpoint
    /// would (its body or its problem, with its cache tags). One failing doesn't fail the others; together they stay within
    /// one <see cref="QueryOptions.CostBudget"/>, or none runs. <paramref name="scopeFor"/>
    /// gives the scope for a sub-query's site (the transport checks the token there).
    /// </summary>
    public async ValueTask<IReadOnlyList<BatchItem>> BatchAsync(JsonObject batch, Func<string?, ValueTask<ReadScope>> scopeFor, DateTimeOffset now, CancellationToken ct)
    {
        if (batch.Count is 0 or > MaxBatch)
        {
            throw Fail.Usage(UsageReason.BadInput, $"A batch holds 1 to {MaxBatch} sub-queries.", null, [new ProblemError("/", "badInput", $"{batch.Count} sub-queries")]);
        }
        foreach (var (name, _) in batch)
        {
            if (!BatchKey.IsMatch(name) || name == "meta")
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{name}' can't name a sub-query: names are letters, digits, - and _ (starting with a letter), and not 'meta'.", null,
                    [new ProblemError("/" + name, "badInput", "bad name")]);
            }
        }
        if (QueryCost.Over(options, [.. batch.Select(pair => (pair.Key, BatchCost(pair.Key, pair.Value)))]) is { } over)
        {
            throw over;
        }
        var cache = new QueryCache();
        var budget = new ExpansionBudget(options.MaxExpandedSize);
        // At most BatchConcurrency sub-queries at once, so one batch can't take most of the connection pool.
        using var gate = new SemaphoreSlim(Math.Max(1, options.BatchConcurrency));
        var tasks = batch.Select(async pair =>
        {
            ReadScope? scope = null;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (kind, args) = BatchArguments(pair.Key, pair.Value);
                // resolveUrl has no site: the URL's host names it.
                var target = kind == "resolveUrl" ? UrlTargets.Match(urlSites, Text(args, "url")) : null;
                scope = (await scopeFor(target?.Site.Id ?? Text(args, "site")).ConfigureAwait(false)) with { Cache = cache, Budget = budget };
                var result = target is not null
                    ? target.Redirect is { } redirect ? new QueryResult(redirect, [], false)
                        : await ResolveAsync(scope, target.Path, target.Locale, SelectParser.Parse(Text(args, "select")), now, ct).ConfigureAwait(false)
                    : await RunAsync(scope, kind, args, now, ct).ConfigureAwait(false);
                return new BatchItem(pair.Key, result, scope);
            }
            catch (ProblemException ex)
            {
                return new BatchItem(pair.Key, QueryResult.Failed(ex.Problem, []), scope);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        var items = await Task.WhenAll(tasks).ConfigureAwait(false);
        // Together they are one answer: refused whole, as which of them went over it depends on which ran first.
        return budget.Exceeded ? throw budget.Refusal() : items;
    }

    /// <summary>What a sub-query costs of the batch's budget; nothing when its parameters are refused, which it answers for itself when it runs.</summary>
    private long BatchCost(string name, JsonNode? value)
    {
        try
        {
            var schema = Schema;
            var (kind, args) = BatchArguments(name, value);
            var types = Text(args, "type")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(schema.FindTypeOrAlias).OfType<ContentTypeSchema>().ToList() ?? [];
            var page = QueryCost.PageSize(options, Int(args, "limit"));
            long Cost(int items, int weight = 0) => QueryCost.Of(schema, SelectParser.Parse(Text(args, "select")), types, items, weight);
            return kind switch
            {
                "entries" => Cost(page, (Counted(args) ? QueryCost.Count : 0) + OffsetCost(Int(args, "offset"), Text(args, "cursor"))),
                "counts" => QueryCost.Count + page,
                "search" => Cost(page, QueryCost.Search + (Counted(args) ? QueryCost.SearchCount : 0)),
                "tree" => Cost(page, QueryCost.Tree),
                "routes" => page,
                _ => Cost(1),
            };
        }
        catch (ProblemException)
        {
            return 0;
        }
    }

    private static bool Counted(JsonObject args) => args["count"] switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var t) && t == "exact" => true,
        _ => throw Fail.Usage(UsageReason.BadInput, "count takes exact (or true).", null, [new ProblemError("/count", "badInput", args["count"]!.ToJsonString())]),
    };

    private static readonly Dictionary<string, string[]> BatchParameters = new(StringComparer.Ordinal)
    {
        ["resolve"] = ["site", "path", "locale", "select"],
        ["resolveUrl"] = ["url", "select"],
        ["entries"] = ["site", "type", "locale", "where", "sort", "limit", "offset", "cursor", "select", "count"],
        ["counts"] = ["site", "type", "by", "locale", "where", "limit"],
        ["entry"] = ["site", "id", "locale", "select"],
        ["tree"] = ["site", "root", "depth", "locale", "select", "limit", "cursor"],
        ["singleton"] = ["site", "type", "key", "locale", "select"],
        ["routes"] = ["site", "locale", "limit", "cursor"],
        ["search"] = ["site", "q", "type", "locale", "where", "mode", "select", "limit", "offset", "cursor", "count", "snippet", "prefix"],
    };

    private static (string Kind, JsonObject Args) BatchArguments(string name, JsonNode? value)
    {
        if (value is not JsonObject { Count: 1 } query || query.First().Value is not JsonObject args || !BatchParameters.TryGetValue(query.First().Key, out var known))
        {
            throw Fail.Usage(UsageReason.BadInput, $"The sub-query '{name}' must be {{ kind: {{ parameters }} }} with one kind of {string.Join(", ", BatchParameters.Keys)}.", null,
                [new ProblemError("/" + name, "badInput", "not a sub-query")]);
        }
        var kind = query.First().Key;
        foreach (var (parameter, _) in args)
        {
            if (!known.Contains(parameter))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{parameter}' isn't a parameter of {kind}.", $"Its parameters: {string.Join(", ", known)}.",
                    [new ProblemError($"/{name}/{kind}/{parameter}", "badInput", "unknown parameter")]);
            }
        }
        return (kind, args);
    }

    /// <summary>Runs one batch sub-query: the same engine call its endpoint makes.</summary>
    private async ValueTask<QueryResult> RunAsync(ReadScope scope, string kind, JsonObject args, DateTimeOffset now, CancellationToken ct)
    {
        switch (kind)
        {
            case "resolve":
                return await ResolveAsync(scope, Text(args, "path") ?? "", Text(args, "locale"), Text(args, "select"), now, ct).ConfigureAwait(false);
            case "entries":
                var sort = args["sort"] is JsonArray keys ? string.Join(",", keys.Select(SortText)) : Text(args, "sort");
                return await EntriesAsync(scope, new EntriesRequest
                {
                    Type = Text(args, "type"),
                    Locale = Text(args, "locale"),
                    Where = Where(args),
                    Sort = sort,
                    Limit = Int(args, "limit"),
                    Offset = Int(args, "offset"),
                    Cursor = Text(args, "cursor"),
                    Select = Text(args, "select"),
                    Count = Counted(args),
                }, ct).ConfigureAwait(false);
            case "counts":
                return await CountsAsync(scope, new CountsRequest
                {
                    Type = Text(args, "type"), By = Text(args, "by"), Locale = Text(args, "locale"), Where = Where(args), Limit = Int(args, "limit"),
                }, ct).ConfigureAwait(false);
            case "entry":
                return await EntryAsync(scope, Id(args, "id") ?? throw Fail.Usage(UsageReason.BadRef, "entry needs an id."), Text(args, "locale"), Text(args, "select"), ct)
                    .ConfigureAwait(false);
            case "tree":
                return await TreeAsync(scope, new TreeRequest
                {
                    Root = Id(args, "root"), Depth = Int(args, "depth"), Locale = Text(args, "locale"), Select = Text(args, "select"), Limit = Int(args, "limit"),
                    Cursor = Text(args, "cursor"),
                }, ct).ConfigureAwait(false);
            case "singleton":
                return await SingletonAsync(scope, Text(args, "type") ?? throw Fail.Usage(UsageReason.UnknownType, "singleton needs a type."), Text(args, "key"),
                    Text(args, "locale"), Text(args, "select"), ct).ConfigureAwait(false);
            case "routes":
                return await RoutesAsync(scope, Text(args, "locale"), Int(args, "limit"), Text(args, "cursor"), ct).ConfigureAwait(false);
            default:
                return await SearchAsync(scope, new SearchRequest
                {
                    Q = Text(args, "q"), Type = Text(args, "type"), Locale = Text(args, "locale"), Where = Where(args), Mode = Text(args, "mode"), Select = Text(args, "select"),
                    Limit = Int(args, "limit"), Offset = Int(args, "offset"), Cursor = Text(args, "cursor"), Count = Counted(args),
                    Snippet = Bool(args, "snippet"), Prefix = Bool(args, "prefix"),
                }, ct).ConfigureAwait(false);
        }
    }

    private static JsonObject? Where(JsonObject args) => args["where"] switch
    {
        null => null,
        JsonObject where => (JsonObject)where.DeepClone(),
        _ => throw Fail.Usage(UsageReason.NotFilterable, "where takes an object in a batch: { \"publishedOn\": { \"gte\": \"2027-01-01\" } }.", null,
            [new ProblemError("/where", "notFilterable", "not an object")]),
    };

    private static string? Text(JsonObject args, string name) => args[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) => text.Length == 0 ? null : text,
        var other => throw Fail.Usage(UsageReason.BadInput, $"{name} takes a string.", null, [new ProblemError("/" + name, "badInput", other.ToJsonString())]),
    };

    private static string? SortText(JsonNode? key, int index) => key switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        _ => throw Fail.Usage(UsageReason.BadInput, "sort takes a string or a list of strings.", null, [new ProblemError($"/sort/{index}", "badInput", key.ToJsonString())]),
    };

    private static int? Int(JsonObject args, string name) => args[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<int>(out var number) => number,
        JsonValue v when v.TryGetValue<string>(out var text) && int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        var other => throw Fail.Usage(UsageReason.BadInput, $"{name} must be a whole number.", null, [new ProblemError("/" + name, "badInput", other.ToJsonString())]),
    };

    private static bool? Bool(JsonObject args, string name) => args[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag,
        JsonValue v when v.TryGetValue<string>(out var text) && text is "true" or "false" => text == "true",
        var other => throw Fail.Usage(UsageReason.BadInput, $"{name} takes true or false.", null, [new ProblemError("/" + name, "badInput", other.ToJsonString())]),
    };

    private static Guid? Id(JsonObject args, string name) => Text(args, name) is not { } text ? null
        : Guid.TryParse(text, out var id) ? id : throw Fail.Usage(UsageReason.BadRef, $"'{text}' isn't an entry id.", null, [new ProblemError("/" + name, "badRef", text)]);

    // ---------------------------------------------------------------------------------------------------------------

    // ---------------------------------------------------------------------------------------------------------------
    // Documents in webhook deliveries (docs/spec/10-platform.md#documents-in-deliveries-m18-b)
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The entry types a webhook's <c>where</c> and <c>select</c> are checked against, as a listing's <c>type</c>: its type
    /// filter's types (each must be an entry type: <c>unknownType</c> otherwise), none when it has no filter (then, as in a
    /// listing without a type, <c>where</c> takes system fields only).
    /// </summary>
    public IReadOnlyList<ContentTypeSchema> DeliveryTypes(IReadOnlyList<string> types, ContentSchema? schema = null)
    {
        ArgumentNullException.ThrowIfNull(types);
        schema ??= Schema;
        return [.. types.Select(key => schema.FindTypeOrAlias(key) is { CanBeEntry: true } type ? type
            : throw Fail.Usage(UsageReason.UnknownType, $"There is no content type '{key}'.",
                $"Types: {string.Join(", ", schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key))}.", [new ProblemError("/types", "unknownType", key)]))];
    }

    /// <summary>
    /// A webhook's <c>where</c>, parsed (and refused with the Query API's typed reasons) against <paramref name="types"/>;
    /// with a <paramref name="reader"/> (a webhook that delivers what the public may read), a field it isn't admitted to
    /// is <c>fieldHidden</c> as in a listing.
    /// </summary>
    public Predicate? DeliveryWhere(JsonObject? where, IReadOnlyList<ContentTypeSchema> types, Reader? reader = null)
    {
        var parsed = QueryParser.ParseWhere(where, types, Options.MaxWhereTerms);
        if (reader is not null)
        {
            CheckHidden(parsed, [], types, reader);
        }
        return parsed;
    }

    /// <summary>
    /// Whether a query's <c>where</c>, <c>sort</c> or count uses a field with a visibility: its filtering, ordering or
    /// counts depend on content not every reader gets, so the answer is personal rather than shared, even when the
    /// selected fields themselves are all public (M20-B).
    /// </summary>
    internal static bool UsesRestrictedField(Predicate? where, IReadOnlyList<SortKey> sort, IReadOnlyList<ContentTypeSchema> types, QueryField? by = null)
    {
        static bool Restricted(QueryField field, IReadOnlyList<ContentTypeSchema> types) =>
            field.Content is { Visibility: not null } || types.Any(t => t.FindField(field.Name) is { Visibility: not null });
        bool In(Predicate? predicate) => predicate switch
        {
            AllOf all => all.Items.Any(In),
            AnyOf any => any.Items.Any(In),
            NotPredicate not => In(not.Item),
            Comparison comparison when Restricted(comparison.Field, types) => true,
            _ => false,
        };
        return In(where) || sort.Any(k => Restricted(k.Field, types)) || (by is not null && Restricted(by, types));
    }

    /// <summary>
    /// Refuses a <c>where</c>, <c>sort</c> or count (<paramref name="by"/>) on a field whose visibility doesn't admit the reader (M20-B,
    /// docs/spec/09-security.md#visibility-m20): <c>usage</c>/<c>fieldHidden</c>, since matching nothing would hide a front
    /// end's bug and the schema says the field exists anyway. A field is hidden when it is on any of the types.
    /// </summary>
    internal static void CheckHidden(Predicate? where, IReadOnlyList<SortKey> sort, IReadOnlyList<ContentTypeSchema> types, Reader reader, QueryField? by = null) =>
        CheckHidden(where, sort, types, reader, by, ahead: false);

    /// <summary>
    /// As above, for a request. A query of the site's own code by a field this host's model gives the reader, and only the newer
    /// applied one doesn't, is <c>unavailable</c>/<c>schemaAhead</c>: it was right for the model it was written against, and is again
    /// once the host is deployed (docs/spec/02-architecture.md#hosts-on-an-older-model).
    /// </summary>
    private static void CheckHidden(Predicate? where, IReadOnlyList<SortKey> sort, IReadOnlyList<ContentTypeSchema> types, ReadScope scope, QueryField? by = null) =>
        CheckHidden(where, sort, types, scope.Reader, by, ahead: scope.Typed && scope.View!.IsOlder);

    private static void CheckHidden(Predicate? where, IReadOnlyList<SortKey> sort, IReadOnlyList<ContentTypeSchema> types, Reader reader, QueryField? by, bool ahead)
    {
        bool Hidden(QueryField field)
        {
            if (field.Content is null)
            {
                return false;
            }
            var hiding = types.Select(t => t.FindField(field.Name)).Append(field.Content).OfType<FieldSchema>().Where(f => !f.Admits(reader)).ToList();
            if (ahead && hiding.Count > 0 && hiding.All(f => f.Declares(reader)))
            {
                throw Fail.Unavailable(UnavailableReason.SchemaAhead, $"The site queries by '{field.Name}', which the database's newer model doesn't give this reader, though this host's does.",
                    "Deploy the newer model to this host.");
            }
            return hiding.Count > 0;
        }
        string? InWhere(Predicate? p) => p switch
        {
            AllOf all => all.Items.Select(InWhere).FirstOrDefault(f => f is not null),
            AnyOf any => any.Items.Select(InWhere).FirstOrDefault(f => f is not null),
            NotPredicate not => InWhere(not.Item),
            Comparison c when Hidden(c.Field) => c.Field.Name,
            _ => null,
        };
        if (InWhere(where) is { } filtered)
        {
            throw Fail.Usage(UsageReason.FieldHidden, $"where names '{filtered}', whose visibility doesn't admit this reader (its documents leave it out).",
                "Filter on fields every reader of the query gets, or read with a token (and visitor groups) the field admits.", [new ProblemError("/where", "fieldHidden", filtered)]);
        }
        if (sort.FirstOrDefault(k => Hidden(k.Field)) is { } sorted)
        {
            throw Fail.Usage(UsageReason.FieldHidden, $"sort names '{sorted.Field.Name}', whose visibility doesn't admit this reader (its documents leave it out).",
                "Sort on fields every reader of the query gets, or read with a token (and visitor groups) the field admits.", [new ProblemError("/sort", "fieldHidden", sorted.Field.Name)]);
        }
        if (by is not null && Hidden(by))
        {
            throw Fail.Usage(UsageReason.FieldHidden, $"by names '{by.Name}', whose visibility doesn't admit this reader (its documents leave it out).",
                "Count by fields every reader of the query gets, or read with a token (and visitor groups) the field admits.", [new ProblemError("/by", "fieldHidden", by.Name)]);
        }
    }

    /// <summary>A webhook's <c>select</c>, parsed and checked (refused as <c>badSelect</c> as the Query API refuses it) against <paramref name="types"/>.</summary>
    public Selection DeliverySelection(string? select, IReadOnlyList<ContentTypeSchema> types, ContentSchema? schema = null) => CheckSelection(SelectParser.Parse(select), schema ?? Schema, types);

    /// <summary>
    /// The documents webhook deliveries carry: these entries' documents in one locale of the scope's site (or shared),
    /// from its source (published, or one draft layer as a preview reads it). <paramref name="locale"/> is both the
    /// document's locale and the reading locale its references resolve in. <c>Existing</c> holds the entries that have a
    /// document there; <c>Matching</c> the shaped documents (and their <c>sys.version</c>) of those that also match
    /// <paramref name="where"/>. One query per call (two with a <c>where</c>), however many entries. With
    /// <paramref name="shapeAs"/> (a webhook that delivers what the public may read, M20-B), documents that reader isn't
    /// admitted to are in <c>Withheld</c> instead of <c>Matching</c>, and the others are shaped as that reader reads them.
    /// </summary>
    public async ValueTask<(IReadOnlySet<Guid> Existing, IReadOnlyDictionary<Guid, (JsonObject Body, string? Version)> Matching, IReadOnlySet<Guid> Withheld)> DeliveryDocumentsAsync(ReadScope scope,
        IReadOnlyCollection<Guid> ids, string locale, IReadOnlyList<string>? types, Predicate? where, Selection selection, bool shape, CancellationToken ct, Reader? shapeAs = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(ids);
        scope = await PrepareAsync(scope, ct).ConfigureAwait(false);
        var site = scope.Site;
        var cutTypes = types is { Count: > 0 } ? [.. types.Select(t => scope.Schema.FindTypeOrAlias(t)).OfType<ContentTypeSchema>()] : AllEntryTypes(scope.Schema);
        var fields = StoredFields(selection, cutTypes, scope.Schema, shapeAs ?? scope.Reader);
        var query = new DocumentQuery(scope.Source, site.Id, [locale], types is { Count: > 0 } ? types : null, null, [], scope.Reader.Filter, Math.Max(1, ids.Count))
        {
            EntryIds = ids, Fields = fields,
        };
        var hits = (await Store.QueryDocumentsAsync(query, ct).ConfigureAwait(false)).Items;
        var existing = hits.Select(h => h.EntryId).ToHashSet();
        var withheld = shapeAs is null ? [] : hits.Where(h => !shapeAs.Sees(h.Visibility)).Select(h => h.EntryId).ToHashSet();
        var matching = where is null || hits.Count == 0
            ? existing
            : (await Store.QueryDocumentsAsync(query with { Where = where, EntryIds = existing }, ct).ConfigureAwait(false)).Items.Select(h => h.EntryId).ToHashSet();
        matching = [.. matching.Where(id => !withheld.Contains(id))];
        var result = new Dictionary<Guid, (JsonObject, string?)>();
        if (!shape)
        {
            foreach (var id in matching)
            {
                result[id] = ([], null);
            }
            return (existing, result, withheld);
        }
        var chosen = hits.Where(h => matching.Contains(h.EntryId)).ToList();
        var shaper = new DocumentShaper(this, shapeAs is null ? scope : scope with { Reader = shapeAs }, ct);
        var shaped = await shaper.ShapeAsync([.. chosen.Select(h => new ShapeRequest(h, selection, locale))]).ConfigureAwait(false);
        for (var i = 0; i < chosen.Count; i++)
        {
            var version = shaped[i]["sys"]?["version"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            result[chosen[i].EntryId] = (shaped[i], version);
        }
        return (existing, result, withheld);
    }

    private static List<ContentTypeSchema> ResolveTypes(ContentSchema schema, string? types, SiteDefinition site)
    {
        if (types is null)
        {
            return [];
        }
        var result = new List<ContentTypeSchema>();
        foreach (var key in types.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var type = schema.FindTypeOrAlias(key);
            if (type is null || !type.CanBeEntry)
            {
                throw Fail.Usage(UsageReason.UnknownType, $"There is no content type '{key}'.",
                    $"Types: {string.Join(", ", schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key))}.", [new ProblemError("/type", "unknownType", key)]);
            }
            if (type.AllowedSites is { } allowed && !allowed.Contains(site.Id))
            {
                throw Fail.Usage(UsageReason.UnknownType, $"'{key}' isn't allowed in the site '{site.Id}'.", null, [new ProblemError("/type", "unknownType", key)]);
            }
            result.Add(type);
        }
        return result;
    }

    /// <summary>
    /// Checks a selection against the queried types: a field must exist in at least one of them. Per-type selections
    /// (<c>...article{heading}</c> at an entry's level; GraphQL's <c>... on Article</c>) must name a type the query can
    /// return (<paramref name="possible"/>: the queried types, or any type <c>resolve</c> or an entry by id may return,
    /// which learn their type when read): another is <c>badSelect</c>. Over the one type such a read found, a shared field
    /// only another possible type has is left out (a field none has is refused). Over one type, its fragment is merged in; over
    /// several (a listing of several types, the tree, search), each type gets its own checked selection (the shared fields
    /// it has and its fragment), which the shaper picks by each entry's type (<see cref="Selection.ForEntryType"/>).
    /// </summary>
    private Selection CheckSelection(Selection selection, ContentSchema schema, IReadOnlyList<ContentTypeSchema> types, IReadOnlyList<ContentTypeSchema>? possible = null) =>
        selection.Checked is { } known
            ? known.GetOrAdd((schema, string.Join(',', types.Select(t => t.Key)) + (possible is null ? "" : "/" + string.Join(',', possible.Select(t => t.Key)))), _ => CheckSelectionOnce(selection, schema, types, possible))
            : CheckSelectionOnce(selection, schema, types, possible);

    private static FieldSchema? Selectable(ContentTypeSchema type, string name) =>
        type.FindByAlias(name) ?? type.Computed.FirstOrDefault(c => c.Key == name);

    private Selection CheckSelectionOnce(Selection selection, ContentSchema schema, IReadOnlyList<ContentTypeSchema> types, IReadOnlyList<ContentTypeSchema>? possible)
    {
        if (selection == Selection.All)
        {
            return selection;
        }
        if (types.Count == 1 && possible is not null && selection.Fields.Keys.Any(k => Selectable(types[0], k) is null))
        {
            // Resolve and an entry by id learn the type when read: a shared field another type they may return has is left
            // out for this one, as in a reference to several types. It is checked against the types that have it, so a bad
            // sub-selection fails whatever the path resolves to: fine if one of them takes it (two types may give one key
            // different kinds), refused with the first refusal when none does. A field none of them has is refused below.
            foreach (var (name, field) in selection.Fields)
            {
                if (Selectable(types[0], name) is not null)
                {
                    continue;
                }
                var alone = new Selection(false, false, new Dictionary<string, FieldSelection>(StringComparer.Ordinal) { [name] = field },
                    new Dictionary<string, Selection>(StringComparer.Ordinal));
                ProblemException? refusal = null;
                foreach (var owner in possible.Where(t => Selectable(t, name) is not null))
                {
                    try
                    {
                        SelectParser.Check(alone, schema, owner, Presets);
                        refusal = null;
                        break;
                    }
                    catch (ProblemException ex)
                    {
                        refusal ??= ex;
                    }
                }
                if (refusal is not null)
                {
                    throw refusal;
                }
            }
            selection = new Selection(selection.IncludesAll, selection.Sys,
                selection.Fields.Where(f => Selectable(types[0], f.Key) is not null || possible.All(t => Selectable(t, f.Key) is null)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal),
                selection.Fragments);
        }
        if (selection.Fragments.Count > 0)
        {
            var returnable = possible ?? (types.Count > 0 ? types : [.. schema.Types.Where(t => t.CanBeEntry && !t.IsComponent)]);
            if (selection.Fragments.Keys.FirstOrDefault(k => schema.FindType(k) is not { CanBeEntry: true }) is { } unknown)
            {
                throw Fail.Usage(UsageReason.BadSelect, $"The select can't be applied: '...{unknown}' doesn't name an entry type.",
                    "Per-type selections name entry types: ...article{heading}.", [new ProblemError("/select", "badSelect", unknown)]);
            }
            if (selection.Fragments.Keys.FirstOrDefault(k => returnable.All(t => t.Key != k)) is { } never)
            {
                throw Fail.Usage(UsageReason.BadSelect, $"The select can't be applied: '...{never}' selects fields of a type this query never returns.",
                    $"This query returns {string.Join(", ", returnable.Select(t => t.Key).Order(StringComparer.Ordinal))}: drop '...{never}{{…}}' or query its type.",
                    [new ProblemError("/select", "badSelect", never)]);
            }
            if (types.Count == 1)
            {
                selection = selection.ForEntryType(types[0].Key);
            }
            else
            {
                var each = types.Count > 0 ? types : returnable;
                var perType = new Dictionary<string, Selection>(StringComparer.Ordinal);
                foreach (var type in each)
                {
                    // The shared fields this type has (or no queried type has, so the check names them), then its fragment.
                    var shared = new Selection(selection.IncludesAll, selection.Sys,
                        selection.Fields.Where(f => Selectable(type, f.Key) is not null || each.All(t => Selectable(t, f.Key) is null)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal),
                        selection.Fragments.Where(f => f.Key == type.Key).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal));
                    perType[type.Key] = CheckSelection(shared.ForEntryType(type.Key), schema, [type]);
                }
                // Nothing shared is left: every type's selection is complete (ForEntryType merges in only sys).
                return new Selection(false, selection.Sys, new Dictionary<string, FieldSelection>(StringComparer.Ordinal), perType);
            }
        }
        if (types.Count == 0)
        {
            return selection;
        }
        var presets = Presets;
        ProblemException? first = null;
        foreach (var type in types)
        {
            try
            {
                // Fields another queried type has are fine; check each type against the fields it has.
                var own = new Selection(selection.IncludesAll, selection.Sys,
                    selection.Fields.Where(f => Selectable(type, f.Key) is not null || types.All(t => Selectable(t, f.Key) is null)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal),
                    selection.Fragments);
                var checkedSelection = SelectParser.Check(own, schema, type, presets);
                if (types.Count == 1)
                {
                    return checkedSelection;
                }
            }
            catch (ProblemException ex)
            {
                first ??= ex;
            }
        }
        if (first is not null)
        {
            throw first;
        }
        return selection;
    }

    /// <summary>Every entry type but the standalone components: what <c>resolve</c> may return.</summary>
    private static List<ContentTypeSchema> EntryTypesOf(ContentSchema schema) =>
        EntryTypeCache.GetValue(schema, static s => [.. s.Types.Where(t => t.CanBeEntry && !t.IsComponent)]);

    /// <summary>The image presets the manifest declares.</summary>
    public IReadOnlyCollection<string> Presets => PresetCache.GetValue(Schema, static s => [.. s.Manifest.Presets?.Select(p => p.Name) ?? []]);

    internal IQueryStore QueryStore => Store;
}

/// <summary><c>GET /search</c>'s parameters.</summary>
public sealed record SearchRequest
{
    public string? Q { get; init; }

    public string? Type { get; init; }

    public string? Locale { get; init; }

    /// <summary>A listing's <c>where</c> (the JSON form; REST brackets through <see cref="QueryParser.BracketsToJson"/>).</summary>
    public JsonObject? Where { get; init; }

    /// <summary><c>fts</c> (the default), <c>semantic</c> or <c>hybrid</c> (these need vector search, <c>Aronia.Search.Vector</c>).</summary>
    public string? Mode { get; init; }

    public string? Select { get; init; }

    /// <summary>The selection already parsed (GraphQL compiles to it); <see cref="Select"/> is ignored when it is set.</summary>
    public Selection? Selection { get; init; }

    public int? Limit { get; init; }

    /// <summary>How many ranked hits to skip before the page (default 0); not with <see cref="Cursor"/>.</summary>
    public int? Offset { get; init; }

    public string? Cursor { get; init; }

    /// <summary><c>count=exact</c>: add <c>total</c> and <c>totalKind</c>.</summary>
    public bool Count { get; init; }

    /// <summary>Whether each item carries <c>meta.snippet</c>: an excerpt of its searchable text with the matches marked.</summary>
    public bool? Snippet { get; init; }

    /// <summary>Search as you type: the last word of <see cref="Q"/>, when the query doesn't end in a space, also finds the words it begins (<see cref="SearchPrefix"/>).</summary>
    public bool? Prefix { get; init; }
}

/// <summary>One sub-query's outcome in a batch: its name, its result (body or problem, with cache tags), and the scope it ran in (null when it failed before).</summary>
public sealed record BatchItem(string Name, QueryResult Result, ReadScope? Scope);
