using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Assistant;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Runs;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.RateLimits;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Issue 833: the send-only <c>forms:submit</c> scope, the explicit <c>forms.readSubmissions</c> permission and its
/// <c>forms:read</c> scope, the refusal of agents for operations marked <c>NoAgents</c> on every surface, and the
/// <c>forms</c> rate-limit policy whose <c>Aronia-Visitor-Address</c> header counts each visitor of a site's token.
/// </summary>
public sealed class FormsAccessTests
{
    private const string Kari = "kari@example.com";
    private const string FormsReader = "forms-reader@example.com";
    private const string Admin = "admin@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress Somewhere = IPAddress.Parse("203.0.113.7");

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null, Action<AroniaBuilder>? configure = null, ILoggerProvider? logs = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            ["Aronia:Access:Roles:formsReader:0"] = "content.read",
            ["Aronia:Access:Roles:formsReader:1"] = "forms.readSubmissions",
            [$"Aronia:Access:Grants:{FormsReader}:Roles:0"] = "formsReader",
            [$"Aronia:Access:Grants:{Admin}:Roles:0"] = "admin",
            ["Aronia:Access:Grants:test-handler:User"] = "system:test.handler",
            ["Aronia:Access:Grants:test-handler:Roles:0"] = "editor",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>()
                .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default);
            configure?.Invoke(cms);
            if (logs is not null)
            {
                cms.Services.AddSingleton(logs);
            }
        }, configuration: configuration);
    }

    private static async Task<string> ServiceTokenAsync(AroniaTestHost host, params string[] scopes)
    {
        var created = await host.ExecuteAsync(new CreateToken { Name = "site", Kind = TokenKinds.Service, Scopes = scopes });
        return created.Secret!;
    }

    private static HttpClient Root(AroniaTestHost host) => new(host.CreateHandler()) { BaseAddress = new Uri(host.Query.BaseAddress!, "/") };

    private sealed class FormsEndpoint : IAroniaEndpoints
    {
        public void Map(IEndpointRouteBuilder endpoints) =>
            endpoints.MapPost("/test/forms/submit", () => Results.Ok()).RequireRateLimit(RateLimitPolicies.Forms);
    }

    [Fact]
    public async Task A_send_only_token_is_refused_every_operation_and_forms_scopes_are_not_given_by_default()
    {
        await using var host = await StartAsync();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var authenticator = host.Services.GetRequiredService<TokenAuthenticator>();
        var policy = host.Services.GetRequiredService<IOperationPolicy>();
        var both = await host.ExecuteAsync(new CreateToken { Name = "site", Kind = TokenKinds.Service, Scopes = [Scopes.FormsSubmit, Scopes.StatisticsCollect] });
        var forms = await host.ExecuteAsync(new CreateToken { Name = "forms", Kind = TokenKinds.Service, Scopes = [Scopes.FormsSubmit] });
        foreach (var secret in new[] { both.Secret!, forms.Secret! })
        {
            var actor = await authenticator.AuthenticateAsync(secret, Ct);
            foreach (var operation in catalog.Operations)
            {
                var refusal = await policy.AuthorizeAsync(actor, operation, IOperationPolicy.NoInput, Ct);
                Assert.True(refusal?.Reason == "missingScope", $"{operation.Name} accepted a send-only token: {refusal}");
            }
        }
        using (var client = host.CreateAuthoringClient(both.Secret!))
        {
            (await client.GetJson("status")).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        }

        var plain = await host.ExecuteAsync(new CreateToken { Name = "plain", Kind = TokenKinds.Service });
        Assert.DoesNotContain(Scopes.FormsSubmit, plain.Token.Scopes);
        Assert.DoesNotContain(Scopes.FormsRead, plain.Token.Scopes);
        Assert.DoesNotContain(Scopes.StatisticsCollect, plain.Token.Scopes);
        Assert.DoesNotContain(Scopes.FormsSubmit, Scopes.Default);
        Assert.DoesNotContain(Scopes.FormsRead, Scopes.Default);
        Assert.Contains(Scopes.FormsSubmit, Scopes.All);
        Assert.Contains(Scopes.FormsRead, Scopes.All);
    }

    [Fact]
    public async Task The_forms_permission_is_explicit_and_a_limited_grant_gives_it_only_in_its_site()
    {
        await using var host = await StartAsync();
        var access = host.Services.GetRequiredService<AccessOptions>();
        Assert.Contains(Permissions.FormsReadSubmissions, Permissions.BuiltIn);
        Assert.Contains(Permissions.FormsReadSubmissions, Permissions.Explicit);
        Assert.DoesNotContain(Permissions.FormsReadSubmissions, Permissions.Platform);
        Assert.DoesNotContain(Permissions.FormsReadSubmissions, Permissions.NoRights);
        Assert.All(AccessRules.BuiltInRoles, role => Assert.DoesNotContain(Permissions.FormsReadSubmissions, role.Permissions));
        Assert.Equal(Permissions.FormsReadSubmissions, AccessRules.PermissionOf(Scopes.FormsRead));
        Assert.True(AccessRules.ScopesCover([Scopes.FormsRead], Permissions.FormsReadSubmissions));
        Assert.False(AccessRules.ScopesCover([Scopes.ContentRead], Permissions.FormsReadSubmissions));

        // An administrator's * doesn't stand for it; a role that names it with forms:read runs the operation.
        using var admin = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Admin, "Admin", ["admin"], Ct));
        (await admin.GetJson("test-module/read-submissions")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        using var adminWithScope = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Admin, "Admin forms", ["content:read", "forms:read"], Ct));
        (await adminWithScope.GetJson("test-module/read-submissions")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        using var reader = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(FormsReader, "Forms reader", ["content:read", "forms:read"], Ct));
        (await reader.GetJson("test-module/read-submissions")).Expect(HttpStatusCode.OK);
        var meta = (await reader.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("forms.readSubmissions", meta["permissions"]!.AsArray().Select(p => (string?)p));

        // A grant limited to one site gives it there only.
        var limited = new Actor(ActorKind.User, "limited@example.com", "limited", null, ["content:read", "forms:read"])
            .WithGrants([new GrantedRole("formsReader", new GrantLimits { Site = "main" })], access);
        Assert.True(limited.HasPermission(Permissions.FormsReadSubmissions));
        Assert.True(limited.MayIn(Permissions.FormsReadSubmissions, "main"));
        Assert.False(limited.MayIn(Permissions.FormsReadSubmissions, "docs"));
        var operation = host.Services.GetRequiredService<OperationCatalog>().Find("testModule.readSubmissions")!;
        IOperationPolicy policy = new DefaultOperationPolicy();
        Assert.Null(policy.AuthorizeEntries(limited, operation, [Permissions.FormsReadSubmissions],
            [new EntryPlace(Guid.NewGuid(), "main", "article", [null], null, [Guid.NewGuid()])]));
        var refused = policy.AuthorizeEntries(limited, operation, [Permissions.FormsReadSubmissions],
            [new EntryPlace(Guid.NewGuid(), "docs", "article", [null], null, [Guid.NewGuid()])]);
        Assert.Equal("missingPermission", refused?.Reason);

        // A limited grant of admin's * doesn't gain an explicit permission either.
        var limitedAdmin = new Actor(ActorKind.User, "limited-admin@example.com", "limited admin", null, ["admin"])
            .WithGrants([new GrantedRole("admin", new GrantLimits { Site = "main" })], access);
        Assert.False(limitedAdmin.HasPermission(Permissions.FormsReadSubmissions));
    }

    [Fact]
    public async Task A_people_only_operation_refuses_agents_and_the_assistant_on_dry_runs_real_calls_and_stored_results()
    {
        await using var host = await StartAsync();
        var access = host.Services.GetRequiredService<AccessOptions>();
        JsonObject Body() => new() { ["word"] = "hello" };

        // The catalog shows the flag; the assistant and both MCP servers don't offer it (the servers' own tests check their lists).
        var described = (await host.Authoring.GetJson("operations/testModule.onlyPeople")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)described["noAgents"]!);
        var openApi = (await host.Authoring.GetJson("openapi.json")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)openApi["paths"]!["/test-module/only-people"]!["post"]!["x-aronia-no-agents"]!);
        var assistantTools = new AssistantTools(host.Executor, Microsoft.Extensions.Logging.Abstractions.NullLogger<AssistantTools>.Instance, host.Clock);
        Assert.Contains("remember_word", assistantTools.Names);
        Assert.DoesNotContain("only_people", assistantTools.Names);

        // A person's token runs it, dry and real; the site's own code runs it too.
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        Assert.Equal("hello", (string?)(await kari.PostJson("test-module/only-people?dryRun=true", Body())).Expect(HttpStatusCode.OK).Json["word"]);
        Assert.Equal("hello", (string?)(await kari.PostJson("test-module/only-people", Body())).Expect(HttpStatusCode.OK).Json["word"]);
        var code = Actor.ForCode("test.handler", access);
        Assert.Equal("code", (await host.Executor.ExecuteAsync(new OnlyPeople { Word = "code" }, new ExecutionOptions(code), Ct)).Word);

        // An agent token is refused for a dry run and for the real call.
        using var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new CreateToken { Name = "Claude", Agent = true, Scopes = ["content:write"] })).Secret);
        (await agent.PostJson("test-module/only-people?dryRun=true", Body())).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        (await agent.PostJson("test-module/only-people", Body())).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");

        // A stored idempotent result and a stored confirm token are refused too, before they are looked up.
        static void Key(HttpRequestMessage request) => request.Headers.Add("Idempotency-Key", "only-people-stored");
        (await host.Authoring.PostJson("test-module/only-people", Body(), Key)).Expect(HttpStatusCode.OK);
        var localAgentSecret = (await host.ExecuteAsync(new CreateToken { Name = "Local Claude", Agent = true, Scopes = ["admin"] })).Secret!;
        using var localAgent = host.CreateAuthoringClient(localAgentSecret);
        (await localAgent.PostJson("test-module/only-people", Body(), Key)).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        var dry = (await host.Authoring.PostJson("test-module/only-people?dryRun=true", Body())).Expect(HttpStatusCode.OK);
        var confirmToken = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(confirmToken);
        (await localAgent.PostJson("test-module/only-people", Body(), r => r.Headers.Add("Aronia-Confirm-Token", confirmToken))).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");

        // A stored run's result is refused to the agent too, and left out of its list of runs.
        var now = host.Clock.GetUtcNow();
        var runId = Guid.CreateVersion7(now);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.InsertRunAsync(new RunRow(runId, "testModule.onlyPeople", host.Actor, RunStates.Succeeded, [], [], [],
                JsonNode.Parse("""{"word":"secret"}"""), null, false, 0, null, now, now, now), null, Ct);
            await session.CommitAsync(Ct);
        }
        (await localAgent.GetJson($"runs/{runId}")).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        var listedByAgent = (await localAgent.GetJson("runs")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(listedByAgent["items"]!.AsArray(), run => (string?)run!["id"] == runId.ToString());
        Assert.Equal("secret", (string?)(await host.Authoring.GetJson($"runs/{runId}")).Expect(HttpStatusCode.OK).Json["result"]!["word"]);

        // The assistant's actor is refused, whether or not its flag alone marks it.
        var assistant = Actor.ForUser(Kari, access, ["content:write"], Actor.AssistantClient) with { Agent = true, Assistant = true };
        foreach (var actor in new[] { assistant, assistant with { Agent = false } })
        {
            foreach (var dryRun in new[] { true, false })
            {
                var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new OnlyPeople { Word = "x" }, new ExecutionOptions(actor, DryRun: dryRun), Ct));
                Assert.Equal("agentNotAllowed", refused.Problem.Reason);
            }
        }
    }

    private static JsonObject Pipeline(string name) =>
        new() { ["name"] = name, ["roles"] = new JsonArray("editor"), ["scopes"] = new JsonArray("content:read", "content:write") };

    private static async Task<string> AdminAgentSecretAsync(AroniaTestHost host)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        return (await host.Executor.ExecuteAsync(new CreateToken { Name = "Admin agent", Agent = true, Scopes = ["admin"] },
            new ExecutionOptions(Actor.ForUser(Admin, access, ["admin"])), Ct)).Secret!;
    }

    private static Task<string> AdminUserTokenAsync(AroniaTestHost host) =>
        host.Services.IssueUserTokenAsync(Admin, "Admin", ["admin"], Ct);

    private static async Task<string> ClientTokenAsync(AroniaTestHost host, string clientId, string secret)
    {
        using var http = Root(host);
        using var response = await http.PostAsync("oauth/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret,
            }), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return (string)JsonNode.Parse(body)!["access_token"]!;
    }

    [Fact]
    public async Task An_agent_creates_an_agent_client_whose_tokens_are_refused_a_people_only_operation()
    {
        await using var host = await StartAsync(configure: cms => cms.AddIdentity());
        using var agent = host.CreateAuthoringClient(await AdminAgentSecretAsync(host));
        var created = (await agent.PostJson("clients", Pipeline("Agent pipeline"))).Expect(HttpStatusCode.Created).Json;
        Assert.True((bool)created["client"]!["agent"]!);
        var clientId = (string)created["client"]!["id"]!;
        var secret = (string)created["secret"]!;

        // The service client's token is an agent's, though its roles and scopes would allow the operation for a person's.
        var token = await ClientTokenAsync(host, clientId, secret);
        using var ci = host.CreateAuthoringClient(token);
        Assert.True((bool)(await ci.GetJson("meta")).Expect(HttpStatusCode.OK).Json["actor"]!["agent"]!);
        (await ci.PostJson("test-module/only-people", new JsonObject { ["word"] = "hello" }))
            .Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");

        // Stored work from the client stays an agent's when its actor is checked again, and a preview token it makes
        // keeps the mark too.
        var access = host.Services.GetRequiredService<AccessOptions>();
        var actor = (await host.Services.GetRequiredService<TokenAuthenticator>().AuthenticateAsync(token, Ct)) with { Agent = false };
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            Assert.True((await StoredActors.RecheckAsync(session, access, actor, host.Clock.GetUtcNow(), Ct)).Agent);
        }
        var preview = (await ci.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        Assert.True((bool)preview["token"]!["agent"]!);

        // The mark is shown where clients are read.
        var listed = (await host.Authoring.GetJson("clients?kind=service")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(listed["items"]!.AsArray(), c => (string?)c!["id"] == clientId && (bool)c["agent"]!);
    }

    [Fact]
    public async Task An_agent_rotates_only_an_agent_client_and_a_person_keeps_a_client_an_agent()
    {
        await using var host = await StartAsync(configure: cms => cms.AddIdentity());
        using var person = host.CreateAuthoringClient(await AdminUserTokenAsync(host));
        using var agent = host.CreateAuthoringClient(await AdminAgentSecretAsync(host));

        // A person's client is no agent, as before: its token can run a people-only operation.
        var persons = (await person.PostJson("clients", Pipeline("Person pipeline"))).Expect(HttpStatusCode.Created).Json;
        Assert.False((bool)persons["client"]!["agent"]!);
        var personsId = (string)persons["client"]!["id"]!;
        var personsSecret = (string)persons["secret"]!;
        var personsToken = await ClientTokenAsync(host, personsId, personsSecret);
        using (var ci = host.CreateAuthoringClient(personsToken))
        {
            Assert.False((bool)(await ci.GetJson("meta")).Expect(HttpStatusCode.OK).Json["actor"]!["agent"]!);
            (await ci.PostJson("test-module/only-people", new JsonObject { ["word"] = "hello" })).Expect(HttpStatusCode.OK);
        }

        // An agent can't rotate a person's client, dry or real, and the old secret still works.
        var refused = (await agent.PostJson($"clients/{personsId}/rotate-secret?dryRun=true", new JsonObject()))
            .Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        Assert.Contains("person", (string?)refused["hint"] ?? "", StringComparison.OrdinalIgnoreCase);
        (await agent.PostJson($"clients/{personsId}/rotate-secret", new JsonObject()))
            .Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        Assert.NotNull(await ClientTokenAsync(host, personsId, personsSecret));

        // An agent can rotate its own client, and a person rotating it leaves it an agent.
        var owned = (await agent.PostJson("clients", Pipeline("Agent pipeline"))).Expect(HttpStatusCode.Created).Json;
        var ownedId = (string)owned["client"]!["id"]!;
        Assert.True((bool)owned["client"]!["agent"]!);
        var rotatedByAgent = (await agent.PostJson($"clients/{ownedId}/rotate-secret", new JsonObject())).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)rotatedByAgent["client"]!["agent"]!);
        Assert.NotNull(await ClientTokenAsync(host, ownedId, (string)rotatedByAgent["secret"]!));
        var rotatedByPerson = (await person.PostJson($"clients/{ownedId}/rotate-secret", new JsonObject())).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)rotatedByPerson["client"]!["agent"]!);
        var agentToken = await ClientTokenAsync(host, ownedId, (string)rotatedByPerson["secret"]!);
        using (var ci = host.CreateAuthoringClient(agentToken))
        {
            Assert.True((bool)(await ci.GetJson("meta")).Expect(HttpStatusCode.OK).Json["actor"]!["agent"]!);
            (await ci.PostJson("test-module/only-people", new JsonObject { ["word"] = "hello" }))
                .Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        }
    }

    [Fact]
    public async Task Runs_list_leaves_out_only_people_runs_before_applying_the_limit()
    {
        await using var host = await StartAsync();
        var now = host.Clock.GetUtcNow();
        var storage = host.Services.GetRequiredService<IStorage>();
        async Task<Guid> InsertAsync(string operation, DateTimeOffset at, string word)
        {
            var id = Guid.CreateVersion7(at);
            await using var session = await storage.BeginAsync(Ct);
            await session.Operations.InsertRunAsync(new RunRow(id, operation, host.Actor, RunStates.Succeeded, [], [], [],
                new JsonObject { ["word"] = word }, null, false, 0, null, at, at, at), null, Ct);
            await session.CommitAsync(Ct);
            return id;
        }
        // Newest first: hidden, visible newer, hidden, visible older.
        await InsertAsync("testModule.echo", now, "older");
        await InsertAsync("testModule.onlyPeople", now.AddSeconds(1), "hidden-one");
        await InsertAsync("testModule.echo", now.AddSeconds(2), "newer");
        await InsertAsync("testModule.onlyPeople", now.AddSeconds(3), "hidden-two");

        var agentSecret = (await host.ExecuteAsync(new CreateToken { Name = "Local Claude", Agent = true, Scopes = ["admin"] })).Secret!;
        using var agent = host.CreateAuthoringClient(agentSecret);
        static List<string?> Words(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string?)i!["result"]!["word"])];

        // Two visible older runs fill a page of two even though two newer hidden runs come first.
        var pageTwo = (await agent.GetJson("runs?limit=2")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["newer", "older"], Words(pageTwo));
        var pageOne = (await agent.GetJson("runs?limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["newer"], Words(pageOne));
        // A person still sees every run, newest first.
        var all = (await host.Authoring.GetJson("runs?limit=2")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["hidden-two", "newer"], Words(all));
    }

    [Fact]
    public async Task Runs_cancel_refuses_an_agent_for_a_people_only_run()
    {
        await using var host = await StartAsync();
        var now = host.Clock.GetUtcNow();
        var run = Guid.CreateVersion7(now);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.InsertRunAsync(new RunRow(run, "testModule.onlyPeople", host.Actor, RunStates.Queued, [], [], [],
                null, null, false, 0, null, now, now, null), null, Ct);
            await session.CommitAsync(Ct);
        }
        var agentSecret = (await host.ExecuteAsync(new CreateToken { Name = "Local Claude", Agent = true, Scopes = ["admin"] })).Secret!;
        using var agent = host.CreateAuthoringClient(agentSecret);
        (await agent.PostJson($"runs/{run}/cancel", new JsonObject())).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        Assert.Equal("queued", (string?)(await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json["state"]);
        Assert.Equal("cancelled", (string?)(await host.Authoring.PostJson($"runs/{run}/cancel", new JsonObject())).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Fact]
    public async Task Runs_of_an_unknown_operation_are_hidden_and_refused_to_agents()
    {
        await using var host = await StartAsync();
        var access = host.Services.GetRequiredService<AccessOptions>();
        var adminActor = Actor.ForUser(Admin, access, ["admin"]);
        var now = host.Clock.GetUtcNow();
        var hiddenDone = Guid.CreateVersion7(now.AddSeconds(2));
        var hiddenQueued = Guid.CreateVersion7(now.AddSeconds(1));
        var known = Guid.CreateVersion7(now);
        async Task InsertAsync(Guid id, DateTimeOffset at, string operation, string state, JsonNode? result)
        {
            await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
            await session.Operations.InsertRunAsync(new RunRow(id, operation, adminActor, state, [], [], [],
                result, null, false, 0, null, at, at, state == RunStates.Queued ? null : at), null, Ct);
            await session.CommitAsync(Ct);
        }
        // Newest first: unknown done, unknown queued, known echo.
        await InsertAsync(known, now, "testModule.echo", RunStates.Succeeded, new JsonObject { ["word"] = "echo" });
        await InsertAsync(hiddenQueued, now.AddSeconds(1), "removedModule.onlyPeople", RunStates.Queued, null);
        await InsertAsync(hiddenDone, now.AddSeconds(2), "removedModule.onlyPeople", RunStates.Succeeded, new JsonObject { ["word"] = "hidden" });

        using var agent = host.CreateAuthoringClient(await AdminAgentSecretAsync(host));
        // The limit is applied after leaving the unknown operation out: a page of one still finds the known run.
        var list = (await agent.GetJson("runs?limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["echo"], list["items"]!.AsArray().Select(i => (string?)i!["result"]!["word"]).ToList());
        (await agent.GetJson($"runs/{hiddenDone}")).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        (await agent.PostJson($"runs/{hiddenQueued}/cancel", new JsonObject())).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");

        // The assistant is refused too, and its list leaves the unknown operation out before the limit.
        var assistant = adminActor with { Agent = true, Assistant = true };
        foreach (var call in new Func<Task>[]
        {
            () => host.Executor.ExecuteAsync(new GetRun { Run = hiddenDone }, new ExecutionOptions(assistant), Ct),
            () => host.Executor.ExecuteAsync(new CancelRun { Run = hiddenQueued }, new ExecutionOptions(assistant), Ct),
        })
        {
            var refused = await Assert.ThrowsAsync<ProblemException>(call);
            Assert.Equal("agentNotAllowed", refused.Problem.Reason);
        }
        var assistantList = await host.Executor.ExecuteAsync(new ListRuns { Limit = 1 }, new ExecutionOptions(assistant), Ct);
        Assert.Equal(["echo"], assistantList.Items.Select(i => (string?)i.Result!["word"]).ToList());

        // People see the runs as before, and a person can cancel the queued one.
        using var person = host.CreateAuthoringClient(await AdminUserTokenAsync(host));
        var personList = (await person.GetJson("runs?limit=3")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["hidden", "echo"], personList["items"]!.AsArray().Select(i => (string?)i!["result"]?["word"]).Where(w => w is not null).ToList());
        Assert.Equal("hidden", (string?)(await person.GetJson($"runs/{hiddenDone}")).Expect(HttpStatusCode.OK).Json["result"]!["word"]);
        Assert.Equal("cancelled", (string?)(await person.PostJson($"runs/{hiddenQueued}/cancel", new JsonObject())).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Fact]
    public async Task The_agent_refusal_holds_before_a_replaced_policy()
    {
        await using var host = await StartAsync(configure: cms => cms.Services.AddSingleton<IOperationPolicy>(new AllowAllPolicy()));
        var secret = (await host.ExecuteAsync(new CreateToken { Name = "Claude", Agent = true, Scopes = ["admin"] })).Secret!;
        var actor = await host.Services.GetRequiredService<TokenAuthenticator>().AuthenticateAsync(secret, Ct);
        Assert.True(actor.Agent);
        foreach (var dryRun in new[] { true, false })
        {
            var refused = await Assert.ThrowsAsync<ProblemException>(() =>
                host.Executor.ExecuteAsync(new OnlyPeople { Word = "x" }, new ExecutionOptions(actor, DryRun: dryRun), Ct));
            Assert.Equal("agentNotAllowed", refused.Problem.Reason);
        }
        var access = host.Services.GetRequiredService<AccessOptions>();
        var person = Actor.ForUser(Kari, access, ["content:write"]);
        Assert.Equal("ok", (await host.Executor.ExecuteAsync(new OnlyPeople { Word = "ok" }, new ExecutionOptions(person), Ct)).Word);
    }

    private sealed class AllowAllPolicy : IOperationPolicy
    {
        public ValueTask<Problem?> AuthorizeAsync(Actor actor, OperationDescriptor operation, object input, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Problem?>(null);
    }

    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient root, string? token, string? visitor, string path = "/test/forms/submit")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (token is not null)
        {
            request.Headers.Authorization = new("Bearer", token);
        }
        if (visitor is not null)
        {
            request.Headers.TryAddWithoutValidation("Aronia-Visitor-Address", visitor);
        }
        return await root.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Two_visitors_of_a_forms_token_have_their_own_network_limit_and_the_token_has_its_own()
    {
        Assert.Equal(10, new RateLimitOptions().Forms.PerNetwork);
        Assert.Equal(600, new RateLimitOptions().Forms.PerActor);
        Assert.Contains(RateLimitPolicies.Forms, RateLimitPolicies.All);

        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "2",
            ["Aronia:RateLimits:Forms:PerActor"] = "10",
        }, configure: cms => cms.Services.AddSingleton<IAroniaEndpoints, FormsEndpoint>());
        host.RemoteAddress = Somewhere;
        using var root = Root(host);
        var token = await ServiceTokenAsync(host, Scopes.FormsSubmit);

        using (var first = await SubmitAsync(root, token, "203.0.113.10"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var limits = first.Headers.GetValues("RateLimit-Policy").Single();
            Assert.Contains("\"forms.actor\";q=10;w=60", limits, StringComparison.Ordinal);
            Assert.Contains("\"forms.network\";q=2;w=60", limits, StringComparison.Ordinal);
            Assert.Contains("\"forms.prefix\";q=32;w=60", limits, StringComparison.Ordinal);
            Assert.StartsWith("\"forms.actor\";r=9;", first.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        }
        using (var second = await SubmitAsync(root, token, "203.0.113.10"))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }
        using (var refused = await SubmitAsync(root, token, "203.0.113.10"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            var body = await refused.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("203.0.113.10", body, StringComparison.Ordinal);
            Assert.Equal("tooManyRequests", (string?)JsonNode.Parse(body)!["reason"]);
        }
        // Another visitor of the same token has its own network and prefix counts.
        using (var other = await SubmitAsync(root, token, "198.51.100.20"))
        {
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
            Assert.Contains("\"forms.network\";r=1;", other.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        }
        // An IPv6 address counts as its /64, as any other network does.
        using (var v6 = await SubmitAsync(root, token, "2001:db8:1:2::1"))
        {
            Assert.Equal(HttpStatusCode.OK, v6.StatusCode);
        }
        using (var sameNetwork = await SubmitAsync(root, token, "2001:db8:1:2:ffff::9"))
        {
            Assert.Equal(HttpStatusCode.OK, sameNetwork.StatusCode);
        }
        using (var v6Refused = await SubmitAsync(root, token, "2001:db8:1:2:1:2:3:4"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, v6Refused.StatusCode);
        }
        using (var anotherNetwork = await SubmitAsync(root, token, "2001:db8:1:3::1"))
        {
            Assert.Equal(HttpStatusCode.OK, anotherNetwork.StatusCode);
        }

        // With a lower token limit, visitors with requests left still share the token's limit, and another token has its own.
        await using var limited = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "100",
            ["Aronia:RateLimits:Forms:PerActor"] = "2",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "1000",
        }, configure: cms => cms.Services.AddSingleton<IAroniaEndpoints, FormsEndpoint>());
        limited.RemoteAddress = Somewhere;
        using var limitedRoot = Root(limited);
        var tokenOne = await ServiceTokenAsync(limited, Scopes.FormsSubmit);
        var tokenTwo = await ServiceTokenAsync(limited, Scopes.FormsSubmit);
        using (await SubmitAsync(limitedRoot, tokenOne, "203.0.113.1")) { }
        using (await SubmitAsync(limitedRoot, tokenOne, "198.51.100.2")) { }
        using (var refused = await SubmitAsync(limitedRoot, tokenOne, "192.0.2.3"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.Contains("forms.actor", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        using (var other = await SubmitAsync(limitedRoot, tokenTwo, "203.0.113.1"))
        {
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
            Assert.Contains("\"forms.actor\";r=1;", other.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_exempt_forms_sender_exempts_itself_only_and_its_visitors_are_still_counted()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:ExemptNetworks:0"] = "203.0.113.0/24",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
            ["Aronia:RateLimits:Forms:PerActor"] = "1",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
        }, configure: cms => cms.Services.AddSingleton<IAroniaEndpoints, FormsEndpoint>());
        host.RemoteAddress = Somewhere;
        using var root = Root(host);
        var token = await ServiceTokenAsync(host, Scopes.FormsSubmit);

        using (var first = await SubmitAsync(root, token, "198.51.100.10"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var limits = first.Headers.GetValues("RateLimit-Policy").Single();
            Assert.DoesNotContain("forms.actor", limits, StringComparison.Ordinal);
            Assert.Contains("\"forms.network\";q=1;w=60", limits, StringComparison.Ordinal);
        }
        // Another visitor is allowed: the exempt sender's actor limit of 1 wasn't spent.
        using (var other = await SubmitAsync(root, token, "198.51.100.20"))
        {
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        }
        using (var refused = await SubmitAsync(root, token, "198.51.100.10"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            var problem = JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!;
            Assert.Equal("tooManyRequests", (string?)problem["reason"]);
            var hint = (string?)problem["hint"] ?? "";
            Assert.DoesNotContain("ExemptNetworks", hint, StringComparison.Ordinal);
            Assert.Contains("form submissions", hint, StringComparison.Ordinal);
        }

        // Loopback in development stays exempt as before, visitors included.
        host.RemoteAddress = IPAddress.Loopback;
        for (var i = 0; i < 2; i++)
        {
            using var loopback = await SubmitAsync(root, token, "198.51.100.30");
            Assert.Equal(HttpStatusCode.OK, loopback.StatusCode);
            Assert.False(loopback.Headers.Contains("RateLimit"));
        }
    }

    [Fact]
    public async Task A_forms_visitor_does_not_share_a_counter_with_the_sender_network()
    {
        // A visitor from the sender's own address uses the visitor's key, so the sender's network key stays free.
        await using (var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
        }, configure: cms => cms.Services.AddSingleton<IAroniaEndpoints, FormsEndpoint>()))
        {
            host.RemoteAddress = Somewhere;
            using var root = Root(host);
            var token = await ServiceTokenAsync(host, Scopes.FormsSubmit);
            using (var visitor = await SubmitAsync(root, token, Somewhere.ToString()))
            {
                Assert.Equal(HttpStatusCode.OK, visitor.StatusCode);
            }
            using (var sender = await SubmitAsync(root, null, null))
            {
                Assert.Equal(HttpStatusCode.OK, sender.StatusCode);
            }
        }

        // And the sender's network key does not use up the visitor's.
        await using (var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "2",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
        }, configure: cms => cms.Services.AddSingleton<IAroniaEndpoints, FormsEndpoint>()))
        {
            host.RemoteAddress = Somewhere;
            using var root = Root(host);
            var token = await ServiceTokenAsync(host, Scopes.FormsSubmit);
            using (var sender = await SubmitAsync(root, null, null))
            {
                Assert.Equal(HttpStatusCode.OK, sender.StatusCode);
            }
            using (var visitor = await SubmitAsync(root, token, Somewhere.ToString()))
            {
                Assert.Equal(HttpStatusCode.OK, visitor.StatusCode);
            }
            using (var senderAgain = await SubmitAsync(root, null, null))
            {
                Assert.Equal(HttpStatusCode.OK, senderAgain.StatusCode);
            }
        }
    }

    [Fact]
    public async Task A_missing_or_invalid_visitor_counts_against_one_shared_key_and_the_header_does_nothing_else()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
            ["Aronia:RateLimits:Authoring:PerActor"] = "5",
            ["Aronia:RateLimits:Authoring:PerNetwork"] = "1",
            ["Aronia:RateLimits:Authoring:PerClient"] = "0",
        }, configure: cms => cms.Services.AddSingleton<IAroniaEndpoints, FormsEndpoint>());
        host.RemoteAddress = Somewhere;
        using var root = Root(host);
        var tokenA = await ServiceTokenAsync(host, Scopes.FormsSubmit);
        var tokenB = await ServiceTokenAsync(host, Scopes.FormsSubmit);

        using (var ok = await SubmitAsync(root, tokenA, null))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Contains("\"forms.network\";r=0;", ok.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        }
        using (var invalid = await SubmitAsync(root, tokenA, "not-an-address"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, invalid.StatusCode);
        }
        using (var shorthand = await SubmitAsync(root, tokenA, "1"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, shorthand.StatusCode);
        }
        // One shared key per token: another token's missing header starts its own.
        using (var other = await SubmitAsync(root, tokenB, null))
        {
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        }
        using (var otherInvalid = await SubmitAsync(root, tokenB, "127.0.0.1:80"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, otherInvalid.StatusCode);
        }
        // A valid header gets its visitor's network key, apart from the shared key.
        using (var valid = await SubmitAsync(root, tokenA, "198.51.100.77"))
        {
            Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        }
        using (var validAgain = await SubmitAsync(root, tokenA, "198.51.100.77"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, validAgain.StatusCode);
        }

        // A token without forms:submit gets no visitor counting on the forms policy: its first two requests with two
        // different headers share the connection's network (one) and the second is refused.
        var otherToken = await ServiceTokenAsync(host, Scopes.ContentRead);
        using (var first = await SubmitAsync(root, otherToken, "203.0.113.50"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }
        using (var second = await SubmitAsync(root, otherToken, "198.51.100.60"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        }
        // Nor does a service token carrying admin get forms:submit's header counting by a scope that stands for everything.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var adminToken = await ServiceTokenAsync(host, Scopes.Admin);
        using (var first = await SubmitAsync(root, adminToken, "203.0.113.70"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }
        using (var second = await SubmitAsync(root, adminToken, "198.51.100.80"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        }

        // On another policy the same header changes nothing: the Authoring API counts the token's actor, not a visitor network.
        using var authoring = new HttpClient(host.CreateHandler()) { BaseAddress = host.Authoring.BaseAddress };
        for (var i = 0; i < 3; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "meta");
            request.Headers.Authorization = new("Bearer", tokenA);
            request.Headers.TryAddWithoutValidation("Aronia-Visitor-Address", $"203.0.113.{100 + i}");
            using var response = await authoring.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var limits = response.Headers.GetValues("RateLimit-Policy").Single();
            Assert.Equal("\"authoring.actor\";q=5;w=60", limits);
            Assert.StartsWith($"\"authoring.actor\";r={4 - i};", response.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_visitor_address_is_never_logged_or_put_in_a_problem()
    {
        var logs = new RecordingLogs();
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
        }, configure: cms => cms.Services.AddSingleton<IAroniaEndpoints, FormsEndpoint>(), logs: logs);
        host.RemoteAddress = Somewhere;
        using var root = Root(host);
        var token = await ServiceTokenAsync(host, Scopes.FormsSubmit);
        const string Address = "198.51.100.77";
        using (var first = await SubmitAsync(root, token, Address))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }
        using (var refused = await SubmitAsync(root, token, Address))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            var body = await refused.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain(Address, body, StringComparison.Ordinal);
            Assert.DoesNotContain(Address, refused.Headers.ToString(), StringComparison.Ordinal);
        }
        await Task.Delay(20, Ct);
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Address, StringComparison.Ordinal));
    }

    private sealed class RecordingLogs : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + exception);
    }
}
