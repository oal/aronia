namespace Aronia.Reading;

/// <summary>
/// A read that ran out of its time limit: a page view's (<c>RazorSiteOptions.PageTimeout</c>) or a reader's own
/// cancellation token. It derives from <see cref="TimeoutException"/>, not from <see cref="OperationCanceledException"/>,
/// so Blazor does not take it for a cancelled component and
/// a template, layout or component can tell it apart.
/// </summary>
public sealed class PageTimeoutException : TimeoutException
{
    /// <summary>The read ran out of its time limit.</summary>
    /// <param name="limit">The limit that ran out; <see cref="TimeSpan.Zero"/> when it isn't known.</param>
    /// <param name="innerException">What was waiting when it ran out.</param>
    public PageTimeoutException(TimeSpan limit, Exception? innerException = null)
        : base(limit > TimeSpan.Zero ? $"The page didn't finish within {limit.TotalMilliseconds:0} ms." : "The read didn't finish before the page's time limit.", innerException)
    {
        Limit = limit;
    }

    /// <summary>The limit that ran out, or <see cref="TimeSpan.Zero"/> when it isn't known.</summary>
    public TimeSpan Limit { get; }
}
