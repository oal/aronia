using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Aronia.Problems;

namespace Aronia.AspNetCore;

/// <summary>
/// What routing answers with an empty body under the Authoring and Query APIs, answered as a problem instead
/// (docs/spec/06-api.md#errors): a path neither API has (404, <c>not_found</c>/<c>endpoint</c>) and a path that exists for
/// other methods (405 with routing's <c>Allow</c>, <c>usage</c>/<c>methodNotAllowed</c>). A startup filter's middleware, so
/// it sees the response after routing, and writes only where nothing else did (an endpoint's own 404 problem stays).
/// Kestrel's own refusals (414 for a request line over its limit, 431 for headers) happen before the app runs and
/// stay empty.
/// </summary>
internal sealed class ApiFallbackProblems : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            await nextMiddleware(context).ConfigureAwait(false);
            var response = context.Response;
            if (response.StatusCode is not (StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed) || response.HasStarted ||
                response.ContentLength is not null || !string.IsNullOrEmpty(response.ContentType) || !UnderApi(context.Request.Path))
            {
                return;
            }
            var headers = response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            headers["Referrer-Policy"] = "no-referrer";
            var problem = response.StatusCode == StatusCodes.Status405MethodNotAllowed
                ? Fail.Usage(UsageReason.MethodNotAllowed,
                    $"{context.Request.Method} isn't allowed on {context.Request.Path}" + (headers.Allow.Count > 0 ? $"; it takes {headers.Allow}." : "."),
                    "Use a method the Allow header lists.").Problem with { Status = StatusCodes.Status405MethodNotAllowed }
                : Fail.NotFound(NotFoundReason.Endpoint, $"There is no endpoint at {context.Request.Path}.",
                    "Check the path against the API's OpenAPI document (GET openapi.json under its base path).").Problem;
            await ProblemWriter.WriteAsync(context, problem).ConfigureAwait(false);
        });
        next(app);
    };

    private static bool UnderApi(PathString path) =>
        path.StartsWithSegments(RenderedSite.Path + QueryEndpoints.BasePath, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments(AuthoringEndpoints.BasePath, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments(QueryEndpoints.BasePath, StringComparison.OrdinalIgnoreCase);
}
