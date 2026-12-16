using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Changesets;
using Aronia.Plans;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M8-B1 verification's fixes (M8-B2): the token endpoint and consent take the user's lock before the connection's
/// (no deadlock with users.delete, never a 500), runs and scheduled changesets check their stored actor again, a service
/// client mints no credentials, and dynamic registration is capped per network, refuses ambiguous redirects and issues
/// refresh tokens only to clients that registered for them.
/// </summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task Refreshes_and_code_exchanges_racing_a_users_deletion_never_answer_500()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        // Four connections, each refreshed in a loop by its own worker, while the user is deleted.
        var refreshTokens = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            using var browser = new Browser();
            refreshTokens.Add((string)(await SignInAsync(setup, browser)).Tokens["refresh_token"]!);
        }
        var statuses = new ConcurrentBag<(HttpStatusCode Status, string? Error)>();
        using var stop = new CancellationTokenSource();
        var refreshed = 0;
        async Task WorkAsync(string refresh)
        {
            while (!stop.IsCancellationRequested)
            {
                var (status, body) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = setup.ClientId });
                statuses.Add((status, (string?)body["error"]));
                if (status == HttpStatusCode.OK)
                {
                    refresh = (string)body["refresh_token"]!;
                    Interlocked.Increment(ref refreshed);
                }
                else
                {
                    return;
                }
            }
        }
        var workers = refreshTokens.Select(r => Task.Run(() => WorkAsync(r), Ct)).ToList();
        while (Volatile.Read(ref refreshed) < 8)
        {
            await Task.Delay(5, Ct);
        }
        (await host.Authoring.PostJson("users/kari@example.com/delete")).Expect(HttpStatusCode.OK);
        await stop.CancelAsync();
        await Task.WhenAll(workers);

        // Every answer is a token or an OAuth error; nothing issued outlives the deletion.
        Assert.All(statuses, s => Assert.True(s.Status == HttpStatusCode.OK || (s.Status == HttpStatusCode.BadRequest && s.Error == "invalid_grant") ||
            (s.Status == HttpStatusCode.ServiceUnavailable && s.Error == "temporarily_unavailable"), $"{(int)s.Status} {s.Error}"));
        Assert.Contains(statuses, s => s.Status == HttpStatusCode.BadRequest);
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE user_id = 'kari@example.com'"));
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.authorizations WHERE user_id = 'kari@example.com'"));
    }

    [Fact]
    public async Task Consent_racing_a_users_deletion_never_answers_500_and_leaves_no_connection()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        // Several consent pages, open and signed in, answered at once while the user is deleted.
        var pending = new List<(Browser Browser, string Url, Dictionary<string, string> Form)>();
        for (var i = 0; i < 4; i++)
        {
            var browser = new Browser();
            var (url, _, _) = AuthorizeUrl(setup);
            var gate = new TaskCompletionSource<HttpResponseMessage>();
            string? consentUrl = null;
            Dictionary<string, string>? form = null;
            var started = browser.AuthorizeAsync(url, new Uri(setup.RedirectUri), (u, f) =>
            {
                consentUrl = u;
                form = f;
                return gate.Task;
            });
            while (form is null && !started.IsCompleted)
            {
                await Task.Delay(5, Ct);
            }
            if (form is null)
            {
                await started;
                Assert.Fail("The authorization ended without a consent page.");
            }
            gate.SetResult(new HttpResponseMessage(HttpStatusCode.SeeOther) { Headers = { Location = new Uri(setup.RedirectUri) } });
            await started;
            pending.Add((browser, consentUrl!, form));
        }
        var origin = host.Address!.GetLeftPart(UriPartial.Authority);
        var posts = pending.Select(p => Task.Run(async () =>
        {
            using var response = await p.Browser.PostAsync(new Uri(p.Url), p.Form, origin, ["content:write"]);
            return response.StatusCode;
        }, Ct)).ToList();
        var deleted = host.Authoring.PostJson("users/kari@example.com/delete");
        var answers = await Task.WhenAll(posts);
        (await deleted).Expect(HttpStatusCode.OK);
        foreach (var (browser, _, _) in pending)
        {
            browser.Dispose();
        }

        Assert.All(answers, status => Assert.True(status is HttpStatusCode.SeeOther or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden, $"{(int)status}"));
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.authorizations WHERE user_id = 'kari@example.com'"));
    }

    [Fact]
    public async Task A_service_client_creates_no_tokens_and_no_clients_whatever_its_roles()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var created = (await host.Authoring.PostJson("clients", new JsonObject { ["name"] = "Pipeline", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("content:read", "admin") }))
            .Expect(HttpStatusCode.Created).Json;
        var clientId = (string)created["client"]!["id"]!;
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/oauth/token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{(string)created["secret"]!}")));
        using var response = await http.SendAsync(request, Ct);
        var token = (string)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["access_token"]!;

        using var ci = host.CreateAuthoringClient(token);
        (await ci.GetJson("meta")).Expect(HttpStatusCode.OK);
        foreach (var kind in new[] { "service", "personal", "read" })
        {
            var body = new JsonObject { ["kind"] = kind, ["name"] = "Minted" };
            if (kind == "read")
            {
                body["site"] = "main";
            }
            Assert.Equal("serviceClient", (string?)(await ci.PostJson("tokens", body)).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        }
        Assert.Equal("serviceClient", (string?)(await ci.PostJson("clients", new JsonObject { ["name"] = "Another", ["roles"] = new JsonArray("author") }))
            .Expect(HttpStatusCode.Forbidden).Json["reason"]);
        Assert.Equal("serviceClient", (string?)(await ci.PostJson($"clients/{clientId}/rotate-secret")).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        Assert.Equal("serviceClient", (string?)(await ci.PostJson($"clients/{clientId}/delete")).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE name = 'Minted'"));
        Assert.Equal(1, await CountAsync(setup, "SELECT count(*) FROM aronia.clients WHERE kind = 'service'"));
    }

    [Fact]
    public async Task Dynamic_registrations_are_capped_per_network_and_make_room_when_full()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Identity:Registration:MaxUnusedPerNetwork"] = "2",
            ["Aronia:Identity:Registration:MaxUnused"] = "3",
            ["Aronia:Identity:Registration:PerIpPerHour"] = "100",
        });
        var host = setup.Host;
        Task<(HttpStatusCode Status, JsonObject Body)> RegisterFromAsync(string ip, string name)
        {
            host.RemoteAddress = IPAddress.Parse(ip);
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            return RegisterClientAsync(setup, new JsonObject { ["client_name"] = name, ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback") });
        }

        // An IPv6 subscriber's /64 is one network: two unused registrations from it, then no more.
        Assert.Equal(HttpStatusCode.Created, (await RegisterFromAsync("2001:db8:1:2::10", "One")).Status);
        Assert.Equal(HttpStatusCode.Created, (await RegisterFromAsync("2001:db8:1:2:ffff::20", "Two")).Status);
        var capped = await RegisterFromAsync("2001:db8:1:2:abcd:1:2:3", "Three");
        Assert.Equal((HttpStatusCode)429, capped.Status);
        // Another network registers; when the whole cap is full, the oldest unused registration makes room.
        Assert.Equal(HttpStatusCode.Created, (await RegisterFromAsync("198.51.100.7", "Four")).Status);
        Assert.Equal(HttpStatusCode.Created, (await RegisterFromAsync("203.0.113.9", "Five")).Status);
        host.RemoteAddress = IPAddress.Loopback;
        var names = (await host.Authoring.GetJson("clients?kind=dynamic")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(c => (string?)c!["name"]).ToList();
        Assert.Equal(3, names.Count);
        Assert.DoesNotContain("One", names);
        Assert.Contains("Five", names);
    }

    [Fact]
    public async Task Registrations_mixing_loopback_and_web_redirects_or_naming_localhost_are_refused()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Registration:RedirectHosts:0"] = "assistant.example.com" });
        var (status, body) = await RegisterClientAsync(setup, new JsonObject
        {
            ["client_name"] = "Mixed", ["redirect_uris"] = new JsonArray("https://assistant.example.com/callback", "http://127.0.0.1/callback"),
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_redirect_uri", (string?)body["error"]);
        (status, body) = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Named", ["redirect_uris"] = new JsonArray("http://localhost/callback") });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_redirect_uri", (string?)body["error"]);
        Assert.Equal(HttpStatusCode.Created, (await RegisterClientAsync(setup, new JsonObject { ["client_name"] = "Native", ["redirect_uris"] = new JsonArray("http://[::1]/callback") })).Status);
    }

    [Fact]
    public async Task A_registration_without_the_refresh_token_grant_gets_no_refresh_token()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Registration:RedirectHosts:0"] = "assistant.example.com" });
        var (_, registered) = await RegisterClientAsync(setup, new JsonObject
        {
            ["client_name"] = "Short-lived", ["redirect_uris"] = new JsonArray("https://assistant.example.com/callback"), ["grant_types"] = new JsonArray("authorization_code"),
        });
        var tokens = await ConnectWithAsync(setup, (string)registered["client_id"]!, "https://assistant.example.com/callback");
        Assert.NotNull(tokens["access_token"]);
        Assert.Null(tokens["refresh_token"]);
    }

    [Fact]
    public async Task An_internationalized_redirect_host_must_be_written_in_punycode()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(extra: new() { ["Aronia:Identity:Registration:RedirectHosts:0"] = "bücher.example" }));
        Assert.Contains("xn--bcher-kva.example", error.ToString(), StringComparison.Ordinal);
    }
}

