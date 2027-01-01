using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace Aronia.Cli.Host;

/// <summary>An HTTP response from a host: the status, the JSON body (null when empty) and the headers that matter.</summary>
internal sealed record HostResponse(int Status, JsonNode? Json, HttpResponseHeaders Headers)
{
    public string? Header(string name) => Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}

/// <summary>
/// The CLI's HTTP client of an Aronia host (ADR 0014): JSON in and out, the bearer token, the client's name and whether
/// an agent runs it, and every failure as a <see cref="CliProblem"/> that keeps the server's code, reason, hint and fix.
/// </summary>
internal sealed class HostClient : IDisposable
{
    /// <summary>
    /// The host sends JSON as deep as its writer wrote it (stored documents, drafts, history and events). Read its
    /// answers at the same depth so a nested result isn't mistaken for something that isn't JSON.
    /// </summary>
    private static readonly JsonDocumentOptions HostJson = new() { MaxDepth = 1000 };

    public const string AuthoringBase = "api/authoring/v1/";

    private readonly HttpClient _http;

    public HostClient(CliContext context, Uri baseUrl, string? token, string client, bool agent)
    {
        BaseUrl = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        _http = new HttpClient(context.CreateHttpHandler(), disposeHandler: true) { Timeout = context.HttpTimeout, BaseAddress = BaseUrl };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("aronia-cli", Output.CliOutput.Version));
        _http.DefaultRequestHeaders.Add("Aronia-Client", client);
        if (agent)
        {
            _http.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        }
        Token = token;
    }

    public Uri BaseUrl { get; }

    /// <summary>The bearer token sent with each request (null: none).</summary>
    public string? Token { get; set; }

    /// <summary>
    /// Called when a request is answered <c>unauthenticated</c>/<c>invalidToken</c>, with the token it carried: true when
    /// the client now has another token to send the request again with (once). The connection sets it to sign in again
    /// with the local developer on a development host over loopback (<see cref="Connection"/>).
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? SignInAgain { get; set; }

    /// <summary>A request to a path under the host (<c>api/authoring/v1/entries</c>, or a path from <c>GET /operations</c>).</summary>
    public Task<HostResponse> SendAsync(HttpMethod method, string path, JsonNode? body, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken) =>
        RetryingAsync(() => SendOnceAsync(method, path, body, headers, cancellationToken), cancellationToken);

    /// <summary>A request sent again once, with a new token, when its token isn't valid on the host and <see cref="SignInAgain"/> gets another.</summary>
    private async Task<T> RetryingAsync<T>(Func<Task<T>> send, CancellationToken cancellationToken)
    {
        var token = Token;
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (CliProblemException e) when (e.Problem.Reason == "invalidToken" && token is not null && SignInAgain is not null)
        {
            if (!await SignInAgain(token, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }
        return await send().ConfigureAwait(false);
    }

    /// <summary>Checks that a path stays on the host signed in to, and builds the request with the token, headers and JSON body.</summary>
    private HttpRequestMessage BuildRequest(HttpMethod method, string path, JsonNode? body, IReadOnlyDictionary<string, string>? headers)
    {
        var url = new Uri(BaseUrl, path.TrimStart('/'));
        if (!CatalogPaths.IsOnHost(BaseUrl, url))
        {
            // A request (and the token with it) only ever goes to the host signed in to (docs/spec/08-agents.md#install-and-connect).
            throw new CliProblemException(new CliProblem("internal", "unsafeCatalogPath",
                $"Refused to send a request to {url.GetLeftPart(UriPartial.Path)}: it isn't on {BaseUrl.GetLeftPart(UriPartial.Path)}.",
                Hint: $"A path from the host's catalog or a response pointed elsewhere. Check the environment's URL in aronia.json, and run {Invocation.Prefix} doctor."));
        }
        var request = new HttpRequestMessage(method, url);
        if (Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        return request;
    }

    private async Task<HostResponse> SendOnceAsync(HttpMethod method, string path, JsonNode? body, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var request = BuildRequest(method, path, body, headers);
        var url = request.RequestUri!;
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw Unreachable(url, e.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unreachable(url, "the request timed out");
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new CliProblemException(FromServerProblem((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), method, url));
            }
            JsonNode? json = null;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length > 0)
            {
                try
                {
                    json = await ParseAsync(response.Content, bytes, cancellationToken).ConfigureAwait(false);
                }
                catch (JsonException e)
                {
                    throw new CliProblemException(new CliProblem("internal", "badResponse", $"{method} {url} answered with something that isn't JSON: {e.Message}",
                        Hint: "Is this an Aronia host? Check the URL in aronia.json."));
                }
            }
            return new HostResponse((int)response.StatusCode, json, response.Headers);
        }
    }

    /// <summary>
    /// A JSON answer, read from its bytes when they are the UTF-8 a host sends (an export's run to megabytes); another charset, a byte
    /// order mark or bytes that aren't UTF-8 are read as text first. Null when that text is empty.
    /// </summary>
    private static async Task<JsonNode?> ParseAsync(HttpContent content, byte[] bytes, CancellationToken cancellationToken)
    {
        var utf8 = content.Headers.ContentType?.CharSet is not { } charset || charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase);
        if (utf8 && bytes[0] < 0x80 && Utf8.IsValid(bytes))
        {
            return JsonNode.Parse(bytes, documentOptions: HostJson);
        }
        var text = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return text.Length > 0 ? JsonNode.Parse(text, documentOptions: HostJson) : null;
    }

    /// <summary>
    /// A file from a path under the host, sent with the token: the response with its headers read and its body not, for the
    /// caller to stream and dispose.
    /// </summary>
    public async Task<HttpResponseMessage> OpenFileAsync(string path, CancellationToken cancellationToken)
    {
        var url = new Uri(BaseUrl, path.TrimStart('/'));
        if (!CatalogPaths.IsOnHost(BaseUrl, url))
        {
            throw new CliProblemException(new CliProblem("internal", "unsafeCatalogPath", $"Refused to send a request to {url.GetLeftPart(UriPartial.Path)}: it isn't on {BaseUrl.GetLeftPart(UriPartial.Path)}."));
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Calls an operation that answers with a file, keeping any media type: the response with its headers read and its
    /// body not, for the caller to stream and dispose. Signs in again once on <c>invalidToken</c>, and a non-success
    /// response becomes a <see cref="CliProblemException"/> (its body read and the response disposed first).
    /// </summary>
    public Task<HttpResponseMessage> OpenFileAsync(HttpMethod method, string path, JsonNode? body, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken) =>
        RetryingAsync(() => OpenFileOnceAsync(method, path, body, headers, cancellationToken), cancellationToken);

    private async Task<HttpResponseMessage> OpenFileOnceAsync(HttpMethod method, string path, JsonNode? body, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var request = BuildRequest(method, path, body, headers);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        var url = request.RequestUri!;
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw Unreachable(url, e.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unreachable(url, "the request timed out");
        }
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new CliProblemException(FromServerProblem((int)response.StatusCode, text, method, url));
            }
        }
        return response;
    }

    /// <summary>
    /// A file streamed as multipart/form-data (one part named <c>file</c>), never read into memory whole: the upload
    /// endpoint (<c>uploads.create</c>) takes it this way.
    /// </summary>
    public Task<HostResponse> UploadAsync(string path, string file, CancellationToken cancellationToken) =>
        RetryingAsync(() => UploadOnceAsync(path, file, cancellationToken), cancellationToken);

    private async Task<HostResponse> UploadOnceAsync(string path, string file, CancellationToken cancellationToken)
    {
        var url = new Uri(BaseUrl, path.TrimStart('/'));
        if (!CatalogPaths.IsOnHost(BaseUrl, url))
        {
            throw new CliProblemException(new CliProblem("internal", "unsafeCatalogPath", $"Refused to send a request to {url.GetLeftPart(UriPartial.Path)}: it isn't on {BaseUrl.GetLeftPart(UriPartial.Path)}."));
        }
        await using var stream = File.OpenRead(file);
        using var content = new MultipartFormDataContent();
        var part = new StreamContent(stream, 81920);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(part, "file", Path.GetFileName(file));
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        if (Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw Unreachable(url, e.Message);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new CliProblemException(FromServerProblem((int)response.StatusCode, text, HttpMethod.Post, url));
            }
            return new HostResponse((int)response.StatusCode, text.Length > 0 ? JsonNode.Parse(text, documentOptions: HostJson) : null, response.Headers);
        }
    }

    public void Dispose() => _http.Dispose();

    public static CliProblemException Unreachable(Uri url, string reason) =>
        new(new CliProblem("unavailable", "unreachable", $"Can't reach {url.GetLeftPart(UriPartial.Authority)}: {reason}.",
            Hint: "Check that the host is running and that the environment's URL in aronia.json points at it.",
            Details: new JsonObject { ["url"] = url.ToString() }));

    /// <summary>Turns a problem-details response into a CLI problem, keeping the server's code, reason, hint and fix.</summary>
    public static CliProblem FromServerProblem(int status, string body, HttpMethod method, Uri url)
    {
        JsonObject? problem = null;
        try
        {
            problem = JsonNode.Parse(body, documentOptions: HostJson) as JsonObject;
        }
        catch (JsonException)
        {
            // Not JSON: fall back to the status.
        }
        var code = Str(problem, "code") ?? status switch
        {
            400 => "usage",
            401 => "unauthenticated",
            403 => "refused",
            404 => "not_found",
            409 => "conflict",
            422 => "validation",
            428 => "needs_confirmation",
            429 => "rate_limited",
            503 => "unavailable",
            _ => "internal",
        };
        var message = Str(problem, "detail") ?? Str(problem, "title") ?? $"{method} {url} failed with HTTP {status}.";
        var details = new JsonObject { ["status"] = status };
        if (problem?["errors"] is JsonArray { Count: > 0 } errors)
        {
            details["errors"] = errors.DeepClone();
        }
        if (Str(problem, "traceId") is { } trace)
        {
            details["traceId"] = trace;
        }
        foreach (var (key, value) in problem ?? [])
        {
            if (key is not ("type" or "title" or "status" or "code" or "reason" or "detail" or "hint" or "fix" or "errors" or "traceId"))
            {
                details[key] = value?.DeepClone();
            }
        }
        var hint = Str(problem, "hint") ?? (code == "unauthenticated" ? $"Sign in with {Invocation.Prefix} login." : null);
        var fix = problem?["fix"] as JsonObject is { } serverFix ? (JsonObject)serverFix.DeepClone()
            : code == "unauthenticated" ? Invocation.Fix("login") : null;
        return new CliProblem(code, Str(problem, "reason") ?? $"http{status}", message, hint, fix, details);
    }

    private static string? Str(JsonObject? obj, string name) =>
        obj?[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
