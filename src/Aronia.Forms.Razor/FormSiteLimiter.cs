using System.Globalization;
using System.Net;
using Aronia.AspNetCore;
using Aronia.RateLimits;

namespace Aronia.Forms.Razor;

/// <summary>
/// Counts posts to a Razor site against the <c>forms</c> rate-limit policy in process: the visitor's network and
/// prefix from the connection address (after the host's forwarded headers), and the site's shared key. The same
/// limits as the CMS's submit endpoint, without a service token.
/// </summary>
internal sealed class FormSiteLimiter(RateLimiter limiter)
{
    /// <summary>The address of the visitor: the connection's, after forwarded headers were applied.</summary>
    public static IPAddress? VisitorAddress(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var address = context.Connection.RemoteIpAddress;
        return address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
    }

    /// <summary>Counts one post, or refuses it. Loopback in development stays exempt as on every policy.</summary>
    public RateLimitDecision Acquire(HttpContext context, string siteId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(siteId);
        if (!limiter.Enabled)
        {
            return RateLimitDecision.Unlimited;
        }
        var address = VisitorAddress(context);
        var forwarded = context.Request.Headers.ContainsKey("X-Forwarded-For") || context.Request.Headers.ContainsKey("Forwarded");
        if (limiter.IsLoopbackExempt(address, forwarded))
        {
            return RateLimitDecision.Unlimited;
        }
        var shared = "razor:" + siteId;
        var keys = new List<RateLimitKey>();
        if (!limiter.IsExemptNetwork(address))
        {
            keys.Add(RateLimitKey.Actor(shared));
        }
        keys.AddRange(FormRateLimit.VisitorKeys(address, shared));
        return limiter.TryAcquire(RateLimitPolicies.Forms, keys);
    }

    /// <summary>
    /// Counts a plain post against the <c>query</c> policy as a page view is, once the <c>forms</c> policy has
    /// refused it: if the page may still be read, the body is read and the page drawn again with 429.
    /// </summary>
    public RateLimitDecision AcquirePage(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!limiter.Enabled)
        {
            return RateLimitDecision.Unlimited;
        }
        var address = VisitorAddress(context);
        var forwarded = context.Request.Headers.ContainsKey("X-Forwarded-For") || context.Request.Headers.ContainsKey("Forwarded");
        var loopbackExempt = limiter.IsLoopbackExempt(address, forwarded);
        if (loopbackExempt || limiter.IsExemptNetwork(address))
        {
            return RateLimitDecision.Unlimited;
        }
        return limiter.TryAcquire(RateLimitPolicies.Query, RateLimiting.Networks(context));
    }

    public static string? RetryAfter(RateLimitDecision decision) =>
        decision.RetryAfterSeconds > 0 ? decision.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture) : null;
}
