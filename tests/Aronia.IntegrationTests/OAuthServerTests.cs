using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// M8-B1's done-when (docs/spec/12-roadmap.md): an MCP client registers dynamically (an allow-listed redirect host) and
/// connects; consent is remembered and asked again when it should be; connections are listed and revoked through the
/// API; the device flow signs the CLI in; a CI client gets a token with client credentials and acts with its roles.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static (Uri Url, string Verifier, string State) AuthorizeFor(Setup setup, string clientId, string redirect, string scope = "content:read content:write")
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var state = Guid.NewGuid().ToString("N");
        var url = new Uri(setup.Host.Address!, $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(redirect)}" +
            $"&state={state}&scope={Uri.EscapeDataString(scope)}&code_challenge={challenge}&code_challenge_method=S256");
        return (url, verifier, state);
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> RegisterClientAsync(Setup setup, JsonObject metadata)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync(new Uri(setup.Host.Address!, "/oauth/register"), new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    /// <summary>Signs in through the fake provider and answers the consent page (when there is one); returns the token response.</summary>
    private static async Task<JsonObject> ConnectWithAsync(Setup setup, string clientId, string redirect, string scope = "content:read content:write", Action<string?>? consent = null)
    {
        using var browser = new SignInBrowser();
        var (url, verifier, state) = AuthorizeFor(setup, clientId, redirect, scope);
        var back = await browser.AuthorizeAsync(url, new Uri(redirect), provider: "oidc", scopes: scope.Split(' '), cancellationToken: Ct);
        consent?.Invoke(browser.Url?.AbsolutePath == "/oauth/consent" ? browser.Html : null);
        Assert.Equal(state, Param(back, "state"));
        var (status, tokens) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = Param(back, "code"), ["redirect_uri"] = redirect, ["client_id"] = clientId, ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, tokens.ToJsonString());
        return tokens;
    }

    [Fact]
    public async Task An_mcp_host_registers_dynamically_with_an_allowed_redirect_and_connects()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Identity:Registration:RedirectHosts:0"] = "assistant.example.com",
            ["Aronia:Identity:Registration:PerIpPerHour"] = "2",
        });
        var host = setup.Host;
        var metadata = (await new HttpClient().GetFromJsonNodeAsync(new Uri(host.Address!, "/.well-known/oauth-authorization-server")))!;
        Assert.Equal(host.Address!.ToString().TrimEnd('/') + "/oauth/register", (string?)metadata["registration_endpoint"]);

        using (var answer = await new HttpClient().GetAsync(new Uri(host.Address!, "/.well-known/oauth-authorization-server"), Ct))
        {
            Assert.Equal("nosniff", Assert.Single(answer.Headers.GetValues("X-Content-Type-Options")));
        }

        // Strictly validated: a confidential client, a redirect host nobody allowed, no name.
        var (status, refused) = await RegisterClientAsync(setup, new JsonObject
        {
            ["client_name"] = "Secret keeper", ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback"), ["token_endpoint_auth_method"] = "client_secret_basic",
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_client_metadata", (string?)refused["error"]);
        (status, refused) = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Evil", ["redirect_uris"] = new JsonArray("https://evil.example.net/callback") });
        Assert.Equal("invalid_redirect_uri", (string?)refused["error"]);
        (status, refused) = await RegisterClientAsync(setup, new JsonObject { ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback") });
        Assert.Equal("invalid_client_metadata", (string?)refused["error"]);
        // A NUL character anywhere in the metadata is a bad request, never a 500.
        (status, refused) = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Nul", ["redirect_uris"] = new JsonArray("https://assistant.example.com/call\0back") });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_client_metadata", (string?)refused["error"]);

        // Nor is a line break, which System.Uri ignores at the end.
        (status, refused) = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Broken", ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback\n") });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_redirect_uri"), (status, (string?)refused["error"]));
        Assert.False(Aronia.Identity.AuthorizationServer.RedirectMatches("http://127.0.0.1/callback", "http://127.0.0.1:4711/callback\n"));

        // Nor an address that .NET throws on, wherever one is read.
        foreach (var malformed in new[] { "\\\\\u202E", "https://\u200E\u200E\u200E\u2066/" })
        {
            (status, refused) = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Malformed", ["redirect_uris"] = new JsonArray(malformed) });
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_redirect_uri"), (status, (string?)refused["error"]));
            (status, refused) = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Malformed", ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback"), ["client_uri"] = malformed });
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_client_metadata"), (status, (string?)refused["error"]));
            Assert.False(Aronia.Identity.AuthorizationServer.RedirectMatches("http://127.0.0.1/callback", malformed));
            Assert.Null(Aronia.Identity.AuthorizationServer.AudienceOf("https://cms.example.com", malformed));
            using var http = new HttpClient();
            using var authorize = await http.GetAsync(AuthorizeFor(setup, malformed, "http://127.0.0.1/callback").Url, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, authorize.StatusCode);
            using var signOut = new HttpRequestMessage(HttpMethod.Post, new Uri(setup.Host.Address!, "/auth/signout"));
            signOut.Headers.TryAddWithoutValidation("Origin", malformed);
            using var handler = new SocketsHttpHandler { RequestHeaderEncodingSelector = (_, _) => Encoding.UTF8 };
            using var utf8 = new HttpClient(handler);
            using var signedOut = await utf8.SendAsync(signOut, Ct);
            Assert.InRange((int)signedOut.StatusCode, 400, 499);
        }

        // An allowed host registers: a public client, no secret, no registration access token.
        var (created, registered) = await RegisterClientAsync(setup, new JsonObject
        {
            ["client_name"] = "Example Assistant‮", ["redirect_uris"] = new JsonArray("https://assistant.example.com/callback"),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"), ["token_endpoint_auth_method"] = "none", ["software_id"] = "ignored",
        });
        Assert.True(created == HttpStatusCode.Created, registered.ToJsonString());
        var clientId = (string)registered["client_id"]!;
        Assert.StartsWith("dcr_", clientId, StringComparison.Ordinal);
        Assert.Equal("none", (string?)registered["token_endpoint_auth_method"]);
        Assert.Null(registered["client_secret"]);
        Assert.Null(registered["registration_access_token"]);
        Assert.Equal("Example Assistant", (string?)registered["client_name"]);

        // It connects: the consent page says it registered itself (its name unverified) and where it returns to.
        string? page = null;
        var tokens = await ConnectWithAsync(setup, clientId, "https://assistant.example.com/callback", consent: html => page = html);
        Assert.Contains("registered itself", page, StringComparison.Ordinal);
        Assert.Contains("assistant.example.com", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, (string)tokens["access_token"]!));
        await using (var claude = await ConnectAsync(setup, (string)tokens["access_token"]!))
        {
            var me = Structured(await claude.CallToolAsync("whoami", cancellationToken: Ct));
            Assert.Equal("Example Assistant (assistant.example.com)", (string?)me["actor"]!["client"]);
        }
        // A redirect URI it didn't register is refused as for any client.
        using (var other = new SignInBrowser())
        {
            var (url, _, _) = AuthorizeFor(setup, clientId, "https://assistant.example.com/elsewhere");
            var error = await Assert.ThrowsAsync<SignInBrowserException>(() => other.FollowAsync(url, cancellationToken: Ct));
            Assert.Equal(400, error.Status);
        }

        // Loopback is always allowed (native apps); the per-IP cap stops a flood (2 registrations an hour here).
        Assert.Equal(HttpStatusCode.Created, (await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Native", ["redirect_uris"] = new JsonArray("http://127.0.0.1/cb") })).Status);
        var flood = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Flood", ["redirect_uris"] = new JsonArray("http://[::1]/cb") });
        Assert.Equal((HttpStatusCode)429, flood.Status);

        // Clients registered and never connected go after a day (the declared job); the connected one stays while its connection lasts.
        var clients = (await host.Authoring.GetJson("clients?kind=dynamic")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(2, clients.Count);
        host.Clock.Advance(TimeSpan.FromDays(2));
        (await host.Authoring.PostJson("jobs/oauth.registrations/run")).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        var left = (await host.Authoring.GetJson("clients?kind=dynamic")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(clientId, (string?)Assert.Single(left)!["id"]);
    }

    [Fact]
    public async Task Consent_is_remembered_within_a_connection_asked_again_for_more_and_forgotten_when_revoked()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var clientId = setup.Oidc.Authority + "/assistant/client.json";
        const string redirect = "https://assistant.example.com/callback";
        setup.Oidc.Serve("/assistant/client.json", new JsonObject
        {
            ["client_id"] = clientId, ["client_name"] = "Example Assistant", ["redirect_uris"] = new JsonArray(redirect), ["token_endpoint_auth_method"] = "none",
        });

        string? page = "none";
        await ConnectWithAsync(setup, clientId, redirect, consent: html => page = html);
        Assert.NotNull(page);
        // The same scopes again: no consent page, and no new connection (the code is the connection's).
        var again = await ConnectWithAsync(setup, clientId, redirect, consent: html => page = html);
        Assert.Null(page);
        Assert.Equal("content:read content:write", (string?)again["scope"]);
        // Fewer: not asked either, and the tokens carry only what was asked for, also after a refresh.
        var fewer = await ConnectWithAsync(setup, clientId, redirect, scope: "content:read", consent: html => page = html);
        Assert.Null(page);
        Assert.Equal("content:read", (string?)fewer["scope"]);
        var (_, refreshed) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)fewer["refresh_token"]!, ["client_id"] = clientId });
        Assert.Equal("content:read", (string?)refreshed["scope"]);
        var kari = await ConnectionsOfKariAsync(setup);
        Assert.Single(kari);

        // More than the connection has: asked, and a new connection.
        await ConnectWithAsync(setup, clientId, redirect, scope: "content:read content:write content:publish", consent: html => page = html);
        Assert.NotNull(page);
        kari = await ConnectionsOfKariAsync(setup);
        Assert.Equal(2, kari.Count);

        // Revoked, the consent is forgotten: asked again.
        foreach (var connection in kari)
        {
            (await host.Authoring.PostJson($"connections/{connection!["id"]}/revoke")).Expect(HttpStatusCode.OK);
        }
        await ConnectWithAsync(setup, clientId, redirect, consent: html => page = html);
        Assert.NotNull(page);

        // A loopback redirect (any app on the computer can claim one) is asked every time.
        page = null;
        await ConnectWithAsync(setup, setup.ClientId, setup.RedirectUri, consent: html => page = html);
        page = null;
        await ConnectWithAsync(setup, setup.ClientId, setup.RedirectUri, consent: html => page = html);
        Assert.NotNull(page);
    }

    private static async Task<List<JsonNode?>> ConnectionsOfKariAsync(Setup setup) =>
        [.. (await setup.Host.Authoring.GetJson("connections?all=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Where(c => (string?)c!["user"] == "kari@example.com" && ((string?)c["clientId"])!.EndsWith("/assistant/client.json", StringComparison.Ordinal))];

    [Fact]
    public async Task Connections_are_listed_and_revoked_through_the_api_within_the_actors_rights()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Roles:keeper:0"] = "tokens.manage",
            ["Aronia:Access:Roles:keeper:1"] = "content.read",
            ["Aronia:Access:Grants:keeper@example.com:Roles:0"] = "keeper",
        });
        var host = setup.Host;
        using var browser = new Browser();
        var (first, _, _) = await SignInAsync(setup, browser);
        var (second, _, _) = await SignInAsync(setup, browser);
        // Kari reads her own connections with a token of hers (the CLI's sign-in would do the same).
        using var kari = host.CreateAuthoringClient(await TokenForAsync(setup, "kari@example.com", ["content:read"]));
        var mine = (await kari.GetJson("connections")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(2, mine.Count);
        Assert.All(mine, c =>
        {
            Assert.Equal("Claude (127.0.0.1)", (string?)c!["client"]);
            Assert.Equal("metadata", (string?)c["kind"]);
            Assert.Equal("mcp", (string?)c["audience"]);
        });
        Assert.Equal("missingPermission", (string?)(await kari.GetJson("connections?all=true")).Expect(HttpStatusCode.Forbidden).Json["reason"]);

        // Revoking one stops its tokens at once; the other keeps working.
        var target = (string)mine[0]!["id"]!;
        var revoked = (await kari.PostJson($"connections/{target}/revoke")).Expect(HttpStatusCode.OK).Json;
        Assert.NotNull(revoked["revokedAt"]);
        var statuses = new[] { await McpStatusAsync(setup, (string)first["access_token"]!), await McpStatusAsync(setup, (string)second["access_token"]!) };
        Assert.Contains(HttpStatusCode.Unauthorized, statuses);
        Assert.Contains(HttpStatusCode.OK, statuses);
        Assert.Single((await kari.GetJson("connections")).Json["items"]!.AsArray());
        Assert.Equal(2, (await kari.GetJson("connections?ended=true")).Json["items"]!.AsArray().Count);
        Assert.Single(await EventsAsync(setup, "authorization.revoked"));

        // Someone else's: not found without tokens.manage; with it, only within the owner's permissions (an editor's are beyond the keeper's).
        using var stranger = host.CreateAuthoringClient(await TokenForAsync(setup, "keeper@example.com", ["content:read", "admin"]));
        var live = (string)(await kari.GetJson("connections")).Json["items"]![0]!["id"]!;
        using var reader = host.CreateAuthoringClient(await TokenForAsync(setup, "kari@example.com", ["content:read"]));
        Assert.Equal(2, (await stranger.GetJson("connections?all=true&ended=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Count);
        Assert.Equal("missingPermission", (string?)(await stranger.PostJson($"connections/{live}/revoke")).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        Assert.Equal("connection", (string?)(await reader.PostJson($"connections/{Guid.NewGuid()}/revoke")).Expect(HttpStatusCode.NotFound).Json["reason"]);
        (await host.Authoring.PostJson($"connections/{live}/revoke")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)second["access_token"]!));
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> DeviceAsync(Setup setup, string path, Dictionary<string, string> form)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync(new Uri(setup.Host.Address!, path), new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    [Fact]
    public async Task The_device_flow_signs_the_cli_in_after_the_person_enters_the_code_and_approves()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var cli = host.Address!.ToString().TrimEnd('/') + "/oauth/clients/aronia-cli";
        var metadata = (await new HttpClient().GetFromJsonNodeAsync(new Uri(host.Address!, "/.well-known/oauth-authorization-server")))!;
        Assert.Contains("urn:ietf:params:oauth:grant-type:device_code", metadata["grant_types_supported"]!.AsArray().Select(g => (string?)g));

        // Only the CLI gets device codes.
        var (_, body) = await DeviceAsync(setup, "/oauth/device_authorization", new() { ["client_id"] = setup.ClientId });
        Assert.Equal("unauthorized_client", (string?)body["error"]);

        var (_, device) = await DeviceAsync(setup, "/oauth/device_authorization", new() { ["client_id"] = cli, ["scope"] = "content:read content:write" });
        var deviceCode = (string)device["device_code"]!;
        var userCode = (string)device["user_code"]!;
        Assert.Matches("^[BCDFGHJKLMNPQRSTVWXZ]{4}-[BCDFGHJKLMNPQRSTVWXZ]{4}$", userCode);
        Assert.Equal(5, (int)device["interval"]!);
        Assert.Equal(600, (int)device["expires_in"]!);
        Dictionary<string, string> Poll() => new() { ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = deviceCode, ["client_id"] = cli };

        // Polling: pending, then slow_down when it polls sooner than the interval.
        Assert.Equal("authorization_pending", (string?)(await TokenAsync(setup, Poll())).Body["error"]);
        Assert.Equal("slow_down", (string?)(await TokenAsync(setup, Poll())).Body["error"]);
        host.Clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("authorization_pending", (string?)(await TokenAsync(setup, Poll())).Body["error"]);

        // A wrong code is a page with the reason; the right one (typed loosely) leads to sign-in and a consent page showing the code.
        using var browser = new SignInBrowser();
        var wrong = await Assert.ThrowsAsync<SignInBrowserException>(() => browser.ApproveDeviceAsync(new Uri((string)device["verification_uri"]!), "BBBB-BBBB", "oidc", cancellationToken: Ct));
        Assert.Equal(400, wrong.Status);
        Assert.Contains("That code isn", wrong.Body, StringComparison.Ordinal);
        var done = await browser.ApproveDeviceAsync(new Uri((string)device["verification_uri"]!), userCode.Replace("-", " ", StringComparison.Ordinal).ToLowerInvariant(), "oidc",
            cancellationToken: Ct);
        Assert.Contains("Signed in", done, StringComparison.Ordinal);
        Assert.Contains(userCode, done, StringComparison.Ordinal);

        host.Clock.Advance(TimeSpan.FromSeconds(10));
        var (ok, tokens) = await TokenAsync(setup, Poll());
        Assert.True(ok == HttpStatusCode.OK, tokens.ToJsonString());
        Assert.StartsWith("aro_", (string?)tokens["access_token"], StringComparison.Ordinal);
        Assert.StartsWith("aror_", (string?)tokens["refresh_token"], StringComparison.Ordinal);
        // The same shape as the browser sign-in: the person's own token, the CLI's, for the Authoring API only.
        using (var asKari = host.CreateAuthoringClient((string)tokens["access_token"]!))
        {
            var meta = (await asKari.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("kari@example.com", (string?)meta["actor"]!["id"]);
            Assert.Equal("aronia-cli", (string?)meta["actor"]!["client"]);
            Assert.False((bool)meta["actor"]!["agent"]!);
            // It may mint the agent token (the agent-token rule), and nothing else.
            (await asKari.PostJson("tokens", new JsonObject { ["name"] = "agent", ["agent"] = true })).Expect(HttpStatusCode.Created);
            Assert.Equal(HttpStatusCode.Forbidden, (await asKari.PostJson("tokens", new JsonObject { ["name"] = "mine" })).Status);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)tokens["access_token"]!));
        var connection = Assert.Single((await host.Authoring.GetJson("connections?all=true")).Json["items"]!.AsArray(), c => (string?)c!["kind"] == "cli")!;
        Assert.Equal("kari@example.com", (string?)connection["user"]);

        // The device code works once: presented again, the connection it made is revoked.
        Assert.Equal("invalid_grant", (string?)(await TokenAsync(setup, Poll())).Body["error"]);
        using (var asKari = host.CreateAuthoringClient((string)tokens["access_token"]!))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await asKari.GetJson("meta")).Status);
        }

        // Declined: access_denied. Unanswered: expired_token after its lifetime.
        var (_, declined) = await DeviceAsync(setup, "/oauth/device_authorization", new() { ["client_id"] = cli });
        using (var other = new SignInBrowser())
        {
            Assert.Contains("declined", await other.ApproveDeviceAsync(new Uri((string)declined["verification_uri_complete"]!), provider: "oidc", decision: "deny",
                cancellationToken: Ct), StringComparison.Ordinal);
        }
        Assert.Equal("access_denied", (string?)(await TokenAsync(setup, new() { ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = (string)declined["device_code"]!, ["client_id"] = cli })).Body["error"]);
        var (_, late) = await DeviceAsync(setup, "/oauth/device_authorization", new() { ["client_id"] = cli });
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("expired_token", (string?)(await TokenAsync(setup, new() { ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = (string)late["device_code"]!, ["client_id"] = cli })).Body["error"]);
        using (var tooLate = new SignInBrowser())
        {
            await Assert.ThrowsAsync<SignInBrowserException>(() => tooLate.ApproveDeviceAsync(new Uri((string)late["verification_uri_complete"]!), provider: "oidc", cancellationToken: Ct));
        }

        // Guessing codes is throttled per address (20 in 15 minutes).
        using var guesser = new SignInBrowser();
        SignInBrowserException? last = null;
        for (var i = 0; i < 21; i++)
        {
            last = await Assert.ThrowsAsync<SignInBrowserException>(() => guesser.ApproveDeviceAsync(new Uri((string)late["verification_uri"]!), "CCCC-CCCC", "oidc", cancellationToken: Ct));
        }
        Assert.Equal(429, last!.Status);
    }

    [Fact]
    public async Task A_service_client_gets_tokens_with_client_credentials_and_acts_with_its_roles()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Roles:keeper:0"] = "tokens.manage",
            ["Aronia:Access:Roles:keeper:1"] = "content.read",
            ["Aronia:Access:Roles:keeper:2"] = "content.write",
            ["Aronia:Access:Roles:keeper:3"] = "assets.upload",
            ["Aronia:Access:Roles:keeper:4"] = "assistant.use",
            ["Aronia:Access:Grants:keeper@example.com:Roles:0"] = "keeper",
        });
        var host = setup.Host;

        // Registering one needs tokens.manage, and its roles grant only what the registrar has: tokens.manage can't make an admin.
        using var keeper = host.CreateAuthoringClient(await TokenForAsync(setup, "keeper@example.com", ["content:read", "content:write", "admin"]));
        Assert.Equal("missingPermission", (string?)(await keeper.PostJson("clients", new JsonObject { ["name"] = "Root", ["roles"] = new JsonArray("admin") }))
            .Expect(HttpStatusCode.Forbidden).Json["reason"]);
        var created = (await keeper.PostJson("clients", new JsonObject { ["name"] = "Import pipeline", ["roles"] = new JsonArray("author") })).Expect(HttpStatusCode.Created).Json;
        var clientId = (string)created["client"]!["id"]!;
        var secret = (string)created["secret"]!;
        Assert.StartsWith("svc_", clientId, StringComparison.Ordinal);
        Assert.StartsWith("arcs_", secret, StringComparison.Ordinal);
        Assert.Equal(new[] { "content:read", "content:write" }, created["client"]!["scopes"]!.AsArray().Select(s => (string?)s));
        Assert.DoesNotContain(secret, (await keeper.GetJson("clients")).Expect(HttpStatusCode.OK).Body!.ToJsonString(), StringComparison.Ordinal);

        async Task<(HttpStatusCode Status, JsonObject Body, HttpResponseMessage Response)> ClientTokenAsync(string? id, string? key, bool basic = true, Dictionary<string, string>? extra = null)
        {
            using var http = new HttpClient();
            var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
            foreach (var (k, v) in extra ?? [])
            {
                form[k] = v;
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/oauth/token"));
            if (basic && id is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(id)}:{Uri.EscapeDataString(key ?? "")}")));
            }
            else if (id is not null)
            {
                form["client_id"] = id;
                form["client_secret"] = key ?? "";
            }
            request.Content = new FormUrlEncodedContent(form);
            var response = await http.SendAsync(request, Ct);
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject(), response);
        }

        // client_secret_basic: an hour-long access token for the Authoring API, no refresh token.
        var (status, tokens, _) = await ClientTokenAsync(clientId, secret);
        Assert.True(status == HttpStatusCode.OK, tokens.ToJsonString());
        Assert.StartsWith("aro_", (string?)tokens["access_token"], StringComparison.Ordinal);
        Assert.Null(tokens["refresh_token"]);
        Assert.Equal(3600, (int)tokens["expires_in"]!);
        using (var ci = host.CreateAuthoringClient((string)tokens["access_token"]!))
        {
            var meta = (await ci.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("service", (string?)meta["actor"]!["kind"]);
            Assert.Equal("service:" + clientId, (string?)meta["actor"]!["id"]);
            Assert.Equal("Import pipeline", (string?)meta["actor"]!["client"]);
            Assert.Contains("content.write", meta["permissions"]!.AsArray().Select(p => (string?)p));
            Assert.DoesNotContain("content.publish", meta["permissions"]!.AsArray().Select(p => (string?)p));
            // It writes as an author: drafts yes, publishing no.
            var entry = (await ci.PostJson("entries", new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Imported" } })).Expect(HttpStatusCode.Created).Json;
            Assert.Equal(HttpStatusCode.Forbidden, (await ci.PostJson($"entries/{entry["entry"]!["id"]}/publish")).Status);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)tokens["access_token"]!));

        // client_secret_post works too, and narrower scopes; wider ones, another resource, both methods at once and a wrong secret don't.
        var (postStatus, posted, _) = await ClientTokenAsync(clientId, secret, basic: false, new() { ["scope"] = "content:read" });
        Assert.True(postStatus == HttpStatusCode.OK, posted.ToJsonString());
        Assert.Equal("content:read", (string?)posted["scope"]);
        Assert.Equal("invalid_scope", (string?)(await ClientTokenAsync(clientId, secret, extra: new() { ["scope"] = "content:publish" })).Body["error"]);
        Assert.Equal("invalid_target", (string?)(await ClientTokenAsync(clientId, secret, extra: new() { ["resource"] = host.Address!.ToString().TrimEnd('/') + "/mcp" })).Body["error"]);
        Assert.Equal("invalid_request", (string?)(await ClientTokenAsync(clientId, secret, extra: new() { ["client_secret"] = secret })).Body["error"]);
        var wrong = await ClientTokenAsync(clientId, secret + "x");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);
        Assert.Equal("invalid_client", (string?)wrong.Body["error"]);
        Assert.StartsWith("Basic", wrong.Response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);

        // Rotation: the old secret and the tokens issued with it stop at once; the new one works.
        var rotated = (await keeper.PostJson($"clients/{clientId}/rotate-secret")).Expect(HttpStatusCode.OK).Json;
        var fresh = (string)rotated["secret"]!;
        Assert.NotEqual(secret, fresh);
        using (var old = host.CreateAuthoringClient((string)tokens["access_token"]!))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetJson("meta")).Status);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await ClientTokenAsync(clientId, secret)).Status);
        var (_, renewed, _) = await ClientTokenAsync(clientId, fresh);

        // Removing it revokes its tokens.
        (await keeper.PostJson($"clients/{clientId}/delete")).Expect(HttpStatusCode.OK);
        using (var gone = host.CreateAuthoringClient((string)renewed["access_token"]!))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await gone.GetJson("meta")).Status);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await ClientTokenAsync(clientId, fresh)).Status);
        var events = (await EventsAsync(setup)).Select(e => (string?)e["type"]).ToList();
        Assert.Contains("client.registered", events);
        Assert.Contains("client.secretRotated", events);
        Assert.Contains("client.deleted", events);
        Assert.DoesNotContain(secret, new JsonArray([.. await EventsAsync(setup)]).ToJsonString(), StringComparison.Ordinal);
    }
}

internal static class HttpJsonExtensions
{
    public static async Task<JsonNode?> GetFromJsonNodeAsync(this HttpClient http, Uri url)
    {
        using (http)
        {
            return JsonNode.Parse(await http.GetStringAsync(url, TestContext.Current.CancellationToken));
        }
    }
}
