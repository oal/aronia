using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.GraphQL;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>
/// GraphQL over HTTP (<c>GET</c>/<c>POST /api/query/v1/graphql</c>, docs/spec/06-api.md#graphql): the request's
/// document runs on the query engine (<see cref="GraphQLExecutor"/>) with REST's caching contract: a strong ETag over the
/// body (304 on <c>If-None-Match</c>), the cache tags in the configured header and in <c>extensions.cacheTags</c>,
/// <c>Vary: Authorization</c>, <c>Cache-Control</c> (public for a GET of public content, <c>private</c> with a token or
/// restricted content, <c>private, no-store</c> with a preview token, <c>no-store</c> for a POST and for errors that ran
/// nothing), and <c>Aronia-Schema</c>. Read tokens, preview tokens and visibility are REST's: each root field's scope is
/// the batch's. The response is <c>application/graphql-response+json</c> unless the request accepts only
/// <c>application/json</c>; with the former a document that ran nothing (it didn't parse, validate, stay within the limits
/// or coerce its variables) answers 400, with the latter 200, as the GraphQL-over-HTTP spec says. A trusted document
/// (registered with <c>graphql.registerDocuments</c>) runs by id for anyone: <c>GET ?id=</c> (or <c>documentId</c>), a POST's
/// <c>documentId</c>, or <c>extensions.persistedQuery.sha256Hash</c>; an unregistered id is <c>not_found</c>/<c>trustedDocument</c>.
/// Ad-hoc documents run in development, and elsewhere only with a read or preview token on a site that enables them
/// (<c>Aronia:GraphQL:Sites:{site}:AdHoc</c>); otherwise <c>refused</c>/<c>adHocDocumentsOff</c> (403).
/// </summary>
internal static class GraphQLEndpoint
{
    public const string ResponseMediaType = "application/graphql-response+json";

    public static async Task GetAsync(HttpContext context)
    {
        var known = new[] { "query", "id", "documentId", "operationName", "variables", "extensions" };
        if (context.Request.Query.Keys.FirstOrDefault(k => !known.Contains(k)) is { } unknown)
        {
            await WriteErrorAsync(context, Fail.Usage(UsageReason.BadInput, $"'{unknown}' isn't a parameter of graphql.", "Send id (a trusted document's) or query, operationName and variables (JSON).").Problem).ConfigureAwait(false);
            return;
        }
        JsonObject? extensions = null;
        if (Query(context, "extensions") is { } extensionsText)
        {
            try
            {
                extensions = RequestJson.Parse(extensionsText) as JsonObject ?? throw new JsonException();
            }
            catch (JsonException)
            {
                await WriteErrorAsync(context, Fail.Usage(UsageReason.BadInput, "extensions must be a JSON object.").Problem).ConfigureAwait(false);
                return;
            }
        }
        JsonObject? variables = null;
        if (Query(context, "variables") is { } text)
        {
            try
            {
                variables = RequestJson.Parse(text) as JsonObject ?? throw new JsonException();
            }
            catch (JsonException)
            {
                await WriteErrorAsync(context, Fail.Usage(UsageReason.BadVariables, "variables must be a JSON object.", "Send variables={\"path\":\"/\"}.").Problem).ConfigureAwait(false);
                return;
            }
        }
        await RunAsync(context, new GraphQLRequest(Query(context, "query"), Query(context, "operationName"), variables), Query(context, "id") ?? Query(context, "documentId"),
            extensions, get: true).ConfigureAwait(false);
    }

