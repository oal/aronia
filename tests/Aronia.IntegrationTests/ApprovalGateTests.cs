using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The approval gate (docs/spec/09-security.md#approvals) counts who wrote to a changeset and what its approver may do now,
/// however the changeset is published and wherever its state shows.
/// </summary>
public sealed class ApprovalGateTests
{
    private const string Reviewer = "reviewer@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(params (string Key, string Value)[] settings)
    {
        var configuration = new Dictionary<string, string?>
        {
            // Three ways to lose what approving asks, each keeping the others.
            ["Aronia:Access:Roles:noPublish:0"] = "content.read",
            ["Aronia:Access:Roles:noPublish:1"] = "changesets.approve",
            ["Aronia:Access:Roles:noPublish:2"] = "content.delete",
            ["Aronia:Access:Roles:noDelete:0"] = "content.read",
            ["Aronia:Access:Roles:noDelete:1"] = "changesets.approve",
            ["Aronia:Access:Roles:noDelete:2"] = "content.publish",
        };
        foreach (var (key, value) in settings)
        {
            configuration["Aronia:Approvals:" + key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddContentMigration<TrimAuthorNames>().AddIdentity(), configuration: configuration);
    }

    private static HttpClient AgentOf(AroniaTestHost host)
    {
        var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        agent.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        return agent;
    }

    private static JsonObject Plan(string key, bool publish) => new()
    {
        ["plan"] = JsonNode.Parse($$"""
            { "version": 1, "namespace": "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b31", "changeset": { "title": "An import" },
              "steps": [ { "create": "author", "key": "{{key}}", "fields": { "name": "Ada" } } ], "publish": {{(publish ? "true" : "false")}} }
            """),
    };

    [Fact]
    public async Task A_plan_an_agent_applies_publishes_only_with_an_approval_where_agents_changesets_need_one()
    {
        await using var host = await StartAsync(("AgentChangesets", "true"));
        using var agent = AgentOf(host);
        (await agent.PostJson("plans/apply?dryRun=true", Plan("ada", publish: true))).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        (await agent.PostJson("plans/apply", Plan("ada", publish: true))).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));

        // Left for a review, it applies; and a person's own plan publishes.
        var applied = (await agent.PostJson("plans/apply", Plan("ada", publish: false))).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)applied["published"]!);
        Assert.True((bool)(await host.Authoring.PostJson("plans/apply", Plan("grace", publish: true))).Expect(HttpStatusCode.OK).Json["published"]!);
    }

    [Fact]
    public async Task A_migration_an_agent_runs_publishes_only_with_an_approval_where_agents_changesets_need_one()
    {
        await using var host = await StartAsync(("AgentChangesets", "true"));
        await Entries.CreateAndPublishAsync(host, Entries.Author("  Kari  "));
        using var agent = AgentOf(host);
        const string Run = "migrations/2027-03-trim-author-names/run";
        (await agent.PostJson(Run + "?dryRun=true", new JsonObject { ["publish"] = true })).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        (await agent.PostJson(Run, new JsonObject { ["publish"] = true })).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        (await host.Authoring.PostJson(Run, new JsonObject { ["publish"] = true })).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// A host where every publish needs an approval, and a changeset there that edits one author and deletes another,
    /// approved by a reviewer who is an editor without limits.
    /// </summary>
    private static async Task<(AroniaTestHost Host, string Changeset)> ApprovedAsync(bool delete = true)
    {
        await using var setup = await StartAsync();
        var edited = await Entries.CreateAndPublishAsync(setup, Entries.Author("Ada"));
        var deleted = await Entries.CreateAndPublishAsync(setup, Entries.Author("Grace"));
        var host = await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Reviewer, ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, edited, changeset, new JsonObject { ["name"] = "Ada Lovelace" })).Expect(HttpStatusCode.OK);
        if (delete)
        {
            (await host.Authoring.PostJson($"entries/{deleted}/delete", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        }
        var hash = (string)(await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json["contentHash"]!;
        var access = host.Services.GetRequiredService<AccessOptions>();
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, $2, $3, 'passkey', $4, $4, $5, $4, 'passkey')
            """, session, Reviewer, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash },
            new ExecutionOptions(Actor.ForUser(Reviewer, access, ["admin"]).WithGrants([new GrantedRole("editor", GrantLimits.None)], access) with { SessionId = session }), Ct);
        return (host, changeset);
    }

    private static async Task<IReadOnlyList<string>> ListedAsync(AroniaTestHost host, string state) =>
        [.. (await host.Authoring.GetJson("changesets?state=" + state)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(c => (string)c!["id"]!)];

    private static async Task RoleAsync(AroniaTestHost host, string role) =>
        (await host.Authoring.PutJson($"users/{Reviewer}/roles", new JsonObject { ["roles"] = new JsonArray(role) })).Expect(HttpStatusCode.OK);

    [Theory]
    [InlineData("noPublish")]
    [InlineData("noDelete")]
    public async Task An_approval_counts_only_while_its_approver_holds_what_approving_asked(string left)
    {
        var (host, changeset) = await ApprovedAsync();
        await using var _ = host;
        Assert.Equal("approved", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        Assert.Contains(changeset, await ListedAsync(host, "approved"));

        await RoleAsync(host, left);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        // Every view says what the publish does.
        var view = await Cs.GetAsync(host, changeset);
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.False((bool)view["review"]!["approved"]!);
        Assert.Equal("in_review", (string?)(await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json["state"]);
        Assert.Contains(changeset, await ListedAsync(host, "in_review"));
        Assert.DoesNotContain(changeset, await ListedAsync(host, "approved"));

        // It counts again once they hold it again.
        await RoleAsync(host, "editor");
        Assert.Equal("approved", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        // What was published stays shown as it was approved, also when its approver may approve nothing any more, or is gone.
        foreach (var role in new[] { left, "viewer" })
        {
            await RoleAsync(host, role);
            Assert.True((bool)(await Cs.GetAsync(host, changeset))["review"]!["approved"]!, role);
        }
        await Database.ExecuteAsync(host, "UPDATE aronia.users SET disabled_at = $1 WHERE id = $2", host.Clock.GetUtcNow(), Reviewer);
        var review = (await Cs.GetAsync(host, changeset))["review"]!;
        Assert.True((bool)review["approved"]! && (bool)review["approvals"]!.AsArray().Single()!["current"]!, "disabled");
    }

    [Fact]
    public async Task An_approver_needs_no_right_to_delete_for_a_changeset_that_deletes_nothing()
    {
        var (host, changeset) = await ApprovedAsync(delete: false);
        await using var _ = host;
        await RoleAsync(host, "noDelete");
        Assert.Equal("approved", (string?)(await Cs.GetAsync(host, changeset))["state"]);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unscheduling_goes_back_to_approved_only_while_the_approval_counts()
    {
        var (host, changeset) = await ApprovedAsync();
        await using var _ = host;
        var at = new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") };
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/schedule", at.DeepClone().AsObject())).Expect(HttpStatusCode.OK);
        Assert.Equal("approved", (string?)(await host.Authoring.PostJson($"changesets/{changeset}/unschedule")).Expect(HttpStatusCode.OK).Json["state"]);

        (await host.Authoring.PostConfirmed($"changesets/{changeset}/schedule", at)).Expect(HttpStatusCode.OK);
        await RoleAsync(host, "noPublish");
        Assert.Equal("open", (string?)(await host.Authoring.PostJson($"changesets/{changeset}/unschedule")).Expect(HttpStatusCode.OK).Json["state"]);
    }
}
