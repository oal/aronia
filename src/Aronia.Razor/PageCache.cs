using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Primitives;
using Aronia.Schema;

namespace Aronia.Razor;

/// <summary>The host's page cache (<c>Aronia:PageCache</c>, docs/spec/07-frontend.md#the-page-cache).</summary>
internal sealed class PageCacheOptions
{
    public const string Section = "Aronia:PageCache";

    /// <summary>How much memory finished pages may take, in megabytes. 0, the default, keeps none.</summary>
    public int Megabytes { get; set; }
}

/// <summary>Where a page is kept: its site, its path, and which of the path's answers it is (the host name and the query).</summary>
internal readonly record struct PageKey(string Site, string Path, string Variant)
{
    /// <summary>The query without what campaigns add to links, which no page goes by. The same names as <c>packages/client/src/cache.ts</c>.</summary>
    public static PageKey Of(string site, Uri url)
    {
        var query = url.Query;
        var variant = new StringBuilder($"{url.Scheme}://{url.IdnHost}:{url.Port}?");
        var queried = false;
        var tracked = false;
        for (var i = 0; i < query.Length;)
        {
            while (i < query.Length && query[i] is '?' or '&')
            {
                i++;
            }
            if (i == query.Length)
            {
                break;
            }
            var start = i;
            while (i < query.Length && query[i] is not ('?' or '&'))
            {
                i++;
            }
            var parameter = query.AsSpan(start, i - start);
            if (IsTracking(parameter))
            {
                tracked = true;
                continue;
            }
            if (queried)
            {
                variant.Append('&');
            }
            variant.Append(parameter);
            queried = true;
        }
        return new PageKey(site, url.AbsolutePath, variant.ToString()) { Queried = queried, Tracked = tracked };
    }

    /// <summary>Whether the key has a query: such a page is the first of its path to go.</summary>
    public bool Queried { get; private init; }

    /// <summary>Whether the URL had such a parameter: its page may name it, so it is answered from the cache and never kept there.</summary>
    public bool Tracked { get; private init; }

    public bool Equals(PageKey other) => Site == other.Site && Path == other.Path && Variant == other.Variant;

    public override int GetHashCode() => HashCode.Combine(Site, Path, Variant);

    private static bool IsTracking(ReadOnlySpan<char> parameter)
    {
        var equals = parameter.IndexOf('=');
        var name = equals < 0 ? parameter : parameter[..equals];
        return name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase)
            || name.Equals("gclid", StringComparison.OrdinalIgnoreCase) || name.Equals("fbclid", StringComparison.OrdinalIgnoreCase)
            || name.Equals("msclkid", StringComparison.OrdinalIgnoreCase) || name.Equals("mc_cid", StringComparison.OrdinalIgnoreCase)
            || name.Equals("mc_eid", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>What a request that may fill the cache carries: where its page goes, its ticket, the model it is read with, and the headers the answer had before the page.</summary>
internal sealed record PageKeeping(PageKey Key, long Ticket, SchemaView View, IReadOnlyDictionary<string, StringValues> Before);

/// <summary>
/// A render of a page that others wait for (<see cref="PageCache.Turn"/>). It ends once, with whether they should look for the page again, and
/// claim its next render if it isn't there, or go on each with their own. They are never handed its answer: only what the cache kept.
/// </summary>
internal sealed class PageRender(PageKey key, SchemaView view, DateTimeOffset began)
{
    private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PageKey Key { get; } = key;

    public SchemaView View { get; } = view;

    public DateTimeOffset Began { get; } = began;

    public Task<bool> Ended => _ended.Task;

    /// <summary>Whether what keeps the page has taken over ending it: it does once the page is kept or is not.</summary>
    public bool Held { get; set; }

    public void Complete(bool again) => _ended.TrySetResult(again);
}

/// <summary>
/// A finished page, with the headers the site gave it. <c>ETag</c> is the strong form of the tag the site gave it (null when it has none, or
/// one of the app's own), and <c>Tags</c> every tag it read, not only those its header had room for.
/// </summary>
internal sealed record KeptPage(byte[] Html, KeyValuePair<string, StringValues>[] Headers, string? ETag, IReadOnlyList<string> Tags, SchemaView View, Guid Entry, string Locale)
{
    /// <summary>When a page with a cache limit was rendered, for the <c>Age</c> its hits say; null for one without.</summary>
    public DateTimeOffset? LimitedAt { get; init; }
}

/// <summary>
/// Finished pages in this process's memory, by address and by cache tag (docs/plans/razor-page-cache.md). It answers only while
/// <see cref="PageCacheFollower"/> follows the event log and drops what a publish changed.
/// </summary>
internal sealed class PageCache
{
    /// <summary>Says in an answer whether it came from the cache, as the other front ends' cache does.</summary>
    public const string Header = "X-Aronia-Cache";

    /// <summary>The most answers kept per path: made-up queries fill no more, and never push out the page without one.</summary>
    public const int MaxVariants = 8;

    /// <summary>How long the cache answers after the event log was last read.</summary>
    public static readonly TimeSpan Unfollowed = TimeSpan.FromMinutes(1);

    /// <summary>The longest a page is kept.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);

    /// <summary>The most purged tags remembered for pages being rendered; past it those pages aren't kept.</summary>
    private const int MaxPurged = 20_000;

    /// <summary>The longest a request waits, for all the renders of its page together, before it renders the page itself.</summary>
    public static readonly TimeSpan MostWait = TimeSpan.FromSeconds(2);

    /// <summary>The most renders a request waits for: the one it found and one that took it over. Then it renders alone, so they don't queue.</summary>
    public const int MostRendersWaited = 2;

    /// <summary>
    /// How many refusals are remembered: a table of hashes of a fixed size, so no address a visitor makes up takes memory. Two keys in one
    /// place only means that the earlier one's next renders are waited for again.
    /// </summary>
    private const int Refusals = 4096;

    private readonly TimeProvider _clock;
    private readonly long _maxBytes;
    private readonly Lock _lock = new();
    private readonly Dictionary<PageKey, LinkedListNode<Slot>> _pages = [];
    private readonly Dictionary<(string Site, string Path), List<LinkedListNode<Slot>>> _paths = [];
    private readonly Dictionary<string, HashSet<LinkedListNode<Slot>>> _tags = new(StringComparer.Ordinal);
    private readonly LinkedList<Slot> _recent = [];
    private readonly Dictionary<string, long> _purged = new(StringComparer.Ordinal);
    private readonly Dictionary<PageKey, PageRender> _renders = [];
    private readonly int[] _refused = new int[Refusals];
    private int _waiting;
    private int _waits;
    private long _bytes;
    private long _generation;
    private long _uses;
    private long _oldestTicket;
    private DateTimeOffset? _followed;

    private sealed record Slot(PageKey Key, KeptPage Page, DateTimeOffset Until, long Bytes)
    {
        /// <summary>When it was last asked for, counted in uses.</summary>
        public long Used { get; set; }
    }

    public PageCache(PageCacheOptions options, TimeProvider clock)
    {
        if (options.Megabytes < 0)
        {
            throw new InvalidOperationException($"{PageCacheOptions.Section}:Megabytes is {options.Megabytes}; it is the memory for finished pages, and 0 keeps none.");
        }
        _clock = clock;
        _maxBytes = options.Megabytes * 1024L * 1024L;
    }

    public bool Enabled => _maxBytes > 0;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _pages.Count;
            }
        }
    }

    public long Bytes
    {
        get
        {
            lock (_lock)
            {
                return _bytes;
            }
        }
    }

    /// <summary>The page kept at an address, rendered with the model reads use now.</summary>
    public KeptPage? Find(PageKey key, SchemaView view)
    {
        lock (_lock)
        {
            return Lookup(key, view);
        }
    }

    private KeptPage? Lookup(PageKey key, SchemaView view)
    {
        if (!Follows() || !_pages.TryGetValue(key, out var node))
        {
            return null;
        }
        if (node.Value.Until <= _clock.GetUtcNow() || !ReferenceEquals(node.Value.Page.View, view))
        {
            Remove(node);
            return null;
        }
        _recent.Remove(node);
        _recent.AddFirst(node);
        node.Value.Used = ++_uses;
        return node.Value.Page;
    }

    /// <summary>The renders others may wait for, under way now.</summary>
    public int Rendering
    {
        get
        {
            lock (_lock)
            {
                return _renders.Count;
            }
        }
    }

    /// <summary>The requests waiting for one of them.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>The waits begun so far.</summary>
    public int Waits => Volatile.Read(ref _waits);

    /// <summary>
    /// What a request that found no page does (docs/spec/07-frontend.md#the-page-cache): take the page, where it has been kept since (<c>Kept</c>), render it for those who come meanwhile (<c>Lead</c>, which it
    /// ends with <see cref="End"/>), wait for the one who does (<c>Wait</c>), or neither, and render alone. Nobody waits for a page whose last render
    /// couldn't be kept, nor for a render that has run for <see cref="MostWait"/>, whose place the next takes. A tracked key's page is never
    /// kept, so it only waits.
    /// </summary>
    public (KeptPage? Kept, PageRender? Lead, PageRender? Wait) Turn(PageKey key, SchemaView view)
    {
        lock (_lock)
        {
            // Under the same lock as taking the render: a page kept just before is never rendered again.
            if (Lookup(key, view) is { } kept)
            {
                return (kept, null, null);
            }
            if (!Follows() || _refused[Place(key)] == Mark(key))
            {
                return default;
            }
            var now = _clock.GetUtcNow();
            if (_renders.TryGetValue(key, out var other) && ReferenceEquals(other.View, view) && now - other.Began < MostWait)
            {
                return (null, null, other);
            }
            if (key.Tracked)
            {
                return default;
            }
            return (null, _renders[key] = new PageRender(key, view, now), null);
        }
    }

    /// <summary>Waits for a render, at most <paramref name="atMost"/>: what it ended with, or false when it hasn't.</summary>
    public async Task<bool> WaitAsync(PageRender render, TimeSpan atMost, CancellationToken cancellationToken)
    {
        if (atMost <= TimeSpan.Zero)
        {
            return false;
        }
        // Counted once it is waiting: its bound runs from here.
        var ended = render.Ended.WaitAsync(atMost, _clock, cancellationToken);
        Interlocked.Increment(ref _waiting);
        Interlocked.Increment(ref _waits);
        try
        {
            return await ended.ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>
    /// Ends a render, once. <paramref name="again"/> says that its page may well be kept another time (it was kept, something it read was purged
    /// meanwhile, or its visitor left); else its key is remembered as one not to wait for, until a page is kept there.
    /// </summary>
    public void End(PageRender render, bool again)
    {
        lock (_lock)
        {
            if (render.Ended.IsCompleted)
            {
                return;
            }
            if (_renders.TryGetValue(render.Key, out var current) && ReferenceEquals(current, render))
            {
                _renders.Remove(render.Key);
            }
            if (!again)
            {
                _refused[Place(render.Key)] = Mark(render.Key);
            }
            render.Complete(again);
        }
    }

    private static int Place(PageKey key) => (int)((uint)key.GetHashCode() % Refusals);

    /// <summary>Never 0, which an empty place has.</summary>
    private static int Mark(PageKey key) => key.GetHashCode() | 1;

    /// <summary>A ticket for a page about to be read, before its first read; null while nothing may be kept.</summary>
    public long? Begin()
    {
        lock (_lock)
        {
            return Follows() ? _generation : null;
        }
    }

    /// <summary>Keeps a page, unless something it read was purged after its ticket.</summary>
    public bool Keep(PageKey key, long ticket, KeptPage page, TimeSpan lifetime) => Keep(key, ticket, page, lifetime, out _);

    /// <summary>The same, saying whether it is <paramref name="stale"/>: not kept for what has happened since its ticket, not for what it is.</summary>
    public bool Keep(PageKey key, long ticket, KeptPage page, TimeSpan lifetime, out bool stale)
    {
        stale = false;
        // The site's own tag purges all of its pages, whether they name it or not.
        var siteTag = "s:" + key.Site;
        if (!page.Tags.Contains(siteTag, StringComparer.Ordinal))
        {
            page = page with { Tags = [.. page.Tags, siteTag] };
        }
        var bytes = SizeOf(key, page);
        if (key.Tracked || bytes > _maxBytes / 4)
        {
            return false;
        }
        lock (_lock)
        {
            if (!Follows() || ticket < _oldestTicket || page.Tags.Any(t => _purged.TryGetValue(t, out var at) && at > ticket))
            {
                stale = true;
                return false;
            }
            if (_pages.TryGetValue(key, out var earlier))
            {
                Remove(earlier);
            }
            if (_paths.TryGetValue((key.Site, key.Path), out var variants) && variants.Count >= MaxVariants)
            {
                Remove(variants.OrderByDescending(v => v.Value.Key.Queried).ThenBy(v => v.Value.Used).First());
            }
            if (_refused[Place(key)] == Mark(key))
            {
                _refused[Place(key)] = 0;
            }
            var node = _recent.AddFirst(new Slot(key, page, _clock.GetUtcNow() + lifetime, bytes) { Used = ++_uses });
            _pages[key] = node;
            _bytes += bytes;
            Add(_paths, (key.Site, key.Path), node);
            foreach (var tag in page.Tags)
            {
                Add(_tags, tag, node);
            }
            while (_bytes > _maxBytes)
            {
                Remove(_recent.Last!);
            }
            return true;
        }
    }

    /// <summary>Drops every page with one of the tags, and those being rendered now that turn out to have one.</summary>
    public void Purge(IReadOnlyCollection<string> tags)
    {
        lock (_lock)
        {
            _generation++;
            if (_purged.Count + tags.Count > MaxPurged)
            {
                _purged.Clear();
                _oldestTicket = _generation;
            }
            foreach (var tag in tags)
            {
                if (_purged.Count < MaxPurged)
                {
                    _purged[tag] = _generation;
                }
                if (_tags.TryGetValue(tag, out var pages))
                {
                    foreach (var node in pages.ToArray())
                    {
                        Remove(node);
                    }
                }
            }
        }
    }

    /// <summary>Drops everything, also what is being rendered.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _oldestTicket = ++_generation;
            _pages.Clear();
            _paths.Clear();
            _tags.Clear();
            _recent.Clear();
            _purged.Clear();
            _bytes = 0;
        }
    }

    /// <summary>Everything committed before <paramref name="at"/> has been purged.</summary>
    public void Followed(DateTimeOffset at)
    {
        lock (_lock)
        {
            _followed = at;
        }
    }

    private bool Follows() => _followed is { } at && _clock.GetUtcNow() - at < Unfollowed;

    private void Remove(LinkedListNode<Slot> node)
    {
        var slot = node.Value;
        _pages.Remove(slot.Key);
        _recent.Remove(node);
        _bytes -= slot.Bytes;
        Drop(_paths, (slot.Key.Site, slot.Key.Path), node);
        foreach (var tag in slot.Page.Tags)
        {
            Drop(_tags, tag, node);
        }
    }

    private static void Add<TKey, TNodes>(Dictionary<TKey, TNodes> index, TKey key, LinkedListNode<Slot> node) where TKey : notnull where TNodes : ICollection<LinkedListNode<Slot>>, new()
    {
        if (!index.TryGetValue(key, out var nodes))
        {
            index[key] = nodes = new TNodes();
        }
        nodes.Add(node);
    }

    private static void Drop<TKey, TNodes>(Dictionary<TKey, TNodes> index, TKey key, LinkedListNode<Slot> node) where TKey : notnull where TNodes : ICollection<LinkedListNode<Slot>>
    {
        if (index.TryGetValue(key, out var nodes) && nodes.Remove(node) && nodes.Count == 0)
        {
            index.Remove(key);
        }
    }

    /// <summary>About what a page takes: its bytes, its texts, and what the indexes need for it.</summary>
    private static long SizeOf(PageKey key, KeptPage page) => 1024 + page.Html.Length + 2L * (key.Path.Length + key.Variant.Length)
        + page.Headers.Sum(h => 64L + 2 * (h.Key.Length + h.Value.ToString().Length)) + page.Tags.Sum(t => 128L + 2 * t.Length);

    // ---------------------------------------------------------------------------------------------------------------
    // What may be kept
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>How long a shared cache may keep an answer without asking again, at most <see cref="MaxLifetime"/>; null when it may not.</summary>
    public static TimeSpan? LifetimeOf(string cacheControl) =>
        CacheControlHeaderValue.TryParse(cacheControl, out var parsed) && parsed is { Public: true, Private: false, NoStore: false, NoCache: false }
        && (parsed.SharedMaxAge ?? parsed.MaxAge) is { } age && age > TimeSpan.Zero ? age < MaxLifetime ? age : MaxLifetime : null;

    /// <summary>
    /// Whether a page's key covers what it varies by, but for <paramref name="allowed"/>. The encoding is a compressing middleware's, which works on
    /// kept pages too, and so does one that answers other origins: <c>Origin</c> is fine where it was there before the page.
    /// </summary>
    public static bool CoversVary(string vary, string allowed = "")
    {
        var rest = vary.AsSpan();
        while (true)
        {
            var comma = rest.IndexOf(',');
            var name = (comma < 0 ? rest : rest[..comma]).Trim();
            if (!name.IsEmpty && !name.Equals("accept-encoding", StringComparison.OrdinalIgnoreCase) && !name.Equals("host", StringComparison.OrdinalIgnoreCase) && !HasName(allowed, name))
            {
                return false;
            }
            if (comma < 0)
            {
                return true;
            }
            rest = rest[(comma + 1)..];
        }
    }

    /// <summary>Whether what varies an answer before its page is rendered is only what every answer, kept or not, passes through.</summary>
    public static bool IsNeutral(string vary) => CoversVary(vary, "origin");

    private static bool HasName(string names, ReadOnlySpan<char> name)
    {
        var rest = names.AsSpan();
        while (true)
        {
            var comma = rest.IndexOf(',');
            if ((comma < 0 ? rest : rest[..comma]).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (comma < 0)
            {
                return false;
            }
            rest = rest[(comma + 1)..];
        }
    }

    /// <summary>Whether a page has a <c>nonce</c> attribute: its value is in a header too, and new in every answer.</summary>
    public static bool HasNonce(ReadOnlySpan<byte> html) => html.IndexOf("nonce=\""u8) >= 0 || html.IndexOf("nonce='"u8) >= 0;

    /// <summary>Headers of one answer, never of the page.</summary>
    [SuppressMessage("Globalization", "CA1308:Normalize strings to uppercase", Justification = "Header names are compared in lower case.")]
    public static bool IsPerAnswer(string header) => header.ToLowerInvariant() is "content-type" or "content-length" or "content-encoding" or "transfer-encoding" or "date" or "server" or "set-cookie" or "connection";
}
