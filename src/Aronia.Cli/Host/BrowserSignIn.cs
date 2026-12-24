using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Host;

/// <summary>What a host's OAuth metadata says (RFC 9728 for the Authoring API, then RFC 8414 for its authorization server).</summary>
internal sealed record OAuthEndpoints(string Issuer, string Resource, Uri Authorization, Uri Token, Uri? Revocation, bool IssParameter)
{
    /// <summary>The device authorization endpoint (RFC 8628), when the host offers the device flow.</summary>
    public Uri? Device { get; init; }

    /// <summary>The first-party CLI client's id: its metadata document on the host (docs/spec/08-agents.md#install-and-connect).</summary>
    public string ClientId => Issuer + "/oauth/clients/aronia-cli";
}

/// <summary>
/// The CLI's browser sign-in (docs/spec/08-agents.md#install-and-connect): the authorization code flow with PKCE (S256)
/// against the host's own authorization server (ADR 0023), as the first-party public client
/// (<c>{issuer}/oauth/clients/aronia-cli</c>) asking for the Authoring API resource, with a loopback redirect on an
/// ephemeral port (RFC 8252). <c>state</c> and <c>iss</c> (RFC 9207) are checked; the wait is short. The tokens it gets
/// are refreshed (rotating <c>aror_</c> refresh tokens) and revoked here too. Protocol only: plain HTTP and JSON nodes.
/// </summary>
internal sealed class BrowserSignIn(CliContext context, Uri baseUrl) : IDisposable
{
    /// <summary>What the CLI asks for: what a person does from a terminal. The consent page offers only what their grants allow.</summary>
    public const string Scope = "content:read content:write content:publish content:delete schema:apply";

    private readonly HttpClient _http = CreateHttp(context);

