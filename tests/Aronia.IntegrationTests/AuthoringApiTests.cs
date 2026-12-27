using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Plans;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>The Authoring API's M3 surface: binding, idempotency, tokens and permissions, runs and module operations.</summary>
public sealed class AuthoringApiTests
{
    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms
            .AddSite<MainSite>().AddSite<DocsSite>()
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default), configuration: configuration);

    private static HttpClient Client(AroniaTestHost host, string token) => host.CreateAuthoringClient(token);

    private static async Task<string> TokenAsync(AroniaTestHost host, JsonObject body, HttpClient? client = null)
    {
        var created = (await (client ?? host.Authoring).PostJson("tokens", body)).Expect(HttpStatusCode.Created).Json;
        var secret = (string)created["secret"]!;
        Assert.StartsWith(((string)created["token"]!["display"]!)[..4], secret, StringComparison.Ordinal);
        return secret;
    }

    [Fact]
    public async Task A_module_operation_is_served_described_and_documented_like_aronia_own()
    {
        await using var host = await StartAsync();
        var echo = (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "hi", ["times"] = 2 })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("hihi", (string?)echo["message"]);
        (await host.Authoring.PostJson("test-module/echo", new JsonObject { ["message"] = "hi", ["nope"] = 1 })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var described = (await host.Authoring.GetJson("operations/testModule.echo")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Echo hello", (string?)described["examples"]![0]!["summary"]);
        var openApi = (await host.Authoring.GetJson("openapi.json")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("testModule.echo", (string?)openApi["paths"]!["/test-module/echo"]!["post"]!["operationId"]);
    }

    [Fact]
    public async Task Query_and_route_values_bind_by_the_input_schema_and_the_path_wins_no_argument_with_the_body()
    {
        await using var host = await StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var read = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        var revision = (long)read.Json["sys"]!["revision"]!;

        // A whole number and a list from the query string.
        (await host.Authoring.PatchJson($"entries/{id}?baseRevision={revision}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Typed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish?locales=en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{id}?baseRevision=abc", new JsonObject { ["set"] = new JsonObject { ["heading"] = "x" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        // The path names the entry; a different one in the body is refused.
        var conflict = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["entry"] = Guid.NewGuid().ToString(), ["set"] = new JsonObject() }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/entry", (string?)conflict["errors"]![0]!["pointer"]);
        // Every schema error is reported, each with its pointer.
        var errors = (await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = 5, ["kind"] = true })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(["/kind", "/title"], errors["errors"]!.AsArray().Select(e => (string?)e!["pointer"]).Order());
    }

    [Fact]
    public async Task A_dry_run_create_has_no_location_and_writes_nothing()
    {
        await using var host = await StartAsync();
        var dry = (await host.Authoring.PostJson("entries?dryRun=true", Entries.LandingPage("draft", site: "main"))).Expect(HttpStatusCode.Created);
        Assert.Null(dry.Response.Headers.Location);
        Assert.Equal("true", dry.Header("Aronia-Dry-Run"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid", (string)dry.Json["entry"]!["id"]!));
        var real = (await host.Authoring.PostJson("entries", Entries.LandingPage("draft", site: "main"))).Expect(HttpStatusCode.Created);
        Assert.EndsWith($"/entries/{real.Json["entry"]!["id"]}", real.Response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal($"\"{real.Json["entry"]!["sys"]!["revision"]}\"", real.Response.Headers.ETag!.ToString());
    }

    [Fact]
    public async Task An_idempotency_key_returns_the_stored_result_and_refuses_a_different_request()
    {
        await using var host = await StartAsync();
        var body = Entries.LandingPage("once", site: "main");
        void Key(HttpRequestMessage r) => r.Headers.Add("Idempotency-Key", "create-once-1");
        var first = (await host.Authoring.PostJson("entries", body, Key)).Expect(HttpStatusCode.Created);
        var second = (await host.Authoring.PostJson("entries", body, Key)).Expect(HttpStatusCode.Created);
        Assert.Equal((string?)first.Json["entry"]!["id"], (string?)second.Json["entry"]!["id"]);
        Assert.Equal("true", second.Header("Aronia-Idempotent-Replay"));
        Assert.Null(first.Header("Aronia-Idempotent-Replay"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'landingPage'"));

        (await host.Authoring.PostJson("entries", Entries.LandingPage("other", site: "main"), Key)).Problem(HttpStatusCode.Conflict, "conflict", "idempotencyKeyReused");
        // Keys are per actor and expire after a day.
        host.Clock.Advance(TimeSpan.FromHours(25));
        (await host.Authoring.PostJson("entries", Entries.LandingPage("other", site: "main"), Key)).Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Concurrent_requests_with_one_idempotency_key_run_once()
    {
        await using var host = await StartAsync();
        var body = Entries.LandingPage("race", site: "main");
        var replies = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => host.Authoring.PostJson("entries", body, r => r.Headers.Add("Idempotency-Key", "race-1"))));
        Assert.All(replies, r => Assert.True(r.Status is HttpStatusCode.Created or HttpStatusCode.Conflict, r.Body?.ToJsonString()));
        Assert.Single(replies.Where(r => r.Status == HttpStatusCode.Created).Select(r => (string?)r.Json["entry"]!["id"]).Distinct());
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'landingPage'"));
    }

    [Fact]
    public async Task Personal_access_tokens_carry_scopes_expire_and_can_be_revoked()
    {
        await using var host = await StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var secret = await TokenAsync(host, new JsonObject { ["name"] = "Reader", ["scopes"] = new JsonArray("content:read") });
        Assert.StartsWith("aru_", secret, StringComparison.Ordinal);
        using var reader = Client(host, secret);

        var meta = (await reader.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("local-developer", (string?)meta["actor"]!["id"]);
        // content:read covers reading personal data unscrubbed, which the local developer (development only) holds.
        Assert.Equal(["content.read", "statistics.read", "sync.readPersonalData"], JsonAssert.Strings(meta["permissions"]));
        (await reader.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        (await reader.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "No" } })).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        Assert.True(await Database.CountEventsAsync(host, "operation.refused") >= 1);
        // A token without tokens.manage can't create tokens at all (it could renew itself).
        (await reader.PostJson("tokens", new JsonObject { ["name"] = "Wider", ["scopes"] = new JsonArray("content:write") })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");

        var list = (await host.Authoring.GetJson("tokens")).Expect(HttpStatusCode.OK).Json;
        var listed = list["items"]!.AsArray().Single()!;
        Assert.Null(listed["secret"]);
        Assert.NotNull(listed["lastUsedAt"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE token_hash = sha256(convert_to($1, 'UTF8'))", secret));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE display = $1", secret));

        (await host.Authoring.PostJson($"tokens/{listed["id"]}/revoke")).Expect(HttpStatusCode.OK);
        (await reader.GetJson($"entries/{id}")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenRevoked");
        Assert.Equal(1, await Database.CountEventsAsync(host, "token.revoked"));

        var shortLived = await TokenAsync(host, new JsonObject { ["name"] = "Short", ["expiresAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") });
        host.Clock.Advance(TimeSpan.FromHours(2));
        (await Client(host, shortLived).GetJson($"entries/{id}")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenExpired");
    }

    [Fact]
    public async Task Query_api_tokens_dont_authenticate_on_the_authoring_api()
    {
        await using var host = await StartAsync();
        var read = await TokenAsync(host, new JsonObject { ["kind"] = "read", ["name"] = "Site server", ["site"] = "main" });
        Assert.StartsWith("arr_", read, StringComparison.Ordinal);
        (await Client(host, read).GetJson("meta")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        var preview = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        Assert.StartsWith("arp_", (string)preview["secret"]!, StringComparison.Ordinal);
        (await Client(host, (string)preview["secret"]!).GetJson("meta")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await Client(host, "aru_not-a-real-token").GetJson("meta")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
    }

    [Fact]
    public async Task A_service_tokens_rights_are_its_roles_narrowed_by_its_scopes_and_field_permissions_hold()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:seoEditor:0"] = "content.read",
            ["Aronia:Access:Roles:seoEditor:1"] = "content.write",
            ["Aronia:Access:Roles:seoEditor:2"] = "SeoPermission",
        });
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));
        var viewer = await TokenAsync(host, new JsonObject { ["kind"] = "service", ["name"] = "Viewer", ["roles"] = new JsonArray("viewer"), ["scopes"] = new JsonArray("content:read", "content:write") });
        Assert.StartsWith("ars_", viewer, StringComparison.Ordinal);
        (await Client(host, viewer).PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "No" } }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");

        var writer = await TokenAsync(host, new JsonObject { ["kind"] = "service", ["name"] = "Writer", ["roles"] = new JsonArray("author"), ["scopes"] = new JsonArray("content:read", "content:write") });
        using var writing = Client(host, writer);
        (await writing.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Yes" } })).Expect(HttpStatusCode.OK);
        var seo = new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["seo.title"] = "Search title" } };
        (await writing.PatchJson($"entries/{article}", seo)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // A field permission inside a plain object holds too, by path or in a whole object; the object's other fields stay free.
        (await writing.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["social"] = new JsonObject { ["title"] = "S", ["noIndex"] = true } } }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await writing.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["social"] = new JsonObject { ["title"] = "S" } } }))
            .Expect(HttpStatusCode.OK);
        (await writing.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["social.noIndex"] = true } }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // Sending back what was read changes nothing, so it needs no field permission.
        var view = (await writing.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        (await writing.SendJsonAsync(HttpMethod.Put, $"entries/{article}/parts/en",
            new JsonObject { ["fields"] = PartFields(view), ["baseRevision"] = (long)view["sys"]!["revision"]! })).Expect(HttpStatusCode.OK);

        var seoEditor = await TokenAsync(host, new JsonObject { ["kind"] = "service", ["name"] = "SEO", ["roles"] = new JsonArray("seoEditor"), ["scopes"] = new JsonArray("content:read", "content:write") });
        (await Client(host, seoEditor).PatchJson($"entries/{article}", seo)).Expect(HttpStatusCode.OK);
        // The local developer has every permission.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["seo.title"] = "Mine" } })).Expect(HttpStatusCode.OK);
        // Only tokens.manage creates service tokens.
        (await writing.PostJson("tokens", new JsonObject { ["kind"] = "service", ["name"] = "Nope" })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    private static JsonObject PartFields(JsonObject view)
    {
        // The en variant's fields of an article: everything but the invariant ones.
        var fields = (JsonObject)view["fields"]!.DeepClone();
        foreach (var invariant in new[] { "publishedOn", "author", "tags", "related", "slug" })
        {
            fields.Remove(invariant);
        }
        return fields;
    }

    [Fact]
    public async Task An_agent_token_carries_its_client_and_writes_into_its_changeset()
    {
        await using var host = await StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var agent = await TokenAsync(host, new JsonObject { ["name"] = "Claude", ["client"] = "Claude", ["agent"] = true });
        var written = (await Client(host, agent).PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Agent's" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changeset", (string?)written["target"]!["kind"]);
        Assert.Equal("Claude", (string?)written["target"]!["changeset"]!["owner"]!["client"]);

        // Publishing it, now or later, is confirmed with the dry run's token.
        using var client = Client(host, agent);
        var changeset = (string)written["target"]!["changeset"]!["id"]!;
        var schedule = new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") };
        (await client.PostJson($"changesets/{changeset}/schedule", schedule)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        (await client.PostJson($"changesets/{changeset}/publish")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dry = (await client.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/publish", null, r => r.Headers.Add("Aronia-Confirm-Token", dry.Header("Aronia-Confirm-Token")!)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal("Agent's", (string?)(await host.Authoring.GetJson($"entries/{id}")).Json["fields"]!["heading"]);
    }

    [Fact]
    public async Task A_move_an_agent_records_in_its_changeset_publishes_nothing_so_it_needs_no_confirm_token()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", site: "main", parent: home));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", site: "main", parent: home));
        var agent = await TokenAsync(host, new JsonObject { ["name"] = "Claude", ["client"] = "Claude", ["agent"] = true });
        using var client = Client(host, agent);

        var move = new JsonObject { ["before"] = a };
        var dry = (await client.PostJson($"entries/{b}/move?dryRun=true", move)).Expect(HttpStatusCode.OK);
        Assert.Null(dry.Header("Aronia-Confirm-Token"));
        var moved = (await client.PostJson($"entries/{b}/move", move)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changeset", (string?)moved["target"]!["kind"]);

        // Moving published pages itself (a person's move, published now) still returns a token from its dry run.
        var direct = (await host.Authoring.PostJson($"entries/{b}/move?dryRun=true", move)).Expect(HttpStatusCode.OK);
        Assert.NotNull(direct.Header("Aronia-Confirm-Token"));
    }

    [Fact]
    public async Task The_local_identity_is_issued_in_development_over_loopback()
    {
        await using var host = await StartAsync();
        using var anonymous = host.CreateAuthoringClient(null);
        var created = (await anonymous.PostJson("auth/local", new JsonObject { ["client"] = "aronia-cli" })).Expect(HttpStatusCode.Created).Json;
        var meta = (await Client(host, (string)created["secret"]!).GetJson("meta")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("local-developer", (string?)meta["actor"]!["id"]);
        Assert.Equal("aronia-cli", (string?)meta["actor"]!["client"]);
        // Everything, and the permissions * doesn't stand for (reading personal data unscrubbed, backdating, reading submissions).
        Assert.Equal(["*", "sync.readPersonalData", "content.backdate", "forms.readSubmissions"], JsonAssert.Strings(meta["permissions"]));
    }

    private static PlanDocument AuthorsPlan(int count, bool publish) => new()
    {
        Namespace = Guid.Parse("6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c"),
        Changeset = new PlanChangeset { Title = "Many authors" },
        Steps = [.. Enumerable.Range(0, count).Select(i => new PlanStep { Create = "author", Key = $"a{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
        Publish = publish,
    };

    [Fact]
    public async Task A_plan_over_the_dry_run_limit_applies_in_chunks_as_a_run_and_publishes_as_one_step()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        var plan = new JsonObject { ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(AuthorsPlan(5, publish: true), Aronia.Json.AroniaJson.Context.PlanDocument) };
        (await host.Authoring.PostJson("plans/apply?dryRun=true", plan)).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");

        var accepted = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.Accepted);
        var run = accepted.Json["run"]!;
        Assert.Equal("queued", (string?)run["state"]);
        Assert.EndsWith($"/runs/{run["id"]}", accepted.Response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));

        Assert.Equal(1, await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken));
        var done = (await host.Authoring.GetJson($"runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.True((string?)done["state"] == "succeeded", done.ToJsonString());
        Assert.Equal(5, (int)done["progress"]!["done"]!);
        Assert.True((bool)done["result"]!["published"]!);
        Assert.Equal(5, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));
        // Chunks committed one by one: one draft event per step, one publish.
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.published"));
        Assert.Single((await host.Authoring.GetJson("runs")).Json["items"]!.AsArray());
    }

    [Fact]
    public async Task A_cancelled_plan_run_keeps_what_it_wrote_and_applying_the_plan_again_resumes_it()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "2", ["Aronia:Plans:ChunkSize"] = "2" });
        var plan = new JsonObject { ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(AuthorsPlan(4, publish: false), Aronia.Json.AroniaJson.Context.PlanDocument) };
        var run = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.Accepted).Json["run"]!;
        var cancelled = (await host.Authoring.PostJson($"runs/{run["id"]}/cancel")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("cancelled", (string?)cancelled["state"]);
        Assert.Equal(0, await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken));

        var resumed = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.Accepted).Json["run"]!;
        Assert.Equal((string?)run["id"], (string?)resumed["id"]);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(TestContext.Current.CancellationToken);
        var done = (await host.Authoring.GetJson($"runs/{run["id"]}")).Json;
        Assert.Equal("succeeded", (string?)done["state"]);
        Assert.False((bool)done["result"]!["published"]!);
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
        (await host.Authoring.PostJson($"runs/{run["id"]}/cancel")).Problem(HttpStatusCode.Conflict, "conflict", "runFinished");
    }

    [Theory]
    [InlineData("disable", false), InlineData("disable", true)]
    [InlineData("delete", false), InlineData("delete", true)]
    public async Task A_users_runs_end_with_them_and_a_later_user_with_their_address_has_none_of_them(string how, bool claimed)
    {
        const string Ola = "ola@example.com";
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "2",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
        });
        var plan = new JsonObject { ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(AuthorsPlan(4, publish: false), Aronia.Json.AroniaJson.Context.PlanDocument) };
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ($1, $1, 'Ola', $2)", Ola, host.Clock.GetUtcNow());
        using var ola = Client(host, await host.Services.IssueUserTokenAsync(Ola, Ola, ["admin"], ct));
        var run = (string)(await ola.PostJson("plans/apply", plan)).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;

        if (claimed)
        {
            // A worker has it, and stops before it wrote anything.
            await using var session = await host.Services.GetRequiredService<Aronia.Storage.IStorage>().BeginAsync(ct);
            Assert.NotNull(await session.Operations.ClaimRunAsync(host.Clock, RunProcessor.Lease, ct));
            await session.CommitAsync(ct);
        }
        (await host.Authoring.PostJson($"users/{Ola}/{how}")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(RunProcessor.Lease + TimeSpan.FromMinutes(1));
        Assert.Equal(claimed ? 1 : 0, await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(ct));
        var ended = (await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(claimed ? "failed" : "cancelled", (string?)ended["state"]);
        Assert.DoesNotContain(Ola, ended.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));

        if (how == "delete")
        {
            Assert.StartsWith("deleted-user:", await Database.ScalarTextAsync(host, "SELECT actor ->> 'id' FROM aronia.runs"), StringComparison.Ordinal);
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs WHERE CAST(actor AS text) LIKE '%ola@example.com%'"));
            await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ($1, $1, 'Ola', $2)", Ola, host.Clock.GetUtcNow());
            using var later = Client(host, await host.Services.IssueUserTokenAsync(Ola, Ola, ["admin"], ct));
            Assert.Empty((await later.GetJson("runs")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
            (await later.GetJson($"runs/{run}")).Problem(HttpStatusCode.NotFound, "not_found", "run");
        }
    }

    [Fact]
    public async Task Reading_everyones_runs_doesnt_cancel_them()
    {
        const string Auditor = "auditor@example.com";
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "2",
            ["Aronia:Access:Roles:auditor:0"] = "content.read",
            ["Aronia:Access:Roles:auditor:1"] = "audit.read",
            [$"Aronia:Access:Grants:{Auditor}:Roles:0"] = "auditor",
        });
        var plan = new JsonObject { ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(AuthorsPlan(4, publish: false), Aronia.Json.AroniaJson.Context.PlanDocument) };
        var run = (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.Accepted).Json["run"]!;
        using var auditor = Client(host, await host.Services.IssueUserTokenAsync(Auditor, Auditor, ["admin"], TestContext.Current.CancellationToken));

        Assert.Equal("queued", (string?)(await auditor.GetJson($"runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["state"]);
        (await auditor.PostJson($"runs/{run["id"]}/cancel")).Problem(HttpStatusCode.NotFound, "not_found", "run");
        Assert.Equal("queued", (string?)(await host.Authoring.GetJson($"runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["state"]);

        Assert.Equal("cancelled", (string?)(await host.Authoring.PostJson($"runs/{run["id"]}/cancel")).Expect(HttpStatusCode.OK).Json["state"]);
    }
}
