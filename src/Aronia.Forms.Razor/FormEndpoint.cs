using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Aronia.AspNetCore;
using Aronia.Forms;
using Aronia.Hosting;
using Aronia.Problems;
using Aronia.RateLimits;
using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>
/// <c>POST /__aronia/form</c>: takes a form posted by one of the site's pages, sends it to <see cref="FormSubmissions"/>
/// in process or forwards it from a site-only host to the CMS, and answers a fetch with JSON or a plain form post with
/// a 303 or the page again. Nothing of the answers is ever logged or put in an exception.
/// </summary>
internal static partial class FormEndpoint
{
    private const string NoStore = "no-store";

    public static async Task SubmitAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = NoStore;
        SiteHeaders.Write(response.Headers, html: false, policy: null, frameAncestors: [], admin: null);
        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "POST";
            return;
        }
        var json = IsJson(request);
        try
        {
            await HandleAsync(context, json).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The visitor left.
        }
        catch (Exception ex)
        {
            // Only the type is logged: an exception's message could hold a value.
            var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Aronia.Forms.Razor");
            if (logger is not null)
            {
                Failed(logger, ex.GetType().Name);
            }
            if (!response.HasStarted)
            {
                response.Headers.CacheControl = NoStore;
                await WriteRetryAsync(context, json, StatusCodes.Status503ServiceUnavailable, message: null).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Whether the post is a fetch sending JSON, which gets a JSON answer, rather than a plain form post.</summary>
    private static bool IsJson(HttpRequest request) =>
        MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
        && type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);

    private static async Task HandleAsync(HttpContext context, bool json)
    {
        var request = context.Request;
        if (SitePages.UrlOf(request) is not { } url || !PreviewRules.IsSameOriginPost(url, SitePages.Header(request)))
        {
            await WriteErrorAsync(context, json, StatusCodes.Status403Forbidden).ConfigureAwait(false);
            return;
        }
        var services = context.RequestServices;
        var pages = services.GetRequiredService<SitePages>();
        var siteOnly = services.GetRequiredService<AroniaHostSettings>().Value.SiteOnly;
        var limited = false;
        if (siteOnly)
        {
            // A site-only host has its own limit on every form post, plain or JSON, before the body is read.
            var pageDecision = services.GetRequiredService<FormSiteLimiter>().AcquirePage(context);
            RateLimiting.WriteHeaders(context.Response, pageDecision);
            if (!pageDecision.Allowed)
            {
                if (FormSiteLimiter.RetryAfter(pageDecision) is { } wait)
                {
                    context.Response.Headers.RetryAfter = wait;
                }
                if (json)
                {
                    await WriteRetryAsync(context, true, StatusCodes.Status429TooManyRequests, message: null).ConfigureAwait(false);
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                }
                return;
            }
        }
        else
        {
            // The limit is taken after the origin check and before the body is read, as the CMS endpoint does.
            var early = await pages.LocateAsync(context, "/").ConfigureAwait(false);
            if (early is not { } where)
            {
                await WriteErrorAsync(context, json, StatusCodes.Status404NotFound).ConfigureAwait(false);
                return;
            }
            var limiter = services.GetRequiredService<FormSiteLimiter>();
            var decision = limiter.Acquire(context, where.Site);
            RateLimiting.WriteHeaders(context.Response, decision);
            if (!decision.Allowed)
            {
                if (FormSiteLimiter.RetryAfter(decision) is { } retry)
                {
                    context.Response.Headers.RetryAfter = retry;
                }
                if (json)
                {
                    // The visitor's language isn't known before the body is read: the script has the right text.
                    await WriteRetryAsync(context, true, StatusCodes.Status429TooManyRequests, message: null).ConfigureAwait(false);
                    return;
                }
                // A plain post is treated as a page view for the query policy: if it may still read a page, the body
                // is read (within 256 KiB) and the page is drawn again with 429 and the answers kept.
                if (!limiter.AcquirePage(context).Allowed)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }
                limited = true;
            }
        }
        FormSubmissionBody body;
        try
        {
            body = await FormSubmissionBodies.ReadAsync(request, forms: true, requireSite: false, requireId: false, context.RequestAborted).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            if (limited)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            var status = ex.Problem.Status is >= 400 and < 500 ? ex.Problem.Status : StatusCodes.Status400BadRequest;
            await WriteErrorAsync(context, json, status).ConfigureAwait(false);
            return;
        }
        if (!PreviewRules.IsLocalPath(body.Page))
        {
            if (limited)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            await WriteErrorAsync(context, json, StatusCodes.Status400BadRequest).ConfigureAwait(false);
            return;
        }
        var located = await pages.LocateAsync(context, body.Page, body.Locale).ConfigureAwait(false);
        if (located is not { } place)
        {
            if (limited)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            await WriteErrorAsync(context, json, StatusCodes.Status404NotFound).ConfigureAwait(false);
            return;
        }
        var (site, locale, preview) = place;
        // Only the preview the site resolved for this post is sent on: a stale or other site's cookie is not.
        var previewToken = body.PreviewToken ?? preview?.Token;
        var id = body.Id ?? Guid.CreateVersion7();
        var options = services.GetRequiredService<RazorSiteOptions>();
        var visitorGroups = previewToken is null && options.VisitorGroups is { } groups ? await groups(context).ConfigureAwait(false) : null;
        var visitorAddress = FormSiteLimiter.VisitorAddress(context)?.ToString();
        var sent = body with { Id = id, Locale = locale, PreviewToken = previewToken };
        var outcome = limited ? new FormOutcome(FormOutcomeKind.TooMany)
            : await SendAsync(context, sent, site, visitorGroups, visitorAddress, siteOnly).ConfigureAwait(false);
        await AnswerAsync(context, sent, outcome, json).ConfigureAwait(false);
    }

    private static async Task<FormOutcome> SendAsync(HttpContext context, FormSubmissionBody body, string site,
        IReadOnlyCollection<string>? visitorGroups, string? visitorAddress, bool siteOnly)
    {
        var services = context.RequestServices;
        if (siteOnly)
        {
            var forwarder = services.GetRequiredService<FormForwarder>();
            return await forwarder.ForwardAsync(body, site, visitorGroups, visitorAddress, context.RequestAborted).ConfigureAwait(false);
        }
        var submissions = services.GetRequiredService<FormSubmissions>();
        try
        {
            var result = await submissions.SubmitAsync(new FormSubmissionRequest
            {
                Id = body.Id!.Value,
                Form = body.Form,
                Site = site,
                Locale = body.Locale,
                Page = body.Page,
                Answers = body.Answers,
                Hidden = body.Hidden,
                PreviewToken = body.PreviewToken,
                VisitorGroups = visitorGroups,
                VisitorAddress = visitorAddress,
            }, context.RequestAborted).ConfigureAwait(false);
            return result.Status switch
            {
                FormSubmissionStatus.Sent => new FormOutcome(FormOutcomeKind.Sent, result.SuccessMessage, result.SuccessPage),
                FormSubmissionStatus.Problems => new FormOutcome(FormOutcomeKind.Problems, Problems: result.Problems),
                _ => new FormOutcome(FormOutcomeKind.Unavailable),
            };
        }
        catch (ProblemException ex)
        {
            return ex.Problem.Status switch
            {
                429 => new FormOutcome(FormOutcomeKind.TooMany, RetryAfter: ex.Problem.Extensions?["retryAfter"]?.ToString()),
                413 => new FormOutcome(FormOutcomeKind.TooLarge),
                400 => new FormOutcome(FormOutcomeKind.Malformed),
                _ => new FormOutcome(FormOutcomeKind.CmsUnavailable),
            };
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Aronia.Forms.Razor");
            if (logger is not null)
            {
                Failed(logger, ex.GetType().Name);
            }
            return new FormOutcome(FormOutcomeKind.CmsUnavailable);
        }
    }

    private static async Task AnswerAsync(HttpContext context, FormSubmissionBody body, FormOutcome outcome, bool json)
    {
        var response = context.Response;
        response.Headers.CacheControl = NoStore;
        var messages = context.RequestServices.GetRequiredService<FormMessagesRegistry>().For(body.Locale);
        if (outcome.RetryAfter is { Length: > 0 } retry)
        {
            response.Headers.RetryAfter = retry;
        }
        if (outcome.Headers is not null)
        {
            foreach (var (name, value) in outcome.Headers)
            {
                response.Headers[name] = value;
            }
        }
        var state = context.RequestServices.GetRequiredService<FormPostState>();
        var pages = context.RequestServices.GetRequiredService<SitePages>();
        switch (outcome.Kind)
        {
            case FormOutcomeKind.Sent:
                if (json)
                {
                    await WriteJsonAsync(context, StatusCodes.Status200OK, writer =>
                    {
                        writer.WriteString("status", "sent");
                        writer.WriteString("successMessage", outcome.SuccessMessage ?? messages.Sent);
                        // A successPage that isn't a same-site path is not sent on, as on a plain post.
                        if (outcome.SuccessPage is { } successPage && PreviewRules.IsLocalPath(successPage))
                        {
                            writer.WriteString("successPage", successPage);
                        }
                        else
                        {
                            writer.WriteNull("successPage");
                        }
                    }).ConfigureAwait(false);
                    return;
                }
                if (outcome.SuccessPage is { } page && PreviewRules.IsLocalPath(page))
                {
                    response.StatusCode = StatusCodes.Status303SeeOther;
                    response.Headers.Location = PreviewRules.Ascii(page);
                    return;
                }
                response.Headers.Append("Set-Cookie", FormSentCookie.Header(body.Form, body.Instance ?? "", context.Request.IsHttps));
                response.StatusCode = StatusCodes.Status303SeeOther;
                // A fresh value makes a new address for each post, so no cache in front serves the empty form there.
                response.Headers.Location = PreviewRules.Ascii(PreviewRules.WithParameter(body.Page, FormSentQuery.Name, FormSentQuery.Value()));
                return;
            case FormOutcomeKind.Problems:
                if (json)
                {
                    await WriteJsonAsync(context, StatusCodes.Status422UnprocessableEntity, writer =>
                    {
                        writer.WriteString("status", "problems");
                        writer.WriteStartObject("problems");
                        foreach (var (key, message) in (outcome.Problems ?? new Dictionary<string, string>()).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                        {
                            writer.WriteString(key, message);
                        }
                        writer.WriteEndObject();
                    }).ConfigureAwait(false);
                    return;
                }
                state.Set(body.Form, body.Instance, body.Answers, outcome.Problems ?? new Dictionary<string, string>(), notice: false);
                await RenderAgainAsync(context, pages, body, StatusCodes.Status422UnprocessableEntity).ConfigureAwait(false);
                return;
            case FormOutcomeKind.TooMany:
                if (json)
                {
                    await WriteRetryAsync(context, true, StatusCodes.Status429TooManyRequests, messages.TryAgain).ConfigureAwait(false);
                    return;
                }
                state.Set(body.Form, body.Instance, body.Answers, new Dictionary<string, string>(), notice: true);
                await RenderAgainAsync(context, pages, body, StatusCodes.Status429TooManyRequests).ConfigureAwait(false);
                return;
            case FormOutcomeKind.CmsUnavailable:
                if (json)
                {
                    await WriteRetryAsync(context, true, StatusCodes.Status503ServiceUnavailable, messages.TryAgain).ConfigureAwait(false);
                    return;
                }
                state.Set(body.Form, body.Instance, body.Answers, new Dictionary<string, string>(), notice: true);
                await RenderAgainAsync(context, pages, body, StatusCodes.Status503ServiceUnavailable).ConfigureAwait(false);
                return;
            case FormOutcomeKind.Unavailable:
                if (json)
                {
                    await WriteJsonAsync(context, StatusCodes.Status404NotFound, writer => writer.WriteString("status", "unavailable")).ConfigureAwait(false);
                    return;
                }
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            case FormOutcomeKind.TooLarge:
                await WriteErrorAsync(context, json, StatusCodes.Status413PayloadTooLarge).ConfigureAwait(false);
                return;
            default:
                await WriteErrorAsync(context, json, StatusCodes.Status400BadRequest).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// Renders the posted page again with the state for its form. A page that can't be rendered answers the status with
    /// nothing else; the visitor still keeps the answers in the browser's page.
    /// </summary>
    private static Task RenderAgainAsync(HttpContext context, SitePages pages, FormSubmissionBody body, int status) =>
        pages.RenderPageAsync(context, body.Page, status, body.Locale, typeof(FormOnlyView),
            new Dictionary<string, object?> { ["FormId"] = body.Form },
            () => context.RequestServices.GetRequiredService<FormRenderSession>().DrawAlone(body.Form, body.Instance ?? "0"));

    private static Task WriteRetryAsync(HttpContext context, bool json, int status, string? message)
    {
        if (json)
        {
            return WriteJsonAsync(context, status, writer =>
            {
                writer.WriteString("status", "retry");
                if (message is not null)
                {
                    writer.WriteString("message", message);
                }
            });
        }
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    private static Task WriteErrorAsync(HttpContext context, bool json, int status)
    {
        context.Response.Headers.CacheControl = NoStore;
        if (json)
        {
            return WriteJsonAsync(context, status, writer => writer.WriteString("status", "error"));
        }
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    private static async Task WriteJsonAsync(HttpContext context, int status, Action<Utf8JsonWriter> write)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = NoStore;
        await using var writer = new Utf8JsonWriter(context.Response.BodyWriter, Aronia.Json.AroniaJson.WriterOptions);
        writer.WriteStartObject();
        write(writer);
        writer.WriteEndObject();
        writer.Flush();
        await context.Response.BodyWriter.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Taking a form post failed ({ErrorType}); nothing of the answers is logged.")]
    private static partial void Failed(ILogger logger, string errorType);
}
