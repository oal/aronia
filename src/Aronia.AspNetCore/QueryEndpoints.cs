using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>
/// The Query API over REST: published content only, shaped for SSR and CDNs. Each endpoint turns its parameters into
/// a call on the query engine (which knows nothing about HTTP) and writes the result with the caching contract
/// (docs/spec/06-api.md#caching): <c>Cache-Control</c>, a strong <c>ETag</c> over the body (<c>If-None-Match</c> gives 304),
/// cache tags in the configured header and in <c>meta.cacheTags</c>, <c>Vary: Authorization</c>, and
/// <c>Aronia-Schema</c>. There is no "signed in, so you see drafts" mode here.
/// </summary>
internal static class QueryEndpoints
{
    public const string BasePath = "/api/query/v1";

    /// <param name="endpoints">Where to map it.</param>
    /// <param name="prefix">What its address starts with: nothing, or the front end's own (<see cref="RenderedSite.Path"/>).</param>
    public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, string prefix = "")
    {
        // Origins and aliases are checked against the served sites here, so a misconfigured host fails at startup.
        _ = endpoints.ServiceProvider.GetRequiredService<SiteOrigins>();
        var group = endpoints.MapGroup(prefix + BasePath);
        group.RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Query);
        AuthoringEndpoints.HardenJson(group);
        foreach (var endpoint in QueryApi.Endpoints)
        {
            var route = group.MapMethods(endpoint.Path, endpoint.Head ? [endpoint.Method, "HEAD"] : [endpoint.Method], (HttpContext context) => AuthoringEndpoints.Run(context, () => endpoint.Handle(context)));
            if (endpoint.Path.StartsWith("graphql", StringComparison.Ordinal))
            {
                route.RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.GraphQL);
            }
        }
        group.MapGet("openapi.json", (HttpContext context) => AuthoringEndpoints.Run(context, () => OpenApiAsync(context)));
        return group;
    }

    /// <summary>
    /// An asset's file or a transform of it (docs/spec/10-platform.md#media), published assets only. Served with
    /// <c>nosniff</c>, <c>Content-Security-Policy: sandbox</c>, an attachment disposition for active types, range
    /// requests, an ETag, and <c>immutable</c> caching when <c>v</c> names the current blob.
    /// </summary>
    internal static async Task AssetAsync(HttpContext context, Guid id)
    {
        var server = context.RequestServices.GetRequiredService<Aronia.Media.AssetServer>();
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, values) in context.Request.Query)
        {
            if (values.Count != 1)
            {
                throw Fail.Usage(UsageReason.BadTransform, $"'{key}' is given {values.Count} times.");
            }
            query[key] = values.ToString();
        }
        Aronia.Media.AssetResponse asset;
        // A restricted asset's signature (M20-C) covers the file, not the transform: it is taken out before the transform
        // parameters (and their own sig) are read.
        query.Remove(Aronia.Media.RestrictedAssets.Parameter, out var access);
        if (query.Remove(Aronia.Media.PreviewAssets.Parameter, out var preview))
        {
            // A preview's asset URL (docs/spec/07-frontend.md#images-in-a-preview): a blob the stack shows, while its
            // preview token is live; anything that doesn't verify is a plain 404, as an unknown asset is.
            var clock = context.RequestServices.GetRequiredService<TimeProvider>();
            var grant = Aronia.Media.PreviewAssets.Verify(await server.PreviewKeyAsync(context.RequestAborted).ConfigureAwait(false), id, preview, clock.GetUtcNow());
            if (grant is null || !await PreviewShowsAsync(context, id, grant).ConfigureAwait(false))
            {
                throw Fail.NotFound(NotFoundReason.Asset, $"This preview URL of the asset {id} isn't valid (anymore).",
                    "A preview URL lasts as long as its preview token, and while the preview shows the file; open the preview again.");
            }
            asset = await server.ServePreviewAsync(id, grant, query, context.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            asset = await server.ServeAsync(id, query, context.RequestAborted, access).ConfigureAwait(false);
        }
        await using var content = asset.Content;
        var response = context.Response;
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "sandbox";
        headers.ContentDisposition = asset.Disposition;
        headers.CacheControl = asset.CacheControl;
        if (asset.FormatFallback is { } fallback)
        {
            // The AVIF budget was full: this is WebP for an AVIF URL, never kept by a cache (no-store); the AVIF follows.
            headers["Aronia-Transform-Fallback"] = fallback;
        }
        var options = context.RequestServices.GetRequiredService<QueryOptions>();
        headers[options.TagHeader] = string.Join(",", asset.CacheTags);
        headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        await Results.Stream(content, asset.MediaType, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue(asset.ETag), enableRangeProcessing: true)
            .ExecuteAsync(context).ConfigureAwait(false);
    }

    /// <summary>Whether a grant's preview token is live and what it previews, as it is now, still has the grant's file as the asset's.</summary>
    private static async Task<bool> PreviewShowsAsync(HttpContext context, Guid id, Aronia.Media.PreviewAssetGrant grant)
    {
        var services = context.RequestServices;
        var token = await services.GetRequiredService<Aronia.Operations.Tokens.TokenAuthenticator>().LivePreviewTokenAsync(grant.TokenId, context.RequestAborted).ConfigureAwait(false);
        if (token?.SiteId is not { } siteId || services.GetRequiredService<SchemaRegistry>().FindServedSite(siteId) is not { } site)
        {
            return false;
        }
        var access = Aronia.Reading.ReadScopes.AccessOf(token, siteId);
        return await services.GetRequiredService<QueryEngine>()
            .ShowsAssetFileAsync(new ReadScope(access.Source, site, access.Reader) { Preview = true }, id, grant.Sha256, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// The preview handshake's check (docs/spec/07-frontend.md#preview): a framework adapter's preview route sends the
    /// token from the link's fragment here before it sets its cookie, and gets what the token shows (its site, the
    /// changesets of its stack, whether shared drafts are under them, whether it reads what is published only, or a published changeset's
    /// version overlay), which of its stack's events it was checked at (<c>cursor</c>, which the bridge gives the stream), when it expires, and the origin the host serves
    /// its admin at (<see cref="IPreviewAdminOrigin"/>; the adapter keeps a link's admin origin only when it is this one);
    /// an unknown, expired or revoked token, or one that isn't a preview token, is refused like on every Query endpoint.
    /// </summary>
    internal static async Task PreviewSessionAsync(HttpContext context)
    {
        var row = await PreviewTokenAsync(context, BearerToken(context)).ConfigureAwait(false);
        var session = PreviewSessionJson(row, context.RequestServices.GetService<IPreviewAdminOrigin>()?.Of(context), (await StackEventsAsync(context, row).ConfigureAwait(false)).Cursor);
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(session.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// What a preview token shows, as the check answers it and the overlay reads it. <paramref name="cursor"/> says which
    /// of its stack's events were there, read before the page's content: whatever is committed while the page renders isn't among them.
    /// </summary>
    internal static JsonObject PreviewSessionJson(Aronia.Storage.TokenRow row, string? adminOrigin, string cursor) => new()
    {
        ["kind"] = "preview",
        ["site"] = row.SiteId,
        ["changesets"] = row.Details["changesets"]?.DeepClone() ?? new JsonArray(),
        ["shared"] = (bool?)row.Details["shared"] == true,
        // What is published only (M24): an adapter that doesn't know it previews the same pages, since reads go by the token.
        ["published"] = (bool?)row.Details["published"] == true,
        // A published changeset's version overlay (M24-B): its changeset and side; null for every other token.
        ["versions"] = row.Details["versions"] is JsonObject versions
            ? new JsonObject { ["changeset"] = versions["changeset"]?.DeepClone(), ["side"] = versions["side"]?.DeepClone() }
            : null,
        ["cursor"] = cursor,
        ["expiresAt"] = row.ExpiresAt is { } expires ? Aronia.Serialization.FieldJson.FormatInstant(expires) : null,
        ["adminOrigin"] = adminOrigin,
    };

    /// <summary>The events that can change what a preview token shows, and whether any is new since a cursor: what its stream reports, and its check.</summary>
    internal static async Task<Aronia.Storage.StackEvents> StackEventsAsync(HttpContext context, Aronia.Storage.TokenRow row, string? since = null, CancellationToken cancellationToken = default)
    {
        var stopping = cancellationToken.CanBeCanceled ? cancellationToken : context.RequestAborted;
        var changesets = (row.Details["changesets"] as JsonArray ?? []).Select(c => Guid.TryParse((string?)c, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
        await using var session = await context.RequestServices.GetRequiredService<Aronia.Storage.IStorage>().BeginReadAsync(stopping).ConfigureAwait(false);
        return await session.Platform.GetStackEventsAsync(changesets, since, stopping).ConfigureAwait(false);
    }

    /// <summary>
    /// The preview bridge's feed (docs/spec/07-frontend.md#preview): server-sent events for a preview token, a
    /// <c>ready</c> event that says whether the stack changed since the cursor the caller names (<c>since</c>, the page's, or
    /// <c>Last-Event-ID</c>, where a dropped stream left off), then a <c>change</c> event (with the event log position) whenever shared drafts, publishing or
    /// one of the stack's changesets record an event, so the front end re-renders with the new drafts; comments keep the
    /// connection open, and <c>expired</c> ends it when the token does. The adapter proxies it to the browser (an
    /// HttpOnly cookie can't be read by EventSource, and the token never reaches client-readable storage).
    /// </summary>
    internal static Task PreviewStreamAsync(HttpContext context) => PreviewStreamAsync(context, BearerToken(context));

    /// <summary><see cref="PreviewStreamAsync(HttpContext)"/> for a token the caller has (a front end in this process reads it from its cookie).</summary>
    internal static async Task PreviewStreamAsync(HttpContext context, string token)
    {
        var row = await PreviewTokenAsync(context, token).ConfigureAwait(false);
        var limits = context.RequestServices.GetRequiredService<PreviewStreamLimits>();
        using var lease = limits.TryAcquire(row) ?? throw Fail.RateLimited(RateLimitedReason.TooManyStreams,
            "Too many preview streams are open (for this preview token, for the person who made it, or on this host).", "Close other preview tabs, or try again shortly.");
        var clock = context.RequestServices.GetRequiredService<TimeProvider>();
        var signals = context.RequestServices.GetRequiredService<Aronia.Storage.IWakeSignals>();
        var authenticator = context.RequestServices.GetRequiredService<Aronia.Operations.Tokens.TokenAuthenticator>();
        // An EventSource that connects again names the last id it got; its URL still has the cursor it was opened with.
        var since = context.Request.Headers["Last-Event-ID"].FirstOrDefault() is { Length: > 0 } left ? left
            : context.Request.Query["since"].FirstOrDefault() is { Length: > 0 } opened ? opened : null;
        if (since?.Length > Aronia.Storage.StackEvents.MaxCursorLength)
        {
            throw Aronia.Storage.StackEvents.BadCursor();
        }
        var seen = await StackEventsAsync(context, row, since).ConfigureAwait(false);
        var response = context.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        response.ContentType = "text/event-stream; charset=utf-8";
        await response.WriteAsync($"retry: 3000\nid: {seen.Cursor}\nevent: ready\ndata: {{\"position\":{seen.Position},\"changed\":{(seen.Changed ? "true" : "false")}}}\n\n", context.RequestAborted).ConfigureAwait(false);
        await response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        var quietSince = clock.GetUtcNow();
        var checkedAt = quietSince;
        var queriedAt = quietSince;
        // One task per NOTIFY wake-up, kept across loop turns, so a notification between two waits isn't lost.
        var wake = signals.WaitAsync(Aronia.Storage.WakeChannels.Events, context.RequestAborted);
        try
        {
            while (!context.RequestAborted.IsCancellationRequested)
            {
                var tick = Task.Delay(PreviewStreamLimits.Tick, clock, context.RequestAborted);
                await Task.WhenAny(wake, tick).ConfigureAwait(false);
                context.RequestAborted.ThrowIfCancellationRequested();
                var now = clock.GetUtcNow();
                if (row.ExpiresAt is { } expires && expires <= now)
                {
                    await response.WriteAsync("event: expired\ndata: {}\n\n", context.RequestAborted).ConfigureAwait(false);
                    return;
                }
                if (now - checkedAt >= PreviewStreamLimits.RecheckToken)
                {
                    // Revocation (and the parent token's) ends the stream: the token is checked again, through the cache.
                    checkedAt = now;
                    try
                    {
                        await authenticator.AuthenticateQueryTokenAsync(token, context.RequestAborted).ConfigureAwait(false);
                    }
                    catch (ProblemException problem) when (problem.Problem.Code == ProblemCode.Unauthenticated)
                    {
                        await response.WriteAsync("event: expired\ndata: {\"reason\":\"" + problem.Problem.Reason + "\"}\n\n", context.RequestAborted).ConfigureAwait(false);
                        return;
                    }
                }
                var woken = wake.IsCompleted;
                if (woken)
                {
                    wake = signals.WaitAsync(Aronia.Storage.WakeChannels.Events, context.RequestAborted);
                }
                // Query on a NOTIFY wake-up, or on the slow fallback when no wake-up came (no listener, or one missed).
                if (woken || now - queriedAt >= PreviewStreamLimits.Fallback)
                {
                    queriedAt = now;
                    seen = await StackEventsAsync(context, row, seen.Exact).ConfigureAwait(false);
                    if (seen.Changed)
                    {
                        await response.WriteAsync($"id: {seen.Cursor}\nevent: change\ndata: {{\"position\":{seen.Position}}}\n\n", context.RequestAborted).ConfigureAwait(false);
                        await response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                        quietSince = now;
                        continue;
                    }
                }
                if (now - quietSince >= TimeSpan.FromSeconds(15))
                {
                    await response.WriteAsync(": keep-alive\n\n", context.RequestAborted).ConfigureAwait(false);
                    await response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                    quietSince = now;
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The browser went away.
        }
    }

    private static string BearerToken(HttpContext context)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
    }

    /// <summary>The preview token's row; refuses a token that isn't one, or is unknown, expired or revoked.</summary>
    internal static async Task<Aronia.Storage.TokenRow> PreviewTokenAsync(HttpContext context, string token, CancellationToken cancellationToken = default)
    {
        if (token.Length == 0)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.MissingToken, "Checking a preview needs its token.", "Send 'Authorization: Bearer arp_…' from the adapter's server.");
        }
        if (!Aronia.Operations.Tokens.TokenAuthenticator.IsAroniaToken(token))
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, "The token isn't valid on the Query API.", "Send the preview token: 'Authorization: Bearer arp_…'.");
        }
        var row = await context.RequestServices.GetRequiredService<Aronia.Operations.Tokens.TokenAuthenticator>().AuthenticateQueryTokenAsync(token, cancellationToken.CanBeCanceled ? cancellationToken : context.RequestAborted).ConfigureAwait(false);
        if (row.Kind != Aronia.Operations.Tokens.TokenKinds.Preview)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, $"This is a {row.Kind} token, not a preview token.", "Create a preview link (preview.createToken, aronia cs preview).");
        }
        return row;
    }

    /// <summary>The transform policy: what URLs may ask for without a signature, and the presets (for image components building <c>srcset</c>).</summary>
    internal static async Task MediaPolicyAsync(HttpContext context)
    {
        var media = context.RequestServices.GetRequiredService<Aronia.Media.MediaOptions>();
        var registry = context.RequestServices.GetRequiredService<SchemaRegistry>();
        // What a URL may ask for without a signature, then what a signed one may add.
        var policy = new JsonObject
        {
            ["widths"] = new JsonArray([.. media.Widths.Order().Select(w => (JsonNode)w)]),
            ["formats"] = new JsonArray([.. Aronia.Media.ImageTransform.UnsignedFormats.Select(f => (JsonNode)f)]),
            ["dpr"] = new JsonArray([.. Enumerable.Range(1, Aronia.Media.ImageTransform.UnsignedMaxDpr).Select(d => (JsonNode)d)]),
            ["enlarge"] = false,
            ["defaultQuality"] = media.DefaultQuality,
            ["maxDimension"] = media.MaxDimension,
            ["presets"] = new JsonArray([.. (registry.Schema.Manifest.Presets ?? []).Select(p => (JsonNode)new JsonObject
            {
                ["name"] = p.Name, ["width"] = p.Width, ["height"] = p.Height, ["fit"] = p.Fit ?? "cover",
                ["formats"] = new JsonArray([.. Aronia.Media.ImageTransform.Formats(p).Select(f => (JsonNode)f)]),
            })]),
            ["signed"] = new JsonObject
            {
                ["parameters"] = new JsonArray("w", "h", "fit", "fmt", "q", "dpr", "fp", "preset"),
                ["formats"] = new JsonArray("avif", "webp", "jpeg", "png"),
                ["fits"] = new JsonArray("cover", "contain", "fill", "inside"),
                ["quality"] = new JsonObject { ["min"] = 1, ["max"] = 100 },
                ["dpr"] = new JsonArray(1, 2, 3),
                ["enlarge"] = true,
                ["algorithm"] = "sig: base64url of the first 16 bytes of HMAC-SHA256 over '{assetId}?{the other parameters sorted by name, as name=value joined by &}'.",
            },
        };
        context.Response.Headers.CacheControl = "public, max-age=300";
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(policy.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>The site named in the path (or the only site the host serves), the reader the token allows, and the scope to read in.</summary>
    internal static async Task<ReadScope> ScopeAsync(HttpContext context, string? siteId)
    {
        SetSchemaHeader(context, context.RequestServices.GetRequiredService<SchemaRegistry>().View);
        var scope = await ResolveScopeAsync(context, siteId).ConfigureAwait(false);
        // The model the read goes by, should another have been applied since.
        SetSchemaHeader(context, scope.View!);
        return scope;
    }

    /// <summary>
    /// <see cref="ScopeAsync"/> without touching the response: a batch resolves its sub-queries' scopes concurrently, and
    /// response headers aren't safe to write from several tasks.
    /// </summary>
    internal static async Task<ReadScope> ResolveScopeAsync(HttpContext context, string? siteId)
    {
        var scopes = context.RequestServices.GetRequiredService<Aronia.Reading.ReadScopes>();
        var site = scopes.Site(siteId);
        var access = await context.RequestServices.GetRequiredService<IQueryAccess>().AuthorizeAsync(context, site.Id).ConfigureAwait(false);
        var scope = await scopes.CreateAsync(site, access, StegaRequested(context), context.RequestAborted, FrontEndAssetUrls.For(context), HintsRequested(context)).ConfigureAwait(false);
        return scope with { RateKeys = RateLimiting.CountedKeys(context) };
    }

    /// <summary>The request header that asks for stega marks (docs/spec/06-api.md#stega-marks), and the response's answer.</summary>
    public const string StegaHeader = "Aronia-Stega";

    /// <summary>The request header that asks for field hints (docs/spec/06-api.md#field-hints), and the response's answer.</summary>
    public const string HintsHeader = "Aronia-Hints";

    /// <summary>
    /// Whether the request asks for stega marks; the scope gives them where the host serves them (<c>Aronia:Preview:Stega</c>)
    /// and only to a preview stack (<see cref="ReadScope.Stega"/>), so the header means nothing on a published read.
    /// </summary>
    private static bool StegaRequested(HttpContext context) =>
        context.Request.Headers[StegaHeader].ToString().Trim() == "1";

    /// <summary>
    /// Whether the request asks for field hints; the scope gives them only to a preview read
    /// (<see cref="ReadScope.Hints"/>), so the header means nothing on a published read.
    /// </summary>
    private static bool HintsRequested(HttpContext context) =>
        context.Request.Headers[HintsHeader].ToString().Trim() == "1";

    /// <summary>
    /// What a Query API response varies on: <c>Authorization</c>, and the visitor's groups when the request names them
    /// (they narrow a read token's; docs/spec/06-api.md#query-api).
    /// </summary>
    internal static string VaryOn(HttpContext context) =>
        context.Request.Headers.ContainsKey(Aronia.Reading.ReadScopes.VisitorGroupsHeader) ? "Authorization, " + Aronia.Reading.ReadScopes.VisitorGroupsHeader : "Authorization";

    /// <summary>A response with stega marks says so (<c>Aronia-Stega: on</c>) and varies by the header that asked for them.</summary>
    internal static void MarkStega(HttpContext context)
    {
        context.Response.Headers[StegaHeader] = "on";
        context.Response.Headers.Vary = VaryOn(context) + ", " + StegaHeader;
    }

    /// <summary>A response with field hints says so (<c>Aronia-Hints: on</c>) and varies by the header that asked for them.</summary>
    internal static void MarkHints(HttpContext context)
    {
        context.Response.Headers[HintsHeader] = "on";
        var vary = context.Response.Headers.Vary.ToString();
        context.Response.Headers.Vary = vary.Length > 0 ? vary + ", " + HintsHeader : VaryOn(context) + ", " + HintsHeader;
    }

    /// <summary>
    /// The caching contract's <c>Cache-Control</c>: <c>no-store</c> for what moves on by itself (the feed), <c>private,
    /// no-store</c> for a preview, <c>private</c> for restricted content and for anything read with a token or from a
    /// private site, otherwise public with <c>s-maxage</c>.
    /// </summary>
    internal static string CacheControl(QueryOptions options, bool cacheable, bool preview, bool personal) =>
        !cacheable ? "no-store"
        : preview ? "private, no-store"
        : personal ? "private, max-age=0"
        : $"public, max-age=0, s-maxage={options.SharedMaxAge}, stale-while-revalidate={options.StaleWhileRevalidate}";

    /// <summary>Writes a query result: the body (or its problem) with the caching contract.</summary>
    internal static async Task WriteAsync(HttpContext context, ReadScope scope, QueryResult result)
    {
        var options = context.RequestServices.GetRequiredService<QueryOptions>();
        var tags = options.Budget(result.CacheTags, scope.Site.Id);
        var cacheControl = CacheControl(options, result.Cacheable, scope.Preview, scope.Personal || result.Restricted);
        if (result.Problem is { } problem)
        {
            WriteTags(context, options, tags);
            await ProblemWriter.WriteAsync(context, problem).ConfigureAwait(false);
            return;
        }
        var body = result.Body!;
        var meta = new JsonObject { ["cacheTags"] = new JsonArray([.. tags.Select(t => (JsonNode)t)]) };
        AddOverlayWarning(context, meta, scope.Cache.OverlayLeftOut);
        AddSearchFallbackWarning(context, meta, result.SearchFallback);
        AddSearchApproximateWarning(meta, result.SearchApproximate);
        AddMeta(meta, result.Meta);
        body["meta"] = meta;
        await WriteBodyAsync(context, options, body, tags, cacheControl, stega: scope.Stega, hints: scope.Hints).ConfigureAwait(false);
    }

    /// <summary>
    /// A preview stack whose overlap was larger than <see cref="QueryOptions.OverlayLimit"/> (ADR 0013): a warning in
    /// <c>meta</c> and the <c>Aronia-Overlay</c> header, since the left-out entries read as their highest layer has them.
    /// </summary>
    internal static void AddOverlayWarning(HttpContext context, JsonObject meta, int leftOut)
    {
        if (leftOut <= 0)
        {
            return;
        }
        meta["warnings"] = new JsonArray(new JsonObject
        {
            ["code"] = "overlayLimited",
            ["message"] = $"The preview's layers overlap in more entries than it merges (Aronia:Query:OverlayLimit); {leftOut} read as their highest layer has them, not merged with the layers below.",
        });
        context.Response.Headers["Aronia-Overlay"] = $"limited; left-out={leftOut}";
    }

    /// <summary>
    /// A vector search that ranked by full text instead (no query embedding within the search policy or this replica's
    /// budget): a warning in <c>meta</c> and <c>Aronia-Search-Fallback: fts</c>; the response isn't stored by caches.
    /// </summary>
    internal static void AddSearchFallbackWarning(HttpContext context, JsonObject meta, bool fallback)
    {
        if (!fallback)
        {
            return;
        }
        var warnings = meta["warnings"] as JsonArray ?? [];
        warnings.Add((JsonNode)new JsonObject { ["code"] = SearchFallbackWarning.Code, ["message"] = SearchFallbackWarning.Message });
        meta["warnings"] = warnings;
        context.Response.Headers["Aronia-Search-Fallback"] = "fts";
    }

    /// <summary>
    /// A vector search that returned its approximate index scan because ranking every matching chunk ran out of time:
    /// a warning in <c>meta</c>; the response isn't stored by caches.
    /// </summary>
    internal static void AddSearchApproximateWarning(JsonObject meta, bool approximate)
    {
        if (!approximate)
        {
            return;
        }
        var warnings = meta["warnings"] as JsonArray ?? [];
        warnings.Add((JsonNode)new JsonObject { ["code"] = SearchApproximateWarning.Code, ["message"] = SearchApproximateWarning.Message });
        meta["warnings"] = warnings;
    }

    /// <summary>What the engine adds to a response's <c>meta</c> (a tree page's <c>treeVersion</c>).</summary>
    internal static void AddMeta(JsonObject meta, JsonObject? extra)
    {
        foreach (var (name, value) in extra ?? [])
        {
            meta[name] = value?.DeepClone();
        }
    }

    private static void WriteTags(HttpContext context, QueryOptions options, IReadOnlyList<string> tags)
    {
        context.Response.Headers.Vary = QueryEndpoints.VaryOn(context);
        if (tags.Count > 0)
        {
            context.Response.Headers[options.TagHeader] = string.Join(",", tags);
        }
    }

    /// <summary>
    /// A site as <c>GET /sites</c> shows it: its locales, URL strategy, origin (the default locale's with a host per
    /// locale), the origin per locale (<c>origins</c>: each locale's own with a host per locale, a locale without one left
    /// out; otherwise the site's origin for every locale) and whether it may be indexed. Aliases aren't public.
    /// </summary>
    internal static JsonObject SiteJson(SiteDefinition site, Aronia.Content.SiteAddress address) => new()
    {
        ["id"] = site.Id,
        ["locales"] = new JsonArray([.. site.Locales.Select(l => (JsonNode)l)]),
        ["defaultLocale"] = site.DefaultLocale,
        ["urlStrategy"] = JsonNamingPolicy.CamelCase.ConvertName(site.UrlStrategy.ToString()),
        ["origin"] = address.Origin,
        ["origins"] = new JsonObject(address.Origins(site.Locales).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
        ["indexable"] = address.Indexable,
    };

    /// <summary>
    /// <c>GET /sites</c>: every served site the request may read. Without a token, the public ones; with one, each site the
    /// token reads as well (its private site included), and the response is personal. A token that isn't valid is a problem
    /// as anywhere on the Query API.
    /// </summary>
    internal static async Task SitesAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var registry = services.GetRequiredService<SchemaRegistry>();
        SetSchemaHeader(context, registry.View);
        var options = services.GetRequiredService<QueryOptions>();
        var origins = services.GetRequiredService<SiteOrigins>();
        var access = services.GetRequiredService<IQueryAccess>();
        var withToken = !string.IsNullOrEmpty(context.Request.Headers.Authorization.ToString());
        var items = new JsonArray();
        var personal = false;
        foreach (var site in registry.ServedSites)
        {
            var isPrivate = options.PrivateSites.Contains(site.Id, StringComparer.Ordinal);
            if (withToken)
            {
                try
                {
                    personal |= (await access.AuthorizeAsync(context, site.Id).ConfigureAwait(false)).Personal;
                }
                catch (ProblemException e) when (e.Problem.Code == ProblemCode.Refused && !isPrivate)
                {
                    // A token for another site still sees the public ones.
                    personal = true;
                }
                catch (ProblemException e) when (e.Problem.Code == ProblemCode.Refused)
                {
                    continue;
                }
            }
            else if (isPrivate)
            {
                continue;
            }
            items.Add((JsonNode)SiteJson(site, origins.AddressOf(site.Id)));
        }
        var body = new JsonObject { ["items"] = items, ["meta"] = new JsonObject { ["cacheTags"] = new JsonArray() } };
        await WriteBodyAsync(context, options, body, [], CacheControl(options, cacheable: true, preview: false, personal: personal || withToken)).ConfigureAwait(false);
    }

    /// <summary>Writes a JSON body with its cache tags, <c>Cache-Control</c> and a strong ETag (304 on a match).</summary>
    internal static async Task WriteBodyAsync(HttpContext context, QueryOptions options, JsonObject body, IReadOnlyList<string> tags, string cacheControl,
        string contentType = "application/json", bool conditional = true, bool stega = false, bool hints = false)
    {
        var response = context.Response;
        WriteTags(context, options, tags);
        if (stega)
        {
            MarkStega(context);
        }
        if (hints)
        {
            MarkHints(context);
        }
        using var buffer = new PooledBufferWriter(4096);
        using (var writer = new Utf8JsonWriter(buffer, AroniaJson.WriterOptions))
        {
            body.WriteTo(writer);
        }
        var bytes = buffer.WrittenMemory;
        var etag = ETagOf(bytes.Span);
        response.Headers.CacheControl = cacheControl;
        if (conditional)
        {
            response.Headers.ETag = etag;
            if (IfNoneMatch(context.Request, etag))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
        }
        response.ContentType = contentType + "; charset=utf-8";
        await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>An <see cref="IBufferWriter{T}"/> over a rented array: it grows by renting a larger one and returns each one when done.</summary>
    internal sealed class PooledBufferWriter(int initialCapacity) : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        private int _written;

        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

        /// <summary>Forgets what was written and keeps the array.</summary>
        public void Clear() => _written = 0;

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsSpan(_written);
        }

        private void Ensure(int sizeHint)
        {
            if (sizeHint < 1)
            {
                sizeHint = 1;
            }
            if (_buffer.Length - _written >= sizeHint)
            {
                return;
            }
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _written + sizeHint));
            _buffer.AsSpan(0, _written).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }

        public void Dispose()
        {
            if (_buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = [];
            }
        }
    }

    internal static string ETagOf(ReadOnlySpan<byte> body)
    {
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(body, hash);
        Span<char> text = stackalloc char[34];
        text[0] = '"';
        text[33] = '"';
        for (var i = 0; i < 16; i++)
        {
            var b = hash[i];
            text[1 + i * 2] = Hex(b >> 4);
            text[2 + i * 2] = Hex(b & 0xF);
        }
        return new string(text);
    }

    private static char Hex(int value) => (char)(value < 10 ? '0' + value : 'a' + value - 10);

    /// <summary>Whether <c>If-None-Match</c> names <paramref name="etag"/> (a strong one), weak or strong, alone, in a list or with <c>*</c>.</summary>
    internal static bool IfNoneMatch(HttpRequest request, string etag)
    {
        var header = request.Headers.IfNoneMatch.ToString().AsSpan().Trim();
        if (header.IsEmpty)
        {
            return false;
        }
        if (header is "*")
        {
            return true;
        }
        var expected = etag.AsSpan();
        while (!header.IsEmpty)
        {
            var comma = header.IndexOf(',');
            var token = (comma < 0 ? header : header[..comma]).Trim();
            if (token.StartsWith("W/", StringComparison.Ordinal))
            {
                token = token[2..];
            }
            if (token.Equals(expected, StringComparison.Ordinal))
            {
                return true;
            }
            if (comma < 0)
            {
                break;
            }
            header = header[(comma + 1)..];
        }
        return false;
    }

    private static readonly ConditionalWeakTable<ContentSchema, Lazy<byte[]>> SchemaJson = [];

    /// <summary>The schema manifest, for codegen in other repositories.</summary>
    internal static async Task SchemaAsync(HttpContext context)
    {
        var view = context.RequestServices.GetRequiredService<SchemaRegistry>().View;
        SetSchemaHeader(context, view);
        var etag = $"\"{view.Schema.Hash}\"";
        context.Response.Headers.ETag = etag;
        if (IfNoneMatch(context.Request, etag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        context.Response.ContentType = "application/json; charset=utf-8";
        var bytes = SchemaJson.GetValue(view.Schema, static schema => new Lazy<byte[]>(() => Encoding.UTF8.GetBytes(schema.Json))).Value;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// The readiness signal: <c>ready</c>, or <c>schemaPending</c> while the code's schema waits for a plan to apply (reads
    /// still work, with the applied manifest). Always 200, so a pending plan doesn't take readers out of rotation.
    /// </summary>
    internal static async Task HealthAsync(HttpContext context)
    {
        var view = context.RequestServices.GetRequiredService<SchemaRegistry>().View;
        SetSchemaHeader(context, view);
        context.Response.Headers.CacheControl = "no-store";
        var body = new JsonObject
        {
            ["status"] = view.IsPending ? "schemaPending" : "ready",
            ["schema"] = view.Schema.Hash,
            ["readSchema"] = view.ReadSchema.Hash,
        };
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }

    private static readonly Lazy<byte[]> OpenApi = new(() => AuthoringEndpoints.DocumentBytes(QueryOpenApi.Build()));

    private static Task OpenApiAsync(HttpContext context)
    {
        QueryApi.CheckKnown(context, []);
        return AuthoringEndpoints.WriteDocumentAsync(context, OpenApi.Value);
    }

    internal static void SetSchemaHeader(HttpContext context, SchemaView view) =>
        context.Response.Headers["Aronia-Schema"] = view.ReadSchema.Hash;
}

/// <summary>
/// The Query API's REST endpoints, declared once: the route, the parameters (with their JSON Schema types and
/// descriptions) and the engine call. The routes and the committed OpenAPI document (<c>docs/openapi/query.v1.json</c>)
/// are both generated from this list.
/// </summary>
/// <summary>
/// <c>batch</c> over HTTP (ADR 0018): the engine runs the sub-queries (each scoped to its site with the request's token);
/// the response holds each name's body or problem (what the single endpoint returns, with its own <c>meta</c>), and
/// <c>meta.cacheTags</c> with the union of their tags, the budget applied once. <c>Cache-Control</c> is the strictest of
/// the sub-queries'; a POST is never stored by shared caches. The ETag covers the whole body.
/// </summary>
internal static class BatchEndpoint
{
    public static JsonObject Parse(string text)
    {
        try
        {
            return RequestJson.Parse(text) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw Fail.Usage(UsageReason.BadInput, "q must be the batch as a JSON object.", "Send q={\"page\":{\"resolve\":{\"path\":\"/\",\"site\":\"main\"}}}.",
                [new ProblemError("/q", "badInput", "not JSON")]);
        }
    }

    public static async Task RunAsync(HttpContext context, JsonObject batch, bool cacheable)
    {
        var services = context.RequestServices;
        var options = services.GetRequiredService<QueryOptions>();
        var engine = services.GetRequiredService<QueryEngine>();
        // Headers are written once, here: the sub-queries run concurrently and never touch the response.
        // Every sub-query reads by one model, and none does while the host can't read content.
        var view = engine.View;
        QueryEndpoints.SetSchemaHeader(context, view);
        view.EnsureReadable();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        // One scope per site (one token check), shared by the sub-queries that read it.
        var scopes = new Dictionary<string, Task<ReadScope>>(StringComparer.Ordinal);
        ValueTask<ReadScope> ScopeFor(string? site)
        {
            lock (scopes)
            {
                var key = site ?? "";
                if (!scopes.TryGetValue(key, out var scope))
                {
                    scopes[key] = scope = ResolveAsync(site);
                }
                return new ValueTask<ReadScope>(scope);
            }
        }
        async Task<ReadScope> ResolveAsync(string? site) => await QueryEndpoints.ResolveScopeAsync(context, site).ConfigureAwait(false) with { View = view };
        var items = await engine.BatchAsync(batch, ScopeFor, now, context.RequestAborted).ConfigureAwait(false);

        var body = new JsonObject();
        var tags = new List<string>();
        var sites = new HashSet<string>(StringComparer.Ordinal);
        // A request that carries a token is personal whatever its sub-queries returned (a refused or invalid token
        // included): what it gets depends on who asks, so shared caches never store it.
        bool storable = cacheable, preview = false, personal = !cacheable || context.Request.Headers.Authorization.Count > 0;
        foreach (var item in items)
        {
            var result = item.Result;
            var site = item.Scope?.Site.Id;
            if (site is not null)
            {
                sites.Add(site);
            }
            var own = site is null ? result.CacheTags.Distinct(StringComparer.Ordinal).ToList() : options.Budget(result.CacheTags, site);
            tags.AddRange(result.CacheTags);
            storable &= result.Cacheable;
            preview |= item.Scope?.Preview ?? false;
            personal |= result.Restricted || (item.Scope?.Personal ?? false);
            if (result.Problem is { } problem)
            {
                // A sub-query refused for want of a token (a private site) depends on who asks too.
                personal |= problem.Code is ProblemCode.Unauthenticated or ProblemCode.Refused;
                body[item.Name] = ProblemWriter.ToJson(problem);
            }
            else
            {
                var sub = result.Body!;
                var subMeta = new JsonObject { ["cacheTags"] = new JsonArray([.. own.Select(t => (JsonNode)t)]) };
                QueryEndpoints.AddOverlayWarning(context, subMeta, item.Scope?.Cache.OverlayLeftOut ?? 0);
                QueryEndpoints.AddSearchFallbackWarning(context, subMeta, result.SearchFallback);
                QueryEndpoints.AddSearchApproximateWarning(subMeta, result.SearchApproximate);
                QueryEndpoints.AddMeta(subMeta, result.Meta);
                sub["meta"] = subMeta;
                body[item.Name] = sub;
            }
        }
        var merged = options.Budget(tags, sites);
        var batchMeta = new JsonObject { ["cacheTags"] = new JsonArray([.. merged.Select(t => (JsonNode)t)]) };
        QueryEndpoints.AddOverlayWarning(context, batchMeta, items.Select(i => i.Scope?.Cache).OfType<QueryCache>().Distinct().Sum(c => c.OverlayLeftOut));
        body["meta"] = batchMeta;
        await QueryEndpoints.WriteBodyAsync(context, options, body, merged, QueryEndpoints.CacheControl(options, storable, preview, personal),
            stega: items.Any(i => i.Scope?.Stega == true), hints: items.Any(i => i.Scope?.Hints == true)).ConfigureAwait(false);
    }
}

internal static class QueryApi
{
    public sealed record Parameter(string Name, string In, string Type, string Description, bool Required = false, string? Format = null);

    public sealed record Endpoint(string OperationId, string Path, string Summary, IReadOnlyList<Parameter> Parameters, string Result, Func<HttpContext, Task> Handle)
    {
        /// <summary>The HTTP method (GET for every read; POST for a batch too large for a URL).</summary>
        public string Method { get; init; } = "GET";

        /// <summary>The request body's schema name, for a POST.</summary>
        public string? Body { get; init; }

        /// <summary>Whether HEAD is mapped too (files).</summary>
        public bool Head { get; init; }

        /// <summary>The success response's media type (JSON, or a file's bytes).</summary>
        public string ResultContentType { get; init; } = "application/json";

        /// <summary>What a success response carries, when it isn't the usual cache headers.</summary>
        public string? ResultDescription { get; init; }
    }

    private static Parameter Transform(string name, string description) => new(name, "query", name is "w" or "h" or "q" or "dpr" ? "integer" : "string", description);

    private static readonly Parameter SiteQuery = new("site", "query", "string", "The site. Optional when the host serves one site.");
    private static readonly Parameter SitePath = new("site", "path", "string", "The site.", Required: true);
    private static readonly Parameter LocaleQuery = new("locale", "query", "string", "The locale (the site's default when left out). Entries live only in a fallback locale are served in it.");
    private static readonly Parameter SelectQuery = new("select", "query", "string", "The fields to return and references to expand: heading,author{name},sections{...hero{headline}},hero:card. Default: every field, references as stubs. At most 3 levels of expansion.");
    private static readonly Parameter LimitQuery = new("limit", "query", "integer", "Page size, 1 to 500 (default 50).");
    private static readonly Parameter OffsetQuery = new("offset", "query", "integer", "Entries or search hits to skip before the page, 0 to 10 000 (default 0). Not with cursor.");
    private static readonly Parameter CursorQuery = new("cursor", "query", "string", "The next value of the previous page, unchanged.");

    private static readonly Parameter WhereQuery = new("where", "query", "object", "Filters in bracket syntax on system fields (id, type, parent, ancestor, publishedAt, updatedAt, createdAt, firstPublishedAt, locale) and [Filterable] fields. Operators: eq, ne, in, nin, gt, gte, lt, lte, exists, contains, startsWith, containsText, match.");

    public static IReadOnlyList<Endpoint> Endpoints { get; } =
    [
        new("resolve", "sites/{site}/resolve", "Resolve a path: { kind: \"entry\", entry, route, breadcrumbs }, { kind: \"redirect\", location, status, locale } or { kind: \"gone\", locale } for a path gone for good (410); a 404 problem when nothing is there. On a site with a host per locale, locale is required (usage problem missingLocale without it).",
            [SitePath, new("path", "query", "string", "The path, with the locale prefix (none with a host per locale), as the visitor's URL has it: it is matched percent-decoded once, and one that is decoded already can't say which of its characters were encoded, which a prefix redirect keeps.", Required: true),
             new("locale", "query", "string", "The locale the path is in: required with a host per locale, where the path doesn't say it; otherwise the path's prefix says it (a locale given is the one looked in)."), SelectQuery], "Resolved",
            async context =>
            {
                CheckKnown(context, ["path", "locale", "select"]);
                var scope = await QueryEndpoints.ScopeAsync(context, Route(context, "site")).ConfigureAwait(false);
                var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
                var result = await Engine(context).ResolveAsync(scope, context.Request.Query["path"].ToString(), Query(context, "locale"), Query(context, "select"), now, context.RequestAborted).ConfigureAwait(false);
                await QueryEndpoints.WriteAsync(context, scope, result).ConfigureAwait(false);
            }),
        new("resolve.url", "resolve", "Resolve a full URL, picking the site by its host (Aronia:Sites:{site}:Origin and :Aliases, or a locale's with a host per locale, which picks the locale too): on the origin's host, the same result, cache tags and ETag as sites/{site}/resolve with the URL's path; on an alias, { kind: \"redirect\", location, status: 308 } to the same path and query on the origin. A host no served site has is a 404 problem (reason host).",
            [new("url", "query", "string", "The absolute http or https URL, with the locale prefix in its path (none with a host per locale). Its fragment is ignored, and its query string too unless it redirects from an alias.", Required: true), SelectQuery], "Resolved",
            async context =>
            {
                CheckKnown(context, ["url", "select"], hint: "Percent-encode the URL in url=; a URL's own query string otherwise arrives as this request's parameters.");
                var target = UrlTargets.Match(context.RequestServices.GetRequiredService<SiteOrigins>(), Query(context, "url"));
                var scope = await QueryEndpoints.ScopeAsync(context, target.Site.Id).ConfigureAwait(false);
                if (target.Redirect is { } redirect)
                {
                    await QueryEndpoints.WriteAsync(context, scope, new QueryResult(redirect, [], false)).ConfigureAwait(false);
                    return;
                }
                var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
                var result = await Engine(context).ResolveAsync(scope, target.Path, target.Locale, SelectParser.Parse(Query(context, "select")), now, context.RequestAborted).ConfigureAwait(false);
                await QueryEndpoints.WriteAsync(context, scope, result).ConfigureAwait(false);
            }),
        new("sites.list", "sites", "The sites this host serves that the request may read: { items }, each with its locales, URL strategy, origin (and origins per locale) and whether search engines may index it, from this environment's configuration (Aronia:Sites:{site}). A private site is listed only with a token for it. Changes only when the host restarts.",
            [], "SiteList",
            async context =>
            {
                CheckKnown(context, []);
                await QueryEndpoints.SitesAsync(context).ConfigureAwait(false);
            }),
        new("sites.get", "sites/{site}", "One site: its locales, URL strategy, origin (and origins per locale) and whether search engines may index it, from this environment's configuration (Aronia:Sites:{site}).",
            [SitePath], "Site",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Route(context, "site")).ConfigureAwait(false);
                CheckKnown(context, []);
                var origins = context.RequestServices.GetRequiredService<SiteOrigins>();
                await QueryEndpoints.WriteAsync(context, scope, new QueryResult(QueryEndpoints.SiteJson(scope.Site, origins.AddressOf(scope.Site.Id)), [], false)).ConfigureAwait(false);
            }),
        new("entries.list", "entries", "List entries: { items, next } (and total with count=exact). offset skips entries before the page, without cursor. where uses bracket syntax: where[publishedOn][gte]=2027-01-01, where[tags][contains]=…, where[or][0][type]=article.",
            [SiteQuery, new("type", "query", "string", "A content type (or several, separated by commas)."), LocaleQuery,
             WhereQuery,
             new("sort", "query", "string", "Sort keys, - for descending: -publishedOn,title. System fields (publishedAt, updatedAt, createdAt, firstPublishedAt, title) and [Sortable] fields; the id breaks ties. Default -publishedAt."),
             LimitQuery, OffsetQuery, CursorQuery, SelectQuery, new("count", "query", "string", "exact adds total (one more query).")], "EntryList",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Query(context, "site")).ConfigureAwait(false);
                var count = Query(context, "count");
                if (count is not (null or "exact"))
                {
                    throw Fail.Usage(UsageReason.BadInput, "count takes exact.", null, [new ProblemError("/count", "badInput", count)]);
                }
                var request = new EntriesRequest
                {
                    Type = Query(context, "type"),
                    Locale = Query(context, "locale"),
                    Where = Where(context),
                    Sort = Query(context, "sort"),
                    Limit = Int(context, "limit"),
                    Offset = Int(context, "offset"),
                    Cursor = Query(context, "cursor"),
                    Select = Query(context, "select"),
                    Count = count == "exact",
                };
                CheckKnown(context, ["site", "type", "locale", "sort", "limit", "offset", "cursor", "select", "count"], allowWhere: true);
                await QueryEndpoints.WriteAsync(context, scope, await Engine(context).EntriesAsync(scope, request, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
            }),
        new("entries.counts", "entries/counts", "How many entries have each value of one field: { items: [{ value, count }], more }, the largest counts first, over the entries entries.list has with the same type, locale and where. A reference's value is a stub (title and URL); a target the reader can't see, or that isn't live in the locale, is left out. An entry counts once per value, and one without a value isn't counted.",
            [SiteQuery, new("type", "query", "string", "A content type (or several, separated by commas).", Required: true),
             new("by", "query", "string", "The [Filterable] field whose values are counted: a reference, a reference list, a list (each item), an enum or a boolean.", Required: true),
             LocaleQuery, WhereQuery, new("limit", "query", "integer", "The most values to return, 1 to 500 (default 50). more says whether others were left out.")], "ValueCounts",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Query(context, "site")).ConfigureAwait(false);
                CheckKnown(context, ["site", "type", "by", "locale", "limit"], allowWhere: true);
                await QueryEndpoints.WriteAsync(context, scope, await Engine(context).CountsAsync(scope, new CountsRequest
                {
                    Type = Query(context, "type"), By = Query(context, "by"), Locale = Query(context, "locale"), Where = Where(context), Limit = Int(context, "limit"),
                }, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
            }),
        new("entries.get", "entries/{id}", "One entry, in the locale or the first locale of its fallback chain where it is live.",
            [new("id", "path", "string", "The entry id.", Required: true, Format: "uuid"), SiteQuery, LocaleQuery, SelectQuery], "Entry",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Query(context, "site")).ConfigureAwait(false);
                CheckKnown(context, ["site", "locale", "select"]);
                if (!Guid.TryParse(Route(context, "id"), out var id))
                {
                    throw Fail.Usage(UsageReason.BadRef, $"'{Route(context, "id")}' isn't an entry id.");
                }
                await QueryEndpoints.WriteAsync(context, scope, await Engine(context).EntryAsync(scope, id, Query(context, "locale"), Query(context, "select"), context.RequestAborted).ConfigureAwait(false))
                    .ConfigureAwait(false);
            }),
        new("tree", "sites/{site}/tree", "A page of a navigation tree: { items, next }, the root page and its descendants in depth-first pre-order (siblings by sort order), each an entry with its depth and hasChildren, its parent in sys.parent. Pages not live in the locale, or hidden from the reader, are left out with their descendants. Page with next until it is null; a page can come back short. meta.treeVersion changes when the tree may have.",
            [SitePath, new("root", "query", "string", "The page to start from (default: the site's root page).", Format: "uuid"),
             new("depth", "query", "integer", $"Levels below the root, 0 to {QueryEngine.MaxTreeDepth} (default: every level)."), LocaleQuery, SelectQuery, LimitQuery, CursorQuery], "Tree",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Route(context, "site")).ConfigureAwait(false);
                CheckKnown(context, ["root", "depth", "locale", "select", "limit", "cursor"]);
                Guid? root = Query(context, "root") is { } text ? Guid.TryParse(text, out var parsed) ? parsed : throw Fail.Usage(UsageReason.BadRef, $"'{text}' isn't an entry id.") : null;
                await QueryEndpoints.WriteAsync(context, scope, await Engine(context).TreeAsync(scope, new TreeRequest
                {
                    Root = root, Depth = Int(context, "depth"), Locale = Query(context, "locale"), Select = Query(context, "select"), Limit = Int(context, "limit"),
                    Cursor = Query(context, "cursor"),
                }, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
            }),
        new("singleton", "sites/{site}/singletons/{type}", "The site's singleton of a type (settings, header, footer; a keyed one such as a menu with key).",
            [SitePath, new("type", "path", "string", "The singleton type.", Required: true), new("key", "query", "string", "A keyed singleton's key (a menu's)."), LocaleQuery, SelectQuery], "Entry",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Route(context, "site")).ConfigureAwait(false);
                CheckKnown(context, ["key", "locale", "select"]);
                await QueryEndpoints.WriteAsync(context, scope,
                    await Engine(context).SingletonAsync(scope, Route(context, "type")!, Query(context, "key"), Query(context, "locale"), Query(context, "select"), context.RequestAborted)
                        .ConfigureAwait(false)).ConfigureAwait(false);
            }),
        new("routes", "sites/{site}/routes", "Every canonical route with lastModified and alternates, for sitemaps and static builds: { items, next }, by locale and then entry id.",
            [SitePath, new("locale", "query", "string", "Only this locale's routes."), LimitQuery, CursorQuery], "RouteList",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Route(context, "site")).ConfigureAwait(false);
                CheckKnown(context, ["locale", "limit", "cursor"]);
                await QueryEndpoints.WriteAsync(context, scope,
                    await Engine(context).RoutesAsync(scope, Query(context, "locale"), Int(context, "limit"), Query(context, "cursor"), context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
            }),
        new("feed", "feed", "The change feed: { items, next, more } with an upsert per locale where a changed entry is live and a remove where it isn't and was ever published, since the cursor. since=latest starts at the end of the log now. Names the descendants and anchored pages whose URLs moved and the entries that refer to a changed entry when its title or URL changed. Poll with next.",
            [SiteQuery, new("since", "query", "string", "The next value of the previous call (left out: from the start), or latest to start at the end of the log now (empty items, more false). One read before the content was reset (system.reset) is refused with badCursor: read everything again."), LimitQuery], "Feed",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Query(context, "site")).ConfigureAwait(false);
                CheckKnown(context, ["site", "since", "limit"]);
                await QueryEndpoints.WriteAsync(context, scope,
                    await Engine(context).FeedAsync(scope, Query(context, "since"), Int(context, "limit"), context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
            }),
        new("search", "search", "Search in a locale: { items, next } (and total, totalKind with count=exact), best match first. q takes web-search syntax (words, \"phrases\", or, -word) for full text; mode=semantic ranks by meaning and mode=hybrid fuses both (vector search). where filters the documents before the ranked candidates are chosen. offset skips ranked hits before the page, without cursor.",
            [SiteQuery, new("q", "query", "string", "What to search for (1 to 256 characters).", Required: true), new("type", "query", "string", "A content type (or several, separated by commas)."),
             LocaleQuery, WhereQuery,
             new("mode", "query", "string", "fts (the default), semantic (by meaning) or hybrid (both, fused by reciprocal rank); semantic and hybrid need vector search (Aronia.Search.Vector)."), SelectQuery, LimitQuery, OffsetQuery, CursorQuery,
             new("count", "query", "string", "exact adds total and totalKind (a count query for full text)."),
             new("snippet", "query", "string", "true adds meta.snippet to each item: an excerpt of its searchable text, { text, matches: [{ start, end }] } with the matches as UTF-16 offsets, and section, the heading above the first match in a rich text field."),
             new("prefix", "query", "string", "true searches as you type: the last word of q, when q doesn't end in a space, also finds the words it begins (full text only).")], "SearchList",
            async context =>
            {
                var scope = await QueryEndpoints.ScopeAsync(context, Query(context, "site")).ConfigureAwait(false);
                CheckKnown(context, ["site", "q", "type", "locale", "mode", "select", "limit", "offset", "cursor", "count", "snippet", "prefix"], allowWhere: true);
                var count = Query(context, "count");
                if (count is not (null or "exact"))
                {
                    throw Fail.Usage(UsageReason.BadInput, "count takes exact.", null, [new ProblemError("/count", "badInput", count)]);
                }
                var snippet = Query(context, "snippet");
                if (snippet is not (null or "true" or "false"))
                {
                    throw Fail.Usage(UsageReason.BadInput, "snippet takes true or false.", null, [new ProblemError("/snippet", "badInput", snippet)]);
                }
                var prefix = Query(context, "prefix");
                if (prefix is not (null or "true" or "false"))
                {
                    throw Fail.Usage(UsageReason.BadInput, "prefix takes true or false.", null, [new ProblemError("/prefix", "badInput", prefix)]);
                }
                var request = new SearchRequest
                {
                    Q = Query(context, "q"), Type = Query(context, "type"), Locale = Query(context, "locale"), Where = Where(context), Mode = Query(context, "mode"),
                    Select = Query(context, "select"), Limit = Int(context, "limit"), Offset = Int(context, "offset"), Cursor = Query(context, "cursor"),
                    Count = count == "exact", Snippet = snippet == "true", Prefix = prefix == "true",
                };
                await QueryEndpoints.WriteAsync(context, scope, await Engine(context).SearchAsync(scope, request, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
            }),
        new("batch", "batch", "Several queries in one round trip: q is the batch as JSON ({ \"name\": { \"resolve\": { \"site\": \"main\", \"path\": \"/\" } }, … }, up to 10), sent with sorted keys so equal batches share a cache entry. Each name holds what its endpoint returns, or its problem.",
            [new("q", "query", "string", "The batch as canonical JSON: object keys sorted, no insignificant whitespace.", Required: true)], "Batch",
            async context =>
            {
                CheckKnown(context, ["q"]);
                var text = Query(context, "q") ?? throw Fail.Usage(UsageReason.BadInput, "batch needs q: the batch as JSON.", null, [new ProblemError("/q", "badInput", "missing")]);
                await BatchEndpoint.RunAsync(context, BatchEndpoint.Parse(text), cacheable: true).ConfigureAwait(false);
            }),
        new("batch.post", "batch", "A batch too large for a URL, as the JSON body. Not cacheable by shared caches.", [], "Batch",
            async context =>
            {
                CheckKnown(context, []);
                var body = await AuthoringEndpoints.ReadBodyAsync(context, AuthoringEndpoints.BodyLimit.Query(context.RequestServices.GetRequiredService<QueryOptions>())).ConfigureAwait(false);
                await BatchEndpoint.RunAsync(context, body, cacheable: false).ConfigureAwait(false);
            }) { Method = "POST", Body = "BatchRequest" },
        new("graphql", "graphql", "GraphQL (docs/spec/06-api.md#graphql): a read-only document run on the same engine as REST, with REST's caching headers and extensions.cacheTags. A trusted document (registered with graphql.registerDocuments) runs by its id for anyone; ad-hoc documents run in development, and elsewhere with a read or preview token on a site that enables them.",
            [new("id", "query", "string", "A trusted document's id: the SHA-256 of its text, 64 hex digits or sha256:<hex> (documentId is taken too). Send it or query."),
             new("query", "query", "string", "An ad-hoc GraphQL document."), new("operationName", "query", "string", "The operation to run, when the document has several."),
             new("variables", "query", "string", "The variables, as a JSON object."), new("extensions", "query", "string", "Extensions, as a JSON object (persistedQuery.sha256Hash names a trusted document).")],
            "GraphQLResponse", GraphQLEndpoint.GetAsync)
        {
            ResultContentType = GraphQLEndpoint.ResponseMediaType,
            ResultDescription = "{ data, errors, extensions.cacheTags } (application/graphql-response+json; application/json when only that is accepted). A document that ran nothing (it didn't parse, validate, stay within the limits or coerce its variables) is a 400 with errors only (200 with application/json). Carries ETag, Cache-Control, the cache tags and Aronia-Schema.",
        },
        new("graphql.post", "graphql", "GraphQL with the request as the JSON body ({ documentId, variables } for a trusted document, { query, operationName, variables } for an ad-hoc one). Not cacheable by shared caches.", [], "GraphQLResponse",
            GraphQLEndpoint.PostAsync)
        {
            Method = "POST", Body = "GraphQLRequest", ResultContentType = GraphQLEndpoint.ResponseMediaType,
            ResultDescription = "{ data, errors, extensions.cacheTags }, as for GET (Cache-Control: no-store or private).",
        },
        new("graphql.schema", "graphql/schema", "The GraphQL schema as SDL: what the model build commits as aronia.graphql (introspection is answered in development only).", [], "GraphQLSchema",
            context =>
            {
                CheckKnown(context, []);
                return GraphQLEndpoint.SchemaAsync(context);
            })
        {
            ResultContentType = "application/graphql", ResultDescription = "The SDL, with an ETag of the read schema's manifest hash.",
        },
        new("assets.get", "assets/{id}/{name}", "A published asset's file, or a transform of an image (docs/spec/10-platform.md#media); with preview, the file a preview showed; a restricted asset's only with access. Unsigned: a preset (with an optional w bucket and fmt among its formats) or a w bucket (with fmt avif, webp or jpeg; avif within the host's AVIF budget, else WebP with Aronia-Transform-Fallback), dpr up to 2, never larger than the source; anything else needs sig (GET /media/policy).",
            [new("id", "path", "string", "The asset entry's id.", Required: true, Format: "uuid"), new("name", "path", "string", "The file name (any; the stub's url carries the stored one).", Required: true),
             new("v", "query", "string", "The first 12 hex digits of the blob's SHA-256: the URL changes with the file, and the response is immutable."),
             Transform("preset", "A named preset from the manifest."), Transform("w", "Width: one of the policy's buckets unsigned."), Transform("h", "Height (signed)."),
             Transform("fit", "cover, contain, fill or inside (signed)."), Transform("fmt", "avif, webp or jpeg (png signed); avif within the host's AVIF budget, else WebP with Aronia-Transform-Fallback; with a preset, one of its formats."),
             Transform("q", "Quality 1–100 (signed)."), Transform("dpr", "Device pixel ratio: 1 or 2 unsigned, 3 signed."),
             Transform("fp", "A focal point x,y from 0 to 1 for cover crops (signed)."), Transform("sig", "The signature of a transform outside the unsigned policy (made on the server)."),
             new("preview", "query", "string", "A preview's grant, which reads through a preview token add to every asset URL: serves the blob the preview showed (published or not) while the token is live, private, no-store."),
             new("access", "query", "string", "A restricted asset's signature (M20-C), which reads by a reader who sees the asset add to its URL: needed for its file and every transform of it, valid until the end of the hour after it was given; private. Not part of sig.")], "File",
            context => Guid.TryParse(Route(context, "id"), out var id) ? QueryEndpoints.AssetAsync(context, id)
                : throw Fail.NotFound(NotFoundReason.Asset, $"'{Route(context, "id")}' isn't an asset id."))
        {
            Head = true, ResultContentType = "*/*",
            ResultDescription = "The file (range requests, ETag), with nosniff, Content-Security-Policy: sandbox, an attachment disposition for active types, and immutable caching when v names the current blob.",
        },
        new("media.policy", "media/policy", "The transform policy: what an asset URL may ask for without a signature (widths, formats, dpr, presets; never enlarged), and what a signed one may add.", [], "MediaPolicy",
            context =>
            {
                CheckKnown(context, []);
                return QueryEndpoints.MediaPolicyAsync(context);
            }),
        new("preview", "preview", "The preview handshake's check: send a preview token (Authorization: Bearer arp_…) and get its site, the changesets of its stack, whether shared drafts are under them, whether it reads what is published only or a published changeset's version overlay (versions: changeset and side), when it expires, and the origin the host serves its admin at (null without one); private, no-store.",
            [], "PreviewSession",
            context =>
            {
                CheckKnown(context, []);
                return QueryEndpoints.PreviewSessionAsync(context);
            })
        {
            ResultDescription = "The token's preview session (Cache-Control: private, no-store).",
        },
        new("preview.stream", "preview/stream", "The preview bridge's feed, as server-sent events for a preview token (Authorization: Bearer arp_…): ready, then change (with the event log position) whenever shared drafts, publishing or the stack's changesets record an event; expired when the token does. Adapters proxy it to the browser.",
            [new("since", "query", "string", "The cursor of the preview session the page was rendered with: ready then says whether the stack has changed since (changed). A Last-Event-ID header (each event's id is a cursor) goes before it. One this host can't read, or longer than 1000 characters, is refused (badCursor).")], "EventStream",
            context =>
            {
                CheckKnown(context, ["since"]);
                return QueryEndpoints.PreviewStreamAsync(context);
            })
        {
            ResultContentType = "text/event-stream", ResultDescription = "An event stream (Cache-Control: private, no-store).",
        },
        new("schema", "schema", "The applied schema manifest (what codegen reads with --from), with an ETag of its hash and the Aronia-Schema header.", [], "Manifest",
            context =>
            {
                CheckKnown(context, []);
                return QueryEndpoints.SchemaAsync(context);
            }),
        new("health", "health", "Whether the host serves reads: { status: ready | schemaPending, schema, readSchema }. Always 200.", [], "Health", QueryEndpoints.HealthAsync)
        {
            ResultDescription = "The status (Cache-Control: no-store).",
        },
    ];

    private static QueryEngine Engine(HttpContext context) => context.RequestServices.GetRequiredService<QueryEngine>();

    private static string? Route(HttpContext context, string name) => context.Request.RouteValues[name] as string;

    private static System.Text.Json.Nodes.JsonObject? Where(HttpContext context) =>
        QueryParser.BracketsToJson(context.Request.Query.Select(q => KeyValuePair.Create(q.Key, (IReadOnlyList<string>)[.. q.Value.OfType<string>()])));

    private static string? Query(HttpContext context, string name) =>
        context.Request.Query.TryGetValue(name, out var value) && value.ToString() is { Length: > 0 } text ? text : null;

    private static int? Int(HttpContext context, string name) =>
        Query(context, name) is not { } text ? null
        : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
        : throw Fail.Usage(UsageReason.BadInput, $"{name} must be a whole number.", null, [new ProblemError("/" + name, "badInput", text)]);

    /// <summary>Unknown query parameters are a usage error naming the known ones (silently ignoring them hides typos).</summary>
    internal static void CheckKnown(HttpContext context, IReadOnlyCollection<string> known, bool allowWhere = false, string? hint = null)
    {
        foreach (var name in context.Request.Query.Keys)
        {
            if (!known.Contains(name) && !(allowWhere && name.StartsWith("where", StringComparison.Ordinal)))
            {
                var parameters = known.Count == 0 && !allowWhere
                    ? "It takes no parameters."
                    : $"Its parameters: {string.Join(", ", known)}{(allowWhere ? ", where[…]" : "")}.";
                throw Fail.Usage(UsageReason.BadInput, $"'{name}' isn't a parameter of this endpoint.", hint is null ? parameters : $"{parameters} {hint}",
                    [new ProblemError("/" + name, "badInput", "unknown parameter")]);
            }
        }
    }
}
