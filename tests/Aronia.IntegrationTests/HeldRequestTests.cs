using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Assistant;
using Aronia.Identity;
using Aronia.Media.NetVips;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Operations.Users;
using Aronia.Statistics;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>A request over a socket whose body is sent when the test says: the host has read its headers, and asked for the body.</summary>
internal sealed class HeldRequest : IDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;

    private HeldRequest(TcpClient client, NetworkStream stream) => (_client, _stream) = (client, stream);

    /// <summary>
    /// Sends the headers and waits for <c>100 Continue</c>, which Kestrel sends when the body is first read: whatever the
    /// endpoint does before that is done.
    /// </summary>
    public static async Task<HeldRequest> StartAsync(AroniaTestHost host, string method, string path, string? token, CancellationToken ct, string contentType = "application/json", string? accept = null, string? idempotencyKey = null)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host.Address!.Host, host.Address.Port, ct);
            var stream = client.GetStream();
            var head = $"{method} {path} HTTP/1.1\r\nHost: {host.Address.Authority}\r\nContent-Type: {contentType}\r\nTransfer-Encoding: chunked\r\nExpect: 100-continue\r\nConnection: close\r\n" +
                (token is null ? "" : $"Authorization: Bearer {token}\r\n") + (accept is null ? "" : $"Accept: {accept}\r\n") + (idempotencyKey is null ? "" : $"Idempotency-Key: {idempotencyKey}\r\n") + "\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
            var got = new StringBuilder();
            var one = new byte[1];
            while (!got.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, ct) == 1)
            {
                got.Append((char)one[0]);
            }
            Assert.StartsWith("HTTP/1.1 100 ", got.ToString(), StringComparison.Ordinal);
            return new HeldRequest(client, stream);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task SendAsync(byte[] part, CancellationToken ct) =>
        await _stream.WriteAsync((byte[])[.. Encoding.ASCII.GetBytes($"{part.Length:x}\r\n"), .. part, .. "\r\n"u8], ct);

    /// <summary>Sends the (rest of the) body and reads the answer.</summary>
    public async Task<(HttpStatusCode Status, string Text)> FinishAsync(string body, CancellationToken ct)
    {
        await SendAsync(Encoding.UTF8.GetBytes(body), ct);
        await _stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct);
        using var reader = new StreamReader(_stream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(ct).WaitAsync(TimeSpan.FromSeconds(60), ct);
        return ((HttpStatusCode)int.Parse(text.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture), text);
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// A request acts with what its token gives once its body has arrived (docs/spec/09-security.md#identity), however long that takes: on
/// every surface that reads one, for every kind of token.
/// </summary>
public sealed class HeldRequestTests : IDisposable
{
    private const string Ola = "ola@example.com";
    private const string Api = "/api/authoring/v1/";

    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-held-").FullName;

    public void Dispose() => Directory.Delete(_blobs, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<AroniaTestHost> StartAsync(ScriptedChatClient? model = null) => AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
    {
        cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity().AddStatistics().AddAssistant().UseFileSystemBlobs(_blobs).UseNetVips();
        if (model is not null)
        {
            cms.Services.AddKeyedSingleton<IChatClient>("default", model);
        }
    }, configuration: model is null
        ? new Dictionary<string, string?> { ["Aronia:Statistics:Enabled"] = "true" }
        : new Dictionary<string, string?> { ["Aronia:Statistics:Enabled"] = "true", ["Aronia:Assistant:Models:default:Model"] = "scripted" }, listen: true);

    private static Task RolesAsync(AroniaTestHost host, params string[] roles) => RolesOfAsync(host, Ola, roles);

    private static async Task RolesOfAsync(AroniaTestHost host, string user, params string[] roles) =>
        (await host.Authoring.PutJson($"users/{user}/roles", Roles(roles))).Expect(HttpStatusCode.OK);

    private static JsonObject Roles(params string[] roles) => new() { ["roles"] = new JsonArray([.. roles.Select(r => (JsonNode)r)]) };

    /// <summary>A token of each kind that may write entries: a person's own, their session's page's, or a service's.</summary>
    private static async Task<string> TokenAsync(AroniaTestHost host, string kind, string role = "editor", string user = Ola)
    {
        var now = host.Clock.GetUtcNow();
        if (kind == "service")
        {
            return (await host.ExecuteAsync(new CreateToken { Name = "Import", Kind = TokenKinds.Service, Roles = [role], Scopes = ["admin"], ExpiresAt = now.AddHours(1) })).Secret!;
        }
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at, last_sign_in_at) VALUES ($1, $1, $1, $2, $2)", user, now);
        await RolesOfAsync(host, user, role);
        if (kind == "session")
        {
            var session = Guid.CreateVersion7();
            await Database.ExecuteAsync(host, """
                INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at)
                VALUES ($1, $2, $3, 'passkey', $4, $4, $5)
                """, session, Ola, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(8));
            return (await host.Services.GetRequiredService<AuthorizationServer>().IssueSessionTokenAsync(
                new SessionInfo(new UserRow(Ola, Ola, Ola, now, now), new UserSessionRow(session, Ola, [], "passkey", now, now, now.AddHours(8), null)), Ct)).Token;
        }
        // Made by the person themselves, as their first token is.
        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var person = Actor.ForUser(user, access, ["*"]).WithGrants((await Operations.Access.AccessGrants.LoadAsync(read.Identity, access, user, null, Ct)).Grants, access);
        return (await host.Executor.ExecuteAsync(new CreateToken { Name = "Laptop", Scopes = ["admin"], ExpiresAt = now.AddHours(1) }, new ExecutionOptions(person), Ct)).Secret!;
    }

    private static async Task HappensAsync(AroniaTestHost host, string what)
    {
        switch (what)
        {
            case "expired":
                host.Clock.Advance(TimeSpan.FromHours(2));
                break;
            case "revoked":
                var id = await Database.ScalarTextAsync(host, "SELECT CAST(id AS text) FROM aronia.api_tokens WHERE revoked_at IS NULL ORDER BY created_at DESC, id DESC LIMIT 1");
                (await host.Authoring.PostJson($"tokens/{id}/revoke")).Expect(HttpStatusCode.OK);
                break;
            case "disabled":
                (await host.Authoring.PostJson($"users/{Ola}/disable")).Expect(HttpStatusCode.OK);
                break;
            case "demoted":
                await RolesAsync(host, "viewer");
                break;
            case "stripped":
                await RolesAsync(host);
                break;
        }
    }

    /// <summary>The path of a read that takes a body.</summary>
    private static async Task<string> ReadingAsync(AroniaTestHost host) =>
        $"{Api}changesets/{(string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Mine" })).Expect(HttpStatusCode.Created).Json["id"]!}/validate";

    private static string Page(string slug) => Entries.LandingPage(slug, site: "main").ToJsonString();

    private static Task<long> EntriesAsync(AroniaTestHost host) => Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries");

    [Theory]
    [InlineData("personal", "expired", 401, "tokenExpired")]
    [InlineData("personal", "revoked", 401, "tokenRevoked")]
    [InlineData("personal", "disabled", 401, "tokenRevoked")]
    [InlineData("personal", "demoted", 403, "missingPermission")]
    [InlineData("session", "expired", 401, "tokenExpired")]
    [InlineData("session", "demoted", 403, "missingPermission")]
    [InlineData("service", "expired", 401, "tokenExpired")]
    [InlineData("service", "revoked", 401, "tokenRevoked")]
    public async Task A_write_goes_by_the_token_as_it_is_when_the_body_has_arrived(string kind, string what, int status, string reason)
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host, kind);
        using var held = await HeldRequest.StartAsync(host, "POST", Api + "entries", token, Ct);
        using var kept = await HeldRequest.StartAsync(host, "POST", Api + "entries", token, Ct);
        var (answered, text) = await kept.FinishAsync(Page("kept"), Ct);
        Assert.True(answered == HttpStatusCode.Created, text);
        await held.SendAsync(" "u8.ToArray(), Ct);
        await HappensAsync(host, what);

        (answered, text) = await held.FinishAsync(Page("held"), Ct);
        Assert.True((int)answered == status, text);
        Assert.Contains($"\"{reason}\"", text, StringComparison.Ordinal);
        Assert.Equal(1, await EntriesAsync(host));
    }

    [Fact]
    public async Task A_refused_retry_by_path_is_recorded_about_no_entry()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host, "personal");
        await Routes.PageAsync(host, "b", await Routes.PageAsync(host, "home"));
        const string Unpublish = Api + "entries/main:%2Fb/unpublish";
        using (var first = await HeldRequest.StartAsync(host, "POST", Unpublish, token, Ct, idempotencyKey: "one-key"))
        {
            var (answered, result) = await first.FinishAsync("{}", Ct);
            Assert.True(answered == HttpStatusCode.OK, result);
        }
        using var retry = await HeldRequest.StartAsync(host, "POST", Unpublish, token, Ct, idempotencyKey: "one-key");
        await HappensAsync(host, "demoted");

        var (status, text) = await retry.FinishAsync("{}", Ct);

        Assert.True(status == HttpStatusCode.Forbidden, text);
        Assert.Equal(1, await Database.CountEventsAsync(host, "operation.refused"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'operation.refused' AND entry_id IS NULL"));
    }

    [Fact]
    public async Task Nobody_gives_themselves_back_what_was_taken_from_them_meanwhile()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host, "personal", "admin");
        using var held = await HeldRequest.StartAsync(host, "PUT", Api + $"users/{Ola}/roles", token, Ct);
        await HappensAsync(host, "demoted");
        var (status, text) = await held.FinishAsync("""{"roles":["admin"]}""", Ct);
        Assert.True(status == HttpStatusCode.Forbidden, text);
        Assert.Equal("viewer", await Database.ScalarTextAsync(host, "SELECT role FROM aronia.grants WHERE user_id = $1", Ola));
    }

    [Fact]
    public async Task What_is_taken_from_someone_stays_taken_however_often_they_ask_for_it()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host, "personal", "admin");
        for (var round = 0; round < 10; round++)
        {
            await RolesAsync(host, "admin");
            var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var asked = 0;
            async Task<HttpStatusCode> AskAsync()
            {
                using var own = host.CreateAuthoringClient(token);
                while (true)
                {
                    var over = taken.Task.IsCompleted;
                    var status = (await own.PutJson($"users/{Ola}/roles", Roles("admin"))).Status;
                    if (status != HttpStatusCode.OK || over)
                    {
                        return status;
                    }
                    Interlocked.Increment(ref asked);
                }
            }
            var asking = Enumerable.Range(0, 4).Select(_ => Task.Run(AskAsync, Ct)).ToList();
            while (Volatile.Read(ref asked) < 4 && !asking.Any(a => a.IsCompleted))
            {
                await Task.Delay(1, Ct);
            }
            await RolesAsync(host, "viewer");
            taken.SetResult();
            Assert.All(await Task.WhenAll(asking), status => Assert.Equal(HttpStatusCode.Forbidden, status));
            Assert.Equal("viewer", await Database.ScalarTextAsync(host, "SELECT role FROM aronia.grants WHERE user_id = $1", Ola));
        }
    }

    [Fact]
    public async Task Of_two_administrators_who_take_each_others_roles_one_does()
    {
        const string Nora = "nora@example.com";
        await using var host = await StartAsync();
        using var ola = host.CreateAuthoringClient(await TokenAsync(host, "personal", "admin"));
        using var nora = host.CreateAuthoringClient(await TokenAsync(host, "personal", "admin", Nora));
        for (var round = 0; round < 10; round++)
        {
            await RolesAsync(host, "admin");
            await RolesOfAsync(host, Nora, "admin");
            var answers = await Task.WhenAll(
                Task.Run(async () => (await ola.PutJson($"users/{Nora}/roles", Roles("viewer"))).Status, Ct),
                Task.Run(async () => (await nora.PutJson($"users/{Ola}/roles", Roles("viewer"))).Status, Ct));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Forbidden], answers.Order());
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.grants WHERE role = 'admin'"));
        }
    }

    [Theory]
    [InlineData("expired", 401)]
    [InlineData("disabled", 401)]
    [InlineData("stripped", 403)]
    public async Task Reads_plans_and_uploads_do_too(string what, int status)
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host, "personal");
        using var read = await HeldRequest.StartAsync(host, "POST", await ReadingAsync(host), token, Ct);
        using var plan = await HeldRequest.StartAsync(host, "POST", Api + "plans/apply", token, Ct);
        using var upload = await HeldRequest.StartAsync(host, "POST", Api + "uploads", token, Ct, "multipart/form-data; boundary=b");
        await upload.SendAsync("--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\nContent-Type: text/plain\r\n\r\nfirst"u8.ToArray(), Ct);
        await HappensAsync(host, what);
        foreach (var (request, body) in new[]
        {
            (read, "{}"),
            (plan, """{"plan":{"version":1,"namespace":"6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c","changeset":{"title":"Seed"},"steps":[{"create":"author","key":"kari","fields":{"name":"Kari"}}],"publish":false}}"""),
            (upload, " and last\r\n--b--\r\n"),
        })
        {
            var (answered, text) = await request.FinishAsync(body, Ct);
            Assert.True((int)answered == status, $"{body}: {text}");
        }
        Assert.Equal(0, await EntriesAsync(host));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.blobs"));
    }

    [Fact]
    public async Task What_another_host_changed_counts_for_a_write_at_once_and_for_a_read_as_for_a_new_request()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host, "personal", "admin");
        await using var other = await host.StartReplicaAsync();
        using var write = await HeldRequest.StartAsync(host, "POST", Api + "entries", token, Ct);
        var reading = await ReadingAsync(host);
        using var early = await HeldRequest.StartAsync(host, "POST", reading, token, Ct);
        using var late = await HeldRequest.StartAsync(host, "POST", reading, token, Ct);
        await RolesAsync(other);

        Assert.Equal(HttpStatusCode.Forbidden, (await write.FinishAsync(Page("held"), Ct)).Status);
        // What this host read of the token is good for ten seconds, for a held request as for a new one.
        Assert.Equal(HttpStatusCode.OK, (await early.FinishAsync("{}", Ct)).Status);
        host.Clock.Advance(TokenAuthenticator.CacheLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Forbidden, (await late.FinishAsync("{}", Ct)).Status);
    }

    [Fact]
    public async Task Rights_read_again_keep_the_scopes_and_what_narrows_the_actor()
    {
        await using var host = await StartAsync();
        var token = await TokenAsync(host, "personal", "viewer");
        var authenticator = host.Services.GetRequiredService<TokenAuthenticator>();
        var confined = Guid.CreateVersion7();
        var signedIn = await authenticator.AuthenticateAsync(token, Ct);
        var actor = signedIn with { Scopes = ["content:read"], Client = "Somebody", Agent = true, WithholdsPersonalData = true, ConfinedTo = confined };
        Assert.Same(actor, await authenticator.CurrentAsync(actor, Ct));

        // More rights now, but no more than the actor's own scopes let through.
        await RolesAsync(host, "admin");
        var current = await authenticator.CurrentAsync(actor, Ct);
        Assert.False(current.HasPermission("content.write"));
        Assert.True(current.HasPermission("content.read"));
        Assert.Equal((actor.Id, "Somebody", true, true, confined), (current.Id, current.Client, current.Agent, current.WithholdsPersonalData, current.ConfinedTo!.Value));

        // A grant that became limited limits.
        (await host.Authoring.PutJson($"users/{Ola}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(new JsonObject { ["role"] = "editor", ["site"] = "docs" }) })).Expect(HttpStatusCode.OK);
        var limited = await authenticator.CurrentAsync(signedIn, Ct);
        Assert.False(Assert.Single(limited.Grants!).Limits.IsEmpty);
    }

    [Theory]
    [InlineData("expired", 401)]
    [InlineData("disabled", 401)]
    [InlineData("demoted", 403)]
    public async Task An_assistants_turn(string what, int status)
    {
        var model = new ScriptedChatClient(ScriptedReply.Say("Hello."));
        await using var host = await StartAsync(model);
        var token = await TokenAsync(host, "session");
        using var held = await HeldRequest.StartAsync(host, "POST", Api + "assistant/turns", token, Ct);
        await HappensAsync(host, what);
        var (answered, text) = await held.FinishAsync("""{"messages":[],"message":"Hi"}""", Ct);
        Assert.True((int)answered == status, text);
        Assert.Empty(model.Requests);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("revoked")]
    public async Task Counts_and_the_Query_APIs_posts(string what)
    {
        await using var host = await StartAsync();
        var hour = host.Clock.GetUtcNow().AddHours(1);
        var counts = (await host.ExecuteAsync(new CreateToken { Name = "Counts", Kind = TokenKinds.Service, Roles = ["viewer"], Scopes = [Scopes.StatisticsCollect], ExpiresAt = hour })).Secret!;
        using (var held = await HeldRequest.StartAsync(host, "POST", Api + "statistics/collect", counts, Ct))
        {
            await HappensAsync(host, what);
            var (status, text) = await held.FinishAsync("""{"events":[]}""", Ct);
            Assert.True(status == HttpStatusCode.Unauthorized, text);
        }
        foreach (var (path, body) in new[] { ("batch", """{"x":{"entries":{"site":"main"}}}"""), ("graphql", """{"query":"{ landingPages(site: \"main\") { nodes { heading } } }"}""") })
        {
            var reads = (await host.ExecuteAsync(new CreateToken { Name = "Front end", Kind = TokenKinds.Read, Site = "main", ExpiresAt = host.Clock.GetUtcNow().AddHours(1) })).Secret!;
            using var held = await HeldRequest.StartAsync(host, "POST", "/api/query/v1/" + path, reads, Ct);
            await HappensAsync(host, what);
            var (status, text) = await held.FinishAsync(body, Ct);
            // A batch answers each read with a status of its own.
            Assert.True(status == (path == "batch" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized), text);
            Assert.Contains($"\"token{(what == "expired" ? "Expired" : "Revoked")}\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"items\"", text, StringComparison.Ordinal);
        }
    }
}

public sealed partial class RemoteMcpTests
{
    [Theory]
    [InlineData("expired", HttpStatusCode.Unauthorized)]
    [InlineData("revoked", HttpStatusCode.Unauthorized)]
    [InlineData("disabled", HttpStatusCode.Unauthorized)]
    [InlineData("kept", HttpStatusCode.OK)]
    public async Task A_message_is_taken_with_its_token_as_it_is_when_it_has_arrived(string what, HttpStatusCode expected)
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        using var held = await HeldRequest.StartAsync(setup.Host, "POST", "/mcp", (string)tokens["access_token"]!, Ct, accept: "application/json, text/event-stream");
        switch (what)
        {
            case "expired":
                setup.Host.Clock.Advance(TimeSpan.FromDays(1));
                break;
            case "revoked":
                var connection = (string)(await setup.Host.Authoring.GetJson("connections?all=true")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
                (await setup.Host.Authoring.PostJson($"connections/{connection}/revoke")).Expect(HttpStatusCode.OK);
                break;
            case "disabled":
                (await setup.Host.Authoring.PostJson("users/kari@example.com/disable")).Expect(HttpStatusCode.OK);
                break;
        }
        var (status, text) = await held.FinishAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""", Ct);
        Assert.True(status == expected, text);
        Assert.Equal(expected == HttpStatusCode.Unauthorized, text.Contains("resource_metadata=", StringComparison.Ordinal));
    }
}