/// <summary>Runs and scheduled changesets act through their stored actor only after checking it again (M8-B2).</summary>
public sealed class StoredActorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() => Hosts.StartAsync(new Dictionary<string, string?>
    {
        ["Aronia:Plans:DryRunStepLimit"] = "3",
        ["Aronia:Plans:ChunkSize"] = "2",
        ["Aronia:Access:Grants:vic@example.com:Roles:0"] = "editor",
    });

    private static async Task<HttpClient> VicAsync(AroniaTestHost host, DateTimeOffset? since = null)
    {
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ('vic@example.com', 'vic@example.com', 'Vic', $1)",
            since ?? host.Clock.GetUtcNow());
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var created = await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Vic's laptop" },
            new Operations.ExecutionOptions(Operations.Actor.ForUser("vic@example.com", access, ["*"])), Ct);
        return host.CreateAuthoringClient(created.Secret);
    }

    private static JsonObject PlanBody(int count) => new()
    {
        ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(new PlanDocument
        {
            Namespace = Guid.Parse("4f0c1a2e-0b7d-4e7a-9a3e-2c1f0d9b8a7c"),
            Changeset = new PlanChangeset { Title = "Vic's authors" },
            Steps = [.. Enumerable.Range(0, count).Select(i => new PlanStep { Create = "author", Key = $"v{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
        }, Json.AroniaJson.Context.PlanDocument),
    };

    [Fact]
    public async Task Disabling_a_user_cancels_their_queued_runs()
    {
        await using var host = await StartAsync();
        using var vic = await VicAsync(host);
        var run = (string)(await vic.PostJson("plans/apply", PlanBody(5))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;
        (await host.Authoring.PostJson("users/vic@example.com/disable")).Expect(HttpStatusCode.OK);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        Assert.Equal("cancelled", await StateAsync(host, run));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
    }

    private static async Task<string> StateAsync(AroniaTestHost host, string run)
    {
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand("SELECT state FROM aronia.runs WHERE id = $1", connection) { Parameters = { new() { Value = Guid.Parse(run) } } };
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task A_run_whose_user_was_disabled_or_deleted_meanwhile_fails_as_unauthenticated()
    {
        await using var host = await StartAsync();
        using var vic = await VicAsync(host);
        var run = (string)(await vic.PostJson("plans/apply", PlanBody(5))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;
        // Disabled behind the operation's back (an older replica, say): each chunk checks its actor again anyway.
        await Database.ExecuteAsync(host, "UPDATE aronia.users SET disabled_at = now() WHERE id = 'vic@example.com'");
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        Assert.Equal("failed", await StateAsync(host, run));
        Assert.Equal("unauthenticated", (string?)JsonNode.Parse((string)(await ProblemAsync(host, run)))!["code"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
    }

    private static async Task<string> ProblemAsync(AroniaTestHost host, string run)
    {
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand("SELECT problem::text FROM aronia.runs WHERE id = $1", connection) { Parameters = { new() { Value = Guid.Parse(run) } } };
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("reinvited")]
    public async Task A_scheduled_changeset_whose_scheduler_cant_act_any_more_fails_instead_of_publishing(string what)
    {
        await using var host = await StartAsync();
        using var vic = await VicAsync(host);
        var changeset = (string)(await vic.PostJson("changesets", new JsonObject { ["title"] = "Monday" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await vic.PostJson("entries", new JsonObject { ["type"] = "author", ["changeset"] = changeset, ["fields"] = new JsonObject { ["name"] = "Scheduled" } }))
            .Expect(HttpStatusCode.Created);
        (await vic.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1) })).Expect(HttpStatusCode.OK);

        if (what == "disabled")
        {
            (await host.Authoring.PostJson("users/vic@example.com/disable")).Expect(HttpStatusCode.OK);
        }
        else
        {
            // Deleted and invited again: the same id, someone else.
            (await host.Authoring.PostJson("users/vic@example.com/delete")).Expect(HttpStatusCode.OK);
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ('vic@example.com', 'vic@example.com', 'Another Vic', $1)",
                host.Clock.GetUtcNow());
        }
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(Ct);
        var row = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("failed", (string?)row["state"]);
        Assert.Equal("tokenRevoked", (string?)row["failure"]!["reason"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));
    }
}
