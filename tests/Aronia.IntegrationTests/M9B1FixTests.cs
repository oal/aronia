using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Operations.Changesets;
using Aronia.Plans;
using Aronia.Testing;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M9-A verification's fixes (M9-B1): a revoke voids for good. An approval given with a revoked token is voided when
/// the token is revoked (a <c>voided</c> step), so it doesn't count again once <c>retention.expired</c> removes the token's
/// row; a revoked token's row stays while a run or a scheduled changeset names it, so they fail rather than act. The list
/// shows the state get, diff and the publish gate agree on.
/// </summary>
public sealed partial class RemoteMcpTests
{
    /// <summary>Runs <c>retention.expired</c> as the scheduler does.</summary>
    private static async Task RunRetentionAsync(Setup setup)
    {
        (await setup.Host.Authoring.PostJson("jobs/retention.expired/run")).Expect(HttpStatusCode.Accepted);
        await setup.Host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
    }

    private static Task<string?> SessionTokenIdAsync(Setup setup, string user = "ola@example.com") => Database.ScalarTextAsync(setup.Host,
        $"SELECT id::text FROM aronia.api_tokens WHERE user_id = '{user}' AND details ? 'session' ORDER BY created_at LIMIT 1");

    [Fact]
    public async Task A_revoked_approval_stays_void_after_the_token_row_is_purged()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, browser);
        var tokenId = await SessionTokenIdAsync(setup);
        (await host.Authoring.PostJson($"tokens/{tokenId}/revoke")).Expect(HttpStatusCode.OK);

        // The revoke itself moved the changeset back and recorded why.
        Assert.Equal("in_review", await Database.ScalarTextAsync(host, $"SELECT state FROM aronia.changesets WHERE id = '{changeset}'"));
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        var voided = view["review"]!["history"]!.AsArray().Last()!;
        Assert.Equal("voided", (string?)voided["kind"]);
        Assert.Equal(ChangesetReviews.VoidedByRevoke, (string?)voided["comment"]);

        // Two days on, retention.expired removes the token's row: the approval still doesn't count.
        host.Clock.Advance(TimeSpan.FromDays(2));
        await RunRetentionAsync(setup);
        Assert.Equal(0, await CountAsync(setup, $"SELECT count(*) FROM aronia.api_tokens WHERE id = '{tokenId}'"));
        view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.False((bool)view["review"]!["approved"]!);
        Assert.False((bool)view["review"]!["approvals"]![0]!["current"]!);
        var refused = (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = hash }))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        Assert.Contains("voided", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Empty((await host.Authoring.GetJson("changesets?state=approved")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
    }

    [Fact]
    public async Task An_approval_a_revoke_raced_with_is_voided_before_its_token_row_goes()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, browser);
        // Revoked behind the operation's back (as if the approval committed just after the revoke looked).
        var tokenId = await SessionTokenIdAsync(setup);
        await Database.ExecuteAsync(host, $"UPDATE aronia.api_tokens SET revoked_at = now() WHERE id = '{tokenId}'");

        host.Clock.Advance(TimeSpan.FromDays(2));
        await RunRetentionAsync(setup);
        Assert.Equal(0, await CountAsync(setup, $"SELECT count(*) FROM aronia.api_tokens WHERE id = '{tokenId}'"));
        Assert.Equal(1, await CountAsync(setup, $"SELECT count(*) FROM aronia.changeset_reviews WHERE changeset_id = '{changeset}' AND voided_at IS NOT NULL"));
        Assert.Equal("in_review", await Database.ScalarTextAsync(host, $"SELECT state FROM aronia.changesets WHERE id = '{changeset}'"));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task A_changeset_scheduled_with_a_revoked_token_fails_even_after_the_purge()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, browser);
        var (changeset, _) = await DraftChangesetAsync(ola);
        (await ola.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(3) })).Expect(HttpStatusCode.OK);
        var tokenId = await SessionTokenIdAsync(setup);
        (await host.Authoring.PostJson($"tokens/{tokenId}/revoke")).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromDays(2));
        await RunRetentionAsync(setup);
        // The scheduled changeset names the revoked token: its row stays, and says the scheduler can't act any more.
        Assert.Equal(1, await CountAsync(setup, $"SELECT count(*) FROM aronia.api_tokens WHERE id = '{tokenId}'"));

        host.Clock.Advance(TimeSpan.FromDays(2));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);
        var row = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("failed", (string?)row["state"]);
        Assert.Equal("tokenRevoked", (string?)row["failure"]!["reason"]);
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));

        // Nothing names it now: the next sweep removes it.
        await RunRetentionAsync(setup);
        Assert.Equal(0, await CountAsync(setup, $"SELECT count(*) FROM aronia.api_tokens WHERE id = '{tokenId}'"));
    }

    [Fact]
    public async Task A_run_started_with_a_revoked_token_fails_even_after_the_purge()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, browser);
        var plan = new JsonObject
        {
            ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(new PlanDocument
            {
                Namespace = Guid.Parse("4f0c1a2e-0b7d-4e7a-9a3e-2c1f0d9b8a7c"),
                Changeset = new PlanChangeset { Title = "Ola's authors" },
                Steps = [.. Enumerable.Range(0, 5).Select(i => new PlanStep { Create = "author", Key = $"o{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
            }, Json.AroniaJson.Context.PlanDocument),
        };
        var run = (string)(await ola.PostJson("plans/apply", plan)).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;
        var tokenId = await SessionTokenIdAsync(setup);
        (await host.Authoring.PostJson($"tokens/{tokenId}/revoke")).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromDays(2));
        await RunRetentionAsync(setup);
        Assert.Equal(1, await CountAsync(setup, $"SELECT count(*) FROM aronia.api_tokens WHERE id = '{tokenId}'"));

        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        Assert.Equal("failed", await Database.ScalarTextAsync(host, $"SELECT state FROM aronia.runs WHERE id = '{run}'"));
        Assert.Equal("unauthenticated", await Database.ScalarTextAsync(host, $"SELECT problem ->> 'code' FROM aronia.runs WHERE id = '{run}'"));
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));
    }

    [Fact]
    public async Task Disabling_an_approver_voids_their_approval_for_good()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, browser);

        // Disabling revokes her tokens; holding her access lock, it voids the approval but leaves the changeset's row alone.
        (await host.Authoring.PostJson("users/ola@example.com/disable")).Expect(HttpStatusCode.OK);
        Assert.Equal("in_review", (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["state"]);
        Assert.Contains(changeset, (await host.Authoring.GetJson("changesets?state=in_review")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string?)i!["id"]));
        // The next sweep moves the stored state too.
        await RunRetentionAsync(setup);
        Assert.Equal("in_review", await Database.ScalarTextAsync(host, $"SELECT state FROM aronia.changesets WHERE id = '{changeset}'"));

        // Enabled again, two days on (her tokens purged): the approval stays void.
        host.Clock.Advance(TimeSpan.FromDays(2));
        await RunRetentionAsync(setup);
        (await host.Authoring.PostJson("users/ola@example.com/enable")).Expect(HttpStatusCode.OK);
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.False((bool)view["review"]!["approved"]!);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task The_list_shows_an_approval_that_stopped_counting_as_get_and_the_gate_do()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, _) = await ApprovedChangesetAsync(setup, browser);
        Assert.Contains(changeset, (await host.Authoring.GetJson("changesets?state=approved")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string?)i!["id"]));

        // Ola is demoted: she can't approve any more, so her approval doesn't count (it would again were she promoted).
        (await host.Authoring.PutJson("users/ola@example.com/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        Assert.Equal("in_review", (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["state"]);
        var all = (await host.Authoring.GetJson("changesets")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal("in_review", (string?)all.Single(i => (string?)i!["id"] == changeset)!["state"]);
        Assert.DoesNotContain(changeset, (await host.Authoring.GetJson("changesets?state=approved")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string?)i!["id"]));
        Assert.Contains(changeset, (await host.Authoring.GetJson("changesets?state=in_review")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string?)i!["id"]));
    }
}
