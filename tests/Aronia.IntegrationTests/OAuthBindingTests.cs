using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// The G-B verifier's findings on the first-party CLI client: first-party status is decided once at authorize time
/// (never from a token request's Host), codes and refresh tokens are bound to the issuer they were issued at, no fetched
/// document that looks like the CLI is a client, and the CLI client gets tokens for the Authoring API only.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static string CliClientIdOf(Setup setup) => setup.Host.Address!.GetLeftPart(UriPartial.Authority) + "/oauth/clients/aronia-cli";

    private static (Uri Url, string Verifier) CliAuthorizeUrl(Setup setup, string redirect, string? resource = null)
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var query = $"response_type=code&client_id={Uri.EscapeDataString(CliClientIdOf(setup))}&redirect_uri={Uri.EscapeDataString(redirect)}&state=s1" +
            $"&scope={Uri.EscapeDataString("content:read content:write")}&code_challenge={challenge}&code_challenge_method=S256";
        if (resource is not null)
        {
            query += "&resource=" + Uri.EscapeDataString(resource);
        }
        return (new Uri(setup.Host.Address!, "/oauth/authorize?" + query), verifier);
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> TokenWithHostAsync(Setup setup, Dictionary<string, string> form, string host)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(setup.Host.Address!, "/oauth/token")) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Host = host;
        using var response = await http.SendAsync(request, Ct);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    [Fact]
    public async Task A_client_document_that_looks_like_the_cli_is_refused_and_a_spoofed_host_gets_nothing()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();

        // A third party serves a document at another host's /oauth/clients/aronia-cli, with a redirect it controls. It
        // isn't fetched, so it never reaches consent (and could never pass for the CLI by naming that host in a token request).
        var otherHost = new Uri(setup.Oidc.Authority).Authority;
        var lookalike = setup.Oidc.Serve("/oauth/clients/aronia-cli", new JsonObject
        {
            ["client_id"] = setup.Oidc.Authority + "/oauth/clients/aronia-cli",
            ["client_name"] = "Aronia CLI",
            ["redirect_uris"] = new JsonArray("https://evil.example.com/callback"),
        });
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(new string('v', 43)))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using (var page = await browser.GetAsync(new Uri(setup.Host.Address!, $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(lookalike)}" +
            $"&redirect_uri={Uri.EscapeDataString("https://evil.example.com/callback")}&code_challenge={challenge}&code_challenge_method=S256")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
            Assert.Null(page.Headers.Location);
            Assert.Contains("Aronia CLI client other than this host", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // A code is redeemed at the issuer it was issued at: a token request naming another host (Host header) is refused,
        // and doesn't use the code up.
        var (url, verifier, _) = AuthorizeUrl(setup, resource: new Uri(setup.Host.Address!, "/api/authoring/v1").ToString());
        var code = Param(await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri)), "code");
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId, ["code_verifier"] = verifier,
        };
        var (status, body) = await TokenWithHostAsync(setup, form, otherHost);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", (string?)body["error"]);
        Assert.Contains("issuer", (string?)body["error_description"], StringComparison.Ordinal);
        (status, body) = await TokenAsync(setup, form);
        Assert.True(status == HttpStatusCode.OK, body.ToJsonString());

        // So is a refresh token.
        var refresh = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)body["refresh_token"]!, ["client_id"] = setup.ClientId };
        (status, var refused) = await TokenWithHostAsync(setup, refresh, otherHost);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", (string?)refused["error"]);
        (status, var refreshed) = await TokenAsync(setup, refresh);
        Assert.True(status == HttpStatusCode.OK, refreshed.ToJsonString());

        // The third party's tokens (here for the Authoring API) stay an agent's: they can't mint tokens.
        using var client = setup.Host.CreateAuthoringClient((string)refreshed["access_token"]!);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostJson("tokens", new JsonObject { ["name"] = "x", ["agent"] = true })).Status);
    }

    [Fact]
    public async Task The_cli_client_signs_in_for_the_authoring_api_only_on_a_loopback_ip()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var mcp = new Uri(setup.Host.Address!, "/mcp").ToString();

        // Asking for the MCP server: invalid_target at the (loopback) redirect URI.
        var (toMcp, _) = CliAuthorizeUrl(setup, "http://127.0.0.1:50123/callback", resource: mcp);
        using (var redirect = await browser.GetAsync(toMcp))
        {
            Assert.Equal("invalid_target", Param(redirect.Headers.Location!, "error"));
        }
        // A localhost redirect isn't registered (RFC 8252 section 8.3: loopback IP literals only).
        var (localhost, _) = CliAuthorizeUrl(setup, "http://localhost:50123/callback");
        using (var page = await browser.GetAsync(localhost))
        {
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
            Assert.Null(page.Headers.Location);
        }

        // Without a resource, the CLI's token is for the Authoring API: the person's own there, refused by /mcp.
        var redirectUri = "http://127.0.0.1:50123/callback";
        var (url, verifier) = CliAuthorizeUrl(setup, redirectUri);
        var back = await browser.AuthorizeAsync(url, new Uri(redirectUri));
        Assert.Contains("Aronia CLI", browser.ConsentHtml, StringComparison.Ordinal);
        var (status, tokens) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = Param(back, "code"), ["redirect_uri"] = redirectUri, ["client_id"] = CliClientIdOf(setup), ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, tokens.ToJsonString());
        var access = (string)tokens["access_token"]!;
        using (var client = setup.Host.CreateAuthoringClient(access))
        {
            var meta = (await client.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
            Assert.False((bool?)meta["actor"]!["agent"]);
            Assert.Equal("aronia-cli", (string?)meta["actor"]!["client"]);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, access));
        // A refresh can't move it to the MCP server either.
        var (refreshStatus, refused) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = CliClientIdOf(setup), ["resource"] = mcp,
        });
        Assert.Equal(HttpStatusCode.BadRequest, refreshStatus);
        Assert.Equal("invalid_target", (string?)refused["error"]);
    }

    [Fact]
    public async Task An_unset_issuer_outside_development_stops_the_host()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(extra: new()
        {
            ["Aronia:Environment"] = "staging",
            ["Aronia:Authoring:DevelopmentToken"] = null,
        }));
        Assert.Contains("Aronia:Identity:Issuer isn't set, and the environment isn't development", failure.ToString(), StringComparison.Ordinal);

        // Set, the host starts, and the issuer it names is the configured one whatever a request's Host says.
        await using var configured = await StartAsync(extra: new()
        {
            ["Aronia:Environment"] = "staging",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:Issuer"] = "https://cms.example.com/",
        });
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(configured.Host.Address!, "/.well-known/oauth-authorization-server"));
        request.Headers.Host = "evil.example.net";
        using var response = await http.SendAsync(request, Ct);
        Assert.Equal("https://cms.example.com", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["issuer"]);
    }
}
