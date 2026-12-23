using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Aronia.Problems;

namespace Aronia.Mcp;

/// <summary>One MCP session: whose it is and what of it runs. Changed under <see cref="McpSessions"/>' lock only.</summary>
internal sealed class McpSession(string person, string user, ClaimsPrincipal principal)
{
    public string Person { get; } = person;

    /// <summary>The user and client that started it (<see cref="ClaimTypes.NameIdentifier"/>), as the SDK compares them.</summary>
    public string User { get; } = user;

    public ClaimsPrincipal Principal { get; } = principal;

    public string? Id { get; set; }

    /// <summary>
    /// The requests and tool calls of it that run now. A call goes on, and may wait for the person's answer, after its request's
    /// connection is lost, so it counts by itself too.
    /// </summary>
    public int Running { get; set; }

    /// <summary>Its open event streams (<c>GET</c>): they say that a client was there, not that it still is.</summary>
    public int Streams { get; set; }

    /// <summary>When it was last used, as a count of uses; a stream counts when it opens.</summary>
    public long LastUsed { get; set; }

    /// <summary>Completes once it has ended to make room for another; null while it goes on.</summary>
    public TaskCompletionSource? Ending { get; set; }
}

/// <summary>
/// The MCP sessions of this process by person (docs/spec/08-agents.md#sessions): each has at most
/// <see cref="AroniaMcpOptions.MaxSessionsPerPerson"/>, over all their clients. One more ends the person's own that was idle
/// longest, else the one used longest ago that has only an event stream open; never one with a request or a tool call running,
/// and never another person's. The SDK keeps the sessions and ends idle ones by
/// itself; one that is ended here goes as a client's own <c>DELETE</c> does, so its id is then answered 404.
/// </summary>
internal sealed class McpSessions(IOptions<AroniaMcpOptions> options)
{
    private const string Item = "aronia.mcp.session";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, McpSession> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<McpSession>> _byPerson = new(StringComparer.Ordinal);
    private long _uses;

    /// <summary>The SDK's own handler of <c>DELETE</c>, set when the endpoints are built.</summary>
    public RequestDelegate? Delete { get; set; }

    /// <summary>
    /// Counts a request of a session as running, until <see cref="Leave"/>. A session that is being ended is waited for, so the
    /// SDK then says that it is gone. False for an id that isn't the caller's session, which is the SDK's to answer.
    /// </summary>
    public async Task<bool> EnterAsync(HttpContext context, string user)
    {
        var id = context.Request.Headers["Mcp-Session-Id"].ToString();
        Task? ending;
        lock (_gate)
        {
            if (id.Length == 0 || !_byId.TryGetValue(id, out var session) || session.User != user)
            {
                return false;
            }
            ending = session.Ending?.Task;
            if (ending is null)
            {
                if (HttpMethods.IsGet(context.Request.Method))
                {
                    session.Streams++;
                    session.LastUsed = ++_uses;
                }
                else
                {
                    Use(session);
                }
                context.Items[Item] = session;
                return true;
            }
        }
        await ending.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        return false;
    }

    /// <summary>The requests and tool calls of a session that run now (for tests); null when there is no such session.</summary>
    public int? RunningOf(string id)
    {
        lock (_gate)
        {
            return _byId.GetValueOrDefault(id)?.Running;
        }
    }

    /// <summary>Counts a tool call of a session as running until it is done, whatever becomes of its request.</summary>
    public async ValueTask<T> CallAsync<T>(string? id, Func<ValueTask<T>> call)
    {
        McpSession? session;
        lock (_gate)
        {
            if (id is not null && _byId.TryGetValue(id, out session))
            {
                Use(session);
            }
            else
            {
                session = null;
            }
        }
        try
        {
            return await call().ConfigureAwait(false);
        }
        finally
        {
            if (session is not null)
            {
                lock (_gate)
                {
                    Done(session);
                }
            }
        }
    }

