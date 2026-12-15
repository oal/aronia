using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;

namespace Aronia.Assistant;

/// <summary>
/// The assistant's two endpoints on the Authoring API (docs/spec/08-agents.md#a-turn): <c>POST /assistant/turns</c>, a turn
/// streamed as server-sent events, and <c>GET /assistant</c>, whether it is on, its models and the person's budget today.
/// </summary>
internal sealed class AssistantEndpoints : IAroniaEndpoints
{
    public const string TurnsPath = AuthoringEndpoints.BasePath + "/assistant/turns";
    public const string StatePath = AuthoringEndpoints.BasePath + "/assistant";

    public void Map(IEndpointRouteBuilder endpoints)
    {
        var turns = endpoints.MapPost(TurnsPath, (HttpContext context) => AuthoringEndpoints.Run(context, () => TurnAsync(context)));
        var state = endpoints.MapGet(StatePath, (HttpContext context) => AuthoringEndpoints.Run(context, () => StateAsync(context)));
        turns.RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Assistant);
        state.RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Authoring);
        foreach (var endpoint in new IEndpointConventionBuilder[] { turns, state })
        {
            // As the Authoring API's: never a page (09: web hardening).
            endpoint.Finally(e =>
            {
                var next = e.RequestDelegate ?? throw new InvalidOperationException("An assistant endpoint needs its request delegate.");
                e.RequestDelegate = context =>
                {
                    var headers = context.Response.Headers;
                    headers.XContentTypeOptions = "nosniff";
                    headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                    headers["Referrer-Policy"] = "no-referrer";
                    return next(context);
                };
            });
        }
    }

    /// <summary>The person behind a request, if they may use the assistant (any authoring token for the state, a session-bound one for turns).</summary>
    private static async Task<Actor> PersonAsync(HttpContext context, AssistantState assistant, bool session)
    {
        var services = context.RequestServices;
        var actor = await services.GetRequiredService<IAuthoringAuthenticator>().AuthenticateAsync(context).ConfigureAwait(false);
        if (session && (actor.Kind != ActorKind.User || actor.SessionId is null || actor.Agent))
        {
            throw Fail.Refused(RefusedReason.SessionRequired, "The assistant takes turns only for a person signed in to the admin.",
                "Use the admin's session token; agents and other tokens use the Authoring API or MCP directly.");
        }
        if (!actor.HasPermission(Permissions.AssistantUse))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"Using the assistant needs the '{Permissions.AssistantUse}' permission.",
                "Ask an administrator for a role that has it.");
        }
        if (session && await assistant.OffBecauseAsync(context.RequestAborted).ConfigureAwait(false) is { } why)
        {
            throw Fail.Unavailable(UnavailableReason.AssistantOff, $"The assistant is off: {why.Why}", why.Fix);
        }
        return actor;
    }

    private static async Task TurnAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var assistant = services.GetRequiredService<AssistantState>();
        var person = await PersonAsync(context, assistant, session: true).ConfigureAwait(false);
        var body = await AuthoringEndpoints.ReadBodyAsync(context, assistant.Options.MaxRequestBytes).ConfigureAwait(false);
        var request = TurnRequest.Parse(body, assistant.Options);
        var turn = services.GetRequiredService<AssistantTurn>();
        var actor = turn.ActorFor(person);
        if (!await turn.SessionLiveAsync(actor, context.RequestAborted).ConfigureAwait(false))
        {
            throw Fail.Refused(RefusedReason.SessionRequired, "The session has ended.", "Sign in again.");
        }
        var pending = await turn.CheckAsync(request, actor, context.RequestAborted).ConfigureAwait(false);

        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        await response.StartAsync(context.RequestAborted).ConfigureAwait(false);
        var output = response.BodyWriter.AsStream();
        await turn.RunAsync(request, actor, pending, async (name, data) =>
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"event: {name}\ndata: {data.ToJsonString(Json)}\n\n");
            await output.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            await output.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        }, context.RequestAborted).ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions Json = new() { TypeInfoResolver = AssistantJsonContext.Default };

    private static async Task StateAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var assistant = services.GetRequiredService<AssistantState>();
        var person = await PersonAsync(context, assistant, session: false).ConfigureAwait(false);
        var options = assistant.Options;
        var off = await assistant.OffBecauseAsync(context.RequestAborted).ConfigureAwait(false);
        var answer = new JsonObject
        {
            ["on"] = off is null,
            ["off"] = off?.Why,
            ["offCause"] = off?.Cause,
            ["offFix"] = off?.Fix,
            ["models"] = new JsonArray([.. options.ModelNames.Select(n => (JsonNode)JsonValue.Create(n))]),
            ["defaultModel"] = options.DefaultModel,
            ["budget"] = null,
        };
        if (options.DailyBudget is { } daily && person.Kind == ActorKind.User)
        {
            var budget = services.GetRequiredService<AssistantBudget>();
            var used = await budget.UsedAsync(person.Id, context.RequestAborted).ConfigureAwait(false);
            answer["budget"] = new JsonObject
            {
                ["day"] = budget.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["daily"] = daily,
                ["used"] = used,
                ["remaining"] = Math.Max(0, daily - used),
            };
        }
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(answer.ToJsonString(Json), context.RequestAborted).ConfigureAwait(false);
    }
}