    public static async Task PostAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = await AuthoringEndpoints.ReadBodyAsync(context, AuthoringEndpoints.BodyLimit.Query(context.RequestServices.GetRequiredService<QueryOptions>())).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            await WriteErrorAsync(context, ex.Problem).ConfigureAwait(false);
            return;
        }
        if (body["variables"] is not (null or JsonObject))
        {
            await WriteErrorAsync(context, Fail.Usage(UsageReason.BadVariables, "variables must be a JSON object.", "Send { \"query\": \"…\", \"variables\": { … } }.").Problem).ConfigureAwait(false);
            return;
        }
        if (!TryString(body["query"], out var query) || !TryString(body["operationName"], out var operationName) || !TryString(body["documentId"], out var documentId)
            || !TryString(body["id"], out var id) || body["extensions"] is not (null or JsonObject))
        {
            await WriteErrorAsync(context, Fail.Usage(UsageReason.BadInput, "query, documentId and operationName are strings, extensions an object.",
                "Send { \"documentId\": \"sha256:…\", \"variables\": { … } } or { \"query\": \"…\", \"operationName\": \"…\" }.").Problem).ConfigureAwait(false);
            return;
        }
        await RunAsync(context, new GraphQLRequest(query, operationName, body["variables"] as JsonObject),
            documentId ?? id, body["extensions"] as JsonObject, get: false).ConfigureAwait(false);
    }

    /// <summary>A JSON string's value (or null for a missing or null node); false for any other JSON value.</summary>
    internal static bool TryString(JsonNode? node, out string? value)
    {
        value = null;
        if (node is null)
        {
            return true;
        }
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            value = v.GetValue<string>();
            return true;
        }
        return false;
    }

    private static readonly ConditionalWeakTable<ContentSchema, Lazy<byte[]>> SchemaBytes = [];

    /// <summary>The SDL the host serves, which is what the model build commits as <c>aronia.graphql</c>.</summary>
    public static async Task SchemaAsync(HttpContext context)
    {
        var view = context.RequestServices.GetRequiredService<SchemaRegistry>().View;
        QueryEndpoints.SetSchemaHeader(context, view);
        var etag = $"\"{view.ReadSchema.Hash}\"";
        context.Response.Headers.ETag = etag;
        context.Response.Headers.CacheControl = "public, max-age=0, s-maxage=60";
        if (context.Request.Headers.IfNoneMatch.ToString().Split(',').Any(t => t.Trim() == etag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        context.Response.ContentType = "application/graphql; charset=utf-8";
        var bytes = SchemaBytes.GetValue(view.ReadSchema, static schema => new Lazy<byte[]>(() => Encoding.UTF8.GetBytes(GraphQLSchema.From(schema).Sdl))).Value;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static string? Query(HttpContext context, string name) =>
        context.Request.Query.TryGetValue(name, out var value) && value.ToString() is { Length: > 0 } text ? text : null;

    /// <summary><c>application/graphql-response+json</c>, unless the request accepts <c>application/json</c> and not it.</summary>
    private static string MediaType(HttpRequest request)
    {
        var accept = request.Headers.Accept.ToString();
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase) && !accept.Contains(ResponseMediaType, StringComparison.OrdinalIgnoreCase)
            ? "application/json" : ResponseMediaType;
    }

    private static async Task RunAsync(HttpContext context, GraphQLRequest request, string? documentId, JsonObject? extensions, bool get)
    {
        var services = context.RequestServices;
        var options = services.GetRequiredService<GraphQLOptions>();
        var queryOptions = services.GetRequiredService<QueryOptions>();
        var executor = services.GetRequiredService<GraphQLExecutor>();
        // The whole request goes by one model; while the host can't read content it is a 503, not an error per root field.
        var view = services.GetRequiredService<SchemaRegistry>().View;
        QueryEndpoints.SetSchemaHeader(context, view);
        view.EnsureReadable();
        try
        {
            // A trusted document by id: the GraphQL-over-HTTP persisted documents convention (documentId, sha256:<hex>; GET
            // also takes id), and Apollo's extensions.persistedQuery.sha256Hash, which clients built for it send.
            if (extensions?["persistedQuery"] is { } persisted)
            {
                if (persisted is not JsonObject persistedObject || !TryString(persistedObject["sha256Hash"], out var hash))
                {
                    throw Fail.Usage(UsageReason.BadInput, "extensions.persistedQuery must be an object whose sha256Hash is a string.",
                        "Send { \"extensions\": { \"persistedQuery\": { \"version\": 1, \"sha256Hash\": \"<hex>\" } } }, or documentId.");
                }
                if (hash is not null && documentId is not null && !SameDocumentId(hash, documentId))
                {
                    throw Fail.Usage(UsageReason.BadInput, "documentId and extensions.persistedQuery.sha256Hash name different documents.", "Send one of them.");
                }
                documentId ??= hash;
            }
            if (documentId is not null && request.Query is not null)
            {
                throw Fail.Usage(UsageReason.BadInput, "Send a trusted document's id or a document, not both.", "Leave out query when sending id.");
            }
            string? id = null;
            if (documentId is not null && !Operations.GraphQL.GraphQLDocumentIds.TryParse(documentId, out id))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{(documentId.Length > 80 ? documentId[..80] + "…" : documentId)}' isn't a trusted document's id.",
                    "Send the SHA-256 of the document's text, as 64 hex digits or sha256:<hex>.");
            }
            // A token that isn't valid is refused as REST refuses it (401), before anything runs, not root field by root
            // field: an Authorization header that isn't an Aronia bearer token (Basic, another scheme, a foreign token)
            // included.
            var row = await AuthenticateAsync(context).ConfigureAwait(false);
            if (id is not null)
            {
                // Trusted documents run for anyone the request's token (or none) lets read: the gate is for ad-hoc ones.
                request = request with { Query = await executor.TrustedDocumentAsync(id, context.RequestAborted).ConfigureAwait(false), DocumentId = id };
            }
            else if (!options.AdHoc)
            {
                CheckAdHoc(row, options);
            }
        }
        catch (ProblemException ex)
        {
            await WriteErrorAsync(context, ex.Problem).ConfigureAwait(false);
            return;
        }
        // Whether any root field read with stega marks (a preview token with Aronia-Stega: 1), so the response says so.
        var stega = false;
        var response = await executor.ExecuteAsync(request, async site =>
            {
                var scope = await QueryEndpoints.ResolveScopeAsync(context, site).ConfigureAwait(false);
                if (scope.Stega)
                {
                    stega = true;
                }
                // GraphQL has no sys.hints in its schema (docs/spec/06-api.md#field-hints); a GraphQL read carries none.
                return scope with { Hints = false };
            }, context.RequestAborted, view)
            .ConfigureAwait(false);
        var mediaType = MediaType(context.Request);
        if (response.RequestError)
        {
            context.Response.StatusCode = mediaType == ResponseMediaType ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK;
            await QueryEndpoints.WriteBodyAsync(context, queryOptions, response.Body, [], "no-store", mediaType, conditional: false).ConfigureAwait(false);
            return;
        }
        // A request that carries a token is personal, whatever it returned: what it gets depends on who asks.
        var personal = !get || response.Restricted || context.Request.Headers.Authorization.Count > 0;
        var cacheControl = QueryEndpoints.CacheControl(queryOptions, get && (response.Cacheable || response.Preview), response.Preview, personal);
        await QueryEndpoints.WriteBodyAsync(context, queryOptions, response.Body, response.CacheTags, cacheControl, mediaType, stega: stega).ConfigureAwait(false);
    }

    private static bool SameDocumentId(string a, string b) =>
        Operations.GraphQL.GraphQLDocumentIds.TryParse(a, out var x) && Operations.GraphQL.GraphQLDocumentIds.TryParse(b, out var y) ? x == y : a == b;

    /// <summary>The request's Query API token, checked: none without an Authorization header, otherwise a valid Aronia token or 401.</summary>
    private static async Task<Storage.TokenRow?> AuthenticateAsync(HttpContext context)
    {
        if (context.Request.Headers.Authorization.ToString().Length == 0)
        {
            return null;
        }
        var token = BearerToken(context);
        if (!Operations.Tokens.TokenAuthenticator.IsAroniaToken(token))
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, "The token isn't valid on the Query API.", "Send a read token: 'Authorization: Bearer arr_…'.");
        }
        return await context.RequestServices.GetRequiredService<Operations.Tokens.TokenAuthenticator>().AuthenticateQueryTokenAsync(token, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Outside development, an ad-hoc document needs a read or preview token whose site enables them.</summary>
    private static void CheckAdHoc(Storage.TokenRow? row, GraphQLOptions options)
    {
        if (row is not { Kind: Operations.Tokens.TokenKinds.Read or Operations.Tokens.TokenKinds.Preview, SiteId: { } site }
            || !options.Sites.TryGetValue(site, out var settings) || !settings.AdHoc)
        {
            throw Fail.Refused(RefusedReason.AdHocDocumentsOff,
                "Ad-hoc GraphQL documents run here only with a read or preview token on a site that enables them (Aronia:GraphQL:Sites:{site}:AdHoc).",
                "Send a trusted document's id (registered with graphql.registerDocuments, which aronia graphql register runs), or a read token for such a site.");
        }
    }

    private static string BearerToken(HttpContext context)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
    }

    /// <summary>A problem outside execution (a bad request, a refused token), as a GraphQL error with the problem's status.</summary>
    private static async Task WriteErrorAsync(HttpContext context, Problem problem)
    {
        var mediaType = MediaType(context.Request);
        var body = new JsonObject
        {
            ["errors"] = new JsonArray(new JsonObject
            {
                ["message"] = problem.Detail ?? problem.Title,
                ["extensions"] = new JsonObject { ["code"] = problem.Code.WireName(), ["reason"] = problem.Reason, ["status"] = problem.Status, ["hint"] = problem.Hint },
            }),
        };
        context.Response.StatusCode = problem.Status is >= 400 and < 500 && (mediaType == ResponseMediaType || problem.Status is 401 or 403) ? problem.Status : StatusCodes.Status200OK;
        if (problem.Code == ProblemCode.Unauthenticated)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Vary = QueryEndpoints.VaryOn(context);
        context.Response.ContentType = mediaType + "; charset=utf-8";
        await context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }
}
