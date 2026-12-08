using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Operations.Users;
using Aronia.Problems;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the v2 verification (M15-B2): in a changeset's view, a page that exists only as a never-published shared
/// draft has the address its shared draft gives it; a change that takes roles.manage from the last user holding it
/// through stored roles is refused (lastRoleManager) when no configuration grant gives it, and two managers taking it
/// from each other at once serialize on the role managers' lock.
/// </summary>
public sealed class M15B2FixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> Staging = new() { ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null };

    private static async Task<JsonObject> NodeAsync(AroniaTestHost host, string page, string? changeset)
    {
        var tree = (await host.Authoring.GetJson($"sites/main/tree?limit=200" + (changeset is null ? "" : $"&changeset={changeset}"))).Expect(HttpStatusCode.OK).Json;
        return (JsonObject)tree["items"]!.AsArray().Single(i => (string?)i!["id"] == page)!;
    }

    [Fact]
    public async Task A_changeset_view_gives_a_page_that_exists_only_as_a_shared_draft_its_shared_drafts_address()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "about", "news");
        var (about, news) = (pages[0], pages[1]);
        var garden = await Entries.CreateAsync(host, Entries.LandingPage("garden", "Garden", site: "main", parent: root));
        var beds = await Entries.CreateAsync(host, Entries.LandingPage("beds", "Beds", site: "main", parent: garden));
        // A published page renamed only in the shared drafts.
        (await Cs.PatchAsync(host, news, null, new JsonObject { ["slug"] = "latest" })).Expect(HttpStatusCode.OK);
        var view = await Cs.CreateAsync(host, "Spring");

        // The never-published pages: read from their shared drafts, at the addresses those give them (they had none).
        var node = await NodeAsync(host, garden, view);
        Assert.Equal("shared", (string?)node["layer"]);
        Assert.Equal("/garden", (string?)node["url"]);
        Assert.Equal("/garden/beds", (string?)(await NodeAsync(host, beds, view))["url"]);
        // A published page keeps its published address in the changeset's view: the shared drafts' rename isn't the
        // changeset's. The shared view has the rename.
        Assert.Null((await NodeAsync(host, news, view))["layer"]);
        Assert.Equal("/news", (string?)(await NodeAsync(host, news, view))["url"]);
        Assert.Equal("/latest", (string?)(await NodeAsync(host, news, null))["url"]);
        Assert.Equal("/about", (string?)(await NodeAsync(host, about, view))["url"]);

        // Every page of the changeset's walk, a page at a time, agrees with the whole walk.
        var whole = (await host.Authoring.GetJson($"sites/main/tree?changeset={view}&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var walked = new List<JsonNode>();
        string? cursor = null;
        do
        {
            var one = (await host.Authoring.GetJson($"sites/main/tree?changeset={view}&limit=1" + (cursor is null ? "" : $"&cursor={cursor}"))).Expect(HttpStatusCode.OK).Json;
            walked.AddRange(one["items"]!.AsArray().Select(i => i!.DeepClone()));
            cursor = (string?)one["next"];
        }
        while (cursor is not null);
        Assert.Equal(whole.Select(i => ((string?)i!["id"], (string?)i["url"])), walked.Select(i => ((string?)i["id"], (string?)i["url"])));
        Assert.All(whole, i => Assert.NotNull((string?)i!["url"]));

        // Added to the changeset and renamed there, the changeset's own address; the shared view keeps the shared draft's.
        (await host.Authoring.PostJson($"changesets/{view}/entries", new JsonObject { ["entry"] = garden })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, garden, view, new JsonObject { ["slug"] = "allotment" })).Expect(HttpStatusCode.OK);
        node = await NodeAsync(host, garden, view);
        Assert.Null(node["layer"]);
        Assert.Equal("/allotment", (string?)node["url"]);
        Assert.Equal("/garden", (string?)(await NodeAsync(host, garden, null))["url"]);
    }

    private static async Task<AroniaTestHost> StagingWithManagersAsync(params string[] admins)
    {
        var host = await Hosts.StartAsync(Staging);
        var access = host.Services.GetRequiredService<AccessOptions>();
        foreach (var id in admins.Append("carl@example.com"))
        {
            await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at, last_sign_in_at) VALUES ($1, $1, $1, now(), now())", id);
        }
        foreach (var id in admins)
        {
            await host.Executor.ExecuteAsync(new SetUserRoles { User = id, Roles = ["admin"] }, Setup(access), Ct);
        }
        await host.Executor.ExecuteAsync(new SetUserRoles { User = "carl@example.com", Roles = ["editor"] }, Setup(access), Ct);
        return host;
    }

    /// <summary>Someone with every permission, passed straight to the executor (no stored user, no token).</summary>
    private static ExecutionOptions Setup(AccessOptions access, bool dryRun = false) =>
        new(Actor.ForUser("setup@example.com", access, ["*"]) with { Permissions = ["*"] }, dryRun);

    private static async Task<HttpClient> TokenAsync(AroniaTestHost host, string user)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        // The token's rights are read from the user's stored grants when it is used.
        var token = await host.Executor.ExecuteAsync(new CreateToken { Name = user + "'s laptop", Scopes = ["admin"] },
            new ExecutionOptions(Actor.ForUser(user, access, ["*"]) with { Permissions = ["*"] }), Ct);
        return host.CreateAuthoringClient(token.Secret);
    }

    [Fact]
    public async Task The_last_user_who_holds_roles_manage_through_stored_roles_keeps_it_unless_configuration_grants_it()
    {
        await using var host = await StagingWithManagersAsync("anne@example.com", "bert@example.com");
        var access = host.Services.GetRequiredService<AccessOptions>();

        // Of two, either may lose it: Bert becomes an editor.
        await host.Executor.ExecuteAsync(new SetUserRoles { User = "bert@example.com", Roles = ["editor"] }, Setup(access), Ct);
        // Anne is the last: her roles, a disable and a deletion are refused, dry runs included; she keeps admin.
        var roles = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }, Setup(access), Ct));
        Assert.Equal(ProblemCode.Refused, roles.Problem.Code);
        Assert.Equal("lastRoleManager", roles.Problem.Reason);
        Assert.Contains("anne@example.com", roles.Problem.Detail, StringComparison.Ordinal);
        Assert.Equal("lastRoleManager", (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new SetUserRoles { User = "anne@example.com", Roles = [] }, Setup(access, dryRun: true), Ct))).Problem.Reason);
        Assert.Equal("lastRoleManager", (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new DisableUser { User = "anne@example.com" }, Setup(access), Ct))).Problem.Reason);
        Assert.Equal("lastRoleManager", (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new DeleteUser { User = "anne@example.com" }, Setup(access, dryRun: true), Ct))).Problem.Reason);
        Assert.Equal("admin", (await host.Executor.ExecuteAsync(new GetUser { User = "anne@example.com" }, Setup(access), Ct)).Roles.Single().Role);
        // Adding roles beside it, or changing someone else's, is fine.
        await host.Executor.ExecuteAsync(new SetUserRoles { User = "anne@example.com", Roles = ["admin", "editor"] }, Setup(access), Ct);
        await host.Executor.ExecuteAsync(new DisableUser { User = "carl@example.com" }, Setup(access), Ct);

        // Once someone else holds it again, Anne may lose it; a disabled holder doesn't count.
        await host.Executor.ExecuteAsync(new SetUserRoles { User = "carl@example.com", Roles = ["admin"] }, Setup(access), Ct);
        Assert.Equal("lastRoleManager", (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }, Setup(access), Ct))).Problem.Reason);
        await host.Executor.ExecuteAsync(new EnableUser { User = "carl@example.com" }, Setup(access), Ct);
        await host.Executor.ExecuteAsync(new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }, Setup(access), Ct);

        // With a configuration grant of roles.manage, the last stored holder may lose it.
        await using var granted = await host.RestartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Grants:ops:User"] = "ops@example.com",
            ["Aronia:Access:Grants:ops:Roles:0"] = "admin",
        });
        var grantedAccess = granted.Services.GetRequiredService<AccessOptions>();
        await granted.Executor.ExecuteAsync(new DisableUser { User = "carl@example.com" }, Setup(grantedAccess), Ct);
    }

    [Fact]
    public async Task Two_managers_taking_roles_manage_from_each_other_at_once_leave_one_holding_it()
    {
        await using var host = await StagingWithManagersAsync("anne@example.com", "bert@example.com");
        var access = host.Services.GetRequiredService<AccessOptions>();
        using var anne = await TokenAsync(host, "anne@example.com");
        using var bert = await TokenAsync(host, "bert@example.com");
        for (var round = 0; round < 5; round++)
        {
            await host.Executor.ExecuteAsync(new SetUserRoles { User = "anne@example.com", Roles = ["admin"] }, Setup(access), Ct);
            await host.Executor.ExecuteAsync(new SetUserRoles { User = "bert@example.com", Roles = ["admin"] }, Setup(access), Ct);
            var replies = await Task.WhenAll(
                anne.PutJson("users/bert@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") }),
                bert.PutJson("users/anne@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") }));
            Assert.Equal(1, replies.Count(r => r.Status == HttpStatusCode.OK));
            var refused = Assert.Single(replies, r => r.Status != HttpStatusCode.OK);
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            // Refused by the guard, or (when its token was read after the other's change) for the permission it just lost.
            Assert.Contains((string?)refused.Json["reason"], new[] { "lastRoleManager", "missingPermission" });
            var holders = 0;
            foreach (var id in new[] { "anne@example.com", "bert@example.com" })
            {
                var user = await host.Executor.ExecuteAsync(new GetUser { User = id }, Setup(access), Ct);
                holders += user.Roles.Any(r => r.Role == "admin") ? 1 : 0;
            }
            Assert.Equal(1, holders);
        }
    }
}
