using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Approval binds to the shared state publishing applies, not only to the changeset's drafts and structural changes
/// (docs/spec/09-security.md#approvals, docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes): an entry's own visibility and its
/// placement or drafted place are in the content hash, and a direct write to them drops an approval it no longer matches.
/// </summary>
public sealed class ApprovedStateHashTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: configuration);

    private static async Task<string> CreatePublishedAsync(AroniaTestHost host, string slug, string heading, string? parent = null)
    {
        var id = await Entries.CreateAsync(host, Entries.LandingPage(slug, heading, "main", parent));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        return id;
    }

    private static async Task<string> CreatePublishedLegalAsync(AroniaTestHost host, string slug, string heading, string parent)
    {
        var id = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "legalPage",
            ["site"] = "main",
            ["parent"] = parent,
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = heading },
        });
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        return id;
    }

    private static Task<AroniaTestHost> RestartScopedAsync(AroniaTestHost host, string type) =>
        host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Types:0"] = type });

    private static async Task<string> EntryUrlAsync(AroniaTestHost host, string entry) =>
        (string?)(await host.Authoring.GetJson($"entries/{entry}")).Expect(HttpStatusCode.OK).Json["sys"]!["url"]
        ?? throw new InvalidOperationException($"Entry {entry} has no URL.");

    private static async Task DraftArticleAndLandingAsync(AroniaTestHost host, string article, string landing, string changeset)
    {
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Approved article" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, landing, changeset, new JsonObject { ["summary"] = "Reviewed summary" })).Expect(HttpStatusCode.OK);
    }

    private static async Task<string> CreateChangesetAsync(AroniaTestHost host, string title)
    {
        var reply = await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = title });
        reply.Expect(HttpStatusCode.Created);
        return (string)reply.Json["id"]!;
    }

    private static async Task<string> ViewHashAsync(AroniaTestHost host, string changeset)
    {
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        return (string)view["contentHash"]!;
    }

    /// <summary>Records a person's approval of the changeset's current content, as the approval page does after step-up.</summary>
    private static async Task<string> ApproveAsync(AroniaTestHost host, string changeset)
    {
        var hash = await ViewHashAsync(host, changeset);
        var id = Guid.Parse(changeset);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        var row = await session.Content.GetChangesetAsync(id, Ct) ?? throw new InvalidOperationException("The changeset is missing.");
        await session.Content.InsertReviewAsync(new ChangesetReviewRow(Guid.CreateVersion7(), id, ChangesetReviews.Approved, hash,
            Actor.LocalDeveloper("approver"), "passkey", null, host.Clock.GetUtcNow()), Ct);
        await session.Content.UpdateChangesetAsync(row with { State = ChangesetStates.Approved, Version = row.Version + 1, UpdatedAt = host.Clock.GetUtcNow() }, Ct);
        await session.CommitAsync(Ct);
        return hash;
    }

    private static async Task AssertDroppedAsync(AroniaTestHost host, string changeset, string oldHash)
    {
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.NotEqual(oldHash, (string?)view["contentHash"]);
        Assert.False((bool)view["review"]!["approved"]!);
        Assert.True((bool)view["review"]!["approvalStale"]!);
        Assert.False((bool)view["review"]!["approvals"]![0]!["current"]!);

        var diff = (await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)diff["state"]);
        Assert.Equal((string?)view["contentHash"], (string?)diff["contentHash"]);
        Assert.True((bool)diff["review"]!["approvalStale"]!);

        var inReview = (await host.Authoring.GetJson("changesets?state=in_review")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(changeset, inReview.Select(i => (string?)i!["id"]));
        var approved = (await host.Authoring.GetJson("changesets?state=approved")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(changeset, approved.Select(i => (string?)i!["id"]));

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    private static async Task AssertUnpublishedAsync(AroniaTestHost host, string entry)
    {
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var parts = await session.Content.GetPartsAsync(Guid.Parse(entry), Ct);
        Assert.All(parts, p => Assert.Null(p.PublishedVersionId));
    }

    [Fact]
    public async Task A_direct_widening_of_an_unpublished_entrys_visibility_makes_its_approval_stale()
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var secret = await Entries.CreateAsync(initial, Entries.LandingPage("secret", "Secret", "main", home));
        (await initial.Authoring.PostJson($"entries/{secret}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.OK);
        await using var host = await initial.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });

        using var client = host.CreateAuthoringClient();
        var changeset = await CreateChangesetAsync(host, "Approved visibility");
        (await client.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = secret, ["from"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);
        Assert.Equal("approved", (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["state"]);

        // The entry isn't live, so its visibility is shared draft state: widening it directly bypasses the changeset.
        (await client.PostConfirmed($"entries/{secret}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") }))
            .Expect(HttpStatusCode.OK);

        await AssertDroppedAsync(host, changeset, approvedHash);
        Assert.True(await Database.CountEventsAsync(host, "changeset.approvalDropped") > 0);
        await AssertUnpublishedAsync(host, secret);

        // Approved again as it now is, it publishes the value the approver saw.
        var newHash = await ApproveAsync(host, changeset);
        Assert.NotEqual(approvedHash, newHash);
        var published = (await client.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = newHash }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var entry = await session.Content.GetEntryAsync(Guid.Parse(secret), Ct);
        Assert.Equal("public", entry!.Visibility);
    }

    [Fact]
    public async Task A_direct_move_of_an_unplaced_page_makes_its_approval_stale()
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var parentA = await CreatePublishedAsync(initial, "pa", "Parent A", home);
        var parentB = await CreatePublishedAsync(initial, "pb", "Parent B", home);
        var child = await Entries.CreateAsync(initial, Entries.LandingPage("child", "Child", "main", parentA));
        await using var host = await initial.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });

        using var client = host.CreateAuthoringClient();
        var changeset = await CreateChangesetAsync(host, "Approved place");
        (await client.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = child, ["from"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);
        Assert.Equal("approved", (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["state"]);

        // The page has no published placement, so moving it directly writes its shared drafted place.
        (await client.PostJson($"entries/{child}/move", new JsonObject { ["parent"] = parentB })).Expect(HttpStatusCode.OK);

        await AssertDroppedAsync(host, changeset, approvedHash);
        Assert.True(await Database.CountEventsAsync(host, "changeset.approvalDropped") > 0);
        await AssertUnpublishedAsync(host, child);

        // Approved again as it now is, it publishes under the parent the approver saw.
        var newHash = await ApproveAsync(host, changeset);
        Assert.NotEqual(approvedHash, newHash);
        var published = (await client.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = newHash }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var placement = await session.Content.GetPlacementAsync(Guid.Parse(child), Ct);
        Assert.Equal(Guid.Parse(parentB), placement!.ParentId);
    }

    [Fact]
    public async Task A_direct_publish_of_another_entry_in_an_approved_changeset_makes_it_stale_under_a_scoped_policy()
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var landing = await CreatePublishedAsync(initial, "landing", "Landing", home);
        var (_, article) = await Entries.DocsRootAsync(initial);
        await using var host = await RestartScopedAsync(initial, "article");
        using var client = host.CreateAuthoringClient();

        // The changeset changes an article (so publishes need a person's approval) and a landing page's summary.
        // A direct publish of the landing page itself isn't covered by the policy.
        var changeset = await CreateChangesetAsync(host, "Scoped publish");
        await DraftArticleAndLandingAsync(host, article, landing, changeset);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);

        var path = await EntryUrlAsync(host, landing);
        (await Cs.PatchAsync(host, landing, null, new JsonObject { ["heading"] = "Direct heading" }))
            .Expect(HttpStatusCode.OK);
        (await client.PostJson($"entries/{landing}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Direct heading", await Cs.PublishedHeadingAsync(host, path));

        // The landing page's published base version changed, so publishing the approved changeset would use base
        // content the approver never saw.
        await AssertDroppedAsync(host, changeset, approvedHash);
        var newHash = await ApproveAsync(host, changeset);
        var published = (await client.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = newHash }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
        Assert.Equal("Direct heading", await Cs.PublishedHeadingAsync(host, path));
    }

    [Theory]
    [InlineData("unpublish")]
    [InlineData("delete")]
    public async Task A_direct_unpublish_or_delete_after_approval_makes_it_stale(string action)
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var landing = await CreatePublishedAsync(initial, "landing", "Landing", home);
        var (_, article) = await Entries.DocsRootAsync(initial);
        await using var host = await RestartScopedAsync(initial, "article");
        using var client = host.CreateAuthoringClient();

        var changeset = await CreateChangesetAsync(host, "Scoped lifecycle");
        await DraftArticleAndLandingAsync(host, article, landing, changeset);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);

        (await client.PostJson($"entries/{landing}/{action}")).Expect(HttpStatusCode.OK);
        await AssertDroppedAsync(host, changeset, approvedHash);
    }

    [Fact]
    public async Task A_direct_restore_after_approval_makes_it_stale()
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var landing = await CreatePublishedAsync(initial, "landing", "Landing", home);
        var (_, article) = await Entries.DocsRootAsync(initial);
        using (var before = initial.CreateAuthoringClient())
        {
            (await before.PostJson($"entries/{landing}/delete")).Expect(HttpStatusCode.OK);
        }
        await using var host = await RestartScopedAsync(initial, "article");
        using var client = host.CreateAuthoringClient();

        var changeset = await CreateChangesetAsync(host, "Scoped restore");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = "Approved article" }, "en")).Expect(HttpStatusCode.OK);
        (await client.PostJson($"entries/{landing}/restore", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);

        (await client.PostJson($"entries/{landing}/restore")).Expect(HttpStatusCode.OK);
        await AssertDroppedAsync(host, changeset, approvedHash);
    }

    [Theory]
    [InlineData("rename")]
    [InlineData("move")]
    public async Task A_direct_parent_route_change_makes_a_child_pages_approval_stale(string action)
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var parent = await CreatePublishedAsync(initial, "parent", "Parent", home);
        var other = await CreatePublishedAsync(initial, "other", "Other", home);
        var child = await CreatePublishedLegalAsync(initial, "child", "Child", parent);
        await using var host = await RestartScopedAsync(initial, "legalPage");
        using var client = host.CreateAuthoringClient();

        var changeset = await CreateChangesetAsync(host, "Scoped child");
        (await Cs.PatchAsync(host, child, changeset, new JsonObject { ["heading"] = "Reviewed child" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);
        var beforePath = await EntryUrlAsync(host, child);

        if (action == "rename")
        {
            (await Cs.PatchAsync(host, parent, null, new JsonObject { ["slug"] = "renamed" })).Expect(HttpStatusCode.OK);
            (await client.PostJson($"entries/{parent}/publish")).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await client.PostConfirmed($"entries/{parent}/move", new JsonObject { ["parent"] = other })).Expect(HttpStatusCode.OK);
        }

        var afterPath = await EntryUrlAsync(host, child);
        Assert.NotEqual(beforePath, afterPath);
        Assert.Equal(child, await Routes.EntryAtAsync(host, afterPath));
        await AssertDroppedAsync(host, changeset, approvedHash);

        var newHash = await ApproveAsync(host, changeset);
        (await client.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = newHash })).Expect(HttpStatusCode.OK);
        Assert.Equal(child, await Routes.EntryAtAsync(host, afterPath));
        Assert.Equal("Reviewed child", await Cs.PublishedHeadingAsync(host, afterPath));
    }

    [Fact]
    public async Task A_direct_parent_visibility_change_makes_a_child_pages_approval_stale()
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var parent = await CreatePublishedAsync(initial, "parent", "Parent", home);
        var child = await CreatePublishedLegalAsync(initial, "child", "Child", parent);
        await using var host = await RestartScopedAsync(initial, "legalPage");
        using var client = host.CreateAuthoringClient();

        var changeset = await CreateChangesetAsync(host, "Scoped visibility child");
        (await Cs.PatchAsync(host, child, changeset, new JsonObject { ["heading"] = "Reviewed child" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);

        (await client.PostJson($"entries/{parent}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.OK);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.Equal("members", (await session.Content.GetEntryAsync(Guid.Parse(child), Ct))!.EffectiveVisibility);
        }
        await AssertDroppedAsync(host, changeset, approvedHash);
    }

    [Fact]
    public async Task An_unrelated_anchor_change_keeps_an_approved_changeset_and_the_relevant_one_stales_it()
    {
        await using var initial = await StartAsync();
        static JsonObject Category(string slug) => new() { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } };
        static JsonObject Product(string slug, string category) => new()
        {
            ["type"] = "product",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category },
        };
        var bikes = await Entries.CreateAndPublishAsync(initial, Category("bikes"));
        var cycles = await Entries.CreateAndPublishAsync(initial, Category("cycles"));
        var roadster = await Entries.CreateAndPublishAsync(initial, Product("roadster", bikes));
        await Entries.CreateAndPublishAsync(initial, Product("tourer", cycles));
        await using var host = await RestartScopedAsync(initial, "product");
        using var client = host.CreateAuthoringClient();

        var changeset = await CreateChangesetAsync(host, "Scoped product");
        (await Cs.PatchAsync(host, roadster, changeset, new JsonObject { ["name"] = "Roadster reviewed" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var approvedHash = await ApproveAsync(host, changeset);

        // Another product's anchor moving does not change this product's route or publish outcome.
        (await Cs.PatchAsync(host, cycles, null, new JsonObject { ["slug"] = "cycles-old" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"entries/{cycles}/publish")).Expect(HttpStatusCode.OK);
        var unchanged = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("approved", (string?)unchanged["state"]);
        Assert.Equal(approvedHash, (string?)unchanged["contentHash"]);
        Assert.True((bool)unchanged["review"]!["approved"]!);

        // Moving the product's own category changes its published path and makes the approval stale.
        (await Cs.PatchAsync(host, bikes, null, new JsonObject { ["slug"] = "bikes-old" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"entries/{bikes}/publish")).Expect(HttpStatusCode.OK);
        await AssertDroppedAsync(host, changeset, approvedHash);
        Assert.Equal(roadster, await Routes.EntryAtAsync(host, "/products/bikes-old/roadster"));
    }

    [Fact]
    public async Task Publishing_one_changeset_stales_another_approved_changeset_holding_the_same_entry()
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var landing = await CreatePublishedAsync(initial, "landing", "Landing", home);
        await using var host = await initial.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        using var client = host.CreateAuthoringClient();
        var path = await EntryUrlAsync(host, landing);

        var a = await CreateChangesetAsync(host, "Heading A");
        (await Cs.PatchAsync(host, landing, a, new JsonObject { ["heading"] = "A heading" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{a}/request-review")).Expect(HttpStatusCode.OK);
        var hashA = await ApproveAsync(host, a);
        var b = await CreateChangesetAsync(host, "Summary B");
        (await Cs.PatchAsync(host, landing, b, new JsonObject { ["summary"] = "B summary" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{b}/request-review")).Expect(HttpStatusCode.OK);
        var hashB = await ApproveAsync(host, b);

        (await client.PostJson($"changesets/{a}/publish", new JsonObject { ["contentHash"] = hashA })).Expect(HttpStatusCode.OK);
        // A changed the entry's published base version, so B's approval no longer matches what it would publish.
        await AssertDroppedAsync(host, b, hashB);

        var newHash = await ApproveAsync(host, b);
        (await client.PostJson($"changesets/{b}/publish", new JsonObject { ["contentHash"] = newHash })).Expect(HttpStatusCode.OK);
        var resolved = (await host.Query.GetJson("sites/main/resolve?path=" + Uri.EscapeDataString(path))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("A heading", (string?)resolved["entry"]!["fields"]!["heading"]);
        Assert.Equal("B summary", (string?)resolved["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task Overlapping_scheduled_changesets_fail_the_second_when_the_first_publishes()
    {
        await using var initial = await StartAsync();
        var home = await CreatePublishedAsync(initial, "home", "Home");
        var landing = await CreatePublishedAsync(initial, "landing", "Landing", home);
        await using var host = await initial.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        using var client = host.CreateAuthoringClient();
        var path = await EntryUrlAsync(host, landing);

        var a = await CreateChangesetAsync(host, "Scheduled heading");
        (await Cs.PatchAsync(host, landing, a, new JsonObject { ["heading"] = "Scheduled A" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{a}/request-review")).Expect(HttpStatusCode.OK);
        var hashA = await ApproveAsync(host, a);
        (await client.PostJson($"changesets/{a}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O"), ["contentHash"] = hashA }))
            .Expect(HttpStatusCode.OK);
        var b = await CreateChangesetAsync(host, "Scheduled summary");
        (await Cs.PatchAsync(host, landing, b, new JsonObject { ["summary"] = "Scheduled B" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{b}/request-review")).Expect(HttpStatusCode.OK);
        var hashB = await ApproveAsync(host, b);
        (await client.PostJson($"changesets/{b}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(2).ToString("O"), ["contentHash"] = hashB }))
            .Expect(HttpStatusCode.OK);

        var scheduler = host.Services.GetRequiredService<DueWorkPublisher>();
        host.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        Assert.True(await scheduler.RunDueAsync(Ct) > 0);
        var viewB = (await host.Authoring.GetJson($"changesets/{b}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("scheduled", (string?)viewB["state"]);
        Assert.NotEqual(hashB, (string?)viewB["contentHash"]);
        Assert.True((bool)viewB["review"]!["approvalStale"]!);

        // A's publish changed the base version B's approval was bound to: B fails when due instead of rebasing under its
        // old approval. Unscheeduling, reapproving as it now is and republishing publishes both edits.
        host.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        Assert.True(await scheduler.RunDueAsync(Ct) > 0);
        var failed = (await host.Authoring.GetJson($"changesets/{b}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("failed", (string?)failed["state"]);
        Assert.Equal("conflict", (string?)failed["failure"]!["code"]);
        Assert.Equal("approvalStale", (string?)failed["failure"]!["reason"]);

        (await client.PostJson($"changesets/{b}/unschedule")).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{b}/request-review")).Expect(HttpStatusCode.OK);
        var newHash = await ApproveAsync(host, b);
        (await client.PostJson($"changesets/{b}/publish", new JsonObject { ["contentHash"] = newHash })).Expect(HttpStatusCode.OK);
        var resolved = (await host.Query.GetJson("sites/main/resolve?path=" + Uri.EscapeDataString(path))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Scheduled A", (string?)resolved["entry"]!["fields"]!["heading"]);
        Assert.Equal("Scheduled B", (string?)resolved["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task The_approved_changeset_existence_check_tracks_whether_any_changeset_is_approved()
    {
        await using var host = await StartAsync();
        await using (var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.False(await read.Content.AnyApprovedChangesetAsync(Ct));
        }
        var changeset = await CreateChangesetAsync(host, "Approved existence");
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        await ApproveAsync(host, changeset);
        await using (var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.True(await read.Content.AnyApprovedChangesetAsync(Ct));
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        await using (var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.False(await read.Content.AnyApprovedChangesetAsync(Ct));
        }
    }

    [Fact]
    public async Task A_shared_draft_create_waits_for_an_approved_publish_and_both_complete()
    {
        await using var host = await StartAsync();
        var home = await CreatePublishedAsync(host, "home", "Home");
        var parent = await CreatePublishedAsync(host, "parent", "Parent", home);
        var sibling = await Entries.CreateAsync(host, Entries.LandingPage("sibling", "Sibling", "main", parent));
        using var client = host.CreateAuthoringClient();

        // Force two unplaced siblings to share a key, so a create beside them takes their entry locks to re-key them.
        var other = await Entries.CreateAsync(host, Entries.LandingPage("other", "Other", "main", parent));
        foreach (var id in new[] { sibling, other })
        {
            await Database.ExecuteAsync(host, TestDb.Either(
                "UPDATE aronia.draft_places SET sort_key = 'a' WHERE entry_id = $1::uuid",
                "UPDATE draft_places SET sort_key = 'a' WHERE entry_id = $1"), Guid.Parse(id));
        }
        var changeset = await CreateChangesetAsync(host, "Approved sibling");
        (await Cs.PatchAsync(host, sibling, changeset, new JsonObject { ["summary"] = "Reviewed sibling" })).Expect(HttpStatusCode.OK);
        (await client.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        await ApproveAsync(host, changeset);

        var create = client.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage",
            ["site"] = "main",
            ["parent"] = parent,
            ["after"] = other,
            ["fields"] = new JsonObject { ["slug"] = "created", ["heading"] = "Created", ["publishedOn"] = "2027-03-01" },
        });
        var publish = client.PostJson($"changesets/{changeset}/publish");
        var results = await Task.WhenAll(create, publish);
        Assert.Equal(HttpStatusCode.Created, results[0].Status);
        Assert.True(results[1].Status is HttpStatusCode.OK or HttpStatusCode.Conflict, $"publish answered {(int)results[1].Status}: {results[1].Json.ToJsonString()}");
    }
}
