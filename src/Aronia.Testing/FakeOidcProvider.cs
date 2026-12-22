using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aronia.Testing;

/// <summary>
/// A small OpenID Connect provider on a loopback port, for tests of sign-in (docs/spec/11-dx-testing.md): discovery,
/// JWKS, an authorization endpoint that signs in <see cref="User"/> at once and redirects back with a code, and a token
/// endpoint that checks the code, the redirect URI and PKCE and returns an RS256 ID token with the request's nonce. It
/// also serves any JSON document added with <see cref="Serve"/>, such as an OAuth client's metadata document. Offline:
/// nothing leaves the machine.
/// </summary>
public sealed class FakeOidcProvider : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly RSA _key = RSA.Create(2048);
    private readonly string _kid = Guid.NewGuid().ToString("N")[..12];
    private readonly ConcurrentDictionary<string, (string ClientId, string RedirectUri, string? Nonce, string? Challenge, FakeOidcUser User)> _codes = new();
    private readonly ConcurrentDictionary<string, (JsonObject Document, string ContentType)> _documents = new(StringComparer.Ordinal);

    private FakeOidcProvider(WebApplication app) => _app = app;

    /// <summary>The provider's issuer and base URL (<c>http://127.0.0.1:{port}</c>).</summary>
    public string Authority { get; private set; } = "";

    /// <summary>The client id the host is registered with.</summary>
    public string ClientId { get; init; } = "aronia-host";

    /// <summary>Who signs in at the authorization endpoint.</summary>
    public FakeOidcUser User { get; set; } = new("user-1", "kari@example.com", "Kari Nordmann");

    /// <summary>The time ID tokens are issued at (the host's fake clock, if it validates lifetimes against it).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>How many sign-ins the authorization endpoint has answered.</summary>
    public int SignIns { get; private set; }

    /// <summary>Configuration for a host that signs in through this provider (<c>Aronia:Identity:Oidc:*</c>).</summary>
    public IReadOnlyDictionary<string, string?> HostConfiguration => new Dictionary<string, string?>
    {
        ["Aronia:Identity:Oidc:Authority"] = Authority,
        ["Aronia:Identity:Oidc:ClientId"] = ClientId,
        ["Aronia:Identity:Oidc:RequireHttpsMetadata"] = "false",
    };

    /// <summary>
    /// Configuration for a host that signs in through this provider as one of several, named <paramref name="name"/>
    /// (<c>Aronia:Identity:Providers:{name}:*</c>; its callback is <c>/oauth/callback/{name}</c>).
    /// </summary>
    public IReadOnlyDictionary<string, string?> ProviderConfiguration(string name) => new Dictionary<string, string?>
    {
        [$"Aronia:Identity:Providers:{name}:Authority"] = Authority,
        [$"Aronia:Identity:Providers:{name}:ClientId"] = ClientId,
        [$"Aronia:Identity:Providers:{name}:RequireHttpsMetadata"] = "false",
    };

    /// <summary>Serves a JSON document at a path (<c>/clients/agent.json</c>), as <paramref name="contentType"/>; returns its URL.</summary>
    public string Serve(string path, JsonObject document, string contentType = "application/json")
    {
        _documents[path] = (document, contentType);
        return Authority + path;
    }

    public static async Task<FakeOidcProvider> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(AroniaTestHost.WithoutFileWatching);
        builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var provider = new FakeOidcProvider(app);
        provider.MapRoutes();
        await app.StartAsync().ConfigureAwait(false);
        provider.Authority = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        return provider;
    }

    // The routes read Authority per request: the port is known only once the app started.
    private void MapRoutes()
    {
        _app.MapGet("/.well-known/openid-configuration", () => Results.Text(new JsonObject
        {
            ["issuer"] = Authority,
            ["authorization_endpoint"] = Authority + "/authorize",
            ["token_endpoint"] = Authority + "/token",
            ["jwks_uri"] = Authority + "/jwks",
            ["response_types_supported"] = new JsonArray("code"),
            ["subject_types_supported"] = new JsonArray("public"),
            ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            ["code_challenge_methods_supported"] = new JsonArray("S256"),
            ["scopes_supported"] = new JsonArray("openid", "profile", "email"),
        }.ToJsonString(), "application/json"));
        _app.MapGet("/jwks", () =>
        {
            var p = _key.ExportParameters(false);
            return Results.Text(new JsonObject
            {
                ["keys"] = new JsonArray(new JsonObject { ["kty"] = "RSA", ["use"] = "sig", ["alg"] = "RS256", ["kid"] = _kid, ["n"] = B64(p.Modulus!), ["e"] = B64(p.Exponent!) }),
            }.ToJsonString(), "application/json");
        });
        _app.MapGet("/authorize", (HttpContext context) =>
        {
            var q = context.Request.Query;
            if (q["client_id"] != ClientId || q["response_type"] != "code" || string.IsNullOrEmpty(q["redirect_uri"]))
            {
                return Results.BadRequest("invalid authorization request");
            }
            var code = B64(RandomNumberGenerator.GetBytes(24));
            _codes[code] = (ClientId, q["redirect_uri"].ToString(), q["nonce"].ToString(), q["code_challenge"].ToString(), User);
            SignIns++;
            var redirect = $"{q["redirect_uri"]}{(q["redirect_uri"].ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?')}code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(q["state"].ToString())}";
            return Results.Redirect(redirect);
        });
        _app.MapPost("/token", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync().ConfigureAwait(false);
            if (form["grant_type"] != "authorization_code" || !_codes.TryRemove(form["code"].ToString(), out var grant) || grant.RedirectUri != form["redirect_uri"] ||
                (form["client_id"].Count > 0 && form["client_id"] != grant.ClientId))
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            }
            if (!string.IsNullOrEmpty(grant.Challenge) && B64(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != grant.Challenge)
            {
                return Results.Json(new { error = "invalid_grant", error_description = "PKCE" }, statusCode: 400);
            }
            var now = Now();
            var claims = new JsonObject
            {
                ["iss"] = Authority,
                ["sub"] = grant.User.Subject,
                ["aud"] = grant.ClientId,
                ["iat"] = now.ToUnixTimeSeconds(),
                ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
                ["exp"] = now.AddMinutes(10).ToUnixTimeSeconds(),
                ["nonce"] = grant.Nonce,
                ["email"] = grant.User.Email,
                ["name"] = grant.User.Name,
            };
            if (grant.User.EmailVerified is { } verified)
            {
                claims["email_verified"] = verified;
            }
            foreach (var (claim, value) in grant.User.Claims ?? [])
            {
                claims[claim] = value?.DeepClone();
            }
            return Results.Text(new JsonObject
            {
                ["access_token"] = B64(RandomNumberGenerator.GetBytes(24)),
                ["token_type"] = "Bearer",
                ["expires_in"] = 600,
                ["id_token"] = Sign(claims),
            }.ToJsonString(), "application/json");
        });
        _app.MapGet("/{**path}", (HttpContext context) =>
            _documents.TryGetValue(context.Request.Path.Value ?? "", out var served) ? Results.Text(served.Document.ToJsonString(), served.ContentType) : Results.NotFound());
    }

    private string Sign(JsonObject claims)
    {
        var header = B64(Encoding.UTF8.GetBytes(new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = _kid }.ToJsonString()));
        var payload = B64(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signature = _key.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{B64(signature)}";
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync().ConfigureAwait(false);
        _key.Dispose();
    }
}

/// <summary>Who signs in at a <see cref="FakeOidcProvider"/>; <paramref name="EmailVerified"/> is the ID token's <c>email_verified</c> (null leaves it out).</summary>
public sealed record FakeOidcUser(string Subject, string? Email, string? Name, bool? EmailVerified = true)
{
    /// <summary>More ID token claims (<c>"groups": ["cms-editors"]</c>, say, for role mapping).</summary>
    public JsonObject? Claims { get; init; }
}