    private static HttpClient CreateHttp(CliContext context)
    {
        var http = new HttpClient(context.CreateHttpHandler(), disposeHandler: true) { Timeout = context.HttpTimeout };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("aronia-cli", Output.CliOutput.Version));
        return http;
    }

    private string Origin => baseUrl.GetLeftPart(UriPartial.Authority);

    /// <summary>The host's OAuth endpoints, or null when it serves no authorization server (no <c>AddIdentity()</c>).</summary>
    public async Task<OAuthEndpoints?> DiscoverAsync(CancellationToken cancellationToken)
    {
        // MapAronia serves the metadata under the host's path base, like every other endpoint.
        var root = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        var resourceMetadata = await GetJsonAsync(new Uri(root, ".well-known/oauth-protected-resource/api/authoring/v1"), cancellationToken).ConfigureAwait(false);
        if (resourceMetadata is null)
        {
            return null;
        }
        var resource = (string?)resourceMetadata["resource"];
        var issuer = resourceMetadata["authorization_servers"] is JsonArray { Count: > 0 } servers ? (string?)servers[0] : null;
        // The token only ever goes to the host signed in to: its authorization server must be on the same origin.
        if (resource is null || issuer is null || !SameOrigin(issuer) || !resource.StartsWith(issuer, StringComparison.Ordinal))
        {
            throw Failed($"The host's OAuth metadata names an authorization server ({issuer ?? "none"}) or resource off {Origin}.",
                "Check the environment's URL in aronia.json, or Aronia:Identity:Issuer on the host.");
        }
        var metadata = await GetJsonAsync(new Uri(issuer.TrimEnd('/') + "/.well-known/oauth-authorization-server"), cancellationToken).ConfigureAwait(false)
            ?? throw Failed($"The host has no authorization server metadata at {issuer}.", "Update the host to an Aronia with Aronia.Identity (AddIdentity or AddMcp).");
        if ((string?)metadata["issuer"] != issuer)
        {
            throw Failed("The authorization server's metadata names another issuer.", "Check Aronia:Identity:Issuer on the host.");
        }
        if (metadata["code_challenge_methods_supported"] is not JsonArray methods || !methods.Any(m => (string?)m == "S256"))
        {
            throw Failed("The host's authorization server doesn't offer PKCE with S256.", "Update the host.");
        }
        var authorize = Endpoint(metadata, "authorization_endpoint") ?? throw Failed("The host's authorization server has no authorization endpoint.", "Update the host.");
        var token = Endpoint(metadata, "token_endpoint") ?? throw Failed("The host's authorization server has no token endpoint.", "Update the host.");
        return new OAuthEndpoints(issuer, resource, authorize, token, Endpoint(metadata, "revocation_endpoint"),
            (bool?)metadata["authorization_response_iss_parameter_supported"] == true) { Device = Endpoint(metadata, "device_authorization_endpoint") };
    }

    private Uri? Endpoint(JsonNode metadata, string name)
    {
        if ((string?)metadata[name] is not { } value)
        {
            return null;
        }
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && SameOrigin(value) ? uri
            : throw Failed($"The host's {name} ({value}) isn't on {Origin}.", "Check the environment's URL in aronia.json.");
    }

    private bool SameOrigin(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && string.Equals(uri.GetLeftPart(UriPartial.Authority), Origin, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs the browser leg: listens on a loopback port, sends the person to the authorization endpoint (opening the
    /// browser unless <paramref name="openBrowser"/> is false; the URL is printed either way), waits for the redirect,
    /// checks it, and exchanges the code.
    /// </summary>
    public async Task<StoredToken> SignInAsync(OAuthEndpoints endpoints, bool openBrowser, TimeSpan timeout, CancellationToken cancellationToken, string scope = Scope)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
        var url = Append(endpoints.Authorization.AbsoluteUri, ("response_type", "code"), ("client_id", endpoints.ClientId), ("redirect_uri", redirect),
            ("scope", scope), ("state", state), ("code_challenge", challenge), ("code_challenge_method", "S256"), ("resource", endpoints.Resource));

        if (openBrowser && !context.OpenBrowser(url))
        {
            if (endpoints.Device is not null)
            {
                // No browser here (a server, a container, an SSH session): sign in with a code on another device instead.
                context.Say("Couldn't open a browser here: signing in with a code you enter on another device instead.");
                listener.Stop();
                return await DeviceSignInAsync(endpoints, timeout, cancellationToken, scope).ConfigureAwait(false);
            }
            context.Say("Couldn't open a browser: open the URL below yourself.");
        }
        context.Say($"Sign in to {Origin} in your browser:\n  {url}\nWaiting for the browser (up to {timeout.TotalMinutes:0.#} minutes)…");

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        IReadOnlyDictionary<string, string> answer;
        try
        {
            answer = await WaitForRedirectAsync(listener, endpoints, state, timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CliProblemException(new CliProblem("unauthenticated", "signInTimedOut", $"The browser didn't come back within {timeout.TotalMinutes:0.#} minutes.",
                Hint: $"Run {Invocation.Prefix} login again; on a machine without a browser, open the printed URL on one that can reach this machine's loopback, or use --token.",
                Fix: Invocation.Fix("login")));
        }
        var tokens = await TokenRequestAsync(endpoints,
            [("grant_type", "authorization_code"), ("code", answer["code"]), ("redirect_uri", redirect), ("client_id", endpoints.ClientId), ("code_verifier", verifier),
             ("resource", endpoints.Resource)], cancellationToken).ConfigureAwait(false);
        return ToStored(endpoints, tokens);
    }

    /// <summary>
    /// The device flow (RFC 8628; docs/spec/08-agents.md#install-and-connect), for a machine without a browser: asks the
    /// host for a device code, prints where to go and the code to enter (on a phone or another computer, where the person
    /// signs in and approves), and polls the token endpoint at the interval the host asks for (slower on <c>slow_down</c>)
    /// until the person decides, the code expires or <paramref name="timeout"/> passes. The tokens are the browser
    /// sign-in's: the person's own, for the Authoring API, refreshed and revoked the same way.
    /// </summary>
    public async Task<StoredToken> DeviceSignInAsync(OAuthEndpoints endpoints, TimeSpan timeout, CancellationToken cancellationToken, string scope = Scope)
    {
        var device = endpoints.Device ?? throw Failed($"{Origin} doesn't offer signing in with a code (the device flow).",
            $"Update the host, or sign in through a browser ({Invocation.Prefix} login --no-browser prints the URL for an SSH port forward).");
        var started = await PostFormAsync(device, [("client_id", endpoints.ClientId), ("scope", scope), ("resource", endpoints.Resource)], cancellationToken).ConfigureAwait(false);
        if (started.Json?["device_code"] is not JsonValue code || (string?)started.Json["user_code"] is not { } userCode || (string?)started.Json["verification_uri"] is not { } verification ||
            !SameOrigin(verification))
        {
            throw Failed($"The host's device authorization endpoint refused: {(string?)started.Json?["error_description"] ?? (string?)started.Json?["error"] ?? $"HTTP {started.Status}"}.",
                "Sign in through a browser instead.");
        }
        var interval = TimeSpan.FromSeconds(Math.Clamp((int?)started.Json["interval"] ?? 5, 1, 60));
        var expires = TimeSpan.FromSeconds(Math.Clamp((int?)started.Json["expires_in"] ?? 600, 30, 3600));
        var complete = (string?)started.Json["verification_uri_complete"] is { } link && SameOrigin(link) ? link : null;
        context.Say($"To sign in to {Origin}, open {verification} on any device and enter the code\n\n    {userCode}\n\n" +
            (complete is null ? "" : $"(or open {complete})\n") + $"Waiting for you to approve it (up to {Math.Min(expires.TotalMinutes, timeout.TotalMinutes):0.#} minutes)…");
        var deadline = DateTimeOffset.UtcNow + (expires < timeout ? expires : timeout);
        while (true)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new CliProblemException(new CliProblem("unauthenticated", "signInTimedOut", "The code wasn't approved in time.",
                    Hint: $"Run {Invocation.Prefix} login --device again, and enter the new code.", Fix: Invocation.Fix("login --device")));
            }
            await context.Delay(interval, cancellationToken).ConfigureAwait(false);
            var polled = await PostFormAsync(endpoints.Token,
                [("grant_type", DeviceCodeGrant), ("device_code", (string)code!), ("client_id", endpoints.ClientId), ("resource", endpoints.Resource)], cancellationToken).ConfigureAwait(false);
            if (polled.Status is >= 200 and < 300 && polled.Json?["access_token"] is not null)
            {
                return ToStored(endpoints, polled.Json) with { Device = true };
            }
            switch ((string?)polled.Json?["error"])
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval += TimeSpan.FromSeconds(5);
                    continue;
                case "access_denied":
                    throw new CliProblemException(new CliProblem("refused", "signInDenied", "The sign-in was declined.", Hint: $"Run {Invocation.Prefix} login --device again.",
                        Fix: Invocation.Fix("login --device")));
                case "expired_token":
                    throw new CliProblemException(new CliProblem("unauthenticated", "signInTimedOut", "The code expired before it was approved.",
                        Hint: $"Run {Invocation.Prefix} login --device again, and enter the new code.", Fix: Invocation.Fix("login --device")));
                default:
                    throw new CliProblemException(new CliProblem("unauthenticated", "signInFailed",
                        $"The host's token endpoint refused: {(string?)polled.Json?["error_description"] ?? (string?)polled.Json?["error"] ?? $"HTTP {polled.Status}"}.",
                        Hint: "Sign in again.", Fix: Invocation.Fix("login --device")));
            }
        }
    }

    /// <summary>The device flow's grant type (RFC 8628 section 3.4).</summary>
    public const string DeviceCodeGrant = "urn:ietf:params:oauth:grant-type:device_code";

    private async Task<(int Status, JsonNode? Json)> PostFormAsync(Uri url, (string Name, string Value)[] form, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Name, f.Value)));
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw HostClient.Unreachable(url, e.Message);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return ((int)response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
            }
            catch (System.Text.Json.JsonException)
            {
                return ((int)response.StatusCode, null);
            }
        }
    }

    /// <summary>How long one connection to the loopback port may take to send its request and read the answer.</summary>
    internal static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Accepts connections on the loopback port until the redirect to <c>/callback</c> with this sign-in's <c>state</c>
    /// arrives, and answers the browser. Connections are served concurrently, each within <see cref="ConnectionTimeout"/>:
    /// an idle one (a browser's speculative preconnect, or anything else on this machine) neither delays the answer nor
    /// stalls the wait. The first connection that carries this sign-in's answer (or fails it) ends the wait.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> WaitForRedirectAsync(TcpListener listener, OAuthEndpoints endpoints, string state, CancellationToken cancellationToken)
    {
        var result = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var serving = new List<Task>();
        var accepting = AcceptLoopAsync();
        try
        {
            using (cancellationToken.Register(() => result.TrySetCanceled(cancellationToken)))
            {
                return await result.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await accepting.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
            Task[] pending;
            lock (serving)
            {
                pending = [.. serving];
            }
            await Task.WhenAll(pending).ConfigureAwait(false);
        }

        async Task AcceptLoopAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                }
                catch (SocketException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                lock (serving)
                {
                    serving.RemoveAll(t => t.IsCompleted);
                    serving.Add(ServeAsync(client));
                }
            }
        }

        async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            connection.CancelAfter(ConnectionTimeout);
            try
            {
                if (await AnswerAsync(client, endpoints, state, connection.Token).ConfigureAwait(false) is { } answer)
                {
                    result.TrySetResult(answer);
                }
            }
            catch (OperationCanceledException)
            {
                // Idle, too slow, or the wait is over: dropped.
            }
            catch (IOException)
            {
                // The other side went away.
            }
            catch (Exception e)
            {
                // This sign-in's answer, refused (another issuer, an error, no code): the sign-in fails with it.
                result.TrySetException(e);
            }
        }
    }

    /// <summary>Reads one request: the sign-in's answer, or null to keep waiting (another path, or not this sign-in's state).</summary>
    private static async Task<IReadOnlyDictionary<string, string>?> AnswerAsync(TcpClient client, OAuthEndpoints endpoints, string state, CancellationToken cancellationToken)
    {
        await using var stream = client.GetStream();
        var target = await ReadRequestTargetAsync(stream, cancellationToken).ConfigureAwait(false);
        if (target is null || !target.StartsWith("/callback?", StringComparison.Ordinal))
        {
            await RespondAsync(stream, 404, "Not found", "This address only takes the sign-in's answer.", cancellationToken).ConfigureAwait(false);
            return null;
        }
        var query = ParseQuery(target["/callback?".Length..]);
        // The state first: a request without this sign-in's state isn't its answer (a stale tab, or a forged request from
        // anything that can reach the port), so whatever else it says is ignored and the wait goes on.
        if (!query.TryGetValue("state", out var returned) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(returned), Encoding.UTF8.GetBytes(state)))
        {
            await RespondAsync(stream, 400, "Sign-in refused", "This answer doesn't belong to the sign-in the CLI is waiting for.", cancellationToken).ConfigureAwait(false);
            return null;
        }
        // RFC 9207: the answer must come from the authorization server we sent the person to.
        if (endpoints.IssParameter ? query.GetValueOrDefault("iss") != endpoints.Issuer : query.TryGetValue("iss", out var iss) && iss != endpoints.Issuer)
        {
            await RespondAsync(stream, 400, "Sign-in refused", "The answer came from another authorization server.", cancellationToken).ConfigureAwait(false);
            throw Failed("The sign-in's answer named another issuer (iss): it was refused.", $"Run {Invocation.Prefix} login again.");
        }
        if (query.TryGetValue("error", out var error))
        {
            var description = query.GetValueOrDefault("error_description") ?? error;
            await RespondAsync(stream, 200, "Not signed in", description, cancellationToken).ConfigureAwait(false);
            throw new CliProblemException(new CliProblem(error == "access_denied" ? "refused" : "unauthenticated", error == "access_denied" ? "signInDenied" : "signInFailed",
                $"The sign-in didn't complete: {description} ({error}).", Hint: $"Run {Invocation.Prefix} login again.", Fix: Invocation.Fix("login")));
        }
        if (!query.ContainsKey("code"))
        {
            await RespondAsync(stream, 400, "Sign-in refused", "The answer has no authorization code.", cancellationToken).ConfigureAwait(false);
            throw Failed("The sign-in's answer has no authorization code.", $"Run {Invocation.Prefix} login again.");
        }
        try
        {
            await RespondAsync(stream, 200, "Signed in", "You can close this tab and go back to the terminal.", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // The answer is in hand; a browser that stopped listening for the page doesn't undo it.
        }
        return query;
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            length += read;
            if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
            {
                break;
            }
        }
        var head = Encoding.ASCII.GetString(buffer, 0, length);
        var line = head.Split("\r\n", 2)[0].Split(' ');
        return line.Length == 3 && line[0] == "GET" && line[1].StartsWith('/') ? line[1] : null;
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string title, string message, CancellationToken cancellationToken)
    {
        var body = $"<!doctype html><meta charset=\"utf-8\"><title>Aronia: {WebUtility.HtmlEncode(title)}</title>" +
                   $"<body style=\"font-family:system-ui;margin:3rem\"><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(message)}</p></body>";
        var bytes = Encoding.UTF8.GetBytes(body);
        var reason = status switch { 200 => "OK", 404 => "Not Found", _ => "Bad Request" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\n" +
                   "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Trades a stored refresh token for new tokens (the refresh token rotates: the returned one replaces it).</summary>
    public async Task<StoredToken> RefreshAsync(StoredToken stored, CancellationToken cancellationToken)
    {
        var endpoints = Endpoints(stored);
        var tokens = await TokenRequestAsync(endpoints,
            [("grant_type", "refresh_token"), ("refresh_token", stored.RefreshToken!), ("client_id", endpoints.ClientId), ("resource", endpoints.Resource)],
            cancellationToken).ConfigureAwait(false);
        return ToStored(endpoints, tokens);
    }

    /// <summary>Revokes the sign-in's connection (RFC 7009, with the refresh token): its tokens and the agent token it minted stop working.</summary>
    public async Task<bool> RevokeAsync(StoredToken stored, CancellationToken cancellationToken)
    {
        if (stored.RevocationEndpoint is not { } endpoint || stored.RefreshToken is not { } refresh || stored.ClientId is not { } clientId ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !SameOrigin(endpoint))
        {
            return false;
        }
        try
        {
            using var content = new FormUrlEncodedContent([KeyValuePair.Create("token", refresh), KeyValuePair.Create("token_type_hint", "refresh_token"),
                KeyValuePair.Create("client_id", clientId)]);
            using var response = await _http.PostAsync(uri, content, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private OAuthEndpoints Endpoints(StoredToken stored)
    {
        if (stored.Issuer is not { } issuer || stored.TokenEndpoint is not { } token || stored.Resource is not { } resource || !SameOrigin(token) || !SameOrigin(issuer))
        {
            throw Failed("The stored sign-in is incomplete or names another host.", $"Sign in again with {Invocation.Prefix} login.");
        }
        return new OAuthEndpoints(issuer, resource, new Uri(issuer), new Uri(token), stored.RevocationEndpoint is { } r ? new Uri(r) : null, false);
    }

    private async Task<JsonNode> TokenRequestAsync(OAuthEndpoints endpoints, (string Name, string Value)[] form, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Name, f.Value)));
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsync(endpoints.Token, content, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw HostClient.Unreachable(endpoints.Token, e.Message);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonNode? json;
            try
            {
                json = text.Length == 0 ? null : JsonNode.Parse(text);
            }
            catch (System.Text.Json.JsonException)
            {
                json = null;
            }
            if (!response.IsSuccessStatusCode || json?["access_token"] is null)
            {
                var error = (string?)json?["error"] ?? $"HTTP {(int)response.StatusCode}";
                throw new CliProblemException(new CliProblem("unauthenticated", error == "invalid_grant" ? "signInExpired" : "signInFailed",
                    $"The host's token endpoint refused: {(string?)json?["error_description"] ?? error} ({error}).",
                    Hint: "Sign in again.", Fix: Invocation.Fix("login")));
            }
            return json;
        }
    }

    private static StoredToken ToStored(OAuthEndpoints endpoints, JsonNode tokens) => new()
    {
        Token = (string)tokens["access_token"]!,
        RefreshToken = (string?)tokens["refresh_token"],
        ExpiresAt = DateTimeOffset.UtcNow.AddSeconds((int?)tokens["expires_in"] ?? 3600),
        Client = "aronia-cli",
        Agent = false,
        Issuer = endpoints.Issuer,
        ClientId = endpoints.ClientId,
        Resource = endpoints.Resource,
        TokenEndpoint = endpoints.Token.AbsoluteUri,
        RevocationEndpoint = endpoints.Revocation?.AbsoluteUri,
        SavedAt = DateTimeOffset.UtcNow,
    };

    private async Task<JsonNode?> GetJsonAsync(Uri url, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw HostClient.Unreachable(url, e.Message);
        }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                throw Failed($"{url.GetLeftPart(UriPartial.Path)} answered {(int)response.StatusCode}.", "Check the host.");
            }
            try
            {
                return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (System.Text.Json.JsonException)
            {
                throw Failed($"{url.GetLeftPart(UriPartial.Path)} isn't JSON.", "Check the environment's URL in aronia.json.");
            }
        }
    }

    private static CliProblemException Failed(string message, string hint) =>
        new(new CliProblem("unauthenticated", "signInFailed", message, Hint: hint, Fix: Invocation.Fix("login")));

    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString((at < 0 ? pair : pair[..at]).Replace('+', ' '));
            var value = at < 0 ? "" : Uri.UnescapeDataString(pair[(at + 1)..].Replace('+', ' '));
            // A repeated parameter is refused by reading as its first value only when it's the same: otherwise drop it.
            if (!result.TryAdd(name, value) && result[name] != value)
            {
                result.Remove(name);
            }
        }
        return result;
    }

    private static string Append(string url, params (string Name, string Value)[] parameters)
    {
        var builder = new StringBuilder(url);
        var separator = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        foreach (var (name, value) in parameters)
        {
            builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return builder.ToString();
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Opens a URL in the person's browser: <c>open</c> on macOS, the shell on Windows, <c>xdg-open</c> elsewhere. Nothing but http and https is opened.</summary>
    public static bool OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !HostAddresses.IsWeb(address))
        {
            return false;
        }
        url = address.AbsoluteUri;
        try
        {
            var start = OperatingSystem.IsWindows() ? new ProcessStartInfo(url) { UseShellExecute = true }
                : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { url }, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public void Dispose() => _http.Dispose();
}
