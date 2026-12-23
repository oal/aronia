using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Aronia.Problems;

namespace Aronia.Mcp;

/// <summary>One MCP session: whose it is and whether a request of it runs. Changed under <see cref="McpSessions"/>' lock only.</summary>
internal sealed class McpSession(string person, string user, ClaimsPrincipal principal)
{
    public string Person { get; } = person;

    /// <summary>The user and client that started it (<see cref="ClaimTypes.NameIdentifier"/>), as the SDK compares them.</summary>
    public string User { get; } = user;

    public ClaimsPrincipal Principal { get; } = principal;

    public string? Id { get; set; }

    /// <summary>The requests of it that run now, an open event stream included, as the SDK counts them.</summary>
    public int Running { get; set; }

    /// <summary>When it was last used, as a count of uses.</summary>
    public long LastUsed { get; set; }

    /// <summary>Completes once it has ended to make room for another; null while it goes on.</summary>
    public TaskCompletionSource? Ending { get; set; }
}

/// <summary>
/// The MCP sessions of this process by person (docs/spec/08-agents.md#sessions): each has at most
/// <see cref="AroniaMcpOptions.MaxSessionsPerPerson"/>, over all their clients. One more ends the person's own that was idle
/// longest, never one with a request running and never another person's. The SDK keeps the sessions and ends idle ones by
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
    /// SDK then says that it is gone. An id that isn't the caller's session is the SDK's to answer.
    /// </summary>
    public async Task EnterAsync(HttpContext context, string user)
    {
        var id = context.Request.Headers["Mcp-Session-Id"].ToString();
        Task? ending;
        lock (_gate)
        {
            if (id.Length == 0 || !_byId.TryGetValue(id, out var session) || session.User != user)
            {
                return;
            }
            ending = session.Ending?.Task;
            if (ending is null)
            {
                Use(session);
                context.Items[Item] = session;
            }
        }
        if (ending is not null)
        {
            await ending.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>The request is answered: its session is idle again, or gone if it never started.</summary>
    public void Leave(HttpContext context)
    {
        if (context.Items.Remove(Item, out var value) && value is McpSession session)
        {
            lock (_gate)
            {
                session.Running--;
                session.LastUsed = ++_uses;
                if (session.Id is null)
                {
                    Remove(session);
                }
            }
        }
    }

    /// <summary>
    /// Takes a place for the session the request starts, which the SDK is about to make. At the limit the person's own idle
    /// session used longest ago ends first; with none idle the new one is refused.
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
                oldest = own.Where(s => s is { Running: 0, Ending: null }).MinBy(s => s.LastUsed);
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
                    $"You have {limit} MCP sessions, each with a request running or its event stream open (Aronia:Mcp:MaxSessionsPerPerson).",
                    "Close an assistant you don't use, then connect again.");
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
