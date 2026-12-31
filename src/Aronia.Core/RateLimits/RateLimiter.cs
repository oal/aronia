using System.Collections.Concurrent;
using System.Net;

namespace Aronia.RateLimits;

/// <summary>
/// One API's limits (requests per window): per actor (the user, or the token for a token without a user), per client (the
/// OAuth client or the client a token names), per network (an IPv4 address or an IPv6 /64; for requests without a valid
/// token) and per host (outbound fetches: a Client ID Metadata Document's host). Null or 0 is no limit.
/// </summary>
public sealed class RateLimitPolicyOptions
{
    public int? PerActor { get; set; }

    public int? PerClient { get; set; }

    public int? PerNetwork { get; set; }

    public int? PerHost { get; set; }

    /// <summary>
    /// Per network prefix (an IPv4 /24, an IPv6 /48), all its networks together; unset, <see cref="RateLimitOptions.PrefixFactor"/>
    /// times <see cref="PerNetwork"/>. A prefix that used its share is refused before its networks are counted, so one
    /// party's many addresses can't fill the exact key table and push everyone else into the shared counters.
    /// </summary>
    public int? PerPrefix { get; set; }

    internal int? Limit(RateLimitKind kind, int prefixFactor) => (kind switch
    {
        RateLimitKind.Actor => PerActor,
        RateLimitKind.Client => PerClient,
        RateLimitKind.Network => PerNetwork,
        RateLimitKind.Prefix => PerPrefix ?? (PerNetwork is { } network and > 0 ? (int)Math.Min(int.MaxValue, (long)network * prefixFactor) : null),
        _ => PerHost,
    }) is { } limit and > 0 ? limit : null;
}

/// <summary>
/// Rate limits (<c>Aronia:RateLimits</c>, docs/spec/06-api.md#rate-limits): per API, per actor, client and network, with a
/// bounded number of keys. Counted in this process: with several replicas each counts its own share of the traffic.
/// </summary>
public sealed class RateLimitOptions
{
    /// <summary>On or off; unset, on in every environment but development.</summary>
    public bool? Enabled { get; set; }

    /// <summary>The window limits count over (fixed windows; default a minute).</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most keys a policy counts exactly; past it, new keys share <see cref="OverflowBuckets"/> counters by hash.</summary>
    public int MaxKeys { get; set; } = 100_000;

    /// <summary>The shared counters keys past <see cref="MaxKeys"/> are counted in (collisions only make a limit stricter).</summary>
    public int OverflowBuckets { get; set; } = 4_096;

    /// <summary>A network prefix's (IPv4 /24, IPv6 /48) default limit as a multiple of the per-network one (default 16).</summary>
    public int PrefixFactor { get; set; } = 16;

    /// <summary>
    /// Requests from loopback aren't limited (a front end on the same machine). Unset: true in development only, since
    /// outside it a proxy on the same machine would turn every client into loopback. A loopback request that carries
    /// <c>X-Forwarded-For</c> or <c>Forwarded</c> (a proxy's, not consumed by the forwarded headers middleware) is never exempt.
    /// </summary>
    public bool? ExemptLoopback { get; set; }

    /// <summary>Networks whose requests aren't limited, in CIDR notation (<c>10.0.0.0/8</c>, <c>2001:db8::/48</c>): a front end's servers, say.</summary>
    public List<string> ExemptNetworks { get; set; } = [];

    /// <summary>The Query API's REST endpoints.</summary>
    public RateLimitPolicyOptions Query { get; set; } = new() { PerActor = 6_000, PerNetwork = 3_000 };

    /// <summary>GraphQL (<c>/api/query/v1/graphql</c>).</summary>
    public RateLimitPolicyOptions GraphQL { get; set; } = new() { PerActor = 3_000, PerNetwork = 1_200 };

    /// <summary>The Authoring API.</summary>
    public RateLimitPolicyOptions Authoring { get; set; } = new() { PerActor = 1_200, PerClient = 12_000, PerNetwork = 300 };

    /// <summary>The OAuth and sign-in endpoints (<c>/oauth/*</c>, <c>/auth/*</c>, the metadata documents).</summary>
    public RateLimitPolicyOptions Identity { get; set; } = new() { PerNetwork = 300 };

    /// <summary>The remote MCP server (<c>/mcp</c>).</summary>
    public RateLimitPolicyOptions Mcp { get; set; } = new() { PerActor = 600, PerClient = 6_000, PerNetwork = 120 };

