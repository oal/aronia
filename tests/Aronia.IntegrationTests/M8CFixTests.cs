using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Mcp;
using Aronia.Operations.Changesets;
using Aronia.Plans;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M8-B2 verification's fixes (M8-C): a provider sign-in counts as a step-up only while its authentication is
/// recent, and as of then; dynamic registration never evicts a client someone is signing in with, and makes room in the
/// network holding the most; a rebase by another publish drops an approval; sign-out ends the session and its tokens;
/// <c>Aronia:Approvals</c> is checked at startup.
/// </summary>
public sealed partial class RemoteMcpTests
{
    /// <summary>Signs a new browser in to the host's own pages through the provider, with the claims given, and returns its session token answer.</summary>
    private static async Task<(SignInBrowser Browser, JsonObject Token)> ProviderSessionAsync(Setup setup, JsonObject claims)
    {
        var host = setup.Host;
        setup.Oidc.User = setup.Oidc.User with { Claims = claims };
        var browser = new SignInBrowser();
        await browser.FollowAsync(new Uri(host.Address!, "/auth/signin?return=%2Fadmin%2F"), cancellationToken: Ct);
        await browser.SignInAsync("oidc", new Uri(host.Address!, "/admin/"), Ct);
        return (browser, await browser.SessionTokenAsync(host.Address!, Ct));
    }

    [Fact]
    public async Task A_provider_sign_in_counts_as_a_step_up_only_when_its_multi_factor_authentication_is_recent()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        var (changeset, hash) = await DraftChangesetAsync(host.Authoring);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var now = host.Clock.GetUtcNow();

        // A provider's single sign-on session whose second factor was a day ago: signed in, but not stepped up.
        var (stale, staleToken) = await ProviderSessionAsync(setup, new JsonObject { ["amr"] = new JsonArray("pwd", "mfa"), ["auth_time"] = now.AddDays(-1).ToUnixTimeSeconds() });
        using (stale)
        {
            Assert.Null((string?)staleToken["session"]!["steppedUpAt"]);
            using var client = host.CreateAuthoringClient((string)staleToken["access_token"]!);
            (await client.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
        }

        // A second factor without auth_time doesn't count either: when it happened is unknown.
        var (unknown, unknownToken) = await ProviderSessionAsync(setup, new JsonObject { ["amr"] = new JsonArray("pwd", "mfa") });
        using (unknown)
        {
            Assert.Null((string?)unknownToken["session"]!["steppedUpAt"]);
        }

        // Two minutes ago: stepped up as of then (the window runs from the authentication, not from the sign-in here).
        var at = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(-2).ToUnixTimeSeconds());
        var (fresh, freshToken) = await ProviderSessionAsync(setup, new JsonObject { ["amr"] = new JsonArray("pwd", "mfa"), ["auth_time"] = at.ToUnixTimeSeconds() });
        using (fresh)
        {
            Assert.Equal(at, DateTimeOffset.Parse((string)freshToken["session"]!["steppedUpAt"]!, CultureInfo.InvariantCulture));
            Assert.Equal(at.AddMinutes(10), DateTimeOffset.Parse((string)freshToken["session"]!["stepUpUntil"]!, CultureInfo.InvariantCulture));
            using var client = host.CreateAuthoringClient((string)freshToken["access_token"]!);
            // Nine minutes on, the step-up two minutes before sign-in is past the ten-minute window.
            host.Clock.Advance(TimeSpan.FromMinutes(9));
            (await client.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
        }
    }

