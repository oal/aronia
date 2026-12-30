using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;

namespace Aronia.Mcp;

/// <summary>What <c>AddMcp(mcp => …)</c> configures beyond the catalog's tools.</summary>
public sealed class AroniaMcpBuilder(IMcpServerBuilder server)
{
    /// <summary>The MCP SDK's builder, for SDK-level configuration.</summary>
    public IMcpServerBuilder Server { get; } = server;

    /// <summary>
    /// Adds SDK tools from a class with <c>[McpServerToolType]</c> (methods with <c>[McpServerTool]</c>) beside the
    /// catalog's. They run as host code, not through the executor: for content changes, declare an operation with
    /// <c>[McpTool]</c> instead (docs/spec/08-agents.md#module-tools).
    /// </summary>
    public AroniaMcpBuilder WithTools<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicMethods | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TTools>()
    {
        Server.WithTools<TTools>();
        return this;
    }
}

public static class McpBuilderExtensions
{
    internal const string ActorItem = "aronia.mcp.actor";
    private const string MalformedItem = "aronia.mcp.malformed";

    /// <summary>
    /// Adds the remote MCP server (docs/spec/08-agents.md#mcp-server): Streamable HTTP at <c>/mcp</c>, mapped by
    /// <c>MapAronia()</c> (or <c>MapAroniaMcp()</c>), protected by the OAuth flow of <c>AddIdentity()</c> (which it adds):
    /// a request without a valid access token for this server gets 401 with <c>WWW-Authenticate</c> naming the protected
    /// resource metadata.
    /// </summary>
    public static AroniaBuilder AddMcp(this AroniaBuilder builder, Action<AroniaMcpBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        builder.AddIdentity();
        services.AddOptions<AroniaMcpOptions>()
            .BindResumable(AroniaMcpOptions.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AroniaMcpOptions>, AroniaMcpOptionsValidator>());
        services.AddHttpContextAccessor();
        services.TryAddSingleton<McpSessions>();
        services.TryAddSingleton<McpToolset>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, McpEndpoints>());
        var server = services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "aronia", Title = "Aronia", Version = typeof(McpBuilderExtensions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" };
            })
            .WithHttpTransport(transport =>
            {
                // Sessions: asking the user (form elicitation) during a tool call needs the session's stream. v0 runs one
                // replica (or session affinity); the stateless round-trip form of elicitation comes later.
                transport.SessionMode = ModelContextProtocol.AspNetCore.HttpServerSessionMode.Stateful;
                transport.ConfigureSessionOptions = async (context, options, _) =>
                {
                    if (context.Items[ActorItem] is Actor actor)
                    {
                        // Only an initialize the SDK took gets here, so nothing else ends a session to make room.
                        await context.RequestServices.GetRequiredService<McpSessions>().StartAsync(context, $"{actor.Kind}:{actor.Id}", McpEndpoints.UserOf(actor)).ConfigureAwait(false);
                        options.ServerInstructions = context.RequestServices.GetRequiredService<McpToolset>().Instructions(actor);
                    }
                };
#pragma warning disable MCPEXP002 // The one place the SDK says when a session starts and when it has ended.
                transport.RunSessionHandler = static (context, server, closed) =>
                    context.RequestServices.GetRequiredService<McpSessions>().RunAsync(context, server, closed);
#pragma warning restore MCPEXP002
            })
            // The SDK reads a call's arguments before any call filter and answers half a surrogate pair with an internal error, so
            // they are checked on the message. The call goes on without them, and the call filter answers for every tool,
            // the SDK's own (WithTools) included. The rest of the params were checked before the SDK had the message (McpMessages).
            .WithMessageFilters(filters => filters.AddIncomingFilter(next => (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.Initialize, Params: JsonObject hello } && HasLongName(hello))
                {
                    throw new ModelContextProtocol.McpProtocolException($"clientInfo's name and version may have {MaxClientName} characters each.", ModelContextProtocol.McpErrorCode.InvalidParams);
                }
                if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall, Params: JsonObject parameters } && TakeMalformed(parameters) is { } problem)
                {
                    context.Items[MalformedItem] = problem;
                }
                return next(context, cancellationToken);
            }))
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => (request, cancellationToken) =>
                request.Items.TryGetValue(MalformedItem, out var problem)
                    ? ValueTask.FromResult(McpToolset.BadInput((string)problem!))
                    : request.Services!.GetRequiredService<McpSessions>().CallAsync(request.Server.SessionId, () => next(request, cancellationToken))))
            .WithListToolsHandler((request, _) =>
                ValueTask.FromResult(new ListToolsResult { Tools = [.. request.Services!.GetRequiredService<McpToolset>().Tools] }))
            .WithCallToolHandler(async (request, cancellationToken) =>
            {
                var services = request.Services!;
                var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
                var actor = http?.Items[ActorItem] as Actor
                    ?? throw new ModelContextProtocol.McpProtocolException("The request isn't signed in.", ModelContextProtocol.McpErrorCode.InvalidRequest);
                return await services.GetRequiredService<McpToolset>()
                    .CallAsync(actor, request.Server, request.Params!.Name, request.Params.Arguments, cancellationToken, IdentityUrls.IssuerOf(http!)).ConfigureAwait(false);
            });
        services.AddOptions<ModelContextProtocol.AspNetCore.HttpServerTransportOptions>().Configure<IOptions<AroniaMcpOptions>>(static (transport, options) =>
        {
#pragma warning disable MCP9006 // Only for sessions, which this server has.
            transport.IdleTimeout = options.Value.SessionIdleTimeout;
#pragma warning restore MCP9006
        });
        configure?.Invoke(new AroniaMcpBuilder(server));
        return builder;
    }

    /// <summary>The longest name and version a client may give itself: every line the SDK logs about its session has them.</summary>
    private const int MaxClientName = 200;

    /// <summary>Whether the client's name or version is too long, read as the SDK reads them (letter case included).</summary>
    private static bool HasLongName(JsonObject parameters)
    {
        try
        {
            var client = ((InitializeRequestParams?)parameters.Deserialize(ModelContextProtocol.McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(InitializeRequestParams))))?.ClientInfo;
            return client?.Name?.Length > MaxClientName || client?.Version?.Length > MaxClientName;
        }
        catch (JsonException)
        {
            // The SDK's to answer: it can't read them either.
            return false;
        }
    }

    /// <summary>What is wrong with a call's arguments, which are then emptied; null when they can be read.</summary>
    private static string? TakeMalformed(JsonObject parameters)
    {
        var arguments = parameters["arguments"];
        try
        {
            if (arguments is not (null or JsonObject))
            {
                parameters["arguments"] = new JsonObject();
                return "The arguments must be an object.";
            }
            RequestJson.Check(arguments);
            return null;
        }
        catch (JsonException ex)
        {
            parameters["arguments"] = new JsonObject();
            return $"The arguments aren't valid JSON: {ex.Message}";
        }
    }

    /// <summary>Maps the remote MCP server on its own (<c>MapAronia()</c> maps it when <c>AddMcp()</c> was called).</summary>
    public static IEndpointConventionBuilder MapAroniaMcp(this IEndpointRouteBuilder endpoints)
    {
        AroniaStartupValidation.Validate(endpoints);
        return McpEndpoints.MapServer(endpoints);
    }
}