    /// <summary>
    /// Vector searches (<c>mode=semantic|hybrid</c>, on REST, batch and GraphQL alike) that need a query embedding this
    /// replica hasn't cached, counted with the keys the request's own API counted it against; past it, the search ranks by
    /// full text.
    /// </summary>
    public RateLimitPolicyOptions Search { get; set; } = new() { PerActor = 300, PerNetwork = 30 };

    /// <summary>
    /// The admin assistant's turns (<c>Aronia.Assistant</c>'s endpoint, docs/spec/08-agents.md#limits-and-cost), per
    /// person; a request without a token the Authoring API accepts counts against its network, so made-up tokens can't
    /// make the host read storage without limit.
    /// </summary>
    public RateLimitPolicyOptions Assistant { get; set; } = new() { PerActor = 20, PerNetwork = 20 };

    /// <summary>
    /// The statistics module's collect endpoints (docs/spec/09-security.md#statistics): per service token on the CMS's, which a
    /// site's servers share, and per network for anything else and for the browsers a Razor site answers.
    /// </summary>
    public RateLimitPolicyOptions Statistics { get; set; } = new() { PerActor = 600, PerNetwork = 240 };

    /// <summary>
    /// Form submissions (docs/spec/06-api.md#rate-limits, docs/spec/09-security.md#forms): per service token with
    /// <c>forms:submit</c> on the CMS's, which a site's visitors share, and per the visitor's network from
    /// <c>Aronia-Visitor-Address</c>. A header that is missing or isn't an address counts against one shared key for the token.
    /// </summary>
    public RateLimitPolicyOptions Forms { get; set; } = new() { PerActor = 600, PerNetwork = 10 };

    /// <summary>Fetches of Client ID Metadata Documents, per host they are fetched from.</summary>
    public RateLimitPolicyOptions Cimd { get; set; } = new() { PerHost = 30 };

    /// <summary>
    /// The bytes of request bodies one actor may have in flight at once over the Authoring API, the admin assistant and MCP
    /// together, as they arrive (default 64 MiB; 0 for no limit). Uploaded files don't count: they go to disk.
    /// </summary>
    public long BodyBytesPerActor { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// What's wrong with these settings, for startup to refuse: an <see cref="ExemptNetworks"/> entry that isn't a CIDR
    /// network, and a non-positive window, key cap, overflow bucket count or prefix factor.
    /// </summary>
    public IReadOnlyList<string> Problems()
    {
        var failures = new List<string>();
        foreach (var entry in ExemptNetworks)
        {
            if (!IPNetwork.TryParse(entry.Trim(), out _))
            {
                failures.Add($"Aronia:RateLimits:ExemptNetworks has '{entry}', which isn't a network in CIDR notation (10.0.0.0/8, 2001:db8::/48).");
            }
        }
        if (Window <= TimeSpan.Zero || MaxKeys < 1 || OverflowBuckets < 1 || PrefixFactor < 1)
        {
            failures.Add("Aronia:RateLimits needs a positive Window, MaxKeys, OverflowBuckets and PrefixFactor.");
        }
        if (BodyBytesPerActor < 0)
        {
            failures.Add("Aronia:RateLimits:BodyBytesPerActor must not be negative: write a number of bytes, or 0 for no limit.");
        }
        return failures;
    }

    internal RateLimitPolicyOptions? Policy(string name) => name switch
    {
        RateLimitPolicies.Query => Query,
        RateLimitPolicies.GraphQL => GraphQL,
        RateLimitPolicies.Authoring => Authoring,
        RateLimitPolicies.Identity => Identity,
        RateLimitPolicies.Mcp => Mcp,
        RateLimitPolicies.Cimd => Cimd,
        RateLimitPolicies.Search => Search,
        RateLimitPolicies.Assistant => Assistant,
        RateLimitPolicies.Statistics => Statistics,
        RateLimitPolicies.Forms => Forms,
        _ => null,
    };
}

/// <summary>The policies' names, as configured and as the <c>RateLimit-Policy</c> header names them.</summary>
public static class RateLimitPolicies
{
    public const string Query = "query";
    public const string GraphQL = "graphql";
    public const string Authoring = "authoring";
    public const string Identity = "identity";
    public const string Mcp = "mcp";
    public const string Cimd = "cimd";
    public const string Search = "search";

    /// <summary>The admin assistant's turns (M22): a package's endpoint names it with <c>RequireRateLimit("assistant")</c>.</summary>
    public const string Assistant = "assistant";

    /// <summary>Counts sent to the statistics module (<c>Aronia.Statistics</c>), and those a Razor site takes from browsers.</summary>
    public const string Statistics = "statistics";

    /// <summary>Form submissions (<c>Aronia.Forms</c>): counted per the site's service token and per its visitor's network.</summary>
    public const string Forms = "forms";

