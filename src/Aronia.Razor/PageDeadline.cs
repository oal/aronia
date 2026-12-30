using Microsoft.AspNetCore.Http;

namespace Aronia.Razor;

/// <summary>
/// One page view's time limit (docs/spec/07-frontend.md#the-razor-front-end-m19): from the request to its answer, every
/// read the page makes shares it. A read that starts after it fails at once instead of starting, and a read still
/// waiting is given up on it; what the read started goes on without the visitor.
/// </summary>
internal sealed class PageDeadline : IDisposable
{
    private readonly HttpContext _context;
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _requestAborted;

    private PageDeadline(HttpContext context, CancellationTokenSource deadline, TimeSpan limit)
    {
        _context = context;
        _deadline = deadline;
        _source = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, deadline.Token);
        _requestAborted = context.RequestAborted;
        Limit = limit;
    }

    /// <summary>The limit this page view runs under.</summary>
    public TimeSpan Limit { get; }

    /// <summary>
    /// The token for waiting on the page's own reads: cancelled when the visitor leaves or the limit runs out. Razor's
    /// initialisation and component rendering use it, and <see cref="SiteRequest.CancellationToken"/> gives it to
    /// the app.
    /// </summary>
    public CancellationToken Token => _source.Token;

    /// <summary>
    /// The token that is cancelled by the limit alone, never by the visitor leaving: what a <c>SiteReader</c> is given,
    /// so a read that stops because of it can throw a <see cref="Aronia.Reading.PageTimeoutException"/> instead of a
    /// cancellation Blazor would ignore.
    /// </summary>
    public CancellationToken Deadline => _deadline.Token;

    /// <summary>Whether the limit has run out (the visitor's leaving is not it).</summary>
    public bool Expired => _deadline.IsCancellationRequested;

    /// <summary>Whether the visitor left before the answer.</summary>
    public bool RequestLeft => _requestAborted.IsCancellationRequested;

    /// <summary>The request's page deadline, or null when no page view started one.</summary>
    public static PageDeadline? Current(HttpContext context) => context.Items[typeof(PageDeadline)] as PageDeadline;

    /// <summary>
    /// Waits for a read until <paramref name="token"/> is cancelled, then throws that cancellation at once, without
    /// waiting for the read (what it started goes on in the background).
    /// </summary>
    public static async Task<T> Within<T>(Task<T> task, CancellationToken token)
    {
        if (!token.CanBeCanceled)
        {
            return await task.ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (task.IsCompletedSuccessfully)
        {
            return task.Result;
        }
        try
        {
            return await task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !task.IsCompleted)
        {
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>
    /// The request's page deadline, starting it now if there isn't one yet: null when <paramref name="limit"/> is zero or
    /// less (the limit is off). <c>Owned</c> says whether this call started it and so disposes it. <paramref name="clock"/>
    /// is the host's time provider, so a test can decide when the limit runs out.
    /// </summary>
    public static (PageDeadline? Deadline, bool Owned) Start(HttpContext context, TimeSpan limit, TimeProvider clock)
    {
        if (Current(context) is { } existing)
        {
            return (existing, false);
        }
        if (limit <= TimeSpan.Zero)
        {
            return (null, false);
        }
        // Timers take at most about 49.7 days (uint.MaxValue - 1 milliseconds); a longer limit is capped to that.
        var capped = limit > TimeSpan.FromMilliseconds(uint.MaxValue - 1) ? TimeSpan.FromMilliseconds(uint.MaxValue - 1) : limit;
        var deadline = new CancellationTokenSource(capped, clock);
        var page = new PageDeadline(context, deadline, capped);
        context.Items[typeof(PageDeadline)] = page;
        return (page, true);
    }

    public void Dispose()
    {
        if (ReferenceEquals(_context.Items[typeof(PageDeadline)], this))
        {
            _context.Items.Remove(typeof(PageDeadline));
        }
        _source.Dispose();
        _deadline.Dispose();
    }
}
