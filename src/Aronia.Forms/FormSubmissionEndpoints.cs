using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.RateLimits;

namespace Aronia.Forms;

/// <summary>
/// <c>POST /api/authoring/v1/forms/submit</c>: where a site's server sends a form submission. It isn't an operation:
/// the executor keeps results for idempotency keys for 24 hours, and answers don't belong there. Answers are
/// <c>sent</c>, <c>problems</c> by input key, <c>unavailable</c>, the rate limit's <c>429</c>, or <c>413</c> for a
/// body over <see cref="FormSubmissions.MaxBodyBytes"/> bytes. No problem or log ever holds an answer or the
/// visitor's address.
/// </summary>
internal sealed class FormSubmissionEndpoints : IAroniaEndpoints
{
    public const string Path = AuthoringEndpoints.BasePath + "/forms/submit";

    /// <summary>The header a site sends the visitor's address in, for the rate limit and a site's spam check only.</summary>
    public const string VisitorAddressHeader = "Aronia-Visitor-Address";

    /// <summary>
    /// The header a site sends the visitor's visibility groups in. Without it the visitor counts as not signed in,
    /// while the Query API without it uses all of the read token's groups.
    /// </summary>
    public const string VisitorGroupsHeader = Reading.ReadScopes.VisitorGroupsHeader;

    public void Map(IEndpointRouteBuilder endpoints)
    {
        var submit = endpoints.MapPost(Path, (RequestDelegate)(context => AuthoringEndpoints.Run(context, () => SubmitAsync(context))));
        submit.RequireRateLimit(RateLimitPolicies.Forms);
        submit.Finally(endpoint =>
        {
            var next = endpoint.RequestDelegate ?? throw new InvalidOperationException("The submit endpoint needs its request delegate.");
            endpoint.RequestDelegate = context =>
            {
                var headers = context.Response.Headers;
                headers.CacheControl = "no-store";
                headers.XContentTypeOptions = "nosniff";
                headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                headers["Referrer-Policy"] = "no-referrer";
                return next(context);
            };
        });
    }

    private static async Task SubmitAsync(HttpContext context)
    {
        var services = context.RequestServices;
        await AuthorizeAsync(context, services).ConfigureAwait(false);
        var view = services.GetRequiredService<Aronia.Schema.SchemaRegistry>().View;
        view.EnsureReadable();
        if (!view.IsApplied)
        {
            throw Fail.Unavailable(UnavailableReason.SchemaPending, "The database hasn't the content model's schema yet.",
                "Apply the schema plan; the answers stay on the page, and the visitor can send again.");
        }
        var body = await FormSubmissionBodies.ReadAsync(context.Request, forms: false, requireSite: true, requireId: true, context.RequestAborted).ConfigureAwait(false);
        var request = new FormSubmissionRequest
        {
            Id = body.Id!.Value,
            Form = body.Form,
            Site = body.Site!,
            Locale = body.Locale,
            Page = body.Page,
            Answers = body.Answers,
            Hidden = body.Hidden,
            PreviewToken = body.PreviewToken,
            VisitorGroups = FormSubmissionHeaders.VisitorGroups(context.Request),
            VisitorAddress = FormSubmissionHeaders.VisitorAddress(context.Request),
        };
        // The body can take its time: it acts by what its token allows now that it is here.
        await AuthorizeAsync(context, services).ConfigureAwait(false);
        var result = await services.GetRequiredService<FormSubmissions>().SubmitAsync(request, context.RequestAborted).ConfigureAwait(false);
        await WriteAsync(context, result).ConfigureAwait(false);
    }

    /// <summary>
    /// Signs in as any request to the Authoring API does, and then takes only a service token that names the scope:
    /// <c>*</c> doesn't stand for it, so nobody puts an administrator's token on a web server to make this work.
    /// </summary>
    private static async Task AuthorizeAsync(HttpContext context, IServiceProvider services)
    {
        const string Scheme = "Bearer ";
        await services.GetRequiredService<IAuthoringAuthenticator>().AuthenticateAsync(context).ConfigureAwait(false);
        var header = context.Request.Headers.Authorization.ToString();
        // The row the sign-in just read, for what an actor doesn't say: a service client's access token is a service's too.
        var row = header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            ? await services.GetRequiredService<TokenAuthenticator>().IdentifyAsync(header[Scheme.Length..].Trim(), context.RequestAborted).ConfigureAwait(false)
            : null;
        if (row is not { Kind: TokenKinds.Service } || !row.Scopes.Contains(Scopes.FormsSubmit))
        {
            throw Fail.Refused(RefusedReason.MissingScope,
                $"Sending form submissions takes a service token with the scope '{Scopes.FormsSubmit}'; no other token is taken, an administrator's included.",
                $"Make one for the site's server: tokens.create with kind 'service' and scopes ['{Scopes.FormsSubmit}'].");
        }
    }

    private static async Task WriteAsync(HttpContext context, FormSubmissionResult result)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        switch (result.Status)
        {
            case FormSubmissionStatus.Sent:
                context.Response.StatusCode = StatusCodes.Status200OK;
                break;
            case FormSubmissionStatus.Problems:
                context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                break;
            default:
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
        await using var writer = new Utf8JsonWriter(context.Response.BodyWriter, AroniaJson.WriterOptions);
        writer.WriteStartObject();
        writer.WriteString("status", result.Status switch
        {
            FormSubmissionStatus.Sent => "sent",
            FormSubmissionStatus.Problems => "problems",
            _ => "unavailable",
        });
        if (result.Status == FormSubmissionStatus.Sent)
        {
            writer.WriteString("successMessage", result.SuccessMessage);
            if (result.SuccessPage is null)
            {
                writer.WriteNull("successPage");
            }
            else
            {
                writer.WriteString("successPage", result.SuccessPage);
            }
        }
        else if (result.Status == FormSubmissionStatus.Problems)
        {
            writer.WriteStartObject("problems");
            foreach (var (key, message) in result.Problems.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteString(key, message);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.Flush();
        await context.Response.BodyWriter.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }
}
