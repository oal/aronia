using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.RateLimits;

namespace Aronia.AspNetCore;

/// <summary>
/// Rate limits on Aronia's HTTP surfaces (docs/spec/06-api.md#rate-limits): each endpoint names its API's policy, and the
/// request is counted before the endpoint runs. A request with a valid Aronia token counts against its actor (the user, or
/// the token) and its client; one without counts against its network (an IPv4 address, an IPv6 /64; behind a proxy only
/// with the forwarded headers middleware, docs/spec/09-security.md). A token is looked up only while its network has
/// requests left, so made-up tokens can't make the host read storage without limit.
/// Responses carry <c>RateLimit-Policy</c> and <c>RateLimit</c> (the IETF draft's structured fields); a refusal is
/// <c>429</c> <c>rate_limited</c>/<c>tooManyRequests</c> with <c>Retry-After</c>.
/// </summary>
public static class RateLimiting
{
    /// <summary>The value prefix of a forms visitor's network and prefix keys, apart from the sender's own networks.</summary>
    private const string VisitorPrefix = "visitor:";

    /// <summary>The value prefix of the shared forms key used when a visitor's header is missing or invalid.</summary>
    private const string SharedPrefix = "shared:";

    /// <summary>
    /// Counts the endpoints' requests against <paramref name="policy"/> (one of <see cref="RateLimitPolicies"/>). An
    /// endpoint's own policy wins over its group's (the last one added).
    /// </summary>
    public static TBuilder RequireRateLimit<TBuilder>(this TBuilder builder, string policy) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        // The policy is metadata (an endpoint's convention runs after its group's, so the last one is the endpoint's own);
        // the counting wraps the request delegate last of all (finally conventions), outside the endpoint's own wrappers,
        // so a request is counted before anything authenticates it.
        builder.Add(endpoint => endpoint.Metadata.Add(new RateLimitPolicyMetadata(policy)));
        builder.Finally(endpoint =>
        {
            if (endpoint.Metadata.OfType<RateLimitCounted>().Any())
            {
                return;
            }
            endpoint.Metadata.Add(RateLimitCounted.Instance);
            var next = endpoint.RequestDelegate ?? throw new InvalidOperationException("A rate limit needs the endpoint's request delegate.");
            endpoint.RequestDelegate = context => InvokeAsync(context, next);
        });
        return builder;
    }

    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var limiter = context.RequestServices.GetService<RateLimiter>();
        if (limiter is null || !limiter.Enabled || context.GetEndpoint()?.Metadata.GetMetadata<RateLimitPolicyMetadata>() is not { } metadata)
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        // Forwarding headers still on the request: nothing applied them (the forwarded headers middleware removes what it
        // applies), because the sender isn't a known proxy (a misconfigured proxy, or a client sending them itself) or the
        // header is Forwarded, which the middleware doesn't read. Such a request is never exempt as loopback (a proxy on
        // the same machine would otherwise switch the limits off for everyone) and counts as the sender's own network;
        // UnappliedForwardingHeaders logs the warning, whatever rate limits are configured.
        var forwarded = context.Request.Headers.ContainsKey("X-Forwarded-For") || context.Request.Headers.ContainsKey("Forwarded");
        var loopbackExempt = limiter.IsLoopbackExempt(context.Connection.RemoteIpAddress, forwarded);
        var senderExempt = loopbackExempt || limiter.IsExemptNetwork(context.Connection.RemoteIpAddress);
        // On forms, an exempt sender (an ExemptNetworks network) exempts itself only: the visitor's keys are still
        // counted. Loopback exemption (in development by default) and the other policies stay exempt as before.
        if (senderExempt && (metadata.Policy != RateLimitPolicies.Forms || loopbackExempt))
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        var (decision, keys) = await DecideAsync(context, limiter, metadata.Policy, senderExempt).ConfigureAwait(false);
        // What the request counted against, for what the engine counts later (a vector search's query embedding).
        context.Items[typeof(RateLimitKey[])] = keys;
        WriteHeaders(context.Response, decision);
        if (!decision.Allowed)
        {
            if (metadata.Policy is RateLimitPolicies.Query or RateLimitPolicies.GraphQL
                && keys.All(k => k.Kind is RateLimitKind.Network or RateLimitKind.Prefix)
                && limiter.ShouldWarnAnonymousRefusal())
            {
                var address = context.Connection.RemoteIpAddress?.ToString() ?? "an unknown address";
                context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Aronia.RateLimits").LogWarning(
                    "The rate limit refused an anonymous Query API request from {Address}. If that is a front end's server-side rendering, let its servers through with Aronia:RateLimits:ExemptNetworks (a CIDR network, such as 10.0.1.0/24) or give the front end a read token (aronia op tokens.create kind=read name=web).",
                    address);
            }
            await RefuseAsync(context, metadata.Policy, decision).ConfigureAwait(false);
            return;
        }
        // JSON bodies are held in memory while a request runs. An upload's isn't, and the Query API's are small (its own limit).
        if (metadata.Policy is not (RateLimitPolicies.Authoring or RateLimitPolicies.Assistant or RateLimitPolicies.Mcp) || AuthoringEndpoints.IsMultipart(context.Request) ||
            keys.FirstOrDefault(k => k.Kind == RateLimitKind.Actor) is not { Value: { } actor })
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        var arrived = context.Request.Body;
        var body = new HeldBody(arrived, limiter, actor, context.Response);
        context.Request.Body = body;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ReferenceEquals(ex, body.Refusal) && !context.Response.HasStarted)
        {
            // MCP's endpoint answers no problems itself.
            await ProblemWriter.WriteAsync(context, ex.Problem).ConfigureAwait(false);
        }
        finally
        {
            // However the request ended: answered, refused, or its client gone.
            body.Release();
            context.Request.Body = arrived;
        }
    }

    /// <summary>A request's body, whose bytes count against its actor from when they arrive until the request ends.</summary>
    private sealed class HeldBody(Stream inner, RateLimiter limiter, string actor, HttpResponse response) : Stream
    {
        private long _held;

        /// <summary>What reading it threw when the actor had too much in flight.</summary>
        public ProblemException? Refusal { get; private set; }

        public void Release()
        {
            limiter.ReleaseBody(actor, _held);
            _held = 0;
        }

        private int Hold(int read)
        {
            if (read <= 0 || limiter.TryHoldBody(actor, read))
            {
                _held += Math.Max(read, 0);
                return read;
            }
            var most = limiter.Options.BodyBytesPerActor;
            if (_held + read > most)
            {
                // Waiting wouldn't help.
                throw Refusal = Fail.Usage(UsageReason.TooComplex, $"The request body is larger than the {most} bytes one actor may have in flight (Aronia:RateLimits:BodyBytesPerActor).",
                    "Send a smaller request, or raise the setting.");
            }
            response.Headers.RetryAfter = "1";
            throw Refusal = Fail.RateLimited(RateLimitedReason.TooManyBytes,
                $"Your requests under way hold too much: at most {most} bytes of request bodies at once, over the Authoring API and MCP together (Aronia:RateLimits:BodyBytesPerActor).",
                "Wait until the others are answered, then send this again; send large requests one after another.");
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Hold(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => Hold(inner.Read(buffer, offset, count));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The keys the rate limits counted the request against (none when it is exempt or limits are off).</summary>
    public static IReadOnlyList<RateLimitKey>? CountedKeys(HttpContext context) =>
        context.Items.TryGetValue(typeof(RateLimitKey[]), out var keys) ? keys as RateLimitKey[] : null;

    private static async ValueTask<(RateLimitDecision Decision, RateLimitKey[] Keys)> DecideAsync(HttpContext context, RateLimiter limiter, string policy, bool exemptSender)
    {
        var token = BearerToken(context);
        var tokens = context.RequestServices.GetRequiredService<TokenAuthenticator>();
        if (token is not null && tokens.Cached(token) is { } cached)
        {
            var known = Keys(policy, cached, context);
            if (exemptSender)
            {
                var visitors = VisitorKeys(known);
                return visitors.Length == 0 ? (RateLimitDecision.Unlimited, []) : (limiter.TryAcquire(policy, visitors), visitors);
            }
            known ??= Networks(context);
            return (limiter.TryAcquire(policy, known), known);
        }
        if (exemptSender)
        {
            // The sender's own keys don't count, but a valid forms token still finds the visitor's keys.
            if (token is not null && await tokens.IdentifyAsync(token, context.RequestAborted).ConfigureAwait(false) is { } identified
                && VisitorKeys(Keys(policy, identified, context)) is { Length: > 0 } visitors)
            {
                return (limiter.TryAcquire(policy, visitors), visitors);
            }
            return (RateLimitDecision.Unlimited, []);
        }
        // Not known to be valid: while the network has requests left, the token is looked up (a valid one counts against its
        // actor and client, not the network); a request without a valid token counts against the network. Once the network
        // has none left, nothing is looked up, so made-up tokens can't make the host read storage without limit.
        var network = Networks(context);
        if (token is not null && limiter.Check(policy, network) is { Allowed: true }
            && await tokens.IdentifyAsync(token, context.RequestAborted).ConfigureAwait(false) is { } row
            && Keys(policy, row, context) is { } keys)
        {
            return (limiter.TryAcquire(policy, keys), keys);
        }
        return (limiter.TryAcquire(policy, network), network);
    }

    /// <summary>The visitor keys among a forms request's keys: its visitor's network and prefix, or its shared key.</summary>
    private static RateLimitKey[] VisitorKeys(RateLimitKey[]? keys) =>
        keys is null ? [] : [.. keys.Where(k => k.Kind is RateLimitKind.Network or RateLimitKind.Prefix
            && (k.Value.StartsWith(VisitorPrefix, StringComparison.Ordinal) || k.Value.StartsWith(SharedPrefix, StringComparison.Ordinal)))];

    /// <summary>The network keys of a request without a token the API accepts: its network and the prefix it is in (an IPv4 /24, an IPv6 /48).</summary>
    internal static RateLimitKey[] Networks(HttpContext context) => context.Connection.RemoteIpAddress is { } address
        ? [RateLimitKey.Network(ClientNetwork.Of(address)), RateLimitKey.Prefix(ClientNetwork.PrefixOf(address))]
        : [Network(context)];

    /// <summary>
    /// The network a request counts against: its address's (an IPv4 address, an IPv6 /64), or, without an IP address (Kestrel
    /// on a Unix socket or a named pipe: a proxy in front of it), the proxy's connection as one network, named apart from
    /// any address so it never shares a counter with one.
    /// </summary>
    internal static RateLimitKey Network(HttpContext context) =>
        RateLimitKey.Network(context.Connection.RemoteIpAddress is { } address ? ClientNetwork.Of(address) : "local-socket");

    /// <summary>
    /// What a valid token counts against on <paramref name="policy"/>: its actor and client only when the policy's API
    /// accepts it (an authoring token issued for the Authoring API, an OAuth token issued for MCP, a read or preview token
    /// on the Query API and GraphQL, a service token with <c>forms:submit</c> on the forms policy); a token the API
    /// refuses counts against the network, as no token does, so a token sent where it doesn't work never spends its user's
    /// quota. Read and preview tokens are shared by design (a front end's servers, a preview link), so each counts as
    /// itself, never as the user who made it. On the forms policy, a service token with <c>forms:submit</c> also counts
    /// against the visitor address in <c>Aronia-Visitor-Address</c> (its network and prefix), or against one shared key
    /// for that token when the header is missing or isn't an address; only that token and that policy read the header.
    /// </summary>
    internal static RateLimitKey[]? Keys(string policy, Storage.TokenRow row) => Keys(policy, row, context: null);

    internal static RateLimitKey[]? Keys(string policy, Storage.TokenRow row, HttpContext? context)
    {
        var audience = (string?)row.Details["audience"];
        var accepted = policy switch
        {
            // The assistant's turns are an Authoring API endpoint (session-bound tokens, which it checks itself).
            RateLimitPolicies.Authoring or RateLimitPolicies.Assistant => TokenKinds.IsAuthoring(row.Kind) && (row.Kind != TokenKinds.OAuth || audience == TokenAudiences.Authoring),
            RateLimitPolicies.Mcp => row.Kind == TokenKinds.OAuth && audience == TokenAudiences.Mcp,
            // Counts come with a service token that may send them (the endpoint refuses any other); browsers send none.
            RateLimitPolicies.Statistics => row.Kind == TokenKinds.Service && row.Scopes.Contains(Aronia.Operations.Scopes.StatisticsCollect),
            // Submissions come with a service token that may send them; all of a site's visitors share it.
            RateLimitPolicies.Forms => row.Kind == TokenKinds.Service && row.Scopes.Contains(Aronia.Operations.Scopes.FormsSubmit),
            RateLimitPolicies.Query or RateLimitPolicies.GraphQL => row.Kind is TokenKinds.Read or TokenKinds.Preview,
            _ => false,
        };
        if (!accepted)
        {
            return null;
        }
        if (row.Kind is TokenKinds.Read or TokenKinds.Preview)
        {
            return [RateLimitKey.Actor("token:" + row.Id)];
        }
        var keys = new List<RateLimitKey> { RateLimitKey.Actor(row.UserId ?? "token:" + row.Id) };
        if (row.Client is { Length: > 0 } client)
        {
            keys.Add(RateLimitKey.Client(client));
        }
        if (policy == RateLimitPolicies.Forms)
        {
            var header = context is not null && context.Request.Headers["Aronia-Visitor-Address"] is { Count: 1 } visit ? visit[0] : null;
            if (VisitorAddress(header) is { } address)
            {
                keys.Add(RateLimitKey.Network(VisitorPrefix + ClientNetwork.Of(address)));
                keys.Add(RateLimitKey.Prefix(VisitorPrefix + ClientNetwork.PrefixOf(address)));
            }
            else
            {
                keys.Add(RateLimitKey.Network(SharedPrefix + row.Id));
            }
        }
        return [.. keys];
    }

    /// <summary>The visitor address from <c>Aronia-Visitor-Address</c>, or null when the header is missing or isn't an address.</summary>
    private static IPAddress? VisitorAddress(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        text = text.Trim();
        if (!IPAddress.TryParse(text, out var address))
        {
            return null;
        }
        // IPAddress.TryParse accepts shorthand such as "1" for 0.0.0.1: an address has all four IPv4 groups or a colon.
        if ((address.AddressFamily == AddressFamily.InterNetwork && text.Split('.').Length != 4) ||
            (address.AddressFamily == AddressFamily.InterNetworkV6 && !text.Contains(':', StringComparison.Ordinal)))
        {
            return null;
        }
        return address;
    }

    private static string? BearerToken(HttpContext context)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) && header[scheme.Length..].Trim() is { Length: > 0 } token && TokenAuthenticator.IsAroniaToken(token)
            ? token : null;
    }

    /// <summary>
    /// <c>RateLimit-Policy: "authoring.actor";q=1200;w=60</c> and <c>RateLimit: "authoring.actor";r=1187;t=42</c>, one item
    /// per limit that applied (draft-ietf-httpapi-ratelimit-headers).
    /// </summary>
    internal static void WriteHeaders(HttpResponse response, RateLimitDecision decision)
    {
        if (decision.Limits.Count == 0)
        {
            return;
        }
        response.Headers["RateLimit-Policy"] = string.Join(", ", decision.Limits.Select(l => $"\"{l.Name}\";q={l.Quota};w={l.WindowSeconds}"));
        response.Headers["RateLimit"] = string.Join(", ", decision.Limits.Select(l => $"\"{l.Name}\";r={l.Remaining};t={l.ResetSeconds}"));
    }

    private static async Task RefuseAsync(HttpContext context, string policy, RateLimitDecision decision)
    {
        var used = decision.Limits.Where(l => l.Remaining == 0).Select(l => l.Name).FirstOrDefault() ?? policy;
        var hint = policy == RateLimitPolicies.Forms
            ? "Wait for Retry-After, then send fewer form submissions from this visitor (RateLimit says what is left)."
            : "Wait for Retry-After, then send fewer requests (RateLimit says what is left). A front end's servers can be exempted (Aronia:RateLimits:ExemptNetworks) or send a read token.";
        var problem = Fail.RateLimited(RateLimitedReason.TooManyRequests,
            $"Too many requests ({used}): try again in {decision.RetryAfterSeconds} seconds.", hint).Problem;
        context.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";
        if (policy == RateLimitPolicies.GraphQL)
        {
            // GraphQL's error shape, as the endpoint's own problems are.
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.ContentType = GraphQLEndpoint.ResponseMediaType + "; charset=utf-8";
            var body = new JsonObject
            {
                ["errors"] = new JsonArray(new JsonObject
                {
                    ["message"] = problem.Detail,
                    ["extensions"] = new JsonObject { ["code"] = problem.Code.WireName(), ["reason"] = problem.Reason, ["status"] = problem.Status, ["hint"] = problem.Hint },
                }),
            };
            await context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
            return;
        }
        if (policy == RateLimitPolicies.Statistics && context.GetEndpoint()?.Metadata.GetMetadata<SiteSurface>() is not null)
        {
            // A browser's count, which nobody reads the answer to.
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        await ProblemWriter.WriteAsync(context, problem).ConfigureAwait(false);
    }
}

/// <summary>The rate-limit policy an endpoint counts against (endpoint metadata).</summary>
public sealed record RateLimitPolicyMetadata(string Policy);

/// <summary>Marks an endpoint whose request delegate counts its requests already.</summary>
internal sealed class RateLimitCounted
{
    public static readonly RateLimitCounted Instance = new();
}
