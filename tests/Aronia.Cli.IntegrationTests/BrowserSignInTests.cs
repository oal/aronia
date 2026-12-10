using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// <c>aronia login</c> through the browser (docs/spec/08-agents.md#install-and-connect): PKCE on a loopback redirect
/// against the host's own authorization server, as the first-party CLI client, with a scripted browser signing in at a
/// fake OIDC provider; refresh on expiry, the agent's token minted with the sign-in, and logout revoking it all.
/// </summary>
public sealed partial class BrowserSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Setup : IAsyncDisposable
    {
        public required FakeOidcProvider Oidc { get; init; }
        public required AroniaTestHost Host { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Oidc.DisposeAsync();
        }
    }

    private static async Task<Setup> StartAsync()
    {
        var oidc = await FakeOidcProvider.StartAsync();
        oidc.User = new FakeOidcUser("kari-0001", "Kari@Example.com", "Kari Nordmann");
        var configuration = new Dictionary<string, string?>(oidc.HostConfiguration) { ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor" };
        var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>().AddIdentity(), DateTimeOffset.UtcNow, configuration, listen: true);
        oidc.Now = () => host.Clock.GetUtcNow();
        return new Setup { Oidc = oidc, Host = host };
    }

    private static CliSession Session(Setup setup, out ScriptedBrowser browser)
    {
        var cli = new CliSession(setup.Host);
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), $$"""{ "environments": { "prod": { "url": "{{setup.Host.Address}}" } } }""");
        var scripted = new ScriptedBrowser();
        cli.Browser = scripted.Open;
        browser = scripted;
        return cli;
    }

    /// <summary>A browser: cookies kept, redirects followed by hand through the provider and the consent page, then back to the CLI's loopback port.</summary>
    private sealed partial class ScriptedBrowser : IDisposable
    {
        private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer(), UseCookies = true });

        public string Decision { get; set; } = "approve";

        public Task? Visit { get; private set; }

        public string? OpenedUrl { get; private set; }

        public string? CallbackAnswer { get; private set; }

        /// <summary>Before signing in: an idle connection to the CLI's loopback port, then a forged answer (wrong state, another issuer).</summary>
        public bool Interfere { get; set; }

        public string? ForgedAnswer { get; private set; }

        /// <summary>How long the forged answer waited behind the idle connection.</summary>
        public TimeSpan ForgedAnsweredIn { get; private set; }

        public bool Open(string url)
        {
            OpenedUrl = url;
            Visit = Task.Run(async () =>
            {
                if (Interfere)
                {
                    var redirect = new Uri(System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["redirect_uri"]!);
                    using var idle = new System.Net.Sockets.TcpClient();
                    await idle.ConnectAsync(IPAddress.Loopback, redirect.Port, Ct);
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    using var forged = await _http.GetAsync(new Uri(redirect, $"/callback?code=stolen&state=forged&iss={Uri.EscapeDataString("https://evil.example.net")}"), Ct);
                    ForgedAnswer = $"{(int)forged.StatusCode} {await forged.Content.ReadAsStringAsync(Ct)}";
                    ForgedAnsweredIn = started.Elapsed;
                }
                await FollowAsync(new Uri(url));
            });
            return true;
        }

        private async Task FollowAsync(Uri url)
        {
            for (var hops = 0; hops < 12; hops++)
            {
                if (url.AbsolutePath == "/callback")
                {
                    // The CLI's loopback listener.
                    using var back = await _http.GetAsync(url, Ct);
                    CallbackAnswer = await back.Content.ReadAsStringAsync(Ct);
                    return;
                }
                using var response = await _http.GetAsync(url, Ct);
                if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.SeeOther)
                {
                    url = new Uri(url, response.Headers.Location!);
                    continue;
                }
                var html = await response.Content.ReadAsStringAsync(Ct);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url} answered {(int)response.StatusCode}: {html}");
                if (url.AbsolutePath == "/oauth/signin" && Regex.Match(html, "data-provider=\"[^\"]+\" href=\"([^\"]+)\"") is { Success: true } provider)
                {
                    // The sign-in page: through the identity provider.
                    url = new Uri(url, WebUtility.HtmlDecode(provider.Groups[1].Value));
                    continue;
                }
                Assert.Contains("Aronia CLI", html, StringComparison.Ordinal);
                var form = new List<KeyValuePair<string, string>>
                {
                    new("request", Hidden(html, "request")), new("csrf", Hidden(html, "csrf")), new("decision", Decision),
                    new("scope", "content:write"), new("scope", "content:publish"),
                };
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url, "/oauth/consent")) { Content = new FormUrlEncodedContent(form) };
                request.Headers.Add("Origin", url.GetLeftPart(UriPartial.Authority));
                using var posted = await _http.SendAsync(request, Ct);
                Assert.Equal(HttpStatusCode.SeeOther, posted.StatusCode);
                url = new Uri(url, posted.Headers.Location!);
            }
            throw new InvalidOperationException("Too many redirects.");
        }

        private static string Hidden(string html, string name) =>
            Regex.Match(html, $"name=\"{name}\" value=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : throw new InvalidOperationException($"No {name} in {html}");

        public void Dispose() => _http.Dispose();
    }

    private static JsonObject Stored(CliSession cli) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(cli.ConfigDirectory, "credentials.json")))!["hosts"]!.AsObject().First().Value!.AsObject();

    [Fact]
    public async Task Login_signs_in_through_the_browser_refreshes_mints_the_agents_token_and_logout_revokes_it_all()
    {
        await using var setup = await StartAsync();
        using var cli = Session(setup, out var browser);
        using var _ = browser;

        // The host is development on loopback, so --browser asks for the browser sign-in over the local identity.
        var login = (await cli.RunAsync("login", "--env", "prod", "--browser")).Ok();
        await browser.Visit!;
        Assert.Equal("browser", (string?)login.Data!["method"]);
        Assert.True((bool)login.Data["refreshable"]!);
        Assert.Contains("Signed in", browser.CallbackAnswer, StringComparison.Ordinal);
        var authorize = new Uri(browser.OpenedUrl!);
        Assert.Equal("/oauth/authorize", authorize.AbsolutePath);
        Assert.Contains("code_challenge_method=S256", authorize.Query, StringComparison.Ordinal);
        Assert.Contains($"client_id={Uri.EscapeDataString(setup.Host.Address!.GetLeftPart(UriPartial.Authority) + "/oauth/clients/aronia-cli")}", authorize.Query, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=http%3A%2F%2F127.0.0.1%3A", authorize.Query, StringComparison.Ordinal);
        Assert.Contains("Sign in to", login.Error, StringComparison.Ordinal);

        var user = Stored(cli)["user"]!;
        var access = (string)user["token"]!;
        var refresh = (string)user["refreshToken"]!;
        Assert.StartsWith("aro_", access, StringComparison.Ordinal);
        Assert.StartsWith("aror_", refresh, StringComparison.Ordinal);

        // The person's own token: not an agent's, named as the CLI, with the scopes consented to.
        var whoami = (await cli.RunAsync("whoami", "--env", "prod")).Ok();
        Assert.Equal("kari@example.com", (string?)whoami.Data!["actor"]!["id"]);
        Assert.Equal("aronia-cli", (string?)whoami.Data["actor"]!["client"]);
        Assert.False((bool)whoami.Data["actor"]!["agent"]!);
        // Its writes go to the shared draft.
        var created = (await cli.RunAsync("create", "author", "name=Kari", "--env", "prod")).Ok();
        Assert.Equal("shared", (string?)created.Data!["target"]!["kind"]);

        // It mints only the agent's token: a personal token for itself is refused, like any token's.
        using (var withAccess = setup.Host.CreateAuthoringClient(access))
        {
            using var minted = await withAccess.PostAsync(new Uri("tokens", UriKind.Relative), Json(new JsonObject { ["name"] = "mine" }), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, minted.StatusCode);
        }

        // An agent running the CLI gets its own token, minted with the sign-in: its writes go to its per-client changeset.
        cli.Agent = true;
        var agentWhoami = (await cli.RunAsync("whoami", "--env", "prod")).Ok();
        Assert.True((bool)agentWhoami.Data!["actor"]!["agent"]!);
        Assert.Equal("aronia-agent", (string?)agentWhoami.Data["actor"]!["client"]);
        var agentToken = (string)Stored(cli)["agent"]!["token"]!;
        var drafted = (await cli.RunAsync("create", "author", "name=Ola", "--env", "prod")).Ok();
        Assert.Equal("changeset", (string?)drafted.Data!["target"]!["kind"]);
        cli.Agent = false;

        // An hour later the access token has expired: the next command refreshes it (the refresh token rotates).
        setup.Host.Clock.Advance(TimeSpan.FromMinutes(61));
        var credentials = Path.Combine(cli.ConfigDirectory, "credentials.json");
        var file = JsonNode.Parse(File.ReadAllText(credentials))!;
        file["hosts"]!.AsObject().First().Value!["user"]!["expiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        File.WriteAllText(credentials, file.ToJsonString());
        (await cli.RunAsync("whoami", "--env", "prod")).Ok();
        var rotated = Stored(cli)["user"]!;
        Assert.NotEqual(refresh, (string?)rotated["refreshToken"]);
        Assert.NotEqual(access, (string?)rotated["token"]);
        using (var old = setup.Host.CreateAuthoringClient(access))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync(new Uri("meta", UriKind.Relative), Ct)).StatusCode);
        }

        // Logout revokes the connection: the sign-in's tokens and the agent's token it minted stop working.
        var logout = (await cli.RunAsync("logout", "--env", "prod")).Ok();
        Assert.Contains(logout.Data!["removed"]!.AsArray(), r => (bool)r!["agent"]! == false && (bool)r["revoked"]!);
        foreach (var token in new[] { (string)rotated["token"]!, agentToken })
        {
            using var client = setup.Host.CreateAuthoringClient(token);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(new Uri("meta", UriKind.Relative), Ct)).StatusCode);
        }
        // Signed out of a development host on loopback, the next command signs in as the local developer by itself.
        var after = (await cli.RunAsync("whoami", "--env", "prod")).Ok();
        Assert.NotEqual("kari@example.com", (string?)after.Data!["actor"]!["id"]);
        Assert.Contains("as the local developer", after.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_agent_token_and_what_it_made_go_with_the_connection_after_the_access_token_that_minted_it_is_purged()
    {
        await using var setup = await StartAsync();
        using var cli = Session(setup, out var browser);
        using var _ = browser;
        // --agent with a browser sign-in mints the agent's token with it (on loopback in development an agent would
        // otherwise take the local identity's).
        (await cli.RunAsync("login", "--env", "prod", "--browser", "--agent")).Ok();
        await browser.Visit!;
        var signIn = Stored(cli)["user"]!;
        var agentToken = (string)Stored(cli)["agent"]!["token"]!;
        using (var agent = setup.Host.CreateAuthoringClient(agentToken))
        {
            var meta = JsonNode.Parse(await agent.GetStringAsync(new Uri("meta", UriKind.Relative), Ct))!;
            Assert.Equal("kari@example.com", (string?)meta["actor"]!["id"]);
            Assert.True((bool)meta["actor"]!["agent"]!);
        }

        // A day and more later, retention.expired has purged the hour-long access token that minted the agent token.
        setup.Host.Clock.Advance(TimeSpan.FromHours(26));
        await using (var session = await setup.Host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.PruneExpiredAsync(setup.Host.Clock.GetUtcNow(), Ct);
            await session.CommitAsync(Ct);
        }
        using (var purged = setup.Host.CreateAuthoringClient((string)signIn["token"]!))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await purged.GetAsync(new Uri("meta", UriKind.Relative), Ct)).StatusCode);
        }
        // The agent token still works, and makes a preview token of its own.
        string preview;
        using (var agent = setup.Host.CreateAuthoringClient(agentToken))
        {
            Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync(new Uri("meta", UriKind.Relative), Ct)).StatusCode);
            using var created = await agent.PostAsync(new Uri("preview-tokens", UriKind.Relative), Json(new JsonObject { ["site"] = "main", ["shared"] = true }), Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            preview = (string)JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["secret"]!;
        }
        async Task<HttpStatusCode> PreviewStatusAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("sites/main/resolve?path=/", UriKind.Relative));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", preview);
            using var response = await setup.Host.Query.SendAsync(request, Ct);
            return response.StatusCode;
        }
        Assert.NotEqual(HttpStatusCode.Unauthorized, await PreviewStatusAsync());

        // Revoking the connection (RFC 7009 with the refresh token, as logout or reuse detection does) still reaches them.
        using (var http = new HttpClient())
        {
            using var revoked = await http.PostAsync(new Uri(setup.Host.Address!, "/oauth/revoke"), new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = (string)signIn["refreshToken"]!, ["client_id"] = (string)signIn["clientId"]!,
            }), Ct);
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        }
        using (var agent = setup.Host.CreateAuthoringClient(agentToken))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync(new Uri("meta", UriKind.Relative), Ct)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await PreviewStatusAsync());
    }

    [Fact]
    public async Task An_idle_connection_or_an_answer_without_the_state_doesnt_stop_the_sign_in()
    {
        await using var setup = await StartAsync();
        using var cli = Session(setup, out var browser);
        using var _ = browser;
        browser.Interfere = true;

        // The idle connection doesn't hold up the next one (connections are served at once); the forged answer (wrong
        // state, whatever its iss) is ignored.
        var login = (await cli.RunAsync("login", "--env", "prod", "--browser", "--timeout", "60")).Ok();
        await browser.Visit!;
        Assert.StartsWith("400 ", browser.ForgedAnswer, StringComparison.Ordinal);
        Assert.Contains("belong to the sign-in", browser.ForgedAnswer, StringComparison.Ordinal);
        Assert.True(browser.ForgedAnsweredIn < TimeSpan.FromSeconds(3), $"The forged answer waited {browser.ForgedAnsweredIn} behind an idle connection.");
        Assert.Contains("Signed in", browser.CallbackAnswer, StringComparison.Ordinal);
        Assert.Equal("browser", (string?)login.Data!["method"]);
    }

    [Fact]
    public async Task Without_a_browser_the_url_is_printed_and_a_declined_or_late_sign_in_fails_cleanly()
    {
        await using var setup = await StartAsync();
        using var cli = Session(setup, out var browser);
        using var _ = browser;

        // --no-browser: nothing is opened, the URL is printed, and the wait times out.
        var headless = await cli.RunAsync("login", "--env", "prod", "--browser", "--no-browser", "--timeout", "5");
        Assert.Equal(8, headless.Exit);
        Assert.Equal("signInTimedOut", (string?)headless.Problem["reason"]);
        Assert.Null(browser.OpenedUrl);
        Assert.Matches("/oauth/authorize\\?response_type=code&client_id=", headless.Error);

        // Declined on the consent page: the CLI says so and stores nothing.
        browser.Decision = "deny";
        var denied = await cli.RunAsync("login", "--env", "prod", "--browser");
        await browser.Visit!;
        Assert.Equal(3, denied.Exit);
        Assert.Equal("signInDenied", (string?)denied.Problem["reason"]);
        Assert.False(File.Exists(Path.Combine(cli.ConfigDirectory, "credentials.json")) && Stored(cli).ContainsKey("user"));
    }

    /// <summary>Waits for the running CLI to print a device sign-in's link (with the code in it).</summary>
    private static async Task<Uri> DeviceLinkAsync(CliSession cli)
    {
        for (var i = 0; i < 500; i++)
        {
            if (Regex.Match(cli.ErrorSoFar(), @"\(or open (\S+)\)") is { Success: true } link)
            {
                return new Uri(link.Groups[1].Value);
            }
            await Task.Delay(20, Ct);
        }
        throw new InvalidOperationException($"The CLI printed no device link: {cli.ErrorSoFar()}");
    }

    [Fact]
    public async Task Login_with_a_device_code_signs_in_without_a_browser_and_connections_are_listed_and_revoked()
    {
        await using var setup = await StartAsync();
        using var cli = Session(setup, out var browser);
        using var _ = browser;
        // Polling waits are taken on the host's clock, so the interval passes at once.
        cli.Delay = async (wait, ct) =>
        {
            setup.Host.Clock.Advance(wait);
            await Task.Delay(20, ct);
        };

        // --device: the CLI prints where to go and the code; the person approves on another device (here a scripted browser).
        var running = cli.RunAsync("login", "--env", "prod", "--device");
        var link = await DeviceLinkAsync(cli);
        Assert.Equal("/oauth/device", link.AbsolutePath);
        var code = System.Web.HttpUtility.ParseQueryString(link.Query)["user_code"]!;
        Assert.Contains(code, cli.ErrorSoFar(), StringComparison.Ordinal);
        using (var phone = new SignInBrowser())
        {
            var page = await phone.ApproveDeviceAsync(link, provider: "oidc", cancellationToken: Ct);
            Assert.Contains(code, page, StringComparison.Ordinal);
        }
        var login = (await running).Ok();
        Assert.Equal("device", (string?)login.Data!["method"]);
        Assert.True((bool)login.Data["refreshable"]!);
        Assert.Null(browser.OpenedUrl);
        var whoami = (await cli.RunAsync("whoami", "--env", "prod")).Ok();
        Assert.Equal("kari@example.com", (string?)whoami.Data!["actor"]!["id"]);
        Assert.Equal("aronia-cli", (string?)whoami.Data["actor"]!["client"]);
        Assert.False((bool)whoami.Data["actor"]!["agent"]!);

        // aronia connections: the sign-in is a connection of Kari's, the CLI's.
        var listed = (await cli.RunAsync("connections", "ls", "--env", "prod")).Ok();
        var connection = Assert.Single(listed.Data!["items"]!.AsArray())!;
        Assert.Equal("cli", (string?)connection["kind"]);
        Assert.Equal("authoring", (string?)connection["audience"]);

        // Revoking it (here with its own token) ends the sign-in.
        (await cli.RunAsync("connections", "revoke", (string)connection["id"]!, "--env", "prod")).Ok();
        Assert.Equal(8, (await cli.RunAsync("whoami", "--env", "prod")).Exit);

        // Where no browser can be opened, the browser sign-in becomes a device sign-in by itself.
        cli.Browser = _ => false;
        running = cli.RunAsync("login", "--env", "prod", "--browser");
        link = await DeviceLinkAsync(cli);
        using (var laptop = new SignInBrowser())
        {
            await laptop.ApproveDeviceAsync(link, provider: "oidc", cancellationToken: Ct);
        }
        var fallback = (await running).Ok();
        Assert.Equal("device", (string?)fallback.Data!["method"]);
        Assert.Contains("Couldn't open a browser here", fallback.Error, StringComparison.Ordinal);
        Assert.Equal(2, (await cli.RunAsync("connections", "ls", "--env", "prod", "--ended")).Ok().Data!["items"]!.AsArray().Count);
    }

    [Fact]
    public async Task Service_clients_are_registered_rotated_and_removed_with_the_clients_verbs()
    {
        await using var setup = await StartAsync();
        using var cli = Session(setup, out var browser);
        using var _ = browser;
        (await cli.RunAsync("login", "--env", "prod")).Ok();

        var created = (await cli.RunAsync("clients", "create", "Deploy pipeline", "--role", "editor", "--scope", "content:read", "--scope", "content:publish", "--env", "prod")).Ok();
        var id = (string)created.Data!["client"]!["id"]!;
        var secret = (string)created.Data["secret"]!;
        Assert.StartsWith("svc_", id, StringComparison.Ordinal);
        Assert.StartsWith("arcs_", secret, StringComparison.Ordinal);
        var listed = (await cli.RunAsync("clients", "ls", "--kind", "service", "--env", "prod")).Ok();
        Assert.Equal(id, (string?)Assert.Single(listed.Data!["items"]!.AsArray())!["id"]);

        // The client credentials grant with the secret: a token acting as the service.
        async Task<HttpStatusCode> TokenStatusAsync(string key)
        {
            using var http = new HttpClient();
            using var response = await http.PostAsync(new Uri(setup.Host.Address!, "/oauth/token"), new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = id, ["client_secret"] = key,
            }), Ct);
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await TokenStatusAsync(secret));

        var rotated = (await cli.RunAsync("clients", "rotate-secret", id, "--env", "prod")).Ok();
        var fresh = (string)rotated.Data!["secret"]!;
        Assert.Equal(HttpStatusCode.Unauthorized, await TokenStatusAsync(secret));
        Assert.Equal(HttpStatusCode.OK, await TokenStatusAsync(fresh));
        (await cli.RunAsync("clients", "delete", id, "--env", "prod")).Ok();
        Assert.Equal(HttpStatusCode.Unauthorized, await TokenStatusAsync(fresh));
    }

    [Fact]
    public async Task The_cli_client_is_a_metadata_document_on_the_host_and_its_redirects_are_loopback_only()
    {
        await using var setup = await StartAsync();
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = setup.Host.Address };
        var issuer = setup.Host.Address!.GetLeftPart(UriPartial.Authority);
        var document = JsonNode.Parse(await http.GetStringAsync(new Uri("oauth/clients/aronia-cli", UriKind.Relative), Ct))!;
        Assert.Equal(issuer + "/oauth/clients/aronia-cli", (string?)document["client_id"]);
        Assert.Equal("none", (string?)document["token_endpoint_auth_method"]);

        // A redirect off loopback is refused on a page, never followed.
        var challenge = new string('a', 43);
        using var refused = await http.GetAsync(new Uri($"oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(issuer + "/oauth/clients/aronia-cli")}" +
            $"&redirect_uri={Uri.EscapeDataString("https://evil.example.com/callback")}&code_challenge={challenge}&code_challenge_method=S256", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Null(refused.Headers.Location);
    }

    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
}
