using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Aronia.Content;
using Aronia.Json;
using Aronia.Localization;
using Aronia.Storage;

namespace Aronia.Identity;

/// <summary>
/// An OAuth client, as its Client ID Metadata Document describes it, or as it registered itself here
/// (<paramref name="Registered"/>: dynamic client registration; nothing vouches for its name, and <paramref name="Host"/>
/// is its first redirect URI's host).
/// </summary>
public sealed record OAuthClient(string ClientId, string Name, string Host, string? ClientUri, string? LogoUri, IReadOnlyList<string> RedirectUris, bool Registered = false)
{
    /// <summary>The scopes a registered client registered for (null: any this server offers).</summary>
    public IReadOnlyList<string>? RegisteredScopes { get; init; }

    /// <summary>How the client is named to people and on its tokens: its name and its host (punycode), <c>Example Assistant (assistant.example.com)</c>.</summary>
    public string Label => $"{Name} ({Host})";
}

/// <summary>Why a client id or its document was refused: an OAuth error code and a description for the error page.</summary>
public sealed class OAuthClientException : Exception
{
    public OAuthClientException(string error, string description)
        : base(description)
    {
        Error = error;
    }

    /// <summary>A problem a person sees on a page, in the host's text (<see cref="MessageIn"/> writes it in their language).</summary>
    public OAuthClientException(string error, HostMessage text)
        : base(text.ToString())
    {
        Error = error;
        Text = text;
    }

    public string Error { get; }

    /// <summary>The message in the host's text, when a person is meant to read it; null for one about the client (in English).</summary>
    public HostMessage? Text { get; }

    /// <summary>The message in a language (problems about the client's own metadata stay in English).</summary>
    public string MessageIn(string? language) => Text?.In(language) ?? Message;
}