    [Fact]
    public async Task Dynamic_registration_never_evicts_a_client_someone_is_signing_in_with_and_evicts_from_the_fullest_network()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Identity:Registration:MaxUnusedPerNetwork"] = "5",
            ["Aronia:Identity:Registration:MaxUnused"] = "3",
            ["Aronia:Identity:Registration:PerIpPerHour"] = "100",
        });
        var host = setup.Host;
        async Task<string> RegisterFromAsync(string ip, string name)
        {
            host.RemoteAddress = IPAddress.Parse(ip);
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var (status, body) = await RegisterClientAsync(setup, new JsonObject { ["client_name"] = name, ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback") });
            Assert.Equal(HttpStatusCode.Created, status);
            return (string)body["client_id"]!;
        }

        // The oldest registration is from one network; two newer ones from another, the first of them signing in now.
        await RegisterFromAsync("198.51.100.7", "Oldest");
        var signingIn = await RegisterFromAsync("203.0.113.9", "Signing in");
        await RegisterFromAsync("203.0.113.9", "Idle");
        host.RemoteAddress = IPAddress.Loopback;
        using (var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }))
        {
            var authorize = $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(signingIn)}&redirect_uri={Uri.EscapeDataString("http://127.0.0.1/callback")}" +
                $"&state=s&code_challenge={new string('a', 43)}&code_challenge_method=S256&resource={Uri.EscapeDataString(new Uri(host.Address!, "/mcp").ToString().TrimEnd('/'))}";
            using var started = await http.GetAsync(new Uri(host.Address!, authorize), Ct);
            Assert.True((int)started.StatusCode is 302 or 303, $"{(int)started.StatusCode}");
        }

        // Full: the fullest network gives up a registration, not the one someone is signing in with.
        await RegisterFromAsync("192.0.2.1", "Newest");
        host.RemoteAddress = IPAddress.Loopback;
        var names = (await host.Authoring.GetJson("clients?kind=dynamic")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(c => (string?)c!["name"]).ToList();
        Assert.Equal(["Newest", "Oldest", "Signing in"], names.Order(StringComparer.Ordinal).ToList());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_publish_that_rebases_an_approved_changeset_drops_its_approval(bool scheduled)
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var author = (string)(await host.Authoring.PostJson("entries", Entries.Author("Ada"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);

        // Changeset A renames her; Ola approves it as it is.
        var a = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Rename" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = a, ["set"] = new JsonObject { ["name"] = "Ada Lovelace" } })).Expect(HttpStatusCode.OK);
        var hash = (string)(await host.Authoring.PostJson($"changesets/{a}/request-review")).Expect(HttpStatusCode.OK).Json["contentHash"]!;
        using (var ola = await SessionClientAsync(setup, browser))
        {
            Assert.Equal("approved", (string?)(await ola.PostJson($"changesets/{a}/approve", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK).Json["state"]);
        }

        // The same rename is published another way: A's draft is rebased (the field leaves it), so its content changed.
        if (scheduled)
        {
            var b = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Same rename" })).Expect(HttpStatusCode.Created).Json["id"]!;
            (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = b, ["set"] = new JsonObject { ["name"] = "Ada Lovelace" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{b}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1) })).Expect(HttpStatusCode.OK);
            host.Clock.Advance(TimeSpan.FromHours(2));
            Assert.True(await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct) > 0);
        }
        else
        {
            (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Ada Lovelace" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        }

        var view = (await host.Authoring.GetJson($"changesets/{a}")).Expect(HttpStatusCode.OK).Json;
        Assert.NotEqual(hash, (string?)view["contentHash"]);
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.False((bool)view["review"]!["approved"]!);
        Assert.Contains("changeset.approvalDropped", (await EventsAsync(setup)).Select(e => (string?)e["type"]));
        // The publisher didn't become one of A's authors (four-eyes would otherwise keep them from approving it).
        Assert.Equal(1, await CountAsync(setup, $"SELECT count(*) FROM aronia.changeset_authors WHERE changeset_id = '{a}'"));
    }

    [Fact]
    public async Task Signing_out_ends_the_session_and_expires_its_tokens()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var token = await browser.SessionTokenAsync(host.Address!, Ct);
        using var ola = host.CreateAuthoringClient((string)token["access_token"]!);
        (await ola.GetJson("changesets")).Expect(HttpStatusCode.OK);

        // Not without the session's CSRF value, and not from another site.
        Assert.Equal(403, await browser.SignOutAsync(host.Address!, "wrong", Ct));
        using (var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/auth/signout")))
        {
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var http = new HttpClient();
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(request, Ct)).StatusCode);
        }
        (await ola.GetJson("changesets")).Expect(HttpStatusCode.OK);

        Assert.Equal(204, await browser.SignOutAsync(host.Address!, (string?)token["csrf"], Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ola.GetJson("changesets")).Status);
        var again = await Assert.ThrowsAsync<SignInBrowserException>(() => browser.SessionTokenAsync(host.Address!, Ct));
        Assert.Equal(401, again.Status);
        Assert.Equal(1, await CountAsync(setup, "SELECT count(*) FROM aronia.user_sessions WHERE user_id = 'ola@example.com' AND revoked_at IS NOT NULL"));
    }
}