    public static readonly IReadOnlyList<string> All = [Query, GraphQL, Authoring, Identity, Mcp, Cimd, Search, Assistant, Statistics, Forms];
}

/// <summary>
/// The rate-limit keys of a form submission's visitor: the visitor's network and prefix from the address, prefixed
/// <c>visitor:</c> so they never share a counter with the sender's networks, or one shared key for the sender when no
/// address is known. Shared by the CMS's submit endpoint and a Razor site sending in process.
/// </summary>
internal static class FormRateLimit
{
    /// <summary>The prefix of a visitor's network and prefix keys.</summary>
    public const string VisitorPrefix = "visitor:";

    /// <summary>The prefix of the shared key used when no visitor address is known.</summary>
    public const string SharedPrefix = "shared:";

    /// <summary>The visitor's network and prefix keys, or one shared key named after the sender.</summary>
    public static IReadOnlyList<RateLimitKey> VisitorKeys(IPAddress? visitor, string shared)
    {
        ArgumentNullException.ThrowIfNull(shared);
        return visitor is null
            ? [RateLimitKey.Network(SharedPrefix + shared)]
            : [RateLimitKey.Network(VisitorPrefix + ClientNetwork.Of(visitor)), RateLimitKey.Prefix(VisitorPrefix + ClientNetwork.PrefixOf(visitor))];
    }
}

public enum RateLimitKind
{
    Actor,
    Client,
    Network,
    Host,

    /// <summary>A network prefix (an IPv4 /24, an IPv6 /48): all of its networks together.</summary>
    Prefix,
}

/// <summary>What a request is counted as: a kind and a value (a user id, a client, a network, a host).</summary>
public readonly record struct RateLimitKey(RateLimitKind Kind, string Value)
{
    public static RateLimitKey Actor(string id) => new(RateLimitKind.Actor, id);

    public static RateLimitKey Client(string id) => new(RateLimitKind.Client, id);

    public static RateLimitKey Network(string network) => new(RateLimitKind.Network, network);

    public static RateLimitKey Prefix(string prefix) => new(RateLimitKind.Prefix, prefix);

    public static RateLimitKey Host(string host) => new(RateLimitKind.Host, host.ToLowerInvariant());
}

/// <summary>One limit as a response reports it: its name (<c>authoring.actor</c>), quota, window, what is left and when it resets.</summary>
public sealed record RateLimitState(string Name, int Quota, int WindowSeconds, int Remaining, int ResetSeconds);

/// <summary>The limiter's answer: allowed or not, the limits that applied, and how long to wait when refused.</summary>
public sealed record RateLimitDecision(bool Allowed, IReadOnlyList<RateLimitState> Limits, int RetryAfterSeconds)
{
    public static readonly RateLimitDecision Unlimited = new(true, [], 0);
}

/// <summary>
/// The rate limiter (docs/spec/06-api.md#rate-limits): fixed-window counters per policy and key, with the key table
/// bounded: a policy counts at most <see cref="RateLimitOptions.MaxKeys"/> keys exactly; when full, keys whose window has
/// passed are swept, and new keys past it are counted in a fixed set of shared counters chosen by hash (so a flood of
/// addresses never grows memory; it can only make the limit stricter for the keys that share a counter). Per process: each
/// replica counts what it serves. The HTTP surfaces call it before an endpoint runs; nothing inside (publishing, workers,
/// jobs) is limited.
/// </summary>
public sealed class RateLimiter
{
    private readonly RateLimitOptions _options;
    private readonly TimeProvider _clock;
    private readonly IPNetwork[] _exempt;
    private readonly ConcurrentDictionary<(string Policy, RateLimitKind Kind), Table> _tables = new();

    public RateLimiter(RateLimitOptions options, TimeProvider clock, bool enabledByDefault)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _clock = clock;
        Enabled = options.Enabled ?? enabledByDefault;
        // enabledByDefault is "not development": loopback is exempt by default in development only.
        ExemptLoopback = options.ExemptLoopback ?? !enabledByDefault;
        // Validated at startup (RateLimitOptions.Problems): an invalid entry here is ignored if constructed directly.
        var exempt = new List<IPNetwork>();
        foreach (var entry in options.ExemptNetworks)
        {
            if (IPNetwork.TryParse(entry.Trim(), out var network))
            {
                exempt.Add(network);
            }
        }
        _exempt = [.. exempt];
    }

    public bool Enabled { get; }

    /// <summary>Whether loopback requests without forwarding headers are exempt (<see cref="RateLimitOptions.ExemptLoopback"/>, or its default).</summary>
    public bool ExemptLoopback { get; }

