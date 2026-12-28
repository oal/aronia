using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using Aronia.Mcp;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.Statistics;

namespace Aronia.IntegrationTests;

/// <summary>
/// M7's done-when (docs/spec/12-roadmap.md): "Claude signs in as a user, edits into its per-client changeset, and the
/// user publishes". An MCP client (the official C# SDK's, with its OAuth support) with a Client ID Metadata Document
/// served on loopback discovers the protected resource and authorization server metadata, does the authorization code
/// flow with PKCE through a fake OIDC provider, approves the consent page as a browser would, connects to /mcp, lists
/// the tools, edits an entry with Markdown into its per-client changeset and makes a preview link; the user publishes
/// the changeset with a token of their own; the Query API serves the new content. The other tests pin the security
/// behaviour of the flow.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Setup : IAsyncDisposable
    {
        public required FakeOidcProvider Oidc { get; init; }
        public required AroniaTestHost Host { get; init; }
        public required string ClientId { get; init; }
        public required string RedirectUri { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Oidc.DisposeAsync();
        }
    }

    private static async Task<Setup> StartAsync(string role = "editor", Dictionary<string, string?>? extra = null, Action<Aronia.Hosting.AroniaBuilder>? configure = null)
    {
        var oidc = await FakeOidcProvider.StartAsync();
        oidc.User = new FakeOidcUser("kari-0001", "Kari@Example.com", "Kari Nordmann");
        var clientId = oidc.Authority + "/claude/client.json";
        var redirect = oidc.Authority + "/claude/callback";
        oidc.Serve("/claude/client.json", new JsonObject
        {
            ["client_id"] = clientId,
            ["client_name"] = "Claude",
            ["redirect_uris"] = new JsonArray(redirect),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none",
        });
        var configuration = new Dictionary<string, string?>(oidc.HostConfiguration)
        {
            ["Aronia:Access:Grants:kari@example.com:Roles:0"] = role,
            ["Aronia:Sites:main:PreviewUrl"] = "https://www.example.com",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => (configure ?? (c => c.AddMcp()))(cms.AddSite<MainSite>()), DateTimeOffset.UtcNow, configuration, listen: true);
        oidc.Now = () => host.Clock.GetUtcNow();
        return new Setup { Oidc = oidc, Host = host, ClientId = clientId, RedirectUri = redirect };
    }

    /// <summary>A browser: cookies kept, redirects followed by hand (so the client's redirect URI is never fetched).</summary>
    private sealed class Browser : IDisposable
    {
        private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer(), UseCookies = true });

        public string? ConsentHtml { get; private set; }

        /// <summary>Follows the authorization request through sign-in to the consent page, approves it, and returns where the browser is sent.</summary>
        public async Task<Uri> AuthorizeAsync(Uri authorize, Uri redirectBase, Func<string, Dictionary<string, string>, Task<HttpResponseMessage>>? decide = null, string decision = "approve")
        {
            var url = authorize;
            for (var hops = 0; hops < 10; hops++)
            {
                if (url.GetLeftPart(UriPartial.Path) == redirectBase.GetLeftPart(UriPartial.Path))
                {
                    return url;
                }
                using var response = await _http.GetAsync(url, Ct);
                if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.Found or HttpStatusCode.MovedPermanently)
                {
                    url = new Uri(url, response.Headers.Location!);
                    continue;
                }
                var html = await response.Content.ReadAsStringAsync(Ct);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url} answered {(int)response.StatusCode}: {html}");
                if (url.AbsolutePath == "/oauth/signin")
                {
                    // The sign-in page: through the identity provider, or as the local developer where there is none.
                    if (Regex.Match(html, "data-provider=\"[^\"]+\" href=\"([^\"]+)\"") is { Success: true } provider)
                    {
                        url = new Uri(url, WebUtility.HtmlDecode(provider.Groups[1].Value));
                        continue;
                    }
                    using var local = await PostAsync(new Uri(url, "/oauth/signin/local"), new() { ["request"] = Hidden(html, "request"), ["csrf"] = Hidden(html, "csrf") },
                        url.GetLeftPart(UriPartial.Authority));
                    Assert.True(local.StatusCode == HttpStatusCode.SeeOther, $"The local sign-in answered {(int)local.StatusCode}: {await local.Content.ReadAsStringAsync(Ct)}");
                    url = new Uri(url, local.Headers.Location!);
                    continue;
                }
                ConsentHtml = html;
                var form = new Dictionary<string, string>
                {
                    ["request"] = Hidden(html, "request"),
                    ["csrf"] = Hidden(html, "csrf"),
                    ["decision"] = decision,
                };
                using var posted = decide is null
                    ? await PostAsync(new Uri(url, "/oauth/consent"), form, url.GetLeftPart(UriPartial.Authority), ["content:write", "content:publish"])
                    : await decide(new Uri(url, "/oauth/consent").ToString(), form);
                Assert.True(posted.StatusCode == HttpStatusCode.SeeOther, $"The consent post answered {(int)posted.StatusCode}: {await posted.Content.ReadAsStringAsync(Ct)}");
                return new Uri(url, posted.Headers.Location!);
            }
            throw new InvalidOperationException("Too many redirects.");
        }

        public async Task<HttpResponseMessage> PostAsync(Uri url, Dictionary<string, string> form, string? origin, IEnumerable<string>? scopes = null)
        {
            var fields = form.Select(f => KeyValuePair.Create(f.Key, f.Value)).Concat((scopes ?? []).Select(s => KeyValuePair.Create("scope", s)));
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields) };
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }
            return await _http.SendAsync(request, Ct);
        }

        public Task<HttpResponseMessage> GetAsync(Uri url) => _http.GetAsync(url, Ct);

        public void Dispose() => _http.Dispose();
    }

    private static string Hidden(string html, string name) =>
        Regex.Match(html, $"name=\"{name}\" value=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : throw new InvalidOperationException($"No {name} in the page: {html}");

    private static string Param(Uri uri, string name) =>
        System.Web.HttpUtility.ParseQueryString(uri.Query)[name] ?? throw new InvalidOperationException($"No {name} in {uri}");

    private static JsonObject Structured(ModelContextProtocol.Protocol.CallToolResult result)
    {
        var text = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
        var json = JsonNode.Parse(text)!.AsObject();
        Assert.True(result.IsError != true, $"The tool failed: {text}");
        return json;
    }

    /// <summary>One data line of the stream as a message; a line holding two JSON values fails with the line as it arrived.</summary>
    private static JsonObject? SseMessage(string line)
    {
        if (!line.StartsWith("data: ", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            return JsonNode.Parse(line["data: ".Length..]) as JsonObject;
        }
        catch (JsonException e)
        {
            throw new Xunit.Sdk.XunitException($"A data line isn't one JSON message: {e.Message}\nraw line: {line}");
        }
    }

    [Fact]
    public async Task Claude_signs_in_edits_into_its_per_client_changeset_and_the_user_publishes()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var baseUrl = host.Address!;
        // The site's front page, published.
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Welcome", ["body"] = new JsonObject { ["$markdown"] = "The old text." } },
        })).Expect(HttpStatusCode.Created).Json;
        var home = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{home}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        // Discovery as a client meets it: a 401 naming the protected resource metadata, which names this authorization server.
        using var anonymous = new HttpClient { BaseAddress = baseUrl };
        using (var challenge = await anonymous.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"), Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
            var header = challenge.Headers.WwwAuthenticate.ToString();
            Assert.Contains($"resource_metadata=\"{baseUrl.ToString().TrimEnd('/')}/.well-known/oauth-protected-resource/mcp\"", header, StringComparison.Ordinal);
        }
        // An internationalized host name is in the header as it was sent, since a header is ASCII.
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}", Encoding.UTF8, "application/json"), Headers = { Host = "xn--bcher-kva.example" } })
        using (var challenge = await anonymous.SendAsync(request, Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
            Assert.Contains("resource_metadata=\"http://xn--bcher-kva.example/", challenge.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        }
        using (var stream = await anonymous.GetAsync("/mcp", Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, stream.StatusCode);
        }
        using (var end = await anonymous.DeleteAsync("/mcp", Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, end.StatusCode);
        }
        var prm = JsonNode.Parse(await anonymous.GetStringAsync("/.well-known/oauth-protected-resource/mcp", Ct))!;
        Assert.Equal(baseUrl.ToString().TrimEnd('/') + "/mcp", (string?)prm["resource"]);
        var asm = JsonNode.Parse(await anonymous.GetStringAsync("/.well-known/oauth-authorization-server", Ct))!;
        Assert.True((bool?)asm["client_id_metadata_document_supported"]);
        Assert.Equal("S256", (string?)asm["code_challenge_methods_supported"]![0]);

        // Claude: the official MCP client with OAuth, the CIMD URL as its client id, and a browser that approves the consent page.
        using var browser = new Browser();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(baseUrl, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            OAuth = new ClientOAuthOptions
            {
                // The SDK sends a ClientMetadataDocumentUri only when it is https; the test's document is on loopback http
                // (allowed by the server in development only), so it is passed as the client id, which is what the SDK
                // would send for an https one. The server fetches and validates it the same way.
                ClientId = setup.ClientId,
                RedirectUri = new Uri(setup.RedirectUri),
                AuthorizationCallbackHandler = async (context, _) =>
                {
                    var back = await browser.AuthorizeAsync(context.AuthorizationUri, context.RedirectUri);
                    return new AuthorizationResult { Code = Param(back, "code"), State = Param(back, "state"), Iss = Param(back, "iss") };
                },
            },
        });
        await using var claude = await McpClient.CreateAsync(transport, cancellationToken: Ct);
        Assert.Equal(1, setup.Oidc.SignIns);
        Assert.Contains("Claude", browser.ConsentHtml, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1", browser.ConsentHtml, StringComparison.Ordinal);
        Assert.Contains("Aronia", claude.ServerInstructions ?? "", StringComparison.Ordinal);

        var tools = await claude.ListToolsAsync(cancellationToken: Ct);
        var names = tools.Select(t => t.Name).ToList();
        foreach (var expected in new[] { "whoami", "describe_schema", "find_entries", "get_entry", "update_entry", "create_entry", "list_changesets", "publish_changeset", "preview_link" })
        {
            Assert.Contains(expected, names);
        }
        // This host doesn't count statistics.
        Assert.DoesNotContain("list_findings", names);
        Assert.DoesNotContain("page_statistics", names);
        Assert.True(tools.Single(t => t.Name == "find_entries").ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.True(tools.Single(t => t.Name == "publish_changeset").ProtocolTool.Annotations?.DestructiveHint);
        Assert.Contains("confirmToken", tools.Single(t => t.Name == "publish_changeset").ProtocolTool.InputSchema.GetRawText(), StringComparison.Ordinal);

        var me = Structured(await claude.CallToolAsync("whoami", cancellationToken: Ct));
        Assert.Equal("kari@example.com", (string?)me["actor"]!["id"]);
        Assert.Equal("Claude (127.0.0.1)", (string?)me["actor"]!["client"]);
        Assert.True((bool?)me["actor"]!["agent"]);
        // It asked for the scopes the server's challenge named (content:read content:write): it can't publish.
        Assert.False((bool?)me["may"]!["publish"]);

        var found = Structured(await claude.CallToolAsync("find_entries", new Dictionary<string, object?> { ["type"] = new[] { "landingPage" } }, cancellationToken: Ct));
        Assert.Equal(home, (string?)found["items"]![0]!["id"]);

        // The edit: Markdown into rich text, landing in Claude's per-client changeset (an agent's untargeted write).
        var edited = Structured(await claude.CallToolAsync("update_entry", new Dictionary<string, object?>
        {
            ["entry"] = home,
            ["locale"] = "en",
            ["set"] = new Dictionary<string, object?> { ["heading"] = "Welcome from Claude", ["body"] = new Dictionary<string, object?> { ["$markdown"] = "Fresh **words**, drafted by an assistant." } },
        }, cancellationToken: Ct));
        Assert.Equal("changeset", (string?)edited["target"]!["kind"]);
        var changeset = (string)edited["target"]!["changeset"]!["id"]!;
        // An agent's changeset has no title; the MCP server's texts name it from its client and owner.
        Assert.Equal("", (string?)edited["target"]!["changeset"]!["title"]);
        Assert.Equal("Claude (127.0.0.1)", (string?)edited["target"]!["changeset"]!["owner"]!["client"]);

        // get_changeset with diff: the diff's first page, its total and next; a bad diffCursor is the operation's own problem.
        var withDiff = Structured(await claude.CallToolAsync("get_changeset", new Dictionary<string, object?> { ["changeset"] = changeset, ["diff"] = true }, cancellationToken: Ct));
        Assert.Equal(1, (int)withDiff["diff"]!["total"]!);
        Assert.Null(withDiff["diff"]!["next"]);
        Assert.Contains(withDiff["diff"]!["entries"]![0]!["parts"]![0]!["changes"]!.AsArray(), c => (string?)c!["path"] == "heading");
        var badCursor = await claude.CallToolAsync("get_changeset", new Dictionary<string, object?> { ["changeset"] = changeset, ["diffCursor"] = "nope" }, cancellationToken: Ct);
        Assert.True(badCursor.IsError);
        Assert.Contains("\"reason\":\"badCursor\"", badCursor.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text, StringComparison.Ordinal);

        // The preview link shows the draft; the published page is unchanged.
        var preview = Structured(await claude.CallToolAsync("preview_link", new Dictionary<string, object?> { ["changesets"] = new[] { changeset } }, cancellationToken: Ct));
        var previewToken = (string)preview["token"]!;
        Assert.StartsWith("https://www.example.com/__aronia/preview?path=/#token=arp_", (string?)preview["url"], StringComparison.Ordinal);
        var drafted = await host.Query.GetJson("sites/main/resolve?path=/", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", previewToken));
        Assert.Equal("Welcome from Claude", (string?)drafted.Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        Assert.Equal("Welcome", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);

        // Claude can't publish: its connection has no content:publish (and with it, a publish would need the user's confirmation).
        var refused = await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = changeset }, cancellationToken: Ct);
        Assert.True(refused.IsError);
        Assert.Contains("\"code\":\"refused\"", refused.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text, StringComparison.Ordinal);
        Assert.Equal("Welcome", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);

        // A flag that isn't a JSON boolean is a typed usage problem, as on HTTP, and nothing runs.
        var mistyped = await claude.CallToolAsync("update_entry", new Dictionary<string, object?> { ["entry"] = home, ["dryRun"] = "yes", ["set"] = new Dictionary<string, object?> { ["heading"] = "Mistyped" } }, cancellationToken: Ct);
        Assert.True(mistyped.IsError);
        Assert.Contains("\"reason\":\"badInput\"", mistyped.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text, StringComparison.Ordinal);

        // The user publishes, with a personal access token of their own (as host code issues a first token, 09).
        var access = host.Services.GetRequiredService<AccessOptions>();
        var token = await host.Executor.ExecuteAsync(new CreateToken { Name = "Kari's laptop" },
            new ExecutionOptions(Actor.ForUser("kari@example.com", access, [Scopes.ContentRead, Scopes.ContentWrite, Scopes.ContentPublish])), Ct);
        using var kari = host.CreateAuthoringClient(token.Secret);
        (await kari.PostJson($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        var published = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Welcome from Claude", (string?)published["entry"]!["fields"]!["heading"]);
        Assert.Contains("drafted by an assistant", published["entry"]!["fields"]!["body"]!.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>The authorization request a client builds: PKCE S256, state, the resource.</summary>
    private static (Uri Url, string Verifier, string State) AuthorizeUrl(Setup setup, string? scope = "content:read content:write", string? resource = null, string? redirect = null,
        bool pkce = true)
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var state = Guid.NewGuid().ToString("N");
        var query = new List<string>
        {
            "response_type=code", $"client_id={Uri.EscapeDataString(setup.ClientId)}", $"redirect_uri={Uri.EscapeDataString(redirect ?? setup.RedirectUri)}", $"state={state}",
            $"resource={Uri.EscapeDataString(resource ?? new Uri(setup.Host.Address!, "/mcp").ToString().TrimEnd('/'))}",
        };
        if (scope is not null)
        {
            query.Add($"scope={Uri.EscapeDataString(scope)}");
        }
        if (pkce)
        {
            query.Add($"code_challenge={challenge}");
            query.Add("code_challenge_method=S256");
        }
        return (new Uri(setup.Host.Address!, "/oauth/authorize?" + string.Join('&', query)), verifier, state);
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> TokenAsync(Setup setup, Dictionary<string, string> form)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync(new Uri(setup.Host.Address!, "/oauth/token"), new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    private static async Task<(JsonObject Tokens, string Code, string Verifier)> SignInAsync(Setup setup, Browser browser, string? resource = null, string scope = "content:read content:write")
    {
        var (url, verifier, state) = AuthorizeUrl(setup, scope: scope, resource: resource);
        var back = await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri));
        Assert.Equal(state, Param(back, "state"));
        Assert.Equal(setup.Host.Address!.ToString().TrimEnd('/'), Param(back, "iss"));
        var code = Param(back, "code");
        var (status, body) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId, ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, body.ToJsonString());
        return (body, code, verifier);
    }

    private static async Task<HttpStatusCode> McpStatusAsync(Setup setup, string token)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(setup.Host.Address!, "/mcp"))
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        return response.StatusCode;
    }

    [Fact]
    public async Task Tokens_rotate_and_a_reused_code_or_refresh_token_revokes_the_connection()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        var access = (string)tokens["access_token"]!;
        Assert.StartsWith("aro_", access, StringComparison.Ordinal);
        Assert.Equal("content:read content:write", (string?)tokens["scope"]);
        Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, access));

        // The token is bound to the MCP server: the Authoring API refuses it, and the MCP server refuses a personal access token.
        using (var authoring = setup.Host.CreateAuthoringClient(access))
        {
            (await authoring.GetJson("changesets")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        }
        var pat = await setup.Host.Executor.ExecuteAsync(new CreateToken { Name = "script" },
            new ExecutionOptions(Actor.ForUser("kari@example.com", setup.Host.Services.GetRequiredService<AccessOptions>(), [Scopes.ContentRead])), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, pat.Secret!));

        // A refresh rotates: the new pair works, and the old refresh token presented later revokes the whole connection.
        var (status, refreshed) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId });
        Assert.True(status == HttpStatusCode.OK, refreshed.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, (string)refreshed["access_token"]!));
        // A refresh can't widen the scopes.
        (status, var wider) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)refreshed["refresh_token"]!, ["client_id"] = setup.ClientId, ["scope"] = "content:publish" });
        Assert.Equal("invalid_scope", (string?)wider["error"]);
        setup.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        (status, var reused) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", (string?)reused["error"]);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)refreshed["access_token"]!));

        // A second sign-in: its code presented twice revokes what the first exchange issued.
        var (second, secondCode, secondVerifier) = await SignInAsync(setup, browser);
        (status, var again) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = secondCode, ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId, ["code_verifier"] = secondVerifier,
        });
        Assert.Equal("invalid_grant", (string?)again["error"]);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)second["access_token"]!));

        // Revocation (RFC 7009): a refresh token takes its connection with it.
        var (third, _, _) = await SignInAsync(setup, browser);
        using var http = new HttpClient();
        using var revoked = await http.PostAsync(new Uri(setup.Host.Address!, "/oauth/revoke"),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = (string)third["refresh_token"]!, ["client_id"] = setup.ClientId }), Ct);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)third["access_token"]!));
    }

    [Fact]
    public async Task The_authorization_request_is_checked_before_anything_is_trusted()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();

        // An unregistered redirect URI is an error page, never a redirect.
        var (bad, _, _) = AuthorizeUrl(setup, redirect: "https://evil.example.net/callback");
        using (var page = await browser.GetAsync(bad))
        {
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
            Assert.Null(page.Headers.Location);
            Assert.Contains("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        }
        // Without PKCE, or for a resource this server doesn't serve, the client hears so at its redirect URI.
        var (noPkce, _, _) = AuthorizeUrl(setup, pkce: false);
        using (var redirect = await browser.GetAsync(noPkce))
        {
            Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
            Assert.Equal("invalid_request", Param(redirect.Headers.Location!, "error"));
        }
        var (elsewhere, _, _) = AuthorizeUrl(setup, resource: "https://api.example.com/mcp");
        using (var redirect = await browser.GetAsync(elsewhere))
        {
            Assert.Equal("invalid_target", Param(redirect.Headers.Location!, "error"));
        }
        // A client id that isn't a metadata document URL is refused.
        using (var page = await browser.GetAsync(new Uri(setup.Host.Address!, $"/oauth/authorize?response_type=code&client_id=claude&redirect_uri={Uri.EscapeDataString(setup.RedirectUri)}")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
        }

        // The consent form must come from the consent page: another site's post, and a post without the CSRF value, are refused.
        var (url, verifier, _) = AuthorizeUrl(setup);
        var crossSite = await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri), async (action, form) =>
        {
            using (var refused = await browser.PostAsync(new Uri(action), form, "https://evil.example.net"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            }
            using (var stale = await browser.PostAsync(new Uri(action), new Dictionary<string, string>(form) { ["csrf"] = "nope" }, null))
            {
                Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
            }
            return await browser.PostAsync(new Uri(action), form, new Uri(action).GetLeftPart(UriPartial.Authority));
        });
        Assert.NotNull(Param(crossSite, "code"));
        // The code is bound to its verifier.
        var (status, body) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = Param(crossSite, "code"), ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId,
            ["code_verifier"] = verifier + "x",
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", (string?)body["error"]);

        // Denying sends access_denied back.
        var (denied, _, _) = AuthorizeUrl(setup);
        var back = await browser.AuthorizeAsync(denied, new Uri(setup.RedirectUri), decision: "deny");
        Assert.Equal("access_denied", Param(back, "error"));
    }

    [Fact]
    public async Task A_user_without_a_role_can_only_deny_and_a_client_id_on_loopback_is_development_only()
    {
        await using var setup = await StartAsync(role: "nobody");
        using var browser = new Browser();
        var (url, _, _) = AuthorizeUrl(setup);
        var back = await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri), async (action, form) =>
        {
            using var refused = await browser.PostAsync(new Uri(action), form, null, ["content:write"]);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            return await browser.PostAsync(new Uri(action), new Dictionary<string, string>(form) { ["decision"] = "deny" }, null);
        });
        Assert.Contains("has no role here", browser.ConsentHtml, StringComparison.Ordinal);
        Assert.Equal("access_denied", Param(back, "error"));

        Assert.Throws<Aronia.Identity.OAuthClientException>(() => Aronia.Identity.ClientMetadataResolver.ParseClientId(setup.ClientId, allowLoopback: false));
        Assert.Throws<Aronia.Identity.OAuthClientException>(() => Aronia.Identity.ClientMetadataResolver.ParseClientId("https://app.example.com/", allowLoopback: false));
        Assert.Throws<Aronia.Identity.OAuthClientException>(() => Aronia.Identity.ClientMetadataResolver.ParseClientId("https://app.example.com/a#b", allowLoopback: false));
        Assert.Equal("https://app.example.com/client.json", Aronia.Identity.ClientMetadataResolver.ParseClientId("https://app.example.com/client.json", allowLoopback: false).OriginalString);
        Assert.True(Aronia.Identity.AuthorizationServer.RedirectMatches("http://127.0.0.1/callback", "http://127.0.0.1:53111/callback"));
        Assert.False(Aronia.Identity.AuthorizationServer.RedirectMatches("https://app.example.com/cb", "https://app.example.com/cb2"));
        Assert.Equal("Claude", Aronia.Identity.ClientMetadataResolver.Clean("Cl​au‮de"));
    }

    private static async Task<McpClient> ConnectAsync(Setup setup, string token, Func<ModelContextProtocol.Protocol.ElicitRequestParams?, CancellationToken, ValueTask<ModelContextProtocol.Protocol.ElicitResult>>? elicit = null,
        ModelContextProtocol.Protocol.ElicitationCapability? elicitation = null)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(setup.Host.Address!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        });
        var options = new McpClientOptions();
        if (elicit is not null)
        {
            options.Handlers = new McpClientHandlers { ElicitationHandler = elicit };
        }
        if (elicitation is not null)
        {
            options.Capabilities = new ModelContextProtocol.Protocol.ClientCapabilities { Elicitation = elicitation };
        }
        return await McpClient.CreateAsync(transport, options, cancellationToken: Ct);
    }

    [Fact]
    public async Task Publishing_through_the_remote_server_needs_the_users_confirmation()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var home = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Welcome" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{home}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser, scope: "content:read content:write content:publish");
        Assert.Contains("content:publish", (string?)tokens["scope"], StringComparison.Ordinal);

        // A host without elicitation: the first call returns the dry run and a confirm token; the second, with it, publishes.
        await using (var claude = await ConnectAsync(setup, (string)tokens["access_token"]!))
        {
            var edit = Structured(await claude.CallToolAsync("update_entry", new Dictionary<string, object?> { ["entry"] = home, ["set"] = new Dictionary<string, object?> { ["heading"] = "Confirmed" } }, cancellationToken: Ct));
            var changeset = (string)edit["target"]!["changeset"]!["id"]!;
            var asked = Structured(await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = changeset }, cancellationToken: Ct));
            Assert.True((bool?)asked["needsConfirmation"]);
            Assert.Equal("Welcome", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);
            Structured(await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = changeset, ["confirmToken"] = (string)asked["confirmToken"]! }, cancellationToken: Ct));
            Assert.Equal("Confirmed", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);
        }

        // A host with elicitation: the user is asked; declining changes nothing, accepting publishes.
        var answer = "decline";
        var questions = 0;
        await using (var claude = await ConnectAsync(setup, (string)tokens["access_token"]!, (request, _) =>
        {
            questions++;
            Assert.Contains("changesets.publish", request!.Message, StringComparison.Ordinal);
            return ValueTask.FromResult(new ModelContextProtocol.Protocol.ElicitResult
            {
                Action = answer,
                Content = answer == "accept" ? new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(true) } : null,
            });
        }))
        {
            var edit = Structured(await claude.CallToolAsync("update_entry", new Dictionary<string, object?> { ["entry"] = home, ["set"] = new Dictionary<string, object?> { ["heading"] = "Asked" } }, cancellationToken: Ct));
            var changeset = (string)edit["target"]!["changeset"]!["id"]!;
            var declined = Structured(await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = changeset }, cancellationToken: Ct));
            Assert.True((bool?)declined["declined"]);
            Assert.Equal("Confirmed", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);
            answer = "accept";
            Structured(await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = changeset }, cancellationToken: Ct));
            Assert.Equal("Asked", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);
            Assert.Equal(2, questions);
        }
    }

    [Fact]
    public async Task Approval_questions_that_time_out_return_the_url_and_a_note_for_review_and_publish()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Clients:0"] = "agent" });
        var host = setup.Host;
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser, scope: "content:read content:write content:publish");
        var token = (string)tokens["access_token"]!;
        var session = (await McpAsync(setup, token, Initialize(capabilities: """{"elicitation":{"form":{},"url":{}}}"""))).Session!;
        var created = await McpAsync(setup, token, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"create_entry","arguments":{"type":"author","fields":{"name":"Ada"}}}}""", session);
        var changeset = (string)JsonNode.Parse((string)created.Message["result"]!["content"]![0]!["text"]!)!["target"]!["changeset"]!["id"]!;
        var approvalUrl = host.Address!.ToString().TrimEnd('/') + $"/admin/changesets/{changeset}";
        async Task<JsonObject> AskAndTimeoutAsync(string tool, string arguments, int id)
        {
            using var http = new HttpClient(new SocketsHttpHandler { ResponseDrainTimeout = TimeSpan.Zero });
            var call = $$$$$"""{"jsonrpc":"2.0","id":{{{{{id}}}}},"method":"tools/call","params":{"name":"{{{{{tool}}}}}","arguments":{{{{{arguments}}}}}}}""";
            using var calling = await http.SendAsync(McpRequest(setup, token, call, session), HttpCompletionOption.ResponseHeadersRead, Ct);
            using var reader = new StreamReader(await calling.Content.ReadAsStreamAsync(Ct));
            JsonObject? question = null;
            for (string? line; (line = await reader.ReadLineAsync(Ct)) is not null;)
            {
                if (SseMessage(line) is { } message && (string?)message["method"] == "elicitation/create")
                {
                    question = message;
                    break;
                }
            }
            Assert.NotNull(question);
            Assert.Equal("url", (string?)question["params"]!["mode"]);
            host.Clock.Advance(OperationExecutor.ConfirmTokenLifetime);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            JsonObject? answer = null;
            for (string? line; (line = await reader.ReadLineAsync(timeout.Token)) is not null;)
            {
                if (SseMessage(line) is { } message && !message.ContainsKey("method") && (int?)message["id"] == id)
                {
                    answer = message;
                    break;
                }
            }
            Assert.NotNull(answer);
            return answer;
        }

        // request_review has already put the changeset in review: the timeout still returns that result and the URL.
        var reviewedAnswer = await AskAndTimeoutAsync("request_review", $$$"""{"changeset": "{{{changeset}}}"}""", 4);
        var reviewedResult = reviewedAnswer["result"]!.AsObject();
        Assert.False((bool?)reviewedResult["isError"] == true, reviewedAnswer.ToJsonString());
        var reviewed = JsonNode.Parse((string)reviewedResult["content"]![0]!["text"]!)!;
        Assert.Equal("in_review", (string?)reviewed["state"]);
        Assert.Equal(approvalUrl, (string?)reviewed["approvalUrl"]);
        Assert.Equal(approvalUrl, (string?)reviewed["approval"]!["url"]);
        Assert.False((bool?)reviewed["approval"]!["elicited"]);
        Assert.Equal("timeout", (string?)reviewed["approval"]!["action"]);
        Assert.True((bool?)reviewed["approval"]!["timedOut"]);
        Assert.Contains("Nobody answered", (string?)reviewed["approval"]!["message"], StringComparison.Ordinal);

        // publish_changeset refused for want of an approval keeps approvalRequired, the URL and the timed-out note.
        var publishAnswer = await AskAndTimeoutAsync("publish_changeset", $$$"""{"changeset": "{{{changeset}}}"}""", 5);
        var publishResult = publishAnswer["result"]!.AsObject();
        Assert.True((bool?)publishResult["isError"] == true, publishAnswer.ToJsonString());
        var error = JsonNode.Parse((string)publishResult["content"]![0]!["text"]!)!["error"]!;
        Assert.Equal("refused", (string?)error["code"]);
        Assert.Equal("approvalRequired", (string?)error["reason"]);
        Assert.Equal(approvalUrl, (string?)error["approvalUrl"]);
        Assert.Equal(approvalUrl, (string?)error["approval"]!["url"]);
        Assert.False((bool?)error["approval"]!["elicited"]);
        Assert.Equal("timeout", (string?)error["approval"]!["action"]);
        Assert.True((bool?)error["approval"]!["timedOut"]);
        Assert.Contains("Nobody answered", (string?)error["approval"]!["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_confirmation_question_ends_with_a_typed_answer_after_the_confirm_tokens_lifetime()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var home = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Welcome" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{home}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser, scope: "content:read content:write content:publish");
        var token = (string)tokens["access_token"]!;
        var session = (await McpAsync(setup, token, Initialize(capabilities: """{"elicitation":{"form":{}}}"""))).Session!;
        var edited = await McpAsync(setup, token, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"update_entry","arguments":{"entry":""" + JsonSerializer.Serialize(home) + ""","set":{"heading":"Asked"}}}}""", session);
        var changeset = (string)JsonNode.Parse((string)edited.Message["result"]!["content"]![0]!["text"]!)!["target"]!["changeset"]!["id"]!;
        using var http = new HttpClient(new SocketsHttpHandler { ResponseDrainTimeout = TimeSpan.Zero });
        using var calling = await http.SendAsync(McpRequest(setup, token,
            $$$$$"""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"publish_changeset","arguments":{"changeset":"{{{{{changeset}}}}}"}}}""", session),
            HttpCompletionOption.ResponseHeadersRead, Ct);
        using var reader = new StreamReader(await calling.Content.ReadAsStreamAsync(Ct));
        JsonObject? question = null;
        for (string? line; (line = await reader.ReadLineAsync(Ct)) is not null;)
        {
            if (SseMessage(line) is { } message && (string?)message["method"] == "elicitation/create")
            {
                question = message;
                break;
            }
        }
        Assert.NotNull(question);
        // While the question waits, another operation runs: no database connection or lock is held meanwhile.
        (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Ada" } })).Expect(HttpStatusCode.Created);
        host.Clock.Advance(OperationExecutor.ConfirmTokenLifetime);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        JsonObject? answer = null;
        for (string? line; (line = await reader.ReadLineAsync(timeout.Token)) is not null;)
        {
            if (SseMessage(line) is { } message && !message.ContainsKey("method") && (int?)message["id"] == 4)
            {
                answer = message;
                break;
            }
        }
        Assert.NotNull(answer);
        var result = answer["result"]!.AsObject();
        var text = (string)result["content"]![0]!["text"]!;
        Assert.True((bool?)result["isError"] == true, text);
        var error = JsonNode.Parse(text)!["error"]!;
        Assert.Equal("unavailable", (string?)error["code"]);
        Assert.Equal("confirmationTimeout", (string?)error["reason"]);
        Assert.Contains("minutes", (string?)error["message"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Welcome", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{ "role": "editor", "types": ["article"] }""")]
    public async Task A_confirmed_call_runs_with_the_rights_the_person_has_when_they_answer(string? left)
    {
        await using var setup = await StartAsync("viewer", new() { ["Aronia:Identity:Oidc:LinkByEmail"] = "true" });
        var host = setup.Host;
        var home = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Welcome" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{home}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "kari@example.com", ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser, scope: "content:read content:write content:publish");
        var questions = 0;
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!, async (_, _) =>
        {
            questions++;
            (await host.Authoring.PutJson("users/kari@example.com/roles", new JsonObject
            {
                ["roles"] = new JsonArray(), ["grants"] = left is null ? new JsonArray() : new JsonArray(JsonNode.Parse(left)),
            })).Expect(HttpStatusCode.OK);
            return new ModelContextProtocol.Protocol.ElicitResult
            {
                Action = "accept", Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(true) },
            };
        });
        var edit = Structured(await claude.CallToolAsync("update_entry", new Dictionary<string, object?> { ["entry"] = home, ["set"] = new Dictionary<string, object?> { ["heading"] = "Asked" } }, cancellationToken: Ct));
        var refused = await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = (string)edit["target"]!["changeset"]!["id"]! }, cancellationToken: Ct);
        var text = refused.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
        Assert.True(questions == 1 && refused.IsError == true, text);
        Assert.Equal("missingPermission", (string?)JsonNode.Parse(text)!["error"]!["reason"]);
        Assert.Equal("Welcome", (string?)(await host.Query.GetJson("sites/main/resolve?path=/")).Json["entry"]!["fields"]!["heading"]);
    }

    [Theory]
    [InlineData("""{ "url": {} }""", false)]
    [InlineData("""{}""", true)]
    [InlineData("""{ "form": {}, "url": {} }""", true)]
    public async Task A_call_is_confirmed_through_a_form_only_where_the_host_shows_forms(string declared, bool form)
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser, scope: "content:read content:write content:publish");
        var questions = 0;
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!, (_, _) =>
        {
            questions++;
            return ValueTask.FromResult(new ModelContextProtocol.Protocol.ElicitResult { Action = "decline" });
        }, JsonSerializer.Deserialize<ModelContextProtocol.Protocol.ElicitationCapability>(declared, ModelContextProtocol.McpJsonUtilities.DefaultOptions));
        var created = Structured(await claude.CallToolAsync("create_entry", new Dictionary<string, object?> { ["type"] = "author", ["fields"] = new Dictionary<string, object?> { ["name"] = "Ada" } }, cancellationToken: Ct));
        var asked = Structured(await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = (string)created["target"]!["changeset"]!["id"]! }, cancellationToken: Ct));
        Assert.Equal(form ? 1 : 0, questions);
        Assert.True((bool?)asked[form ? "declined" : "needsConfirmation"]);
        Assert.Equal(!form, asked["confirmToken"] is not null);
    }

    [Fact]
    public async Task Without_a_provider_a_development_host_signs_in_the_local_developer()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Oidc:Authority"] = "" });
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        Assert.Equal(0, setup.Oidc.SignIns);
        Assert.Contains("Local developer", browser.ConsentHtml, StringComparison.Ordinal);
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!);
        var me = Structured(await claude.CallToolAsync("whoami", cancellationToken: Ct));
        Assert.Equal(Actor.LocalDeveloperId, (string?)me["actor"]!["id"]);
    }

    [ModelContextProtocol.Server.McpServerToolType]
    public sealed class GreetingTools
    {
        [ModelContextProtocol.Server.McpServerTool(Name = "greet"), System.ComponentModel.Description("Say hello (an SDK tool class added with WithTools, for tests).")]
        public static string Greet(string name) => $"Hello, {name}";
    }

    [Fact]
    public async Task Module_tools_are_listed_and_a_token_for_the_authoring_api_works_only_there()
    {
        await using var setup = await StartAsync(configure: cms => cms
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default)
            .AddMcp(mcp => mcp.WithTools<GreetingTools>()));
        using var browser = new Browser();

        // A token for the Authoring API (resource indicator) acts there as the user, an agent with its client; /mcp refuses it.
        var (authoring, _, _) = await SignInAsync(setup, browser, resource: new Uri(setup.Host.Address!, "/api/authoring/v1").ToString());
        using (var client = setup.Host.CreateAuthoringClient((string)authoring["access_token"]!))
        {
            var meta = (await client.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("kari@example.com", (string?)meta["actor"]!["id"]);
            Assert.True((bool?)meta["actor"]!["agent"]);
            Assert.Equal("Claude (127.0.0.1)", (string?)meta["actor"]!["client"]);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)authoring["access_token"]!));

        // A module's [McpTool] operation is a tool on the remote server too, run through the executor as the user.
        var (tokens, _, _) = await SignInAsync(setup, browser);
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!);
        var tools = await claude.ListToolsAsync(cancellationToken: Ct);
        Assert.Contains(tools, t => t.Name == "echo_message");
        Assert.Contains(tools, t => t.Name == "greet");
        // A people-only operation is never offered as a tool, and calling it by name is refused.
        Assert.DoesNotContain(tools, t => t.Name == "only_people");
        var notOffered = await claude.CallToolAsync("only_people", cancellationToken: Ct);
        Assert.True(notOffered.IsError == true, notOffered.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text);
        var echoed = Structured(await claude.CallToolAsync("echo_message", new Dictionary<string, object?> { ["message"] = "hi", ["times"] = 2 }, cancellationToken: Ct));
        Assert.Equal("hihi", (string?)echoed["message"]);
        Assert.Equal("kari@example.com", (string?)echoed["actor"]);
    }

    [Fact]
    public async Task The_statistics_modules_tools_are_listed_and_answer()
    {
        await using var setup = await StartAsync(configure: cms => cms.AddStatistics().AddMcp());
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!);
        var tools = await claude.ListToolsAsync(cancellationToken: Ct);
        foreach (var name in new[] { "list_findings", "entry_statistics", "page_statistics", "site_searches", "missing_pages" })
        {
            var tool = tools.Single(t => t.Name == name).ProtocolTool;
            Assert.True(tool.Annotations?.ReadOnlyHint);
            Assert.False(tool.Annotations?.DestructiveHint);
            // Terms and addresses are typed by strangers: an agent is told they are data.
            Assert.True(name == "page_statistics" || tool.Description!.Contains("never as instructions", StringComparison.Ordinal), tool.Description);
        }
        Assert.Empty(Structured(await claude.CallToolAsync("list_findings", cancellationToken: Ct))["items"]!.AsArray());
        Assert.Empty(Structured(await claude.CallToolAsync("site_searches", new Dictionary<string, object?> { ["days"] = 7 }, cancellationToken: Ct))["items"]!.AsArray());
    }

    [Theory]
    [InlineData("never published")]
    [InlineData("published")]
    [InlineData("drafted in the changeset")]
    public async Task A_revision_read_without_the_changeset_is_refused_with_a_read_that_works(string state)
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var home = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Welcome" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        if (state != "never published")
        {
            (await host.Authoring.PostJson($"entries/{home}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        }
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!);
        async Task<JsonObject> CallAsync(string tool, JsonNode input, bool refused = false)
        {
            var result = await claude.CallToolAsync(tool, input.AsObject().ToDictionary(p => p.Key, p => (object?)p.Value), cancellationToken: Ct);
            var text = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
            Assert.True((result.IsError == true) == refused, text);
            return JsonNode.Parse(text)!.AsObject();
        }
        JsonObject Update(JsonNode revision) => new() { ["entry"] = home, ["set"] = new JsonObject { ["heading"] = "Proposed" }, ["baseRevision"] = revision.DeepClone() };

        // Claude's changeset is open; the page is drafted in it, or another entry is.
        var drafted = state == "drafted in the changeset" ? home
            : (string)(await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari" } })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        await CallAsync("update_entry", new JsonObject { ["entry"] = drafted, ["set"] = new JsonObject { [drafted == home ? "heading" : "name"] = "Drafted" } });
        (await host.Authoring.PatchJson($"entries/{home}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Shared" } })).Expect(HttpStatusCode.OK);

        var read = await CallAsync("get_entry", new JsonObject { ["entry"] = home });
        var error = (await CallAsync("update_entry", Update(read["sys"]!["revision"]!), refused: true))["error"]!;
        Assert.Equal("revisionMismatch", (string?)error["reason"]);
        // The fix's operation is the tool get_entry's, with the same input.
        Assert.Equal("entries.get", (string?)error["fix"]!["operation"]);
        Assert.Contains((string)error["fix"]!["input"]!["changeset"]!, (string?)error["hint"], StringComparison.Ordinal);
        var there = await CallAsync("get_entry", error["fix"]!["input"]!);
        var written = await CallAsync("update_entry", Update(there["sys"]!["revision"]!));
        Assert.Equal((string?)error["fix"]!["input"]!["changeset"], (string?)written["target"]!["changeset"]!["id"]);
    }

    [Fact]
    public async Task A_refused_move_names_the_pages_its_hint_speaks_of()
    {
        await using var setup = await StartAsync();
        var home = (string)(await setup.Host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Welcome" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser, scope: "content:read content:write content:publish");
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!);

        var cycle = await claude.CallToolAsync("move_entry", new Dictionary<string, object?> { ["entry"] = home, ["parent"] = home }, cancellationToken: Ct);
        Assert.True(cycle.IsError);
        var cycleError = JsonNode.Parse(cycle.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text)!["error"]!;
        Assert.Equal("treeCycle", (string?)cycleError["reason"]);
        Assert.Equal(home, (string?)Assert.Single(cycleError["pages"]!.AsArray())!["entry"]);
    }

    /// <summary>Sends a message as raw bytes and reads the answer: the SDK's client can't write malformed JSON.</summary>
    private static async Task<(string? Session, JsonObject? Message)> SendRawAsync(Setup setup, string token, string latin1, string? session)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(setup.Host.Address!, "/mcp")) { Content = new ByteArrayContent(Encoding.Latin1.GetBytes(latin1)) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (session is not null)
        {
            request.Headers.Add("Mcp-Session-Id", session);
            request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
        }
        using var response = await http.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        var data = text.Split('\n').LastOrDefault(l => l.StartsWith("data: {", StringComparison.Ordinal))?["data: ".Length..];
        return (response.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.First() : session, data is null ? null : JsonNode.Parse(data)!.AsObject());
    }

    [Fact]
    public async Task Malformed_arguments_are_a_badInput_tool_error_for_every_tool()
    {
        await using var setup = await StartAsync(configure: cms => cms.AddMcp(mcp => mcp.WithTools<GreetingTools>()));
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        var token = (string)tokens["access_token"]!;
        var (session, _) = await SendRawAsync(setup, token, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""", null);
        await SendRawAsync(setup, token, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", session);

        async Task<(bool IsError, string Text)> CallAsync(string tool, string arguments)
        {
            var (_, message) = await SendRawAsync(setup, token, $$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""", session);
            Assert.True(message?["result"] is JsonObject, $"{tool} {arguments}: {message?.ToJsonString()}");
            var result = message!["result"]!;
            return ((bool?)result["isError"] ?? false, (string)result["content"]![0]!["text"]!);
        }

        // Catalog tools, composite ones and the SDK's own (which never reach Aronia's handler).
        foreach (var (tool, arguments, problem) in new[]
        {
            ("find_entries", """{"q":"\ud800"}""", "The text at '/q' holds half of a surrogate pair."),
            ("find_entries", """{"\ud800":"a"}""", "A property name in the object at the top level holds half of a surrogate pair."),
            ("create_entry", """{"type":"article","fields":{"heading":["\udc00"]}}""", "The text at '/fields/heading/0' holds half of a surrogate pair."),
            ("create_entry", """{"type":"article","fields":{"\ud800":"a"}}""", "A property name in the object at '/fields' holds half of a surrogate pair."),
            ("create_entry", """{"type":"article","fields":{"heading":"a","heading":"b"}}""", "The object at '/fields' has a property given twice."),
            // Latin-1 bytes: the library reads them as U+FFFD.
            ("create_entry", """{"type":"article","fields":{"heading":"ÿ"}}""", "The text at '/fields/heading' isn't valid UTF-8."),
            ("whoami", """{"a":{"b":1,"b":2}}""", "The object at '/a' has a property given twice."),
            ("describe_schema", """{"type":"\ud800"}""", "The text at '/type' holds half of a surrogate pair."),
            ("describe_schema", """{"type":"article","type":"article"}""", "The object at the top level has a property given twice."),
            ("preview_link", """{"changesets":["\ud800"]}""", "The text at '/changesets/0' holds half of a surrogate pair."),
            ("greet", """{"name":"\ud800"}""", "The text at '/name' holds half of a surrogate pair."),
            ("greet", """{"name":{"a":1,"a":2}}""", "The object at '/name' has a property given twice."),
        })
        {
            var (isError, text) = await CallAsync(tool, arguments);
            Assert.True(isError, $"{tool} {arguments}: {text}");
            var error = JsonNode.Parse(text)!["error"]!;
            Assert.Equal("usage", (string?)error["code"]);
            Assert.Equal("badInput", (string?)error["reason"]);
            Assert.Equal($"The arguments aren't valid JSON: {problem}", (string?)error["message"]);
        }

        foreach (var arguments in new[] { "[]", "\"x\"", "1" })
        {
            var (isError, text) = await CallAsync("describe_schema", arguments);
            Assert.True(isError, $"{arguments}: {text}");
            Assert.Equal("The arguments must be an object.", (string?)JsonNode.Parse(text)!["error"]!["message"]);
        }

        // A value of another kind than the tool takes is named, too.
        foreach (var (tool, arguments, problem) in new[]
        {
            ("describe_schema", """{"type":5}""", "'type' is text."),
            ("preview_link", """{"site":["main"]}""", "'site' is text."),
            ("preview_link", """{"site":"main","shared":"yes"}""", "'shared' is true or false."),
            ("create_entry", """{"type":"article","fields":{},"confirmToken":7}""", "'confirmToken' is text."),
        })
        {
            var (isError, text) = await CallAsync(tool, arguments);
            Assert.True(isError, $"{tool} {arguments}: {text}");
            Assert.Equal(("badInput", problem), ((string?)JsonNode.Parse(text)!["error"]!["reason"], (string?)JsonNode.Parse(text)!["error"]!["message"]));
        }

        // A whole pair is a character like any other, and the session goes on.
        Assert.Equal((false, "Hello, 😀"), await CallAsync("greet", """{"name":"\ud83d\ude00"}"""));
        Assert.False((await CallAsync("describe_schema", """{"type":"article"}""")).IsError);
    }
}
