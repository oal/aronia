using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;

namespace Aronia.AspNetCore;

/// <summary>
/// Turns an Authoring API request into an actor. The seam for real tokens: personal access tokens and OAuth
/// access tokens arrive with identity, behind this same interface. Query API tokens (read and preview tokens) are a
/// separate mechanism and never authenticate here.
/// </summary>
public interface IAuthoringAuthenticator
{
    /// <summary>Returns the actor, or throws an <c>unauthenticated</c> problem.</summary>
    ValueTask<Actor> AuthenticateAsync(HttpContext context);
}

/// <summary>
/// The Authoring API's sign-in: personal access tokens (<c>aru_</c>) and service tokens (<c>ars_</c>), validated by
/// the domain core (<see cref="TokenAuthenticator"/>), which carry the client's name and whether it is an agent; and,
/// in a development environment from loopback only, <c>Aronia:Authoring:DevelopmentToken</c>, which signs in as the
/// local developer identity and reads the client from <c>Aronia-Client</c> and <c>Aronia-Agent: true</c> (both
/// self-reported, so they drive defaults and labels, never boundaries).
/// </summary>
internal sealed class DevelopmentTokenAuthenticator(IOptions<AroniaHostOptions> options, TokenAuthenticator tokens) : IAuthoringAuthenticator
{
    public async ValueTask<Actor> AuthenticateAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header))
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.MissingToken, "The Authoring API needs a token.",
                "Send 'Authorization: Bearer <token>': a personal access token (tokens.create), or in development the local identity (POST /api/authoring/v1/auth/local).");
        }
        const string scheme = "Bearer ";
        var token = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
        var expected = options.Value.Authoring.DevelopmentToken;
        var isDevelopment = options.Value.EnvironmentKind == EnvironmentKind.Development;
        // The development token counts only from loopback, for a loopback host, and not from a web page (DNS rebinding and
        // cross-site requests; the same checks as POST /auth/local).
        if (expected is not null && isDevelopment && IsLoopback(context) && LocalRequestRefusal(context.Request) is null && FixedTimeEquals(token, expected))
        {
            var client = context.Request.Headers["Aronia-Client"].ToString() is { Length: > 0 and <= 64 } name ? name : "development-token";
            var agent = string.Equals(context.Request.Headers["Aronia-Agent"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
            return Actor.LocalDeveloper(client) with { Agent = agent };
        }
        if (TokenAuthenticator.IsAroniaToken(token))
        {
            return await tokens.AuthenticateAsync(token, context.RequestAborted).ConfigureAwait(false);
        }
        throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, "The token isn't valid here.",
            "Check the token. The development token works only in a development environment and from loopback.");
    }

    /// <summary>Whether the request comes from loopback. An unknown remote address isn't loopback.</summary>
    internal static bool IsLoopback(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address);

    /// <summary>
    /// Why a loopback request may not act as the local developer, or null when it may: a web page in the developer's
    /// browser must not reach the local identity. DNS rebinding sends a foreign host name to 127.0.0.1 (refused by the
    /// Host check), and a cross-site page sends its <c>Origin</c> or <c>Sec-Fetch-Site: cross-site</c>.
    /// </summary>
    internal static (string Message, string Hint)? LocalRequestRefusal(HttpRequest request)
    {
        if (!IsLoopbackHost(request.Host.Host))
        {
            return ($"The local developer identity is only for requests to a loopback host, not '{request.Host.Host}'.",
                "Call it as http://localhost:<port>, http://127.0.0.1:<port> or http://[::1]:<port>.");
        }
        var sameOrigin = string.Equals(request.Headers["Sec-Fetch-Site"].ToString(), "same-origin", StringComparison.OrdinalIgnoreCase);
        // A form post from a page with Referrer-Policy: no-referrer (the host's sign-in page) carries Origin: null; the
        // browser's Sec-Fetch-Site still says it came from this origin.
        if (request.Headers.Origin.ToString() is { Length: > 0 } origin && !(origin == "null" && sameOrigin) &&
            !(Uri.TryCreate(origin, UriKind.Absolute, out var originUri) && IsLoopbackHost(originUri.Host is "::1" ? "[::1]" : originUri.Host)))
        {
            return ($"The local developer identity isn't for a page from '{origin}'.", "Call it from the CLI or a script, not from a web page.");
        }
        if (string.Equals(request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            return ("The local developer identity isn't for a cross-site request.", "Call it from the CLI or a script, not from a web page.");
        }
        return null;
    }

    /// <summary>Whether a host name (without its port) names this machine: <c>localhost</c>, <c>127.0.0.1</c> or <c>[::1]</c>.</summary>
    internal static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "[::1]" or "::1";

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
}

