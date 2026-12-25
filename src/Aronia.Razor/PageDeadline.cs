using Microsoft.AspNetCore.Http;

namespace Aronia.Razor;

/// <summary>
/// A page view that ran out of its time limit (<see cref="RazorSiteOptions.PageTimeout"/>). The visitor gets the site's
/// error page with status 503 and <c>Retry-After: 1</c>, never kept by a cache.
/// </summary>
public sealed class PageTimeoutException : TimeoutException
{
    /// <summary>The page view ran out of its time limit.</summary>
    /// <param name="limit">The limit that ran out.</param>
    /// <param name="innerException">What was waiting when it ran out.</param>
    public PageTimeoutException(TimeSpan limit, Exception? innerException = null)
        : base($"The page didn't finish within {limit.TotalMilliseconds:0} ms.", innerException)
    {
        Limit = limit;
    }

    /// <summary>The limit that ran out.</summary>
    public TimeSpan Limit { get; }
}

/// <summary>
/// One page view's time limit (docs/spec/07-frontend.md#the-razor-front-end-m19): from the request to its answer, every
/// read the page makes shares its token. A read that starts after it fails at once instead of starting, and a read still
/// waiting is given up on it; what the read started goes on without the visitor.
/// </summary>
internal sealed class PageDeadline : IDisposable
{
    private readonly HttpContext _context;
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _requestAborted;

    private PageDeadline(HttpContext context, CancellationTokenSource source, TimeSpan limit)
    {
        _context = context;
        _source = source;
        _requestAborted = context.RequestAborted;
        Limit = limit;
    }

    /// <summary>The limit this page view runs under.</summary>
    public TimeSpan Limit { get; }

    /// <summary>The token every read of the page takes: cancelled when the visitor leaves or the limit runs out.</summary>
    public CancellationToken Token => _source.Token;

    /// <summary>Whether the limit has run out (the visitor's leaving is not it).</summary>
    public bool Expired => !_requestAborted.IsCancellationRequested && _source.IsCancellationRequested;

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
    /// less (the limit is off). <c>Owned</c> says whether this call started it and so disposes it.
    /// </summary>
    public static (PageDeadline? Deadline, bool Owned) Start(HttpContext context, TimeSpan limit)
    {
        if (Current(context) is { } existing)
        {
            return (existing, false);
        }
        if (limit <= TimeSpan.Zero)
        {
            return (null, false);
        }
        var source = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        source.CancelAfter(limit);
        var deadline = new PageDeadline(context, source, limit);
        context.Items[typeof(PageDeadline)] = deadline;
        return (deadline, true);
    }

    public void Dispose()
    {
        if (ReferenceEquals(_context.Items[typeof(PageDeadline)], this))
        {
            _context.Items.Remove(typeof(PageDeadline));
        }
        _source.Dispose();
    }
}