/// <summary>Runs authorize every chunk and their publish again with the rights their user has then (M8-C).</summary>
public sealed class RunAuthorizationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(AroniaTestHost Host, HttpClient Vic)> StartAsync()
    {
        var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ('vic@example.com', 'vic@example.com', 'Vic', $1)", host.Clock.GetUtcNow());
        (await host.Authoring.PutJson("users/vic@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.OK);
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var created = await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Vic's laptop" },
            new Operations.ExecutionOptions(Operations.Actor.ForUser("vic@example.com", access, ["*"]) with
            {
                Permissions = Operations.Access.AccessRules.Effective(Operations.Access.AccessRules.Granted(["editor"], access.AllRoles), ["*"]),
            }), Ct);
        return (host, host.CreateAuthoringClient(created.Secret));
    }

    private static JsonObject PlanBody(int count) => new()
    {
        ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(new PlanDocument
        {
            Namespace = Guid.Parse("5a0c1a2e-0b7d-4e7a-9a3e-2c1f0d9b8a7c"),
            Changeset = new PlanChangeset { Title = "Vic's authors" },
            Steps = [.. Enumerable.Range(0, count).Select(i => new PlanStep { Create = "author", Key = $"v{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
            Publish = true,
        }, Json.AroniaJson.Context.PlanDocument),
    };

    private static async Task<JsonObject> RunAsync(AroniaTestHost host, string run)
    {
        return JsonNode.Parse((await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT json_build_object('state', state, 'problem', problem)::text FROM aronia.runs WHERE id = $1",
            "SELECT json_object('state', state, 'problem', json(problem)) FROM runs WHERE id = $1"), Guid.Parse(run)))!)!.AsObject();
    }

    [Theory]
    [InlineData("author", 0)]
    [InlineData("viewer", 0)]
    public async Task A_run_whose_user_lost_the_rights_it_needs_fails_as_refused_and_publishes_nothing(string demotedTo, int written)
    {
        var (host, vic) = await StartAsync();
        await using var _ = host;
        using var __ = vic;
        var run = (string)(await vic.PostJson("plans/apply", PlanBody(5))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;

        // Demoted after the run started: the plan publishes, so every chunk needs publish rights too; an author lacks them, a viewer has none.
        (await host.Authoring.PutJson("users/vic@example.com/roles", new JsonObject { ["roles"] = new JsonArray(demotedTo) })).Expect(HttpStatusCode.OK);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);

        var row = await RunAsync(host, run);
        Assert.Equal("failed", (string?)row["state"]);
        Assert.Equal("refused", (string?)row["problem"]!["code"]);
        Assert.Equal("missingPermission", (string?)row["problem"]!["reason"]);
        Assert.Equal(written, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'operation.refused' AND actor ->> 'id' = 'vic@example.com'") > 0);
    }

    [Fact]
    public async Task Finished_runs_go_after_their_retention_and_adopting_a_copy_clears_the_plans_they_were_given()
    {
        var (host, vic) = await StartAsync();
        await using var _ = host;
        using var __ = vic;
        var old = Guid.Parse((string)(await vic.PostJson("plans/apply", PlanBody(5))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!);
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        host.Clock.Advance(TimeSpan.FromDays(20));
        // As old as it, and still waiting.
        await Database.ExecuteAsync(host, "INSERT INTO aronia.runs (id, operation, actor, state, input, created_at, updated_at) SELECT $1, operation, actor, 'queued', input, created_at, updated_at FROM aronia.runs WHERE id = $2",
            Guid.CreateVersion7(), old);
        var newer = Guid.CreateVersion7();
        await Database.ExecuteAsync(host, "INSERT INTO aronia.runs (id, operation, actor, state, input, created_at, updated_at, finished_at) SELECT $1, operation, actor, 'failed', input, $3, $3, $3 FROM aronia.runs WHERE id = $2",
            newer, old, host.Clock.GetUtcNow());
        Assert.True(Jobs.RunPruneJob.Definition.Destructive);
        host.Clock.Advance(TimeSpan.FromDays(11));
        var storage = host.Services.GetRequiredService<Storage.IStorage>();
        (await host.Authoring.PostJson("jobs/runs.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs WHERE id = $1", old));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));

        await Database.ExecuteAsync(host, "INSERT INTO aronia.run_plans (run_id, plan) SELECT id, '{}' FROM aronia.runs");
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Platform.QuietRestoredOutboundAsync("restored", [], host.Clock.GetUtcNow(), Ct);
            await session.CommitAsync(Ct);
        }
        Assert.Equal("{}", await Database.ScalarTextAsync(host, "SELECT input::text FROM aronia.runs WHERE id = $1", newer));
        Assert.Equal("queued", await Database.ScalarTextAsync(host, "SELECT r.state FROM aronia.run_plans p JOIN aronia.runs r ON r.id = p.run_id"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.run_plans"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs WHERE state = 'queued' AND input ->> 'planHash' IS NOT NULL"));
    }

    [Fact]
    public async Task A_run_whose_user_keeps_the_rights_publishes()
    {
        var (host, vic) = await StartAsync();
        await using var _ = host;
        using var __ = vic;
        var run = (string)(await vic.PostJson("plans/apply", PlanBody(5))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        Assert.Equal("succeeded", (string?)(await RunAsync(host, run))["state"]);
        Assert.Equal(5, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));
    }
}

