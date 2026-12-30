using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Aronia.AspNetCore;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.RateLimits;
using Aronia.Schema;

namespace Aronia.Statistics;

/// <summary>
/// <c>POST /api/authoring/v1/statistics/collect</c> (docs/plans/statistics.md, item 2): where the sites' servers send what
/// their browsers and bots did. It isn't an operation: nobody confirms, retries or audits a count. It answers <c>204</c>
/// whatever becomes of the events, and refuses a batch with one it can't read, which is our own adapter's mistake.
/// </summary>
internal sealed class StatisticsEndpoints : IAroniaEndpoints
{
    public const string CollectPath = AuthoringEndpoints.BasePath + "/statistics/collect";

    public void Map(IEndpointRouteBuilder endpoints)
    {
        var collect = endpoints.MapPost(CollectPath, (RequestDelegate)(context => AuthoringEndpoints.Run(context, () => CollectAsync(context))));
        collect.RequireRateLimit(RateLimitPolicies.Statistics);
        collect.Finally(endpoint =>
        {
            var next = endpoint.RequestDelegate ?? throw new InvalidOperationException("The collect endpoint needs its request delegate.");
            endpoint.RequestDelegate = context =>
            {
                var headers = context.Response.Headers;
                headers.CacheControl = "no-store";
                headers.XContentTypeOptions = "nosniff";
                headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                headers["Referrer-Policy"] = "no-referrer";
                return next(context);
            };
        });
    }

    private static async Task CollectAsync(HttpContext context)
    {
        var services = context.RequestServices;
        await AuthorizeAsync(context, services).ConfigureAwait(false);
        var view = services.GetRequiredService<SchemaRegistry>().View;
        view.EnsureReadable();
        if (!view.IsApplied)
        {
            throw Fail.Unavailable(UnavailableReason.SchemaPending, "The database hasn't the content model's schema yet.", "Apply the schema plan; the site drops what it couldn't send meanwhile.");
        }
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw Bad("The body is application/json.", StatusCodes.Status415UnsupportedMediaType);
        }
        var events = Parse(await ReadAsync(context.Request, context.RequestAborted).ConfigureAwait(false));
        // The body can take its time: it counts by what its token allows now that it is here.
        await AuthorizeAsync(context, services).ConfigureAwait(false);
        var collector = services.GetRequiredService<StatisticsBuffer>();
        foreach (var e in events)
        {
            collector.Add(e);
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// Signs in as any request to the Authoring API does (revoked, expired, disabled, and the local developer's outside
    /// development: all refused there), and then takes only a service token that names the scope: <c>*</c> doesn't stand for it,
    /// so nobody puts an administrator's token on a web server to make this work.
    /// </summary>
    private static async Task AuthorizeAsync(HttpContext context, IServiceProvider services)
    {
        const string Scheme = "Bearer ";
        await services.GetRequiredService<IAuthoringAuthenticator>().AuthenticateAsync(context).ConfigureAwait(false);
        var header = context.Request.Headers.Authorization.ToString();
        // The row the sign-in just read, for what an actor doesn't say: a service client's access token is a service's too.
        var row = header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            ? await services.GetRequiredService<TokenAuthenticator>().IdentifyAsync(header[Scheme.Length..].Trim(), context.RequestAborted).ConfigureAwait(false)
            : null;
        if (row is not { Kind: TokenKinds.Service } || !row.Scopes.Contains(Scopes.StatisticsCollect))
        {
            throw Fail.Refused(RefusedReason.MissingScope, $"Sending statistics takes a service token with the scope '{Scopes.StatisticsCollect}'; no other token is taken, an administrator's included.",
                $"Make one for the site's server: tokens.create with kind 'service' and scopes ['{Scopes.StatisticsCollect}'].");
        }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > StatisticsEventJson.MaxBytes)
        {
            throw TooLarge();
        }
        const int chunkSize = 8192;
        var chunk = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            using var buffer = new MemoryStream(request.ContentLength is { } contentLength && contentLength > 0 ? (int)Math.Min(contentLength, StatisticsEventJson.MaxBytes) : 0);
            int read;
            while ((read = await request.Body.ReadAsync(chunk.AsMemory(0, chunkSize), ct).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > StatisticsEventJson.MaxBytes)
                {
                    throw TooLarge();
                }
            }
            return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static List<StatisticsEvent> Parse(ReadOnlyMemory<byte> body)
    {
        JsonNode? parsed;
        try
        {
            parsed = RequestJson.Parse(body.Span);
        }
        catch (JsonException)
        {
            throw Bad("The body isn't valid JSON.");
        }
        if (parsed is not JsonObject { Count: 1 } obj || obj["events"] is not JsonArray array)
        {
            throw Bad("The body is an object with 'events', a list, and nothing else.");
        }
        if (array.Count > StatisticsEventJson.MaxEvents)
        {
            throw Bad($"'events' has {array.Count} events; send at most {StatisticsEventJson.MaxEvents}.");
        }
        var events = new List<StatisticsEvent>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            if (StatisticsEventJson.Read(array[i], browser: false, out var problem) is not { } read)
            {
                throw Bad($"Event {i}: {problem}. Nothing of the batch is counted.");
            }
            events.Add(read);
        }
        return events;
    }

    private static ProblemException TooLarge() => Bad($"The body is larger than {StatisticsEventJson.MaxBytes} bytes: send fewer events at a time.", StatusCodes.Status413PayloadTooLarge);

    private static ProblemException Bad(string detail, int status = StatusCodes.Status400BadRequest) =>
        new(Fail.Usage(UsageReason.BadInput, detail).Problem with { Status = status });
}
