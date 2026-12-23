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
        var body = await AuthoringEndpoints.ReadBodyAsync(context, new AuthoringEndpoints.BodyLimit(assistant.Options.MaxRequestBytes, "Aronia:Assistant:MaxRequestBytes")).ConfigureAwait(false);
        // The body can take its time: the turn is the person's as they may act now that it is here.
        person = await PersonAsync(context, assistant, session: true).ConfigureAwait(false);
        var request = TurnRequest.Parse(body, assistant.Options);
        var turn = services.GetRequiredService<AssistantTurn>();
        var actor = turn.ActorFor(person);
        if (!await turn.SessionLiveAsync(actor, context.RequestAborted).ConfigureAwait(false))
        {
            throw Fail.Refused(RefusedReason.SessionRequired, "The session has ended.", "Sign in again.");
        }
        // One turn per person: taken before anything is read that another turn could be changing (the budget, a confirmation).
        await using var lease = await turn.TakeAsync(actor, context.RequestAborted).ConfigureAwait(false);
        var pending = await turn.CheckAsync(request, actor, context.RequestAborted).ConfigureAwait(false);

        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        await response.StartAsync(context.RequestAborted).ConfigureAwait(false);
        await using var stream = new TurnStream(response.BodyWriter.AsStream(), assistant.Options.KeepAlive, context.RequestAborted);
        await turn.RunAsync(request, actor, pending, lease, stream.SendAsync, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// A turn's events to the browser, with a comment line whenever the stream was silent for a while (a model thinking, a
    /// slow tool), as the preview stream sends: proxies and browsers drop a connection nothing arrives on.
    /// </summary>
    private sealed class TurnStream : IAsyncDisposable
    {
        private readonly Stream _output;
        private readonly CancellationToken _aborted;
        private readonly CancellationTokenSource _ended;
        private readonly SemaphoreSlim _writing = new(1, 1);
        private readonly Task _keepingAlive;
        private long _wrote = System.Diagnostics.Stopwatch.GetTimestamp();

        public TurnStream(Stream output, TimeSpan keepAlive, CancellationToken aborted)
        {
            _output = output;
            _aborted = aborted;
            _ended = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            _keepingAlive = KeepAliveAsync(keepAlive);
        }

        public Task SendAsync(string name, JsonObject data) => WriteAsync($"event: {name}\ndata: {data.ToJsonString(Json)}\n\n", _aborted);

        private async Task WriteAsync(string text, CancellationToken ct)
        {
            await _writing.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), _aborted).ConfigureAwait(false);
                await _output.FlushAsync(_aborted).ConfigureAwait(false);
                Volatile.Write(ref _wrote, System.Diagnostics.Stopwatch.GetTimestamp());
            }
            finally
            {
                _writing.Release();
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A stream that can't be written to fails the turn's own next event.")]
        private async Task KeepAliveAsync(TimeSpan interval)
        {
            try
            {
                while (true)
                {
                    var left = interval - System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref _wrote));
                    if (left > TimeSpan.Zero)
                    {
                        await Task.Delay(left + TimeSpan.FromMilliseconds(1), _ended.Token).ConfigureAwait(false);
                        continue;
                    }
                    await WriteAsync(": keep-alive\n\n", _ended.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // The turn ended, or the browser went away.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _ended.CancelAsync().ConfigureAwait(false);
            await _keepingAlive.ConfigureAwait(false);
            _ended.Dispose();
            _writing.Dispose();
        }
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
