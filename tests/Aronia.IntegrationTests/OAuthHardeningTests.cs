using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Mcp;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The authorization server's edge cases found after M7: concurrent refreshes, email trust, revocation reach, startup checks, request shape.</summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task Concurrent_refreshes_rotate_once_and_keep_the_connection()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId };

        // A client retrying in parallel: one refresh rotates, the others hear the token was just used, and nothing is revoked.
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => TokenAsync(setup, new(form))));
        var winner = Assert.Single(results, r => r.Status == HttpStatusCode.OK).Body;
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), r =>
        {
            Assert.Equal("invalid_grant", (string?)r.Body["error"]);
            Assert.Contains("just used", (string?)r.Body["error_description"], StringComparison.Ordinal);
        });
        Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, (string)winner["access_token"]!));
        var (status, next) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)winner["refresh_token"]!, ["client_id"] = setup.ClientId });
        Assert.True(status == HttpStatusCode.OK, next.ToJsonString());
    }

    [Fact]
    public async Task An_email_names_the_user_only_when_the_provider_says_it_is_verified()
    {
        // Without email_verified the email isn't trusted: the user is the provider's subject, which has no role here.
        await using (var setup = await StartAsync())
        {
            setup.Oidc.User = new FakeOidcUser("kari-0001", "Kari@Example.com", "Kari Nordmann", EmailVerified: null);
            using var browser = new Browser();
            await DenyAsync(setup, browser);
            Assert.Contains("has no role here", browser.ConsentHtml, StringComparison.Ordinal);
            Assert.Equal(1, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.users WHERE id = 'kari-0001'"));
        }
        // A provider configured to trust emails without the claim: the email names the user; one it says isn't verified still doesn't.
        await using (var trusting = await StartAsync(extra: new() { ["Aronia:Identity:Oidc:TrustEmailWithoutVerification"] = "true" }))
        {
            trusting.Oidc.User = new FakeOidcUser("kari-0001", "Kari@Example.com", "Kari Nordmann", EmailVerified: null);
            using (var browser = new Browser())
            {
                await SignInAsync(trusting, browser);
            }
            trusting.Oidc.User = new FakeOidcUser("kari-0002", "Kari@Example.com", "Kari Nordmann", EmailVerified: false);
            using (var browser = new Browser())
            {
                await DenyAsync(trusting, browser);
                Assert.Contains("has no role here", browser.ConsentHtml, StringComparison.Ordinal);
            }
        }
    }

    private static async Task DenyAsync(Setup setup, Browser browser)
    {
        var (url, _, _) = AuthorizeUrl(setup);
        await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri), (action, form) =>
            browser.PostAsync(new Uri(action), new Dictionary<string, string>(form) { ["decision"] = "deny" }, null));
    }

    [Fact]
    public async Task Revoking_a_connection_revokes_the_preview_tokens_it_made()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        string previewToken;
        await using (var client = await ConnectAsync(setup, (string)tokens["access_token"]!))
        {
            previewToken = (string)Structured(await client.CallToolAsync("preview_link", new Dictionary<string, object?>(), cancellationToken: Ct))["token"]!;
        }
        async Task<HttpStatusCode> PreviewStatusAsync() =>
            (await setup.Host.Query.GetJson("sites/main/resolve?path=/", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", previewToken))).Status;
        Assert.NotEqual(HttpStatusCode.Unauthorized, await PreviewStatusAsync());

        using var http = new HttpClient();
        using var revoked = await http.PostAsync(new Uri(setup.Host.Address!, "/oauth/revoke"),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId }), Ct);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await PreviewStatusAsync());

        // Right after the revoke, the refresh token is refused as revoked, not as "just used" by a retry.
        var (status, refused) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", (string?)refused["error"]);
        Assert.Contains("revoked", (string?)refused["error_description"], StringComparison.Ordinal);
        Assert.DoesNotContain("just used", (string?)refused["error_description"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loopback_clients_outside_development_stop_the_host()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(extra: new()
        {
            ["Aronia:Environment"] = "staging",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:AllowLoopbackClients"] = "true",
        }));
        Assert.Contains("Aronia:Identity:AllowLoopbackClients is true, but the environment isn't development", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Token_requests_repeat_the_redirect_uri_and_name_one_resource()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var mcp = new Uri(setup.Host.Address!, "/mcp").ToString().TrimEnd('/');

        // Two resources in the authorization request: invalid_target at the redirect URI.
        var (twice, _, _) = AuthorizeUrl(setup);
        using (var redirect = await browser.GetAsync(new Uri(twice + "&resource=" + Uri.EscapeDataString(mcp))))
        {
            Assert.Equal("invalid_target", Param(redirect.Headers.Location!, "error"));
        }

        var (url, verifier, _) = AuthorizeUrl(setup);
        var code = Param(await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri)), "code");
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = setup.ClientId, ["code_verifier"] = verifier,
        };
        // The authorization request sent a redirect_uri, so the token request must repeat it (OAuth 2.1 section 4.1.3).
        var (status, body) = await TokenAsync(setup, form);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", (string?)body["error"]);
        // A repeated resource is invalid_target.
        using (var http = new HttpClient())
        {
            var fields = form.Append(KeyValuePair.Create("redirect_uri", setup.RedirectUri))
                .Append(KeyValuePair.Create("resource", mcp)).Append(KeyValuePair.Create("resource", mcp));
            using var response = await http.PostAsync(new Uri(setup.Host.Address!, "/oauth/token"), new FormUrlEncodedContent(fields), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_target", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["error"]);
        }
        // Neither failure used the code up.
        (status, body) = await TokenAsync(setup, new(form) { ["redirect_uri"] = setup.RedirectUri });
        Assert.True(status == HttpStatusCode.OK, body.ToJsonString());
    }

    [Theory]
    [InlineData(false, "timed out")]
    [InlineData(true, "couldn't be fetched")]
    public async Task A_client_metadata_document_that_never_finishes_is_refused_as_one_that_never_came(bool closes, string message)
    {
        await using var setup = await StartAsync();
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var clients = ActivatorUtilities.CreateInstance<Aronia.Identity.ClientMetadataResolver>(setup.Host.Services);
        clients.Timeout = TimeSpan.FromSeconds(1);
        var resolving = clients.ResolveAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/client.json", allowLoopback: true, Ct);
        using var connection = await listener.AcceptTcpClientAsync(Ct);
        await connection.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{"u8.ToArray(), Ct);
        if (closes)
        {
            connection.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);
        }
        var refused = await Assert.ThrowsAsync<Aronia.Identity.OAuthClientException>(() => resolving.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal("invalid_client", refused.Error);
        Assert.Contains(message, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://app.example.com/callback", true)]
    [InlineData("https://app.example.com@other.example.net/callback", false)]
    [InlineData("https://app.example.com/callback#", false)]
    [InlineData("https://app.example.com/call\\nback", false)]
    [InlineData("http://app.example.com/callback", false)]
    public async Task A_client_metadata_documents_redirect_uris_are_checked_as_a_registrations_are(string redirect, bool allowed)
    {
        await using var setup = await StartAsync();
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var id = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/client.json";
        var clients = ActivatorUtilities.CreateInstance<Aronia.Identity.ClientMetadataResolver>(setup.Host.Services);
        var resolving = clients.ResolveAsync(id, allowLoopback: true, Ct);
        using var connection = await listener.AcceptTcpClientAsync(Ct);
        var body = $$"""{"client_id":"{{id}}","client_name":"App","redirect_uris":["{{redirect}}"]}""";
        await connection.GetStream().WriteAsync(System.Text.Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}"), Ct);
        if (allowed)
        {
            Assert.Equal(redirect, Assert.Single((await resolving).RedirectUris));
            return;
        }
        var refused = await Assert.ThrowsAsync<Aronia.Identity.OAuthClientException>(() => resolving);
        Assert.StartsWith("Every redirect URI must be", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_metadata_document_must_be_json_and_its_cache_is_pruned()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var textId = setup.Oidc.Serve("/text/client.json", new JsonObject
        {
            ["client_id"] = setup.Oidc.Authority + "/text/client.json",
            ["client_name"] = "Text",
            ["redirect_uris"] = new JsonArray(setup.RedirectUri),
        }, "text/plain");
        using (var page = await browser.GetAsync(new Uri(setup.Host.Address!,
            $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(textId)}&redirect_uri={Uri.EscapeDataString(setup.RedirectUri)}")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
            Assert.Contains("application/json", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        // One that gives a property twice isn't valid JSON, and the page says so.
        var twiceId = setup.Oidc.Serve("/twice/client.json", JsonNode.Parse("""{"client_name":"a","client_name":"b"}""")!.AsObject());
        using (var page = await browser.GetAsync(new Uri(setup.Host.Address!,
            $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(twiceId)}&redirect_uri={Uri.EscapeDataString(setup.RedirectUri)}")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
            Assert.Contains("valid JSON", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        await SignInAsync(setup, browser);
        Assert.Equal(1, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.client_metadata_cache"));
        // retention.expired drops documents past their cache lifetime (at most a day).
        await using (var session = await setup.Host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.PruneExpiredAsync(setup.Host.Clock.GetUtcNow().AddDays(2), Ct);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(0, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.client_metadata_cache"));
    }

    [Fact]
    public async Task A_client_metadata_fetch_failure_shows_one_message_and_logs_the_cause()
    {
        var logs = new FetchLogs();
        await using var setup = await StartAsync(configure: cms =>
        {
            cms.AddMcp();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        });
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var clientId = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/client.json";
        using var browser = new Browser();
        var fetching = browser.GetAsync(new Uri(setup.Host.Address!,
            $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(setup.RedirectUri)}"));
        using var connection = await listener.AcceptTcpClientAsync(Ct);
        await connection.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{"u8.ToArray(), Ct);
        connection.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);
        using var page = await fetching;
        Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
        var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync(Ct));
        Assert.Contains("The client's metadata document couldn't be fetched.", html, StringComparison.Ordinal);
        var entry = Assert.Single(logs.Entries, e => e.Category.Contains("ClientMetadataResolver", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(clientId, entry.Message, StringComparison.Ordinal);
        Assert.NotNull(entry.Exception);
        var exception = entry.Exception!;
        Assert.False(string.IsNullOrEmpty(exception.Message));
        Assert.DoesNotContain(exception.Message, html, StringComparison.Ordinal);
    }

    private sealed class FetchLogs : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Category, string Message, Exception? Exception)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(FetchLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    owner.Entries.Enqueue((logLevel, category, formatter(state, exception), exception));
                }
            }
        }
    }
}
