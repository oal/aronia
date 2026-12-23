using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Plans;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Fixes from the M3 verification: confirmation by what changes, the local identity, token rules, runs, maintenance, a pending schema.</summary>
public sealed class SecurityFixTests
{
    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) => Hosts.StartAsync(configuration);

    private static PlanDocument AuthorsPlan(int count, bool publish, string title = "Authors") => new()
    {
        Namespace = Guid.Parse("7a1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c"),
        Changeset = new PlanChangeset { Title = title },
        Steps = [.. Enumerable.Range(0, count).Select(i => new PlanStep { Create = "author", Key = $"a{i}", Fields = new JsonObject { ["name"] = $"{title} {i}" } })],
        Publish = publish,
    };

    private static JsonObject PlanBody(PlanDocument plan) =>
        new() { ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(plan, AroniaJson.Context.PlanDocument) };

    private static HttpClient Agent(AroniaTestHost host)
    {
        var client = host.CreateAuthoringClient();
        client.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        client.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        return client;
    }

    [Fact]
    public async Task An_agent_confirms_a_plan_that_publishes_even_though_plans_apply_is_a_write()
    {
        await using var host = await StartAsync();
        using var agent = Agent(host);
        var body = PlanBody(AuthorsPlan(2, publish: true));
        (await agent.PostJson("plans/apply", body)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));

        var dry = (await agent.PostJson("plans/apply?dryRun=true", body)).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        (await agent.PostJson("plans/apply", body, r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK);
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));

        // A plan that only writes its changeset needs no confirming.
        (await agent.PostJson("plans/apply", PlanBody(AuthorsPlan(2, publish: false, "Drafts")))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_agent_confirms_a_publishing_plan_run_when_it_starts()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        using var agent = Agent(host);
        var body = PlanBody(AuthorsPlan(5, publish: true));
        (await agent.PostJson("plans/apply", body)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));

        // Its dry run starts nothing and returns the token, bound to the plan.
        var dry = (await agent.PostJson("plans/apply?dryRun=true", body)).Expect(HttpStatusCode.OK);
        Assert.Null(dry.Json["run"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));
        var token = dry.Header("Aronia-Confirm-Token")!;
        (await agent.PostJson("plans/apply", PlanBody(AuthorsPlan(6, publish: true)), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.BadRequest, "usage", "badConfirmToken");
        (await agent.PostJson("plans/apply", body, r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));

        // A person's client needs no token, and its dry run of a large plan stays unsupported.
        (await host.Authoring.PostJson("plans/apply?dryRun=true", PlanBody(AuthorsPlan(5, publish: true, "Mine")))).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
    }

    private static async Task<Reply> LocalLogin(AroniaTestHost host, Action<HttpRequestMessage>? configure = null, bool json = true)
    {
        using var anonymous = host.CreateAuthoringClient(null);
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/local");
        if (json)
        {
            request.Content = new StringContent("""{ "client": "aronia-cli" }""", Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        configure?.Invoke(request);
        var response = await anonymous.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Reply(response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), response);
    }

    [Fact]
    public async Task The_local_identity_refuses_foreign_hosts_origins_remote_addresses_and_requests_without_json()
    {
        await using var host = await StartAsync();
        (await LocalLogin(host)).Expect(HttpStatusCode.Created);
        (await LocalLogin(host, r => r.Headers.Host = "localhost:5180")).Expect(HttpStatusCode.Created);
        (await LocalLogin(host, r => r.Headers.Add("Origin", "http://localhost:3000"))).Expect(HttpStatusCode.Created);

        // DNS rebinding: a foreign name pointing at 127.0.0.1.
        (await LocalLogin(host, r => r.Headers.Host = "rebind.example.com")).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
        (await LocalLogin(host, r => r.Headers.Add("Origin", "https://evil.example.com"))).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
        (await LocalLogin(host, r => r.Headers.TryAddWithoutValidation("Origin", "\\\\\u202E"))).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
        (await LocalLogin(host, r => r.Headers.Add("Origin", "null"))).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
        (await LocalLogin(host, r => r.Headers.Add("Sec-Fetch-Site", "cross-site"))).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
        (await LocalLogin(host, json: false)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await LocalLogin(host, r => r.Content = new StringContent("client=x", Encoding.UTF8, new MediaTypeHeaderValue("text/plain"))))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        host.RemoteAddress = IPAddress.Parse("203.0.113.7");
        (await LocalLogin(host)).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
        // An unknown remote address isn't loopback, for the development token too.
        host.RemoteAddress = null;
        (await LocalLogin(host)).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
        (await host.Authoring.GetJson("meta")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
    }

    [Fact]
    public async Task The_local_identity_is_refused_outside_development()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null });
        (await LocalLogin(host)).Problem(HttpStatusCode.Forbidden, "refused", "localIdentityNotAllowed");
    }

    private static async Task<JsonObject> CreateTokenAsync(HttpClient client, JsonObject body) =>
        (await client.PostJson("tokens", body)).Expect(HttpStatusCode.Created).Json;

    [Fact]
    public async Task A_token_cant_renew_itself_outlive_its_creator_or_drop_the_agent_flag()
    {
        await using var host = await StartAsync();
        var now = host.Clock.GetUtcNow();
        // An administrator's short-lived token (tokens.manage through the admin scope).
        var admin = await CreateTokenAsync(host.Authoring, new JsonObject { ["name"] = "Admin", ["scopes"] = new JsonArray("admin"), ["expiresAt"] = now.AddHours(1).ToString("O") });
        using var adminClient = host.CreateAuthoringClient((string)admin["secret"]!);
        var capped = await CreateTokenAsync(adminClient, new JsonObject { ["name"] = "Script" });
        Assert.Equal(now.AddHours(1), DateTimeOffset.Parse((string)capped["token"]!["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture));
        (await adminClient.PostJson("tokens", new JsonObject { ["name"] = "Longer", ["expiresAt"] = now.AddDays(30).ToString("O") }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // A plain token can't mint tokens at all.
        var reader = await CreateTokenAsync(host.Authoring, new JsonObject { ["name"] = "Reader", ["scopes"] = new JsonArray("content:read") });
        using var readerClient = host.CreateAuthoringClient((string)reader["secret"]!);
        (await readerClient.PostJson("tokens", new JsonObject { ["name"] = "Renewed", ["scopes"] = new JsonArray("content:read") }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");

        // An agent's tokens are agents' tokens.
        using var agent = Agent(host);
        var minted = await CreateTokenAsync(agent, new JsonObject { ["name"] = "Mine", ["agent"] = false });
        Assert.True((bool)minted["token"]!["agent"]!);
        var meta = (await host.CreateAuthoringClient((string)minted["secret"]!).GetJson("meta")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)meta["actor"]!["agent"]!);
    }

    [Fact]
    public async Task A_service_tokens_roles_cant_grant_more_than_its_creator_has()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:tokenKeeper:0"] = "tokens.manage",
            ["Aronia:Access:Roles:tokenKeeper:1"] = "content.read",
            ["Aronia:Access:Grants:ops:Roles:0"] = "tokenKeeper",
        });
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        var created = await host.Executor.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken { Name = "Ops", Scopes = ["admin"] },
            new ExecutionOptions(Actor.ForUser("ops", access, ["admin"])), TestContext.Current.CancellationToken);
        using var ops = host.CreateAuthoringClient(created.Secret);
        Assert.Equal(["content.read", "tokens.manage"], JsonAssert.Strings((await ops.GetJson("meta")).Expect(HttpStatusCode.OK).Json["permissions"]).Order(StringComparer.Ordinal));

        (await ops.PostJson("tokens", new JsonObject { ["kind"] = "service", ["name"] = "Root", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("admin") }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ops.PostJson("tokens", new JsonObject { ["kind"] = "service", ["name"] = "Editor", ["roles"] = new JsonArray("editor"), ["scopes"] = new JsonArray("content:read") }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ops.PostJson("tokens", new JsonObject { ["kind"] = "service", ["name"] = "Viewer", ["roles"] = new JsonArray("viewer"), ["scopes"] = new JsonArray("content:read") }))
            .Expect(HttpStatusCode.Created);
    }

    [Fact]
    public void An_actor_without_explicit_permissions_has_none()
    {
        var actor = new Actor(ActorKind.User, "someone", null, null, ["admin"]);
        Assert.Empty(actor.Permissions);
        Assert.False(actor.HasPermission("content.read"));
        Assert.True(Actor.LocalDeveloper("cli").HasPermission("tokens.manage"));
        var access = new Aronia.Operations.Access.AccessOptions();
        Assert.Empty(Actor.ForUser("someone", access, ["admin"]).Permissions);
    }

    [Fact]
    public async Task A_worker_whose_lease_ran_out_cant_write_the_run_and_a_cancel_survives_its_checkpoint()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        var accepted = (await host.Authoring.PostJson("plans/apply", PlanBody(AuthorsPlan(5, publish: false)))).Expect(HttpStatusCode.Accepted);
        var runId = Guid.Parse((string)accepted.Json["run"]!["id"]!);
        var storage = host.Services.GetRequiredService<IStorage>();
        var ct = TestContext.Current.CancellationToken;

        // Worker A claims the run, then stalls past its lease; worker B claims it again.
        RunRow stale;
        await using (var session = await storage.BeginAsync(ct))
        {
            stale = (await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, ct))!;
            await session.CommitAsync(ct);
        }
        host.Clock.Advance(RunProcessor.Lease + TimeSpan.FromMinutes(1));
        RunRow current;
        await using (var session = await storage.BeginAsync(ct))
        {
            current = (await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, ct))!;
            await session.CommitAsync(ct);
        }
        Assert.Equal(runId, current.Id);
        Assert.Equal(stale.Attempts + 1, current.Attempts);

        (await host.Authoring.PostJson($"runs/{runId}/cancel")).Expect(HttpStatusCode.OK);
        await using (var session = await storage.BeginAsync(ct))
        {
            // The stale worker's checkpoint is refused; the current worker's is written and keeps the cancel.
            Assert.False(await session.Operations.UpdateOwnedRunAsync(stale with { Checkpoint = new JsonObject { ["next"] = 4 } }, stale.Attempts, ct));
            Assert.True(await session.Operations.UpdateOwnedRunAsync(current with { Checkpoint = new JsonObject { ["next"] = 2 }, CancelRequested = false }, current.Attempts, ct));
            await session.CommitAsync(ct);
        }
        await using (var session = await storage.BeginAsync(ct))
        {
            var row = (await session.Operations.GetRunAsync(runId, ct))!;
            Assert.True(row.CancelRequested);
            Assert.Equal(2, (int)row.Checkpoint["next"]!);
        }
    }

    [Fact]
    public async Task Applying_a_plan_again_after_its_changeset_was_abandoned_starts_a_fresh_run()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        var body = PlanBody(AuthorsPlan(5, publish: false));
        var first = (await host.Authoring.PostJson("plans/apply", body)).Expect(HttpStatusCode.Accepted).Json;
        var runId = (string)first["run"]!["id"]!;
        var changeset = (string)first["changeset"]!;
        (await host.Authoring.PostJson($"runs/{runId}/cancel")).Expect(HttpStatusCode.OK);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        var version = (long)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["version"]!;
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon", new JsonObject { ["version"] = version })).Expect(HttpStatusCode.OK);

        var second = (await host.Authoring.PostJson("plans/apply", body)).Expect(HttpStatusCode.Accepted).Json;
        Assert.NotEqual(runId, (string?)second["run"]!["id"]);
        Assert.NotEqual(changeset, (string?)second["changeset"]);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"runs/{second["run"]!["id"]}")).Json["state"]);
    }

    [Fact]
    public async Task The_worker_prunes_expired_idempotency_keys_and_confirm_tokens()
    {
        await using var host = await StartAsync();
        (await host.Authoring.PostJson("entries", Entries.Author("Kari"), r => r.Headers.Add("Idempotency-Key", "k1"))).Expect(HttpStatusCode.Created);
        var id = await Entries.CreateAsync(host, Entries.Author("Ola"));
        (await host.Authoring.PostJson($"entries/{id}/publish?dryRun=true")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.idempotency_keys"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.confirm_tokens"));

        var processor = host.Services.GetRequiredService<RunProcessor>();
        Assert.Equal(0, await processor.PruneExpiredAsync(TestContext.Current.CancellationToken));
        host.Clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(2, await processor.PruneExpiredAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.idempotency_keys"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.confirm_tokens"));
    }
}
