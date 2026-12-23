using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Aronia.Content;
using Aronia.Json;
using Aronia.Statistics;

namespace Aronia.Razor;

/// <summary>
/// The site's side of the statistics module (docs/spec/07-frontend.md#statistics, docs/plans/statistics.md): takes what the
/// browser counted at <see cref="CollectPath"/> and sees which pages bots fetch. What <c>createCollector</c> in
/// <c>@aronia-cms/client/collector</c> does, with the counts handed over in process.
/// </summary>
internal static partial class StatisticsRoutes
{
    public const string CollectPath = "/__aronia/collect";

    public static EmbeddedScript Script { get; } = new("statistics.js", "/__aronia/statistics.js");

    /// <summary>What takes the host's counts; null when it counts nothing.</summary>
    public static IStatisticsCollector? Collector(IServiceProvider services) => services.GetService<IStatisticsCollector>();

    /// <summary>
    /// Takes one event from a browser on one of the site's own pages. Answers <c>204</c> for one it drops on purpose too: the browser
    /// never learns which.
    /// </summary>
    public static async Task CollectAsync(HttpContext context)
    {
        var (request, response) = (context.Request, context.Response);
        response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "POST";
            return;
        }
        if (!IsSameOrigin(request))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        var buffer = new byte[StatisticsEventJson.MaxBrowserBytes + 1];
        var length = request.ContentLength > StatisticsEventJson.MaxBrowserBytes ? buffer.Length
            : await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, context.RequestAborted).ConfigureAwait(false);
        if (length > StatisticsEventJson.MaxBrowserBytes)
        {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        StatisticsEvent? read = null;
        try
        {
            read = StatisticsEventJson.Read(RequestJson.Parse(buffer.AsSpan(0, length)), browser: true, out _);
        }
        catch (JsonException)
        {
        }
        if (read is null)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!KnownBots.LooksAutomated(request.Headers.UserAgent) && SitePages.UrlOf(request) is { } url && Collector(context.RequestServices) is { } collector)
        {
            var (site, preview) = await context.RequestServices.GetRequiredService<SitePages>().SiteOfAsync(context).ConfigureAwait(false);
            if (!preview)
            {
                collector.Add(read with { Site = site, Host = HostOf(url) });
            }
        }
        response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// Counts a bot's request for a page, from what it was answered: the page at 200 and 304, the path at the site's 404. Returns at once
    /// for a person's.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A page is never lost because it couldn't be counted.")]
    public static void Answered(HttpContext context, SiteRequest site, bool known)
    {
        try
        {
            var request = context.Request;
            var userAgent = request.Headers.UserAgent.ToString();
            if (!KnownBots.LooksAutomated(userAgent) || !HttpMethods.IsGet(request.Method) || site.Preview is not null || Collector(context.RequestServices) is not { } collector
                || Prefetch().IsMatch($"{request.Headers["Sec-Purpose"]} {request.Headers["Purpose"]}") || SitePages.UrlOf(request) is not { } url)
            {
                return;
            }
            var html = context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true;
            var fetch = new StatisticsEvent { Type = StatisticsEventType.Fetch, Site = known ? site.Site.Scope.Site.Id : null, Host = HostOf(url), UserAgent = userAgent };
            (Guid Entry, string Locale)? page = site.Kept is { } kept ? (kept.Entry, kept.Locale)
                : site is { Page: { } shown, PageEndpoint: null } ? (shown.Page.Id, shown.Page.Locale) : null;
            switch (context.Response.StatusCode)
            {
                case StatusCodes.Status200OK when html && page is not null:
                case StatusCodes.Status304NotModified when page is not null:
                    collector.Add(fetch with { Entry = page.Value.Entry, Locale = page.Value.Locale });
                    break;
                case StatusCodes.Status404NotFound when html && url.AbsolutePath.Length <= StatisticsEventJson.MaxPath:
                    collector.Add(fetch with { Path = url.AbsolutePath });
                    break;
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Whether a post comes from the site's own pages: the browser says so, or names an origin on the request's own host.</summary>
    private static bool IsSameOrigin(HttpRequest request) =>
        request.Headers.TryGetValue("Sec-Fetch-Site", out var from) ? from == "same-origin"
        : RequestUrl.TryParse(request.Headers.Origin, out var origin) && origin.Scheme is "http" or "https" && SitePages.UrlOf(request) is { } url && HostOf(origin) == HostOf(url);

    /// <summary>A host name in ASCII, with its port when that isn't the scheme's own.</summary>
    private static string HostOf(Uri url) => url.IsDefaultPort ? url.IdnHost : $"{url.IdnHost}:{url.Port}";

    [GeneratedRegex(@"\bprefetch\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Prefetch();
}