    public RateLimitOptions Options => _options;

    private readonly Dictionary<string, long> _bodies = new(StringComparer.Ordinal);

    /// <summary>
    /// Counts <paramref name="bytes"/> of a request body that arrived for <paramref name="actor"/>, until <see cref="ReleaseBody"/>;
    /// false (and nothing counted) when the actor would have more in flight than <see cref="RateLimitOptions.BodyBytesPerActor"/>.
    /// </summary>
    public bool TryHoldBody(string actor, long bytes)
    {
        if (_options.BodyBytesPerActor == 0)
        {
            return true;
        }
        lock (_bodies)
        {
            var held = _bodies.GetValueOrDefault(actor) + bytes;
            if (held > _options.BodyBytesPerActor)
            {
                return false;
            }
            _bodies[actor] = held;
            return true;
        }
    }

    /// <summary>The request ended: its body's bytes are no longer in flight.</summary>
    public void ReleaseBody(string actor, long bytes)
    {
        if (_options.BodyBytesPerActor == 0)
        {
            return;
        }
        lock (_bodies)
        {
            var left = _bodies.GetValueOrDefault(actor) - bytes;
            if (left > 0)
            {
                _bodies[actor] = left;
            }
            else
            {
                _bodies.Remove(actor);
            }
        }
    }

    /// <summary>The bytes of request bodies in flight for an actor now (for tests and metrics).</summary>
    public long BodyBytes(string actor)
    {
        lock (_bodies)
        {
            return _bodies.GetValueOrDefault(actor);
        }
    }

    private int _anonymousRefusalWarned;

    /// <summary>Whether to warn about the first refused anonymous Query API reader: true the first time only.</summary>
    public bool ShouldWarnAnonymousRefusal() => Interlocked.Exchange(ref _anonymousRefusalWarned, 1) == 0;

    /// <summary>
    /// Whether a request from <paramref name="address"/> is limited at all (exempt: loopback, if so configured and the
    /// request carries no forwarding headers, and the exempt networks).
    /// </summary>
    public bool IsExempt(IPAddress? address, bool forwarded = false) =>
        IsLoopbackExempt(address, forwarded) || IsExemptNetwork(address);

