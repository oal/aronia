using System.Buffers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>
/// The Authoring API. Every operation endpoint is projected from the operation catalog: one generic binder turns
/// route values, the query string and the JSON body into the operation's input, and the executor runs it. Nothing
/// here knows what an individual operation does.
/// </summary>
internal static partial class AuthoringEndpoints
{
    public const string BasePath = "/api/authoring/v1";

    /// <summary>The headers of an API that answers JSON. An endpoint that serves something else (an asset's file) sets its own over them.</summary>
    internal static void HardenJson(RouteGroupBuilder group) => ((IEndpointConventionBuilder)group).Finally(endpoint =>
    {
        var next = endpoint.RequestDelegate ?? throw new InvalidOperationException("An API endpoint needs its request delegate.");
        endpoint.RequestDelegate = context =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            headers["Referrer-Policy"] = "no-referrer";
            return next(context);
        };
    });

    public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(BasePath);
        group.RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Authoring);
        // JSON for bearer tokens, never a page: nothing may sniff, frame or render it, and no referrer leaves it (09: web
        // hardening). Set before the handler writes, on every answer (problems and rate-limit refusals too).
        HardenJson(group);
        var catalog = endpoints.ServiceProvider.GetRequiredService<OperationCatalog>();
        var limits = endpoints.ServiceProvider.GetRequiredService<OperationLimits>();

        var openApi = new Lazy<byte[]>(() => DocumentBytes(OpenApiDocument.Build(catalog)));

        group.MapGet("meta", (HttpContext context) => Run(context, () => MetaAsync(context)));
        group.MapGet("operations", (HttpContext context) => Run(context, () => DescribeAllAsync(context, catalog, limits)));
        group.MapGet("operations/{name}", (HttpContext context) => Run(context, () => DescribeAsync(context, catalog, limits, (string)context.Request.RouteValues["name"]!)));
        group.MapGet("openapi.json", (HttpContext context) => Run(context, () => WriteDocumentAsync(context, openApi.Value)));
        group.MapPost("auth/local", (HttpContext context) => Run(context, () => LocalLoginAsync(context)));
        // The signed file address a media element loads (uploads.link): no bearer token, so it takes the Query API's
        // network limit (an office shares one address, and seeking makes many requests). Not an operation: not in OpenAPI.
        group.MapMethods("uploads/{sha256}/content", ["GET", "HEAD"], (HttpContext context) => Run(context, () => UploadContentAsync(context)))
            .RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Query)
            .ExcludeFromDescription();

        foreach (var operation in catalog.Operations)
        {
            if (operation.Http is not { } http)
            {
                continue;
            }
            var limit = new BodyLimit(limits.MaxInputBytes(operation), operation.Metadata.MaxInputBytesSetting);
            group.MapMethods(http.Path, [http.Method], (HttpContext context) => Run(context, () => ExecuteAsync(context, operation, limit)))
                .WithName(operation.Name)
                .WithMetadata(operation);
        }
        return group;
    }

    /// <summary>Query parameters the binder reads itself rather than binding to the input.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "dryRun", "confirmToken" };

    private static async Task ExecuteAsync(HttpContext context, OperationDescriptor operation, BodyLimit limit)
    {
        if (context.Request.Headers.ContainsKey("webhook-id") && context.Request.Headers.ContainsKey("webhook-signature"))
        {
            // Before anything runs or is recorded: a refusal is an event, and a webhook that gets those events would be sent the
            // refusal of its own delivery, and so on. No operation takes a delivery's body.
            throw Fail.Usage(UsageReason.NotSupported, "A webhook delivery can't call an operation of the Authoring API.",
                "Point the webhook at a receiver of your own, which checks its signature and calls the API with a request of its own.");
        }
        var services = context.RequestServices;
        var actor = await services.GetRequiredService<IAuthoringAuthenticator>().AuthenticateAsync(context).ConfigureAwait(false);
        var executor = services.GetRequiredService<OperationExecutor>();
        var schema = executor.Catalog.InputSchema(operation);
        var dryRun = IsDryRun(context);

        var multipart = IsMultipart(context.Request);
        // Who may not run the operation is refused before its body is read.
        await executor.EnsureMayAsync(operation, Routed(context, schema), actor, context.RequestAborted).ConfigureAwait(false);
        var input = multipart ? [] : await ReadBodyAsync(context, limit).ConfigureAwait(false);
        foreach (var (name, routeValue) in context.Request.RouteValues)
        {
            if (routeValue is not string)
            {
                continue;
            }
            var (text, routed) = RouteValue(schema, name, routeValue);
            if (input.TryGetPropertyValue(name, out var inBody) && !JsonNode.DeepEquals(inBody, routed) && inBody?.ToString() != text)
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{name}' is '{text}' in the path but '{inBody?.ToJsonString()}' in the body.",
                    $"Leave '{name}' out of the body; the path names it.", [new ProblemError($"/{name}", "badInput", "differs from the path")]);
            }
            input[name] = routed;
        }
        foreach (var (name, values) in context.Request.Query)
        {
            if (Reserved.Contains(name))
            {
                continue;
            }
            if (input.ContainsKey(name))
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{name}' is given both in the path or body and in the query string.");
            }
            input[name] = InputBinding.Coerce(InputBinding.PropertySchema(schema, name), [.. values.OfType<string>()]);
        }
        if (context.Request.Headers.IfMatch.ToString() is { Length: > 0 } ifMatch)
        {
            // If-Match carries a draft revision (entries) or a row version (changesets).
            var target = InputBinding.PropertySchema(schema, "baseRevision") is not null ? "baseRevision"
                : InputBinding.PropertySchema(schema, "version") is not null ? "version" : null;
            if (target is not null && !input.ContainsKey(target))
            {
                input[target] = long.TryParse(ifMatch.Trim().TrimStart('W', '/').Trim('"'), out var revision)
                    ? revision
                    : throw Fail.Usage(UsageReason.BadInput, "If-Match must carry a revision, such as \"7\".");
            }
        }

        var options = new ExecutionOptions(actor, dryRun)
        {
            IdempotencyKey = context.Request.Headers["Idempotency-Key"].ToString() is { Length: > 0 } key ? key : null,
            ConfirmToken = context.Request.Headers["Aronia-Confirm-Token"].ToString() is { Length: > 0 } header ? header
                : context.Request.Query["confirmToken"].ToString() is { Length: > 0 } query ? query : null,
        };
        var outcome = multipart
            ? await UploadAsync(context, executor, operation, input, options).ConfigureAwait(false)
            : await executor.BindAndRunAsync(operation, input, options, context.RequestAborted).ConfigureAwait(false);
        var result = outcome.Result;

        var response = context.Response;
        response.StatusCode = operation.Http!.SuccessStatus;
        response.Headers.CacheControl = "no-store";
        if (dryRun)
        {
            response.Headers["Aronia-Dry-Run"] = "true";
        }
        if (outcome.ConfirmToken is { } token)
        {
            response.Headers["Aronia-Confirm-Token"] = token;
            response.Headers["Aronia-Confirm-Token-Expires"] = Aronia.Serialization.FieldJson.FormatInstant(outcome.ConfirmTokenExpires!.Value);
        }
        if (outcome.Replayed)
        {
            response.Headers["Aronia-Idempotent-Replay"] = "true";
        }
        if (outcome.Repeated)
        {
            response.Headers["Aronia-Repeated"] = "true";
        }
        if (result is IVersionedResult versioned)
        {
            response.Headers.ETag = versioned.ETag;
        }
        if (result is Aronia.Operations.Runs.IAcceptedAsRun { Run: { } run })
        {
            response.StatusCode = StatusCodes.Status202Accepted;
            response.Headers.Location = $"{BasePath}/runs/{run.Id}";
        }
        else if (response.StatusCode == StatusCodes.Status201Created && !dryRun && result is ICreatedResult created)
        {
            // A dry run created nothing, so it has no location.
            response.Headers.Location = $"{BasePath}/{created.ResourcePath}";
        }

        if (result is Aronia.Media.IFileResult file && !dryRun)
        {
            await FileAsync(context, file).ConfigureAwait(false);
            return;
        }
        if (result is Aronia.Live.LiveStream stream && !dryRun && AcceptsStream(context))
        {
            await LiveStreamEndpoint.StreamAsync(context, operation, actor, stream).ConfigureAwait(false);
            return;
        }
        response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(response.Body, result, executor.Catalog.ResultInfo(operation), context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Whether the caller asked for the live event stream (live.stream) rather than its JSON result.</summary>
    private static bool AcceptsStream(HttpContext context) =>
        context.Request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A multipart call: the file streams to disk and is probed before the executor runs, so the scope and permissions are
    /// checked first.
    /// </summary>
    private static async Task<OperationOutcome> UploadAsync(HttpContext context, OperationExecutor executor, OperationDescriptor operation, JsonObject input,
        ExecutionOptions options)
    {
        var value = await executor.BindInputAsync(operation, input, options.Actor, context.RequestAborted).ConfigureAwait(false);
        if (value is not Aronia.Media.IUploadInput upload)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{operation.Name}' takes JSON, not multipart/form-data.", "Send 'Content-Type: application/json'.");
        }
        await executor.AuthorizeAsync(operation, value, options.Actor, context.RequestAborted).ConfigureAwait(false);
        using var staged = await StageUploadAsync(context).ConfigureAwait(false);
        return await executor.RunAsync(operation, upload.WithUpload(staged), options, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// A file answer (uploads.file): the bytes as the blob store or the transform cache has them, with <c>nosniff</c>, a
    /// sandboxing CSP on top of the API's (a file opened directly runs nothing and reaches nothing), an attachment
    /// disposition for active types (HTML, SVG, …), an ETag and range requests; private caching, as the bytes never change.
    /// </summary>
    private static async Task FileAsync(HttpContext context, Aronia.Media.IFileResult file)
    {
        var asset = await file.Open(context.RequestAborted).ConfigureAwait(false);
        await StreamAssetAsync(context, asset).ConfigureAwait(false);
    }

    /// <summary>
    /// A media element's file (uploads/{sha256}/content, with the signed <c>access</c> of uploads.link): the same file
    /// answer as uploads.file, without a bearer token, for the one blob the signature names.
    /// </summary>
    private static async Task UploadContentAsync(HttpContext context)
    {
        var sha = context.Request.RouteValues["sha256"] as string ?? "";
        var access = context.Request.Query.TryGetValue(Aronia.Media.UploadLinks.Parameter, out var values) ? values.ToString() : null;
        var asset = await context.RequestServices.GetRequiredService<Aronia.Media.AssetServer>()
            .ServeLinkedUploadAsync(sha, access, context.RequestAborted).ConfigureAwait(false);
        await StreamAssetAsync(context, asset).ConfigureAwait(false);
    }

    /// <summary>
    /// The shared answer of a file route (uploads.file, a linked upload's content): <c>nosniff</c>, a sandboxing CSP on
    /// top of the API's, the blob's disposition, caching, an ETag, range requests and a same-origin resource policy.
    /// </summary>
    private static async Task StreamAssetAsync(HttpContext context, Aronia.Media.AssetResponse asset)
    {
        await using var content = asset.Content;
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";
        headers.ContentDisposition = asset.Disposition;
        headers.CacheControl = asset.CacheControl;
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        if (asset.FormatFallback is { } fallback)
        {
            headers["Aronia-Transform-Fallback"] = fallback;
        }
        await Results.Stream(content, asset.MediaType, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue(asset.ETag), enableRangeProcessing: true)
            .ExecuteAsync(context).ConfigureAwait(false);
    }

    internal static bool IsMultipart(HttpRequest request) =>
        request.ContentType is { } type && type.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The streaming half of an upload (docs/spec/06-api.md#the-operation-catalog: an endpoint may stream and then call
    /// the executor): the multipart body's 'file' part is staged on disk by the domain core's upload pipeline (hashed,
    /// sniffed and size-checked as it streams), never buffered in memory.
    /// </summary>
    private static async Task<Aronia.Media.StagedUpload> StageUploadAsync(HttpContext context)
    {
        var uploads = context.RequestServices.GetRequiredService<Aronia.Media.BlobUploads>();
        var media = context.RequestServices.GetRequiredService<Aronia.Media.MediaOptions>();
        // The type's own limit applies as the bytes arrive; this only lifts the server's default cap.
        LetServerRead(context, media.MaxAnyBytes + (1024 * 1024));
        var boundary = Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) ? type.Boundary.ToString().Trim('"') : "";
        if (boundary.Length == 0)
        {
            throw Fail.Usage(UsageReason.BadUpload, "The multipart body has no boundary.", "Send multipart/form-data with the file in a part named 'file'.");
        }
        var reader = new Microsoft.AspNetCore.WebUtilities.MultipartReader(boundary, context.Request.Body);
        Aronia.Media.StagedUpload? staged = null;
        try
        {
            while (await reader.ReadNextSectionAsync(context.RequestAborted).ConfigureAwait(false) is { } section)
            {
                if (!Microsoft.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || !disposition.Name.Equals("file", StringComparison.Ordinal))
                {
                    continue;
                }
                if (staged is not null)
                {
                    throw Fail.Usage(UsageReason.BadUpload, "An upload has one 'file' part.", "Upload files one at a time.");
                }
                var name = disposition.FileNameStar.HasValue ? disposition.FileNameStar.ToString() : disposition.FileName.ToString().Trim('"');
                staged = await uploads.StageAsync(section.Body, name, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception) when (staged is not null)
        {
            staged.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is (IOException or InvalidDataException) and not BadHttpRequestException { StatusCode: not StatusCodes.Status413PayloadTooLarge })
        {
            // A body that was cut off or came too slowly says nothing about the file: Run answers it as a request that
            // couldn't be read, so a client never takes it for a refusal of the file.
            throw Fail.Usage(UsageReason.BadUpload, $"The multipart body couldn't be read: {ex.Message}", "Send multipart/form-data with the file in a part named 'file'.");
        }
        return staged ?? throw Fail.Usage(UsageReason.BadUpload, "The multipart body has no part named 'file'.", "Send the file as the 'file' part (curl -F file=@hero.jpg).");
    }

    /// <summary>The route's values alone, as the operation's input has them.</summary>
    private static JsonObject Routed(HttpContext context, JsonElement schema)
    {
        var input = new JsonObject();
        foreach (var (name, value) in context.Request.RouteValues.Where(v => v.Value is string))
        {
            input[name] = RouteValue(schema, name, value!).Value;
        }
        return input;
    }

    private static (string Text, JsonNode? Value) RouteValue(JsonElement schema, string name, object value)
    {
        // A path given where the route names an entry arrives with its slashes escaped (Kestrel leaves %2F alone).
        var text = ((string)value).Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
        return (text, InputBinding.Coerce(InputBinding.PropertySchema(schema, name), [text]));
    }

    /// <summary>The most bytes a JSON body may have, and the setting that says so, if one does.</summary>
    internal readonly record struct BodyLimit(int Bytes, string? Setting)
    {
        public static BodyLimit Query(Aronia.Query.QueryOptions options) => new(options.MaxRequestBytes, "Aronia:Query:MaxRequestBytes");

        public ProblemException Exceeded() => OperationLimits.TooLarge(Bytes, Setting);
    }

    /// <summary>What <c>auth/local</c> reads: it answers without a token, and its body is a name and a flag.</summary>
    private static readonly BodyLimit LocalLoginBody = new(64 * 1024, null);

    /// <summary>
    /// Has the server take bodies of this size on the request, whatever its own limit for every request is: the endpoint's is the one
    /// that says why. A proxy in front has a limit of its own.
    /// </summary>
    internal static void LetServerRead(HttpContext context, long bytes)
    {
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } server)
        {
            server.MaxRequestBodySize = bytes;
        }
    }

    internal static async Task<JsonObject> ReadBodyAsync(HttpContext context, BodyLimit limit)
    {
        var request = context.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || request.ContentLength == 0)
        {
            return [];
        }
        if (request.ContentLength > limit.Bytes)
        {
            throw limit.Exceeded();
        }
        // Read at most a chunk past the cap, so a body without a Content-Length can't make us buffer more.
        const int chunkSize = 8192;
        LetServerRead(context, (long)limit.Bytes + chunkSize);
        var initial = request.ContentLength is { } contentLength && contentLength > 0 ? (int)Math.Min(contentLength, limit.Bytes) : chunkSize;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initial, chunkSize));
        try
        {
            var length = 0;
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length > limit.Bytes)
                    {
                        throw limit.Exceeded();
                    }
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var read = await request.Body.ReadAsync(buffer.AsMemory(length, buffer.Length - length), context.RequestAborted).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                length += read;
                if (length > limit.Bytes)
                {
                    throw limit.Exceeded();
                }
            }
            var bytes = buffer.AsSpan(0, length);
            // An empty (or whitespace-only) body is no input at all: `{}`.
            if (bytes.Trim(" \t\r\n"u8).IsEmpty)
            {
                return [];
            }
            if (request.ContentType is { } contentType && !contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                throw Fail.Usage(UsageReason.BadInput, $"The body must be JSON, not '{contentType}'.", "Send 'Content-Type: application/json'.");
            }
            try
            {
                return RequestJson.Parse(bytes) switch
                {
                    null => [],
                    JsonObject obj => obj,
                    _ => throw Fail.Usage(UsageReason.BadInput, "The body must be a JSON object."),
                };
            }
            catch (JsonException ex)
            {
                throw Fail.Usage(UsageReason.BadInput, $"The body isn't valid JSON: {ex.Message}");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// <c>?dryRun=true</c> (or a bare <c>?dryRun</c>), or the <c>Aronia-Dry-Run: true</c> header; <c>false</c> or <c>0</c>
    /// asks for the real call. Any other value is a usage problem, never a real call: a mistyped dry run mustn't write.
    /// </summary>
    private static bool IsDryRun(HttpContext context)
    {
        if (context.Request.Query.TryGetValue("dryRun", out var query))
        {
            return DryRunFlag(query.ToString(), "The query parameter 'dryRun'", allowBare: true);
        }
        return context.Request.Headers.TryGetValue("Aronia-Dry-Run", out var header)
            && DryRunFlag(header.ToString(), "The header 'Aronia-Dry-Run'", allowBare: false);
    }

    private static bool DryRunFlag(string value, string what, bool allowBare) => value.ToLowerInvariant() switch
    {
        "true" or "1" => true,
        "" when allowBare => true,
        "false" or "0" => false,
        _ => throw Fail.Usage(UsageReason.BadInput, $"{what} is 'true' or 'false'.", "Send dryRun=true for a dry run, or leave it out for the real call."),
    };

    /// <summary>
    /// The local developer identity for <c>aronia login --env local</c>: a development environment, over loopback, issues
    /// a personal access token for the local developer (named after the client), with no token needed to ask.
    /// </summary>
    private static async Task LocalLoginAsync(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<IOptions<AroniaHostOptions>>().Value;
        if (options.EnvironmentKind != EnvironmentKind.Development || !DevelopmentTokenAuthenticator.IsLoopback(context))
        {
            throw Fail.Refused(RefusedReason.LocalIdentityNotAllowed, "Only a development environment, over loopback, issues the local developer identity.",
                "Use a personal access token, or sign in.");
        }
        // A web page in the developer's browser must not be able to reach this (DevelopmentTokenAuthenticator.LocalRequestRefusal),
        // and requiring JSON forces a CORS preflight, which this endpoint never answers.
        var request = context.Request;
        if (DevelopmentTokenAuthenticator.LocalRequestRefusal(request) is { } refusal)
        {
            throw Fail.Refused(RefusedReason.LocalIdentityNotAllowed, refusal.Message, refusal.Hint);
        }
        if (!(Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) &&
              mediaType.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)))
        {
            throw Fail.Usage(UsageReason.BadInput, "POST /auth/local takes 'Content-Type: application/json'.", "Send a JSON body, such as {\"client\": \"aronia-cli\"}.");
        }
        var body = await ReadBodyAsync(context, LocalLoginBody).ConfigureAwait(false);
        var client = AgentTools.Words(body["client"], "client") is { Length: > 0 and <= 64 } name ? name : "aronia-cli";
        var executor = context.RequestServices.GetRequiredService<OperationExecutor>();
        var created = await executor.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken
        {
            Name = $"Local login ({client})",
            Client = client,
            Agent = AgentTools.Flag(body["agent"], "agent"),
        }, new ExecutionOptions(Actor.LocalDeveloper(client)), context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status201Created;
        context.Response.Headers.CacheControl = "no-store";
        await JsonSerializer.SerializeAsync(context.Response.Body, created, AroniaJson.Context.CreatedToken, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>An OpenAPI document as it is sent. It is the same for as long as the host runs, so each is written once.</summary>
    internal static byte[] DocumentBytes(JsonObject document) => System.Text.Encoding.UTF8.GetBytes(document.ToJsonString(OpenApiDocument.WriteOptions));

    internal static async Task WriteDocumentAsync(HttpContext context, byte[] document)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = document.Length;
        await context.Response.Body.WriteAsync(document, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task MetaAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var actor = await services.GetRequiredService<IAuthoringAuthenticator>().AuthenticateAsync(context).ConfigureAwait(false);
        var registry = services.GetRequiredService<SchemaRegistry>();
        var options = services.GetRequiredService<IOptions<AroniaHostOptions>>().Value;
        var catalog = services.GetRequiredService<OperationCatalog>();
        var environment = services.GetService<Aronia.Hosting.EnvironmentState>();
        if (environment is { Restored: true })
        {
            // Another replica may have adopted the database meanwhile (on a production host too, where AllowsOutboundAsync doesn't read it).
            await using var read = await services.GetRequiredService<Aronia.Storage.IStorage>().BeginReadAsync(context.RequestAborted).ConfigureAwait(false);
            await environment.RefreshAsync(read, context.RequestAborted).ConfigureAwait(false);
        }
        var meta = new MetaResponse(
            Version,
            options.EnvironmentKind.ToString().ToLowerInvariant(),
            catalog.Hash,
            registry.Schema.Hash,
            registry.IsApplied,
            new MetaActor(actor.Kind.ToString().ToLowerInvariant(), actor.Id, actor.Name, actor.Client, actor.Agent, actor.TokenId),
            actor.Scopes,
            ["confirmTokens", "idempotencyKeys", "runs", "personalAccessTokens", "previewTokens"])
        {
            Permissions = actor.Permissions,
            SchemaPending = registry.IsPending,
            Restored = environment?.Restored ?? false,
        };
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(meta, AroniaHttpJsonContext.Wire.MetaResponse, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task DescribeAllAsync(HttpContext context, OperationCatalog catalog, OperationLimits limits)
    {
        await context.RequestServices.GetRequiredService<IAuthoringAuthenticator>().AuthenticateAsync(context).ConfigureAwait(false);
        var list = new OperationList([.. catalog.Operations.Select(o => Describe(catalog, limits, o))], null);
        await context.Response.WriteAsJsonAsync(list, AroniaHttpJsonContext.Wire.OperationList, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task DescribeAsync(HttpContext context, OperationCatalog catalog, OperationLimits limits, string name)
    {
        await context.RequestServices.GetRequiredService<IAuthoringAuthenticator>().AuthenticateAsync(context).ConfigureAwait(false);
        var operation = catalog.Find(name)
            ?? throw Fail.NotFound(NotFoundReason.Operation, $"There is no operation '{name}'.", $"See GET {BasePath}/operations for the catalog.");
        await context.Response.WriteAsJsonAsync(Describe(catalog, limits, operation), AroniaHttpJsonContext.Wire.OperationDescription, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static OperationDescription Describe(OperationCatalog catalog, OperationLimits limits, OperationDescriptor operation)
    {
        var m = operation.Metadata;
        return new OperationDescription(
            operation.Name,
            JsonNamingPolicy.CamelCase.ConvertName(m.Effect.ToString()),
            m.Scope,
            m.Summary,
            m.Idempotent,
            m.DryRunnable,
            operation.Http is { } http ? new OperationHttp(http.Method, $"{BasePath}/{http.Path}", http.SuccessStatus) : null,
            catalog.InputSchema(operation),
            catalog.ResultSchema(operation))
        {
            Permissions = m.RequiredPermissions,
            Destructive = m.Destructive,
            LongRunning = m.LongRunning,
            NoAgents = m.NoAgents,
            MaxInputBytes = limits.MaxInputBytes(operation),
            Examples = [.. m.Examples.Select(e => new OperationExampleView(e.Summary, JsonNode.Parse(e.Input)!.AsObject()))],
            Reasons = [.. m.Reasons.Concat(ReasonCatalog.Common).Distinct().Select(Reason)],
            McpTool = m.McpTool is { } tool ? new OperationMcpTool(tool.Name, McpToolRules.Title(tool), tool.Description ?? m.Summary, McpToolRules.Annotations(m), tool.Assistant) : null,
            File = operation.AnswersWithFile,
            Stream = operation.AnswersWithStream,
        };
    }

    internal static ReasonView Reason(ReasonRef reason) =>
        ReasonCatalog.Find(reason.Code, reason.Reason) is { } info
            ? new ReasonView(info.Code, info.Reason, info.Description, info.Hint)
            : new ReasonView(reason.Code, reason.Reason, "", "");

    private static string Version { get; } =
        typeof(OperationExecutor).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>Runs an Aronia endpoint and turns failures into problem details.</summary>
    internal static async Task Run(HttpContext context, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!context.Response.HasStarted)
        {
            await ProblemWriter.WriteAsync(context, ex.Problem).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            // The server refused to read the body: over its own request limit, or malformed. The input's fault, not a 500.
            await ProblemWriter.WriteAsync(context, (ex.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? Fail.Usage(UsageReason.TooComplex, $"The request body is too large: {ex.Message}", "Send a smaller request (a smaller rich-text document or fewer values), or raise the server's request limit (Kestrel:Limits:MaxRequestBodySize).")
                : Fail.Usage(UsageReason.BadInput, $"The request body couldn't be read: {ex.Message}", "Send the whole body, as its Content-Length says.")).Problem).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsJsonDepth(ex) && !context.Response.HasStarted)
        {
            // A safety net: rich text is limited to RichTextValidator.MaxDepth and request bodies to 64 levels, so this
            // shouldn't happen, but JSON nested past what System.Text.Json writes is the input's fault, not a 500.
            await ProblemWriter.WriteAsync(context, Fail.Usage(UsageReason.BadInput, "The content nests deeper than a JSON document can carry here.",
                "Flatten it: fewer lists, quotes or components inside each other.").Problem).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !context.Response.HasStarted
                                   && context.RequestServices.GetRequiredService<Aronia.Storage.IStorage>().IsUnavailable(ex))
        {
            // The database is restarting or out of reach (or the pool stayed exhausted): the same request works once it is back.
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Aronia.AspNetCore");
            LogDatabaseUnavailable(logger, context.Request.Path, ex.Message);
            context.Response.Headers.RetryAfter = "1";
            await ProblemWriter.WriteAsync(context, Fail.Unavailable(UnavailableReason.DatabaseUnavailable,
                "The database didn't answer: it is restarting or out of reach, or every pooled connection stayed busy.",
                "Retry in a moment: the host reconnects by itself. Send writes with an Idempotency-Key, so a retry can't apply one twice if the connection dropped as it committed.").Problem).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !context.Response.HasStarted
                                   && context.RequestServices.GetRequiredService<Aronia.Storage.IStorage>().IsLockTimeout(ex))
        {
            await ProblemWriter.WriteAsync(context, Fail.WriteBusy("something this request needs").Problem).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !context.Response.HasStarted
                                   && context.RequestServices.GetRequiredService<Aronia.Storage.IStorage>().IsOutOfLocks(ex))
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Aronia.AspNetCore");
            LogUnhandled(logger, ex, context.Request.Path);
            await ProblemWriter.WriteAsync(context, Fail.LockTableFull().Problem).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !context.Response.HasStarted)
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Aronia.AspNetCore");
            LogUnhandled(logger, ex, context.Request.Path);
            await ProblemWriter.WriteAsync(context, new Problem
            {
                Code = ProblemCode.Internal,
                Title = "Something went wrong",
                Detail = "An unexpected error occurred. It has been logged with the trace id below.",
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Whether an exception is System.Text.Json refusing to read or write past its maximum depth.</summary>
    internal static bool IsJsonDepth(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is System.Text.Json.JsonException or InvalidOperationException && (ex.Message.Contains("maximum allowed depth", StringComparison.Ordinal) || ex.Message.Contains("maximum configured depth", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled error in an Aronia endpoint ({Path})")]
    private static partial void LogUnhandled(ILogger logger, Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The database didn't answer an Aronia endpoint ({Path}): {Error}")]
    private static partial void LogDatabaseUnavailable(ILogger logger, string path, string error);
}