/// <summary>
/// Decides what a Query API request may read (docs/spec/09-security.md#who-can-read-published-content): the seam for
/// another way to authenticate readers. It returns the reader (the visibilities it unlocks), the source (published, or a
/// preview token's stack), and whether the response depends on who asks; or throws a problem.
/// </summary>
public interface IQueryAccess
{
    ValueTask<QueryAccess> AuthorizeAsync(HttpContext context, string siteId);
}

/// <summary>What a Query API request may read: who reads, from which source, and whether the response is personal (never in shared caches).</summary>
public sealed record QueryAccess(Aronia.Query.Reader Reader, Aronia.Query.ReadSource Source, bool Personal)
{
    /// <summary>The preview token the request reads through (its stack's asset URLs are bound to it), else null.</summary>
    public Aronia.Media.PreviewTokenGrant? PreviewToken { get; init; }
}

/// <summary>
/// The default Query API access: without a token, the public entries of a public site (a site listed in
/// <c>Aronia:Query:PrivateSites</c> needs a token); with a read token (<c>arr_</c>) for the site, its public and
/// signed-in entries and the visibility groups the token unlocks; with a preview token (<c>arp_</c>) for the site, its
/// stack (the shared drafts if it names them, then its changesets in order) over published content, every visibility.
/// A token for another site is refused, and authoring tokens are refused here. Every response read with a token is
/// personal.
/// </summary>
internal sealed class TokenQueryAccess(TokenAuthenticator tokens, Aronia.Query.QueryOptions options) : IQueryAccess
{
    private static readonly object AuthenticatedKey = new();

    public async ValueTask<QueryAccess> AuthorizeAsync(HttpContext context, string siteId)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header))
        {
            if (options.PrivateSites.Contains(siteId, StringComparer.Ordinal))
            {
                throw Fail.Unauthenticated(UnauthenticatedReason.MissingToken, $"The site '{siteId}' isn't public: reading it needs a read token.",
                    "Send 'Authorization: Bearer arr_…' from the front end's server (never from a browser).");
            }
            return new QueryAccess(Aronia.Query.Reader.Anonymous, Aronia.Query.ReadSource.Published, Personal: false);
        }
        const string scheme = "Bearer ";
        var token = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
        if (!TokenAuthenticator.IsAroniaToken(token))
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.InvalidToken, "The token isn't valid on the Query API.", "Send a read token: 'Authorization: Bearer arr_…'.");
        }
        // Once per request: GET /sites asks for every served site with the same token.
        if (context.Items.TryGetValue(AuthenticatedKey, out var kept) is false || kept is not (string keptToken, Aronia.Storage.TokenRow keptRow) || keptToken != token)
        {
            keptRow = await tokens.AuthenticateQueryTokenAsync(token, context.RequestAborted).ConfigureAwait(false);
            context.Items[AuthenticatedKey] = (token, keptRow);
        }
        var row = keptRow;
        if (row.SiteId != siteId)
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"The {row.Kind} token is for the site '{row.SiteId}', not '{siteId}'.", $"Use a {row.Kind} token for this site.");
        }
        if (row.Kind == TokenKinds.Preview)
        {
            var layers = new List<Guid>();
            if ((bool?)row.Details["shared"] == true)
            {
                layers.Add(Aronia.Query.StackSource.SharedLayer);
            }
            layers.AddRange(row.Details["changesets"]?.AsArray().Select(c => Guid.TryParse((string?)c, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty) ?? []);
            return new QueryAccess(Aronia.Query.Reader.Preview, new Aronia.Query.StackSource(layers), Personal: true)
            {
                PreviewToken = row.ExpiresAt is { } expires ? new Aronia.Media.PreviewTokenGrant(row.Id, expires) : null,
            };
        }
        var groups = row.Details["groups"]?.AsArray().Select(g => (string?)g).OfType<string>() ?? [];
        return new QueryAccess(Aronia.Query.Reader.WithGroups(groups), Aronia.Query.ReadSource.Published, Personal: true);
    }
}