    /// <summary>Whether <paramref name="address"/> is loopback exempt (<see cref="ExemptLoopback"/>), without forwarding headers.</summary>
    public bool IsLoopbackExempt(IPAddress? address, bool forwarded = false)
    {
        if (address is null)
        {
            return false;
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return ExemptLoopback && !forwarded && IPAddress.IsLoopback(address);
    }

    /// <summary>Whether <paramref name="address"/> is in one of <see cref="RateLimitOptions.ExemptNetworks"/>.</summary>
    public bool IsExemptNetwork(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return _exempt.Any(n => n.Contains(address));
    }

    /// <summary>
    /// Counts one request against <paramref name="policy"/> for each key it has a limit for; refused (and counted nowhere)
    /// when any of them is used up for this window.
    /// </summary>
    public RateLimitDecision TryAcquire(string policy, IReadOnlyList<RateLimitKey> keys) => Decide(policy, keys, count: true);

    /// <summary>What <see cref="TryAcquire"/> would answer, without counting the request.</summary>
    public RateLimitDecision Check(string policy, IReadOnlyList<RateLimitKey> keys) => Decide(policy, keys, count: false);

    private RateLimitDecision Decide(string policy, IReadOnlyList<RateLimitKey> keys, bool count)
    {
        if (!Enabled || _options.Policy(policy) is not { } limits)
        {
            return RateLimitDecision.Unlimited;
        }
        var now = _clock.GetUtcNow();
        var window = _options.Window;
        var windowTicks = window.Ticks;
        var start = now.UtcTicks - now.UtcTicks % windowTicks;
        var resetSeconds = Math.Max(1, (int)Math.Ceiling(TimeSpan.FromTicks(start + windowTicks - now.UtcTicks).TotalSeconds));
        var windowSeconds = Math.Max(1, (int)Math.Ceiling(window.TotalSeconds));
        var counters = new List<(Counter Counter, int Limit, string Name)>(keys.Count);
        // A prefix that used its share refuses first, before its networks get keys of their own in the table.
        foreach (var key in keys.Where(k => k.Kind == RateLimitKind.Prefix))
        {
            if (limits.Limit(key.Kind, _options.PrefixFactor) is { } limit
                && _tables.GetOrAdd((policy, key.Kind), _ => new Table(_options.MaxKeys, _options.OverflowBuckets)).Get(key.Value, start).Peek(start) >= limit)
            {
                return new RateLimitDecision(false, [new RateLimitState($"{policy}.prefix", limit, windowSeconds, 0, resetSeconds)], resetSeconds);
            }
        }
        // Reported in the order given, a prefix after the rest.
        foreach (var key in keys.Where(k => k.Kind != RateLimitKind.Prefix).Concat(keys.Where(k => k.Kind == RateLimitKind.Prefix)))
        {
            if (limits.Limit(key.Kind, _options.PrefixFactor) is not { } limit)
            {
                continue;
            }
            var table = _tables.GetOrAdd((policy, key.Kind), _ => new Table(_options.MaxKeys, _options.OverflowBuckets));
            counters.Add((table.Get(key.Value, start), limit, $"{policy}.{key.Kind.ToString().ToLowerInvariant()}"));
        }
        if (counters.Count == 0)
        {
            return RateLimitDecision.Unlimited;
        }
        var allowed = true;
        foreach (var (counter, limit, _) in counters)
        {
            if (counter.Peek(start) >= limit)
            {
                allowed = false;
            }
        }
        var states = new List<RateLimitState>(counters.Count);
        foreach (var (counter, limit, name) in counters)
        {
            var used = allowed && count ? counter.Increment(start) : counter.Peek(start);
            states.Add(new RateLimitState(name, limit, windowSeconds, Math.Max(0, limit - used), resetSeconds));
        }
        return new RateLimitDecision(allowed, states, allowed ? 0 : resetSeconds);
    }

    /// <summary>The keys a policy counts exactly now, and the shared counters it has used (for tests and metrics).</summary>
    public (int Keys, int Overflow) Size(string policy, RateLimitKind kind) =>
        _tables.TryGetValue((policy, kind), out var table) ? table.Size : (0, 0);

    private sealed class Counter
    {
        private readonly Lock _gate = new();
        private long _start;
        private int _count;

        public int Peek(long start)
        {
            lock (_gate)
            {
                return _start == start ? _count : 0;
            }
        }

        public int Increment(long start)
        {
            lock (_gate)
            {
                if (_start != start)
                {
                    _start = start;
                    _count = 0;
                }
                return ++_count;
            }
        }

        public bool Expired(long start)
        {
            lock (_gate)
            {
                return _start < start;
            }
        }
    }

    /// <summary>One policy's counters for one kind of key: exact up to a cap, then shared by hash.</summary>
    private sealed class Table(int maxKeys, int overflowBuckets)
    {
        private readonly ConcurrentDictionary<string, Counter> _exact = new(StringComparer.Ordinal);
        private readonly Counter?[] _overflow = new Counter?[overflowBuckets];
        private readonly Lock _sweep = new();
        private long _sweptAt = long.MinValue;

        public (int Keys, int Overflow) Size => (_exact.Count, _overflow.Count(c => c is not null));

        public Counter Get(string key, long start)
        {
            if (_exact.TryGetValue(key, out var counter))
            {
                return counter;
            }
            if (_exact.Count >= maxKeys)
            {
                Sweep(start);
            }
            if (_exact.Count < maxKeys)
            {
                return _exact.GetOrAdd(key, _ => new Counter());
            }
            var slot = (int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_overflow.Length);
            return Volatile.Read(ref _overflow[slot]) ?? Interlocked.CompareExchange(ref _overflow[slot], new Counter(), null) ?? _overflow[slot]!;
        }

        /// <summary>Drops the keys whose window has passed: once per window at most, by one caller.</summary>
        private void Sweep(long start)
        {
            if (Interlocked.Read(ref _sweptAt) >= start || !_sweep.TryEnter())
            {
                return;
            }
            try
            {
                if (_sweptAt >= start)
                {
                    return;
                }
                foreach (var (key, counter) in _exact)
                {
                    if (counter.Expired(start))
                    {
                        _exact.TryRemove(key, out _);
                    }
                }
                Interlocked.Exchange(ref _sweptAt, start);
            }
            finally
            {
                _sweep.Exit();
            }
        }
    }
}

/// <summary>The network an address counts as: an IPv4 address itself, an IPv6 address's /64 (one subscriber's prefix).</summary>
public static class ClientNetwork
{
    /// <summary>The prefix an address's network belongs to for the aggregate limit: an IPv4 /24, an IPv6 /48 (one site's allocation).</summary>
    public static string PrefixOf(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            bytes[3] = 0;
            return new IPAddress(bytes) + "/24";
        }
        Array.Clear(bytes, 6, 10);
        return new IPAddress(bytes) + "/48";
    }

    public static string? Of(string? ip) => ip is null ? null : IPAddress.TryParse(ip, out var address) ? Of(address) : ip;

    public static string Of(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}