/// <summary><c>Aronia:Approvals</c> is checked at startup (M8-C).</summary>
public sealed class ApprovalOptionsTests
{
    [Fact]
    public async Task A_policy_naming_an_unknown_client_kind_site_or_type_or_a_non_positive_window_stops_startup()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Approvals:Clients:0"] = "robot",
            ["Aronia:Approvals:Sites:0"] = "nowhere",
            ["Aronia:Approvals:Types:0"] = "nothing",
            ["Aronia:Approvals:StepUpWindow"] = "00:00:00",
        }));
        var message = error.ToString();
        Assert.Contains("'robot'", message, StringComparison.Ordinal);
        Assert.Contains("'nowhere'", message, StringComparison.Ordinal);
        Assert.Contains("'nothing'", message, StringComparison.Ordinal);
        Assert.Contains("StepUpWindow", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_valid_policy_has_no_failures()
    {
        var schema = Schema.ContentSchema.Parse(TestModel.TestModel.ManifestJson);
        Assert.Empty(ApprovalOptionsCheck.Validate(new ApprovalOptions { Clients = ["agent", "service"], Types = ["author"], Sites = [schema.Sites[0].Id] }, schema));
    }
}

/// <summary>A person's own passkeys through the Authoring API (M8-C's account page): list, add, remove with step-up, never the last by accident.</summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task A_person_adds_and_removes_their_own_passkeys_from_a_session_with_step_up()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, browser);
        ola.DefaultRequestHeaders.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
        var list = (await ola.GetJson("passkeys")).Expect(HttpStatusCode.OK).Json;
        Assert.Single(list["items"]!.AsArray());
        Assert.Equal(1, (int)list["signIn"]!["passkeys"]!);

        // A token with API scopes alone can't start a registration.
        using (var pat = host.CreateAuthoringClient(await TokenForAsync(setup, "ola@example.com", ["content:read"])))
        {
            (await pat.PostJson("passkeys/options")).Problem(HttpStatusCode.Forbidden, "refused", "personRequired");
        }

        // A second passkey (a phone, say): the options, the device's answer, registered once.
        using var phone = new SoftwarePasskey();
        var options = (await ola.PostJson("passkeys/options")).Expect(HttpStatusCode.OK).Json["options"]!;
        var credential = phone.Create(options.ToJsonString(), host.Address!.GetLeftPart(UriPartial.Authority));
        var added = (await ola.PostJson("passkeys", new JsonObject { ["credential"] = credential, ["name"] = "Phone" })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Phone", (string?)added["name"]);
        (await ola.PostJson("passkeys", new JsonObject { ["credential"] = credential })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(2, (await ola.GetJson("passkeys")).Json["items"]!.AsArray().Count);

        // Removing one needs a recent step-up.
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        var refused = (await ola.PostJson($"passkeys/{(string)added["id"]!}/delete")).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
        Assert.Equal("/admin/settings/passkeys", (await browser.StepUpAsync(new Uri(host.Address!, (string)refused["stepUp"]!), cancellationToken: Ct)).AbsolutePath);
        var left = (await ola.PostJson($"passkeys/{(string)added["id"]!}/delete")).Expect(HttpStatusCode.OK).Json;
        var last = (string)left["items"]!.AsArray().Single()!["id"]!;

        // The last way to sign in goes only when asked explicitly.
        var lastRefused = (await ola.PostJson($"passkeys/{last}/delete")).Problem(HttpStatusCode.Forbidden, "refused", "lastSignInMethod");
        Assert.Contains("recovery link", (string?)lastRefused["detail"], StringComparison.Ordinal);
        Assert.Contains("recovery-link command", (string?)lastRefused["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain("invitation", lastRefused.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recovery-link command", (string?)lastRefused["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("invitation", (string?)lastRefused["hint"], StringComparison.OrdinalIgnoreCase);
        Assert.Empty((await ola.PostJson($"passkeys/{last}/delete", new JsonObject { ["allowLastSignInMethod"] = true })).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        // The session began with it, so it ended too.
        (await ola.GetJson("passkeys")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenExpired");

        var types = (await EventsAsync(setup)).Select(e => (string?)e["type"]).ToList();
        Assert.Contains("user.passkeyAdded", types);
        Assert.Equal(2, types.Count(t => t == "user.passkeyRemoved"));
    }

    [Fact]
    public async Task A_passkey_is_added_with_one_connection_for_operations()
    {
        // #441: the ceremony read users and passkeys on a second connection while its operation held one.
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" }, configure: cms => cms.AddMcp().WithSmallestBudget());
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, browser);
        var origin = host.Address!.GetLeftPart(UriPartial.Authority);
        ola.DefaultRequestHeaders.Add("Origin", origin);
        await using var held = await OneOperationsConnection.HoldAsync(host);

        using var phone = new SoftwarePasskey();
        var options = (await ola.PostJson("passkeys/options")).Expect(HttpStatusCode.OK).Json["options"]!;
        // The browser is told which passkeys she has.
        Assert.Single(options["excludeCredentials"]!.AsArray());
        (await ola.PostJson("passkeys", new JsonObject { ["credential"] = phone.Create(options.ToJsonString(), origin), ["name"] = "Phone" })).Expect(HttpStatusCode.Created);
        // The page beside it, which has no operation, still reads on its own.
        await browser.StepUpAsync(new Uri(host.Address!, "/auth/step-up?return=%2Fadmin%2F"), cancellationToken: Ct);
    }
}
