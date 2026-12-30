using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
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
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw Bad(StatusCodes.Status415UnsupportedMediaType, "The body is application/json.");
        }
        var body = await ReadBodyAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        var request = Parse(body, context.Request);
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

    private static async Task<JsonObject> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > FormSubmissions.MaxBodyBytes)
        {
            throw TooLarge();
        }
        const int chunkSize = 8192;
        var initial = request.ContentLength is { } contentLength && contentLength > 0
            ? (int)Math.Min(contentLength, FormSubmissions.MaxBodyBytes) : chunkSize;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initial, chunkSize));
        try
        {
            var length = 0;
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length > FormSubmissions.MaxBodyBytes)
                    {
                        throw TooLarge();
                    }
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var read = await request.Body.ReadAsync(buffer.AsMemory(length, buffer.Length - length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                length += read;
                if (length > FormSubmissions.MaxBodyBytes)
                {
                    throw TooLarge();
                }
            }
            try
            {
                return RequestJson.Parse(buffer.AsSpan(0, length)) as JsonObject
                    ?? throw Bad(StatusCodes.Status400BadRequest, "The body is a JSON object with the submission.");
            }
            catch (JsonException)
            {
                throw Bad(StatusCodes.Status400BadRequest, "The body isn't valid JSON.");
            }
            catch (ArgumentException)
            {
                throw Bad(StatusCodes.Status400BadRequest, "The body isn't valid JSON.");
            }
            catch (InvalidOperationException)
            {
                throw Bad(StatusCodes.Status400BadRequest, "The body isn't valid JSON.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads the submission from the JSON body. Problems name the property and never repeat its value, so no answer
    /// can reach a problem.
    /// </summary>
    private static FormSubmissionRequest Parse(JsonObject body, HttpRequest http)
    {
        var id = Uuid(body, "id");
        var form = Uuid(body, "form");
        var site = RequiredText(body, "site", 100);
        var locale = RequiredText(body, "locale", 100);
        var page = Page(body);
        var hidden = OptionalText(body, "hidden", 10_000);
        var previewToken = OptionalText(body, "previewToken", 1000);
        var answers = Answers(body);
        return new FormSubmissionRequest
        {
            Id = id,
            Form = form,
            Site = site,
            Locale = locale,
            Page = page,
            Answers = answers,
            Hidden = hidden,
            PreviewToken = previewToken,
            VisitorGroups = VisitorGroups(http),
            VisitorAddress = VisitorAddress(http),
        };
    }

    private static Guid Uuid(JsonObject body, string name)
    {
        if (body[name] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) && id != Guid.Empty)
        {
            return id;
        }
        throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a non-empty UUID.");
    }

    private static string Page(JsonObject body)
    {
        if (body["page"] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, "'page' is a text.");
        }
        CheckUsable("page", text);
        return FormText.Page(text);
    }

    private static string RequiredText(JsonObject body, string name, int maxLength)
    {
        if (body[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a text.");
        }
        if (text.Length > maxLength)
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is longer than {maxLength} characters.");
        }
        CheckUsable(name, text);
        return text.Trim();
    }

    private static void CheckUsable(string name, string text)
    {
        if (!FormText.IsUsable(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' has characters that can't be used.");
        }
    }

    private static string? OptionalText(JsonObject body, string name, int maxLength)
    {
        var node = body[name];
        if (node is null)
        {
            return null;
        }
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a text.");
        }
        if (text.Length > maxLength)
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is longer than {maxLength} characters.");
        }
        CheckUsable(name, text);
        return text;
    }

    private static Dictionary<string, FormAnswer> Answers(JsonObject body)
    {
        if (body["answers"] is not JsonObject answers)
        {
            throw Bad(StatusCodes.Status400BadRequest, "'answers' is an object of answers by input key.");
        }
        var result = new Dictionary<string, FormAnswer>(StringComparer.Ordinal);
        foreach (var (key, node) in answers)
        {
            if (key.Length is 0 or > 200 || !FormText.IsUsable(key))
            {
                throw Bad(StatusCodes.Status400BadRequest, "Each answer's input key is 1 to 200 characters without unusable characters.");
            }
            switch (node)
            {
                case null:
                    result[key] = new FormAnswer([]);
                    break;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    result[key] = FormAnswer.FromText(text);
                    break;
                case JsonArray list:
                    var values = new List<string>(list.Count);
                    foreach (var item in list)
                    {
                        if (item is not JsonValue itemValue || !itemValue.TryGetValue<string>(out var itemText))
                        {
                            throw Bad(StatusCodes.Status400BadRequest, "Each answer is a text or a list of texts.");
                        }
                        values.Add(itemText);
                    }
                    result[key] = new FormAnswer(values);
                    break;
                default:
                    throw Bad(StatusCodes.Status400BadRequest, "Each answer is a text or a list of texts.");
            }
        }
        return result;
    }

    /// <summary>
    /// The visitor's groups from <c>Aronia-Visitor-Groups</c>: absent or <c>public</c> is a visitor who isn't signed in
    /// (null), while the Query API without it uses all of its read token's groups; an empty value or <c>signedIn</c> is
    /// a signed-in visitor in no group. The header's own parsing is shared with the Query API's
    /// <see cref="Reading.ReadScopes.WithVisitorGroups"/>.
    /// </summary>
    private static IReadOnlyCollection<string>? VisitorGroups(HttpRequest http) =>
        http.Headers.TryGetValue(VisitorGroupsHeader, out var header) ? Reading.ReadScopes.ParseVisitorGroups(header.ToString()) : null;

    private static string? VisitorAddress(HttpRequest http) =>
        http.Headers.TryGetValue(VisitorAddressHeader, out var values) && values.Count == 1 && !string.IsNullOrWhiteSpace(values[0])
            ? values[0]!.Trim() : null;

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

    private static ProblemException TooLarge() => new(Fail.Usage(UsageReason.TooComplex,
        $"The body is larger than {FormSubmissions.MaxBodyBytes} bytes.", "Send fewer or shorter answers.").Problem with { Status = StatusCodes.Status413PayloadTooLarge });

    private static ProblemException Bad(int status, string detail) =>
        new(Fail.Usage(UsageReason.BadInput, detail).Problem with { Status = status });
}