    /// <summary>The request is answered: its session is idle again, or gone if it never started.</summary>
    public void Leave(HttpContext context)
    {
        if (context.Items.Remove(Item, out var value) && value is McpSession session)
        {
            lock (_gate)
            {
                if (HttpMethods.IsGet(context.Request.Method))
                {
                    // Not a use: a stream often closes because its client has been gone for a while.
                    session.Streams--;
                }
                else
                {
                    Done(session);
                }
                if (session.Id is null)
                {
                    Remove(session);
                }
            }
        }
    }

    /// <summary>
    /// Takes a place for the session the request starts, which the SDK is about to make. At the limit the person's own idle
    /// session used longest ago ends first, then the one with only an event stream open; with a request running in each the new
    /// one is refused.
    /// </summary>
    public async Task StartAsync(HttpContext context, string person, string user)
    {
        var limit = options.Value.MaxSessionsPerPerson;
        while (true)
        {
            McpSession? oldest;
            Task? ending = null;
            lock (_gate)
            {
                var own = _byPerson.TryGetValue(person, out var list) ? list : _byPerson[person] = [];
                if (own.Count < limit)
                {
                    var session = new McpSession(person, user, context.User);
                    Use(session);
                    own.Add(session);
                    context.Items[Item] = session;
                    return;
                }
                oldest = own.Where(s => s is { Running: 0, Ending: null }).MinBy(s => (s.Streams > 0, s.LastUsed));
                if (oldest is not null)
                {
                    oldest.Ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                else
                {
                    ending = own.Find(s => s.Ending is not null)?.Ending!.Task;
                }
            }
            if (oldest is not null)
            {
                await EndAsync(context, oldest).ConfigureAwait(false);
            }
            else if (ending is not null)
            {
                await ending.WaitAsync(context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                throw Fail.RateLimited(RateLimitedReason.TooManySessions,
                    $"You have {limit} MCP sessions, each with a request running (Aronia:Mcp:MaxSessionsPerPerson).",
                    "Wait for one to finish or answer what it asks, then connect again.");
            }
        }
    }

    /// <summary>Runs the session the request started for as long as the SDK keeps it.</summary>
    public Task RunAsync(HttpContext context, McpServer server, CancellationToken closed)
    {
        // The request ends long before the session does: nothing below may hold on to its context.
        var session = context.Items[Item] as McpSession;
        if (session is not null && server.SessionId is { } id)
        {
            lock (_gate)
            {
                session.Id = id;
                _byId[id] = session;
            }
        }
        return RunAsync(session, server, closed);
    }

    private async Task RunAsync(McpSession? session, McpServer server, CancellationToken closed)
    {
        try
        {
            await server.RunAsync(closed).ConfigureAwait(false);
        }
        finally
        {
            if (session is not null)
            {
                lock (_gate)
                {
                    Remove(session);
                }
            }
        }
    }

    /// <summary>Ends a session through the SDK's <c>DELETE</c>, as the user and client that started it.</summary>
    private async Task EndAsync(HttpContext context, McpSession session)
    {
        try
        {
            var request = new DefaultHttpContext { RequestServices = context.RequestServices, User = session.Principal };
            request.Request.Method = HttpMethods.Delete;
            request.Request.Headers["Mcp-Session-Id"] = session.Id;
            await Delete!(request).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                Remove(session);
            }
            session.Ending!.SetResult();
        }
    }

    private void Use(McpSession session)
    {
        session.Running++;
        session.LastUsed = ++_uses;
    }

    private void Done(McpSession session)
    {
        session.Running--;
        session.LastUsed = ++_uses;
    }

    private void Remove(McpSession session)
    {
        if (session.Id is { } id)
        {
            _byId.Remove(id);
        }
        if (_byPerson.TryGetValue(session.Person, out var own) && own.Remove(session) && own.Count == 0)
        {
            _byPerson.Remove(session.Person);
        }
    }
}