/// <summary>
/// Client ID Metadata Documents (draft-ietf-oauth-client-id-metadata-document, as the MCP authorization specification
/// uses them): a client id is an HTTPS URL; its document is fetched through the SSRF guard (addresses checked at connect
/// time, no redirects, a size cap and a timeout), validated (its <c>client_id</c> is exactly the URL, it has a name and
/// redirect URIs, and it is a public client) and cached in <c>client_metadata_cache</c> as its Cache-Control allows
/// (five minutes to a day).
/// </summary>
public sealed partial class ClientMetadataResolver(IStorage storage, TimeProvider clock, Microsoft.Extensions.Options.IOptions<AroniaIdentityOptions> identity,
    Aronia.RateLimits.RateLimiter? limiter = null, ILogger<ClientMetadataResolver>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<ClientMetadataResolver>.Instance;

    public const int MaxDocumentBytes = 16 * 1024;

    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(1);

    // Without a timeout of their own, which would end at the headers: a fetch has one for all of it (FetchAsync).
    private readonly HttpClient _public = new(Aronia.Webhooks.SafeHttp.CreateHandler(allowPrivate: false, TimeSpan.FromSeconds(5))) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    private readonly HttpClient _loopback = new(Aronia.Webhooks.SafeHttp.CreateHandler(allowPrivate: true, TimeSpan.FromSeconds(5))) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    /// <summary>How long fetching a document may take, its body included.</summary>
    internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Checks a client id's form: an <c>https</c> URL with a path, no fragment, user info or dot segments (or <c>http</c> loopback when allowed).</summary>
    public static Uri ParseClientId(string? clientId, bool allowLoopback)
    {
        if (string.IsNullOrEmpty(clientId) || clientId.Length > 2048 || !RequestUrl.TryParse(clientId, out var uri))
        {
            throw new OAuthClientException("invalid_client", "The client_id must be the URL of the client's metadata document (Client ID Metadata Documents).");
        }
        var loopback = IsLoopbackHost(uri.Host);
        if (!(uri.Scheme == Uri.UriSchemeHttps || (allowLoopback && loopback && uri.Scheme == Uri.UriSchemeHttp)))
        {
            throw new OAuthClientException("invalid_client", allowLoopback
                ? "The client_id must be an https URL (or http on a loopback address in development)."
                : "The client_id must be an https URL.");
        }
        if (loopback && !allowLoopback)
        {
            throw new OAuthClientException("invalid_client", "A client_id on a loopback address is allowed in development only.");
        }
        if (uri.AbsolutePath is "" or "/" || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0 || clientId.Contains("/./", StringComparison.Ordinal) ||
            clientId.Contains("/../", StringComparison.Ordinal) || uri.OriginalString != clientId)
        {
            throw new OAuthClientException("invalid_client", "The client_id URL must have a path and no fragment, user info or dot segments.");
        }
        return uri;
    }

    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    /// <summary>
    /// The client a client id names: a client registered here (<c>dcr_…</c>, while its registration lasts and its redirect
    /// URIs are still allowed), or a Client ID Metadata Document, from the cache while it is fresh, else fetched and validated.
    /// </summary>
    public async Task<OAuthClient> ResolveAsync(string? clientId, bool allowLoopback, CancellationToken cancellationToken)
    {
        if (clientId is not null && clientId.StartsWith(Aronia.Operations.Tokens.OAuthClients.DynamicPrefix, StringComparison.Ordinal))
        {
            return await ResolveRegisteredAsync(clientId, cancellationToken).ConfigureAwait(false);
        }
        var uri = ParseClientId(clientId, allowLoopback);
        var now = clock.GetUtcNow();
        await using (var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await session.Identity.GetClientMetadataAsync(uri.OriginalString, cancellationToken).ConfigureAwait(false) is { } cached && cached.ExpiresAt > now)
            {
                return Validate(uri, cached.Document);
            }
        }
        var (document, lifetime) = await FetchAsync(uri, allowLoopback, cancellationToken).ConfigureAwait(false);
        var client = Validate(uri, document);
        await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            await session.Identity.PutClientMetadataAsync(new ClientMetadataRow(uri.OriginalString, document, now, now + lifetime), cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        return client;
    }

    private async Task<OAuthClient> ResolveRegisteredAsync(string clientId, CancellationToken cancellationToken)
    {
        ClientRow? row;
        await using (var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            row = clientId.Length <= 64 ? await session.Identity.GetClientAsync(clientId, cancellationToken).ConfigureAwait(false) : null;
        }
        row = RequireLiveRegistration(row, clock.GetUtcNow());
        var redirects = (row.Metadata["redirect_uris"] as JsonArray ?? []).Select(u => (string?)u).OfType<string>().ToList();
        // Allowed when it registered; checked again, so a host taken off the allow-list stops working for clients registered before.
        if (redirects.FirstOrDefault(r => !RedirectAllowed(r, identity.Value.Registration.RedirectHosts)) is { } refused)
        {
            throw new OAuthClientException("invalid_client", $"This client's redirect URI ({refused}) isn't allowed here any more.");
        }
        var scope = (string?)row.Metadata["scope"];
        return new OAuthClient(row.Id, row.Name, HostOf(redirects[0]), HttpsUri((string?)row.Metadata["client_uri"]), HttpsUri((string?)row.Metadata["logo_uri"]), redirects, Registered: true)
        {
            RegisteredScopes = scope is null ? null : scope.Split(' ', StringSplitOptions.RemoveEmptyEntries),
        };
    }

    /// <summary>A dynamic client's row that is still live at <paramref name="now"/>; throws <c>invalid_client</c> when it is gone or expired.</summary>
    internal static ClientRow RequireLiveRegistration(ClientRow? row, DateTimeOffset now) =>
        row is { Kind: Aronia.Operations.Tokens.OAuthClients.Dynamic, ExpiresAt: { } expires } && expires > now
            ? row
            : throw new OAuthClientException("invalid_client", "This client isn't registered here (or its registration expired): register it again.");

    /// <summary>A redirect URI's host as people see it (punycode), or its scheme for an app's own (<c>com.example.app:</c>).</summary>
    private static string HostOf(string redirect)
    {
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var uri))
        {
            return redirect;
        }
        return uri.HostNameType switch
        {
            UriHostNameType.IPv4 or UriHostNameType.IPv6 => uri.Host,
            UriHostNameType.Dns => new IdnMapping().GetAscii(uri.IdnHost),
            _ => uri.Scheme + ":",
        };
    }

    /// <summary>Whether a <c>Aronia:Identity:Registration:RedirectHosts</c> entry is well formed: a host, <c>*.</c> and a host, or a scheme with a dot and a colon.</summary>
    public static bool IsRedirectHostEntry(string entry) =>
        entry is { Length: > 1 and <= 253 } && (entry.EndsWith(':') ? entry[..^1].Contains('.', StringComparison.Ordinal) && Uri.CheckSchemeName(entry[..^1])
            : Uri.CheckHostName(entry.StartsWith("*.", StringComparison.Ordinal) ? entry[2..] : entry) == UriHostNameType.Dns);

    /// <summary>
    /// Whether a registered client may redirect to a URI: <c>http</c> on a loopback address (any port; RFC 8252 section
    /// 7.3), <c>https</c> on an allowed host (exactly, or a subdomain of a <c>*.</c> entry), or an allowed app scheme. Never
    /// with a fragment or user info.
    /// </summary>
    public static bool RedirectAllowed(string redirect, IReadOnlyList<string> allowed)
    {
        if (redirect.Any(char.IsControl) || !RequestUrl.TryParse(redirect, out var uri) || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0 ||
            redirect.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            return IsLoopbackHost(uri.Host);
        }
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            var host = uri.IdnHost.ToLowerInvariant();
            return allowed.Any(a => !a.EndsWith(':') && (a.StartsWith("*.", StringComparison.Ordinal)
                ? host.EndsWith(a[1..].ToLowerInvariant(), StringComparison.Ordinal) && host.Length > a.Length - 1
                : string.Equals(host, a, StringComparison.OrdinalIgnoreCase)));
        }
        return IsPrivateUseScheme(uri) && allowed.Any(a => a.EndsWith(':') && string.Equals(a[..^1], uri.Scheme, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Validates a dynamic client registration request (RFC 7591 section 2) strictly: a public client
    /// (<c>token_endpoint_auth_method</c> <c>none</c>), the authorization code grant (with refresh tokens) and the
    /// <c>code</c> response type only, a name, 1 to 10 allowed redirect URIs, https <c>client_uri</c> and <c>logo_uri</c>,
    /// scopes this server offers. Metadata it doesn't understand is ignored, as the RFC says. Returns what is stored.
    /// </summary>
    public static (string Name, JsonObject Metadata) ValidateRegistration(JsonObject request, IReadOnlyList<string> allowedHosts, IReadOnlyList<string> offeredScopes)
    {
        ArgumentNullException.ThrowIfNull(request);
        static OAuthException Bad(string description) => new("invalid_client_metadata", description);
        if (request["token_endpoint_auth_method"] is { } auth && (auth is not JsonValue v || !v.TryGetValue<string>(out var method) || method != "none"))
        {
            throw Bad("Only public clients register here (token_endpoint_auth_method none, with PKCE). A service that needs a secret is registered by an administrator (clients.create).");
        }
        static List<string>? Strings(JsonNode? node, string name)
        {
            if (node is null)
            {
                return null;
            }
            if (node is not JsonArray array || array.Any(n => n is not JsonValue value || !value.TryGetValue<string>(out _)))
            {
                throw Bad($"{name} must be an array of strings.");
            }
            return [.. array.Select(n => (string)n!)];
        }
        if (Strings(request["grant_types"], "grant_types") is { } grants && (!grants.Contains("authorization_code") || grants.Any(g => g is not ("authorization_code" or "refresh_token"))))
        {
            throw Bad("grant_types may be authorization_code and refresh_token only (and must include authorization_code).");
        }
        if (Strings(request["response_types"], "response_types") is { } responses && responses.Any(r => r != "code"))
        {
            throw Bad("response_types may be code only.");
        }
        var redirects = Strings(request["redirect_uris"], "redirect_uris") ?? throw new OAuthException("invalid_redirect_uri", "Register at least one redirect URI.");
        if (redirects.Count is 0 or > 10 || redirects.Any(r => r.Length > 2048))
        {
            throw new OAuthException("invalid_redirect_uri", "Register 1 to 10 redirect URIs.");
        }
        if (redirects.FirstOrDefault(r => !RedirectAllowed(r, allowedHosts)) is { } refused)
        {
            throw new OAuthException("invalid_redirect_uri",
                $"The redirect URI '{refused}' isn't allowed here: use http on a loopback address (127.0.0.1 or [::1]) or a host the administrator allowed (Aronia:Identity:Registration:RedirectHosts).");
        }
        static bool Loopback(string redirect) => System.Uri.TryCreate(redirect, UriKind.Absolute, out var u) && u.Scheme == System.Uri.UriSchemeHttp;
        // Loopback redirects as IP literals only, as for the CLI (RFC 8252 section 8.3: a resolver may point localhost elsewhere).
        if (redirects.FirstOrDefault(r => Loopback(r) && System.Uri.TryCreate(r, UriKind.Absolute, out var u) && u.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6)) is { } named)
        {
            throw new OAuthException("invalid_redirect_uri", $"The redirect URI '{named}' names a loopback host: use the IP literal (http://127.0.0.1 or http://[::1]), not localhost.");
        }
        // The consent page names the host a client returns to, which a registration mixing a loopback app with a web
        // host would make ambiguous: register them as two clients.
        if (redirects.Any(Loopback) && !redirects.All(Loopback))
        {
            throw new OAuthException("invalid_redirect_uri", "Register loopback redirect URIs and others as separate clients: one client's redirect URIs are all loopback, or none.");
        }
        var rawName = request["client_name"] is JsonValue n && n.TryGetValue<string>(out var text) ? text : null;
        var name = Clean(rawName);
        if (rawName is null || rawName.Length > 200 || name.Length == 0)
        {
            throw Bad("client_name is required (at most 200 characters): people see it on the consent page.");
        }
        string? Uri(string field)
        {
            if (request[field] is null)
            {
                return null;
            }
            return request[field] is JsonValue value && value.TryGetValue<string>(out var s) && HttpsUri(s) is { } https && s.Length <= 2048
                ? https : throw Bad($"{field} must be an https URL.");
        }
        var metadata = new JsonObject
        {
            ["redirect_uris"] = new JsonArray([.. redirects.Select(r => (JsonNode)r)]),
            ["grant_types"] = new JsonArray([.. (Strings(request["grant_types"], "grant_types") ?? ["authorization_code", "refresh_token"]).Distinct().Select(g => (JsonNode)g)]),
        };
        if (Uri("client_uri") is { } clientUri)
        {
            metadata["client_uri"] = clientUri;
        }
        if (Uri("logo_uri") is { } logoUri)
        {
            metadata["logo_uri"] = logoUri;
        }
        if (request["scope"] is { } scopeNode)
        {
            var scope = scopeNode is JsonValue sv && sv.TryGetValue<string>(out var sc) ? sc : throw Bad("scope must be a string of space-separated scopes.");
            var scopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            if (scopes.FirstOrDefault(x => !offeredScopes.Contains(x)) is { } unknown)
            {
                throw Bad($"The scope '{unknown}' isn't offered. Scopes: {string.Join(' ', offeredScopes)}.");
            }
            if (scopes.Count > 0)
            {
                metadata["scope"] = string.Join(' ', scopes);
            }
        }
        return (name.Length > 64 ? name[..64] : name, metadata);
    }

    private async Task<(JsonObject Document, TimeSpan Lifetime)> FetchAsync(Uri uri, bool allowLoopback, CancellationToken cancellationToken)
    {
        var http = allowLoopback && IsLoopbackHost(uri.Host) ? _loopback : _public;
        // Fetches have their own limit per host (Aronia:RateLimits:Cimd), so client ids can't make the host hammer a site.
        if (limiter?.TryAcquire(Aronia.RateLimits.RateLimitPolicies.Cimd, [Aronia.RateLimits.RateLimitKey.Host(uri.Host)]) is { Allowed: false } refused)
        {
            throw new OAuthClientException("invalid_client", $"Too many client metadata documents were fetched from {uri.Host} just now. Try again in {refused.RetryAfterSeconds} seconds.");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new OAuthClientException("invalid_client", $"The client's metadata document answered {(int)response.StatusCode} (redirects aren't followed).");
            }
            if (response.Content.Headers.ContentType?.MediaType is not { } mediaType ||
                !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            {
                throw new OAuthClientException("invalid_client", "The client's metadata document must be served as application/json.");
            }
            if (response.Content.Headers.ContentLength > MaxDocumentBytes)
            {
                throw new OAuthClientException("invalid_client", "The client's metadata document is too large.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            var buffer = new byte[MaxDocumentBytes + 1];
            var read = 0;
            while (read < buffer.Length && await stream.ReadAsync(buffer.AsMemory(read), limit.Token).ConfigureAwait(false) is var n and > 0)
            {
                read += n;
            }
            if (read > MaxDocumentBytes)
            {
                throw new OAuthClientException("invalid_client", "The client's metadata document is too large.");
            }
            JsonObject document;
            try
            {
                document = RequestJson.Parse(buffer.AsSpan(0, read)) as JsonObject ?? throw new OAuthClientException("invalid_client", "The client's metadata document isn't a JSON object.");
                if (IdentityEndpoints.HoldsNul(document))
                {
                    throw new OAuthClientException("invalid_client", "The client's metadata document holds a NUL character.");
                }
            }
            catch (JsonException)
            {
                throw new OAuthClientException("invalid_client", "The client's metadata document isn't valid JSON.");
            }
            var lifetime = response.Headers.CacheControl is { NoStore: false, MaxAge: { } maxAge } ? maxAge : DefaultLifetime;
            if (response.Headers.CacheControl is { NoStore: true } or { NoCache: true })
            {
                lifetime = MinLifetime;
            }
            return (document, lifetime < MinLifetime ? MinLifetime : lifetime > MaxLifetime ? MaxLifetime : lifetime);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            LogFetchFailed(_logger, uri.OriginalString, ex);
            throw new OAuthClientException("invalid_client", "The client's metadata document couldn't be fetched.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OAuthClientException("invalid_client", "Fetching the client's metadata document timed out.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fetching the client metadata document for {ClientId} failed")]
    private static partial void LogFetchFailed(ILogger logger, string clientId, Exception exception);

    private static OAuthClient Validate(Uri uri, JsonObject document)
    {
        if ((string?)Text(document, "client_id") != uri.OriginalString)
        {
            throw new OAuthClientException("invalid_client", "The metadata document's client_id isn't exactly its URL.");
        }
        if (document.ContainsKey("client_secret") || document.ContainsKey("client_secret_expires_at"))
        {
            throw new OAuthClientException("invalid_client", "A client metadata document can't carry a client secret.");
        }
        if (Text(document, "token_endpoint_auth_method") is { } method && method != "none")
        {
            throw new OAuthClientException("invalid_client", $"Only public clients (token_endpoint_auth_method none) are supported; the document asks for '{method}'.");
        }
        if (document["grant_types"] is JsonArray grants && !grants.Any(g => g is JsonValue v && v.TryGetValue<string>(out var s) && s == "authorization_code"))
        {
            throw new OAuthClientException("invalid_client", "The client's grant_types don't include authorization_code.");
        }
        var redirects = new List<string>();
        foreach (var node in document["redirect_uris"] as JsonArray ?? [])
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || text.Any(char.IsControl) || text.Contains('#', StringComparison.Ordinal) ||
                !RequestUrl.TryParse(text, out var redirect) || redirect.UserInfo.Length > 0 || !(redirect.Scheme == Uri.UriSchemeHttps || (redirect.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(redirect.Host)) || IsPrivateUseScheme(redirect)))
            {
                throw new OAuthClientException("invalid_client", "Every redirect URI must be https, http on a loopback address, or an app's own scheme, without a user name, a fragment or a control character.");
            }
            redirects.Add(text);
        }
        if (redirects.Count == 0)
        {
            throw new OAuthClientException("invalid_client", "The client's metadata document has no redirect_uris.");
        }
        var name = Clean(Text(document, "client_name"));
        if (string.IsNullOrEmpty(name))
        {
            throw new OAuthClientException("invalid_client", "The client's metadata document has no client_name.");
        }
        return new OAuthClient(uri.OriginalString, name.Length > 64 ? name[..64] : name, new IdnMapping().GetAscii(uri.IdnHost), HttpsUri(Text(document, "client_uri")),
            HttpsUri(Text(document, "logo_uri")), redirects);
    }

    private static bool IsPrivateUseScheme(Uri uri) => uri.Scheme.Contains('.', StringComparison.Ordinal);

    private static string? Text(JsonObject document, string name) =>
        document[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? HttpsUri(string? value) =>
        value is not null && RequestUrl.TryParse(value, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

    /// <summary>A name as people see it: control, format (invisible and bidirectional) and separator characters out, spaces collapsed.</summary>
    public static string Clean(string? value)
    {
        if (value is null)
        {
            return "";
        }
        var text = new System.Text.StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }
            text.Append(category == UnicodeCategory.SpaceSeparator ? " " : rune.ToString());
        }
        return string.Join(' ', text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
