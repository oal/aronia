using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Forms;
using Aronia.Hosting;

namespace Aronia.Forms.Razor;

/// <summary>
/// Sends a submission from a host that serves the site alone to the CMS's endpoint, with the service token, the
/// visitor's groups and address, and at most ten seconds of waiting. It never puts an answer or the visitor's address
/// in a log or an exception.
/// </summary>
internal sealed partial class FormForwarder(IOptions<RazorFormsOptions> options, ILogger<FormForwarder> logger) : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>The most bytes of the CMS's answer it reads into memory.</summary>
    private const int MaxAnswerBytes = 256 * 1024;

    public async Task<FormOutcome> ForwardAsync(FormSubmissionBody body, string site, IReadOnlyCollection<string>? groups,
        string? visitorAddress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var settings = options.Value.Forward;
        var url = string.IsNullOrWhiteSpace(settings.Url) ? null : settings.Url.Trim();
        var token = string.IsNullOrWhiteSpace(settings.Token) ? null : settings.Token.Trim();
        if (url is null || token is null)
        {
            return new FormOutcome(FormOutcomeKind.CmsUnavailable);
        }
        var payload = Payload(body, site);
        var wait = settings.Timeout <= TimeSpan.Zero ? RazorFormsOptions.MaxTimeout
            : settings.Timeout > RazorFormsOptions.MaxTimeout ? RazorFormsOptions.MaxTimeout : settings.Timeout;
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(wait);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(url), FormSubmissionEndpoints.Path.TrimStart('/')))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            if (groups is not null)
            {
                request.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", groups.Count == 0 ? "signedIn" : string.Join(',', groups));
            }
            if (!string.IsNullOrWhiteSpace(visitorAddress))
            {
                request.Headers.TryAddWithoutValidation(FormSubmissionEndpoints.VisitorAddressHeader, visitorAddress);
            }
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limited.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status == 200 || status == 422)
            {
                var text = await ReadAsync(response, limited.Token).ConfigureAwait(false);
                if (text is null)
                {
                    return new FormOutcome(FormOutcomeKind.CmsUnavailable);
                }
                try
                {
                    if (JsonNode.Parse(text) is not JsonObject answer)
                    {
                        return new FormOutcome(FormOutcomeKind.CmsUnavailable);
                    }
                    if (status == 200)
                    {
                        var message = (string?)answer["successMessage"];
                        var page = (string?)answer["successPage"];
                        return new FormOutcome(FormOutcomeKind.Sent, message, page);
                    }
                    var problems = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (answer["problems"] is JsonObject map)
                    {
                        foreach (var (key, value) in map)
                        {
                            if (value is JsonValue v && v.TryGetValue<string>(out var message))
                            {
                                problems[key] = message;
                            }
                        }
                    }
                    return new FormOutcome(FormOutcomeKind.Problems, Problems: problems);
                }
                catch (JsonException)
                {
                    return new FormOutcome(FormOutcomeKind.CmsUnavailable);
                }
            }
            switch (status)
            {
                case 404:
                    return new FormOutcome(FormOutcomeKind.Unavailable);
                case 429:
                    var retry = response.Headers.RetryAfter?.Delta is { } delta
                        ? ((int)Math.Ceiling(delta.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : response.Headers.TryGetValues("Retry-After", out var retries) ? retries.FirstOrDefault() : null;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var name in new[] { "RateLimit", "RateLimit-Policy" })
                    {
                        if (response.Headers.TryGetValues(name, out var values))
                        {
                            headers[name] = string.Join(", ", values);
                        }
                    }
                    return new FormOutcome(FormOutcomeKind.TooMany, RetryAfter: retry, Headers: headers);
                case 413:
                    return new FormOutcome(FormOutcomeKind.TooLarge);
                case 400:
                    return new FormOutcome(FormOutcomeKind.Malformed);
                default:
                    LogRefused(logger, status);
                    return new FormOutcome(FormOutcomeKind.CmsUnavailable);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            LogFailed(logger, "timeout");
            return new FormOutcome(FormOutcomeKind.CmsUnavailable);
        }
        catch (Exception ex)
        {
            // Only the type: an exception's message could hold what was sent.
            LogFailed(logger, ex.GetType().Name);
            return new FormOutcome(FormOutcomeKind.CmsUnavailable);
        }
    }

    private static string Payload(FormSubmissionBody body, string site)
    {
        var json = new JsonObject
        {
            ["id"] = (body.Id ?? Guid.CreateVersion7()).ToString(),
            ["form"] = body.Form.ToString(),
            ["site"] = site,
            ["locale"] = body.Locale,
            ["page"] = body.Page,
        };
        var answers = new JsonObject();
        foreach (var (key, answer) in body.Answers)
        {
            answers[key] = answer.Values.Count == 1
                ? (JsonNode?)JsonValue.Create(answer.Values[0])
                : new JsonArray([.. answer.Values.Select(value => (JsonNode?)JsonValue.Create(value))]);
        }
        json["answers"] = answers;
        if (body.Hidden is not null)
        {
            json["hidden"] = body.Hidden;
        }
        if (body.PreviewToken is not null)
        {
            json["previewToken"] = body.PreviewToken;
        }
        return json.ToJsonString();
    }

    private static async Task<string?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (buffer.Length + read > MaxAnswerBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public void Dispose() => _http.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The CMS didn't take a form submission (status {Status}); the visitor was asked to try again.")]
    private static partial void LogRefused(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending a form submission to the CMS failed ({Failure}); the visitor was asked to try again.")]
    private static partial void LogFailed(ILogger logger, string failure);
}