/// <summary>
/// <c>/mcp</c>: the SDK's Streamable HTTP endpoints, each wrapped so that it runs only for a valid OAuth access token
/// issued for this server (the domain core validates it: revoked, expired or another resource's tokens are refused).
/// The actor is kept for the tool handlers, and the request's user is set from it so the SDK binds each session to the
/// user and client that started it.
/// </summary>
internal sealed class McpEndpoints : IAroniaEndpoints
{
    public AroniaEndpointsKind Kind => AroniaEndpointsKind.Mcp;

    public void Map(IEndpointRouteBuilder endpoints) => MapServer(endpoints);

    public static IEndpointConventionBuilder MapServer(IEndpointRouteBuilder endpoints)
    {
        var mapped = endpoints.MapMcp(AuthorizationServer.McpPath);
        mapped.Finally(endpoint =>
        {
            var inner = endpoint.RequestDelegate;
            if (inner is not null)
            {
                if (endpoint.Metadata.OfType<IHttpMethodMetadata>().Any(m => m.HttpMethods.Contains(HttpMethods.Delete)))
                {
                    endpoints.ServiceProvider.GetRequiredService<McpSessions>().Delete = inner;
                }
                endpoint.RequestDelegate = context => AuthenticateThenAsync(context, inner);
            }
        });
        // Counted before the token is checked (the wrapper above): see RateLimiting.
        mapped.RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Mcp);
        // JSON and event streams for bearer tokens, never a page (09: web hardening): nothing may sniff, frame or render
        // them, and no referrer leaves them. Outermost, so challenges and rate-limit refusals carry them too.
        mapped.Finally(endpoint =>
        {
            var next = endpoint.RequestDelegate;
            if (next is not null)
            {
                endpoint.RequestDelegate = context =>
                {
                    var headers = context.Response.Headers;
                    headers.XContentTypeOptions = "nosniff";
                    headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                    headers["Referrer-Policy"] = "no-referrer";
                    return next(context);
                };
            }
        });
        return mapped;
    }

    /// <summary>The user and client a session is bound to.</summary>
    public static string UserOf(Actor actor) => $"{actor.Kind}:{actor.Id}|{actor.Client}";

    private static async Task AuthenticateThenAsync(HttpContext context, RequestDelegate inner)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
        var authenticator = context.RequestServices.GetRequiredService<TokenAuthenticator>();
        Actor actor;
        try
        {
            if (token.Length == 0)
            {
                await ChallengeAsync(context, null, "Sign in: this MCP server needs an OAuth access token.").ConfigureAwait(false);
                return;
            }
            if (!TokenAuthenticator.IsAroniaToken(token))
            {
                await ChallengeAsync(context, "invalid_token", "The token isn't one this server issued.").ConfigureAwait(false);
                return;
            }
            actor = await authenticator.AuthenticateAsync(token, context.RequestAborted, TokenAudiences.Mcp).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.Unauthenticated)
        {
            await ChallengeAsync(context, "invalid_token", ex.Problem.Detail ?? ex.Problem.Title).ConfigureAwait(false);
            return;
        }
        Accept(actor);
        var sessions = context.RequestServices.GetRequiredService<McpSessions>();
        try
        {
            // The check below holds the message to it. The server's own limit is only raised for it, never lowered: over that one it closes the
            // connection, and a client still sending wouldn't see why it was refused.
            var most = context.RequestServices.GetRequiredService<McpToolset>().MaxMessageBytes;
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize < most)
            {
                AuthoringEndpoints.LetServerRead(context, most);
            }
            var own = await sessions.EnterAsync(context, UserOf(actor)).ConfigureAwait(false);
            if (!await McpMessages.CheckAsync(context, most, own).ConfigureAwait(false))
            {
                // As the SDK answers a small message to a session that has ended, so the client starts a new one.
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("""{"jsonrpc":"2.0","id":null,"error":{"code":-32001,"message":"Session not found"}}""", context.RequestAborted).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPost(context.Request.Method) && McpMessages.Malformed(context.Request.Body) is { } malformed)
            {
                await malformed.WriteAsync(context).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsPost(context.Request.Method))
            {
                // The message has arrived, within its limit: the token again, as a message acts with what its token gives by then.
                // Free while the first answer is kept.
                Accept(await authenticator.AuthenticateAsync(token, context.RequestAborted, TokenAudiences.Mcp).ConfigureAwait(false));
            }
            await inner(context).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.Unauthenticated && !context.Response.HasStarted)
        {
            await ChallengeAsync(context, "invalid_token", ex.Problem.Detail ?? ex.Problem.Title).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!context.Response.HasStarted)
        {
            // Of a session that never started, too: its id is no use to the client.
            context.Response.Headers.Remove("Mcp-Session-Id");
            await ProblemWriter.WriteAsync(context, ex.Problem).ConfigureAwait(false);
        }
        finally
        {
            sessions.Leave(context);
        }

        void Accept(Actor signedIn)
        {
            // MCP hosts are always agent clients (09: client kinds).
            var agent = signedIn with { Agent = true };
            context.Items[McpBuilderExtensions.ActorItem] = agent;
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, UserOf(agent)), new Claim(ClaimTypes.Name, agent.Name ?? agent.Id)], "aronia"));
        }
    }

    /// <summary>401 with the RFC 9728 challenge: where the protected resource metadata is, and the scopes to ask for.</summary>
    private static async Task ChallengeAsync(HttpContext context, string? error, string description)
    {
        var challenge = $"Bearer resource_metadata=\"{IdentityUrls.ResourceMetadataOf(context, AuthorizationServer.McpPath)}\", scope=\"{string.Join(' ', AuthorizationServer.DefaultScopes)}\"";
        if (error is not null)
        {
            challenge += $", error=\"{error}\", error_description=\"{description.Replace("\"", "'", StringComparison.Ordinal)}\"";
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = challenge;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(new System.Text.Json.Nodes.JsonObject { ["error"] = error ?? "unauthorized", ["error_description"] = description }.ToJsonString(),
            context.RequestAborted).ConfigureAwait(false);
    }
}
