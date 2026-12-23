using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// M21-B's review (docs/spec/09-security.md#grant-limits-m21, "Review fixes (M21-B)"): a recorded move judged at its
/// published place, plan steps asking what their own operations ask, a recorded delete's publish, where-used across
/// sites, approval counting with the approving set, and a <c>*</c> grant giving a limited one.
/// </summary>
public sealed class M21BReviewFixTests
{
    private const string Blogger = "blogger@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Blogger}:Roles:0"] = "viewer",
            ["Aronia:Access:Roles:publisher:0"] = "content.read",
            ["Aronia:Access:Roles:publisher:1"] = "content.write",
            ["Aronia:Access:Roles:publisher:2"] = "content.publish",
            ["Aronia:Access:Roles:approverOnly:0"] = "content.read",
            ["Aronia:Access:Roles:approverOnly:1"] = "changesets.approve",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: configuration);
    }

    private static async Task<string> TokenForAsync(AroniaTestHost host, string user)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        var created = await host.Executor.ExecuteAsync(new CreateToken { Name = user + "'s laptop", Scopes = ["admin"] },
            new ExecutionOptions(Actor.ForUser(user, access, ["*"])), Ct);
        return created.Secret!;
    }

    private static JsonObject Grant(string role, string? site = null, string? subtree = null)
    {
        var grant = new JsonObject { ["role"] = role };
        if (site is not null)
        {
            grant["site"] = site;
        }
        if (subtree is not null)
        {
            grant["subtree"] = subtree;
        }
        return grant;
    }

    /// <summary>/ with /blog (and /blog/first) and /about (and /about/team).</summary>
    private sealed record Site(string Home, string Blog, string About, string Post, string Team);

    private static async Task<Site> SiteAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var blog = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("blog", site: "main", parent: home));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", site: "main", parent: home));
        var post = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("first", site: "main", parent: blog));
        var team = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("team", site: "main", parent: about));
        return new Site(home, blog, about, post, team);
    }

    private static async Task<HttpClient> UserAsync(AroniaTestHost host, string email, params JsonObject[] grants)
    {
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = email,
            ["grants"] = new JsonArray([.. grants]),
        })).Expect(HttpStatusCode.Created);
        return host.CreateAuthoringClient(await TokenForAsync(host, email));
    }

    private static void RefusedFor(Reply reply, params string[] entries)
    {
        var problem = reply.Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var named = problem["errors"]?.AsArray().Select(e => (string?)e!["entry"]).ToHashSet() ?? [];
        foreach (var entry in entries)
        {
            Assert.Contains(entry, named);
        }
    }

    /// <summary>A session that stepped up just now, as the approval page leaves one (<c>GrantLimitTests</c>).</summary>
    private static async Task<Guid> SteppedUpAsync(AroniaTestHost host, string user)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, $2, $3, 'passkey', $4, $4, $5, $4, 'passkey')
            """, session, user, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        return session;
    }

    private static string Plan(string title, string step) => $$"""
        { "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b31", "changeset": { "title": "{{title}}" }, "steps": [ {{step}} ] }
        """;

    private static Task<Reply> ApplyAsync(HttpClient client, string plan) =>
        client.PostJson("plans/apply", new JsonObject { ["plan"] = JsonNode.Parse(plan) });

    [Fact]
    public async Task A_recorded_move_into_the_subtree_is_judged_where_the_page_is_published()
    {
        // Someone without limits records a move of /about under /blog; the blog's editor can't publish, schedule or approve
        // it: the page comes from outside their subtree. Before, the origin was read in the changeset's layer, where the
        // recorded move had already put the page under /blog, so both ends were the destination.
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await UserAsync(host, Blogger, Grant("editor", "main", site.Blog));
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{site.About}/move", new JsonObject { ["parent"] = site.Blog, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        RefusedFor(await blogger.PostJson($"changesets/{changeset}/publish?dryRun=true"), site.About);
        RefusedFor(await blogger.PostJson($"changesets/{changeset}/publish"), site.About);
        RefusedFor(await blogger.PostConfirmed($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") }),
            site.About);

        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var hash = (string)(await Cs.GetAsync(host, changeset))["contentHash"]!;
        var access = host.Services.GetRequiredService<AccessOptions>();
        var approver = Actor.ForUser(Blogger, access, ["admin"])
            .WithGrants([new GrantedRole("viewer", GrantLimits.None), new GrantedRole("editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(site.Blog) })], access)
            with { SessionId = await SteppedUpAsync(host, Blogger) };
        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => host.Executor.ExecuteAsync(
            new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, new ExecutionOptions(approver), Ct));
        Assert.True(refused.Problem.Reason == "missingPermission", $"{refused.Problem.Reason}: {refused.Problem.Detail}");

        // A recorded move inside the subtree is the editor's to publish.
        var inside = await Cs.CreateAsync(host, "Inside");
        var second = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("second", site: "main", parent: site.Blog));
        (await host.Authoring.PostJson($"entries/{second}/move", new JsonObject { ["parent"] = site.Post, ["changeset"] = inside })).Expect(HttpStatusCode.OK);
        (await blogger.PostJson($"changesets/{inside}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Each_step_of_a_plan_asks_what_its_own_operation_asks_where_the_entry_is()
    {
        // An author under /about and an editor under /blog: deleting /about/team needs content.delete there, which only the
        // blog's grant gives. Before, a plan's steps all asked for plans.apply's content.write, so the delete and a move
        // from /about into /blog (entries.move asks content.publish at both ends) went through as plan steps.
        const string Writer = "writer@example.com";
        await using var host = await StartAsync(new() { [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "viewer" });
        var site = await SiteAsync(host);
        using var writer = await UserAsync(host, Writer, Grant("author", "main", site.About), Grant("editor", "main", site.Blog));

        RefusedFor(await writer.PostConfirmed($"entries/{site.Team}/delete"), site.Team);
        RefusedFor(await ApplyAsync(writer, Plan("Delete", $$"""{ "delete": "{{site.Team}}" }""")), site.Team);
        RefusedFor(await ApplyAsync(writer, Plan("Move", $$"""{ "move": "{{site.Team}}", "parent": "{{site.Blog}}" }""")), site.Team);

        // What the author's grant gives under /about still works as a step, and the editor's under /blog.
        (await ApplyAsync(writer, Plan("Edit", $$"""{ "set": "{{site.Team}}", "fields": { "heading": "The team" } }"""))).Expect(HttpStatusCode.OK);
        (await ApplyAsync(writer, Plan("Delete inside", $$"""{ "delete": "{{site.Post}}" }"""))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Publishing_a_recorded_delete_needs_the_right_to_delete_where_the_entry_is()
    {
        // Publishing the main site everywhere, deleting only under /blog: a changeset that deletes /about/team publishes
        // only for someone who may delete there, as entries.delete would ask.
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await UserAsync(host, Blogger, Grant("publisher", "main"), Grant("editor", "main", site.Blog));
        RefusedFor(await blogger.PostConfirmed($"entries/{site.Team}/delete"), site.Team);

        var outside = await Cs.CreateAsync(host, "Outside");
        (await host.Authoring.PostJson($"entries/{site.Team}/delete", new JsonObject { ["changeset"] = outside })).Expect(HttpStatusCode.OK);
        RefusedFor(await blogger.PostJson($"changesets/{outside}/publish"), site.Team);

        var inside = await Cs.CreateAsync(host, "Inside");
        (await host.Authoring.PostJson($"entries/{site.Post}/delete", new JsonObject { ["changeset"] = inside })).Expect(HttpStatusCode.OK);
        (await blogger.PostJson($"changesets/{inside}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Where_used_leaves_out_entries_of_sites_a_site_limit_leaves_out()
    {
        await using var host = await StartAsync(new()
        {
            [$"Aronia:Access:Grants:{Blogger}:Site"] = "main",
        });
        var (author, docsRoot) = await Entries.DocsRootAsync(host);
        using var blogger = host.CreateAuthoringClient(await TokenForAsync(host, Blogger));

        var all = (await host.Authoring.GetJson($"entries/{author}/references")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(docsRoot, all.ToJsonString(), StringComparison.Ordinal);
        var mine = (await blogger.GetJson($"entries/{author}/references")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(docsRoot, mine.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Home", mine.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_approval_counts_only_while_its_approver_holds_what_approving_asks_for_every_entry()
    {
        // Approving asks content.publish and changesets.approve at every entry; counting an approval asked only the second,
        // so an approver who since lost content.publish there still let the changeset publish.
        await using var setup = await StartAsync();
        var site = await SiteAsync(setup);
        (await setup.Authoring.PostJson("users", new JsonObject { ["email"] = Blogger, ["grants"] = new JsonArray(Grant("editor", "main", site.Blog)) }))
            .Expect(HttpStatusCode.Created);
        await using var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, site.Post, changeset, new JsonObject { ["heading"] = "In the campaign" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var hash = (string)(await Cs.GetAsync(host, changeset))["contentHash"]!;
        var access = host.Services.GetRequiredService<AccessOptions>();
        var approver = Actor.ForUser(Blogger, access, ["admin"])
            .WithGrants([new GrantedRole("viewer", GrantLimits.None), new GrantedRole("editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(site.Blog) })], access)
            with { SessionId = await SteppedUpAsync(host, Blogger) };
        await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, new ExecutionOptions(approver), Ct);

        // The blogger keeps changesets.approve under /blog but loses content.publish there.
        (await host.Authoring.PutJson($"users/{Blogger}/roles", new JsonObject
        {
            ["roles"] = new JsonArray(),
            ["grants"] = new JsonArray(Grant("approverOnly", "main", site.Blog)),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task A_grant_of_everything_gives_a_limited_grant_of_a_role_with_everything()
    {
        // An administrator (*) who also holds a limited grant: '*' stands for every field permission, so a limited grant of
        // the admin role (its content permissions and fields.*) is theirs to give. Before, only a literal fields.* counted.
        const string Boss = "boss@example.com";
        await using var host = await StartAsync(new() { [$"Aronia:Access:Grants:{Boss}:Roles:0"] = "admin" });
        var site = await SiteAsync(host);
        using var boss = await UserAsync(host, Boss, Grant("editor", "main", site.Blog));

        (await boss.PostJson("users", new JsonObject
        {
            ["email"] = "blog-admin@example.com",
            ["grants"] = new JsonArray(Grant("admin", "main", site.Blog)),
        })).Expect(HttpStatusCode.Created);
    }
}
