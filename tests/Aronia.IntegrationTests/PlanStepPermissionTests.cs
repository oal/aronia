using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Sets every live author's own visibility to members-only, as a migration's plan step.</summary>
public sealed class MakeAuthorsMembersOnlyMigration() : ContentMigration("2027-03-make-author-members-only")
{
    internal override async ValueTask<(IReadOnlyList<PlanStep> Steps, IReadOnlyList<PlanSkipped> Skipped)> PlanAsync(OperationContext ctx, CancellationToken ct)
    {
        var ids = await ctx.Content.GetEntryIdsAsync("author", EntryScope.Live, null, 500, ct).ConfigureAwait(false);
        return ([.. ids.Select(id => new PlanStep { Set = JsonValue.Create(id.ToString()), Visibility = ["members"] })], []);
    }
}

/// <summary>Deletes every author, as a migration's plan step.</summary>
public sealed class DeleteAuthorsMigration() : ContentMigration("2027-03-delete-authors")
{
    internal override async ValueTask<(IReadOnlyList<PlanStep> Steps, IReadOnlyList<PlanSkipped> Skipped)> PlanAsync(OperationContext ctx, CancellationToken ct)
    {
        var ids = await ctx.Content.GetEntryIdsAsync("author", EntryScope.Active, null, 500, ct).ConfigureAwait(false);
        return ([.. ids.Select(id => new PlanStep { Delete = JsonValue.Create(id.ToString()) })], []);
    }
}

/// <summary>Creates an author with its original publish time, as a migration's plan step.</summary>
public sealed class ImportAuthorMigration() : ContentMigration("2027-03-import-author")
{
    internal override ValueTask<(IReadOnlyList<PlanStep> Steps, IReadOnlyList<PlanSkipped> Skipped)> PlanAsync(OperationContext ctx, CancellationToken ct) =>
        ValueTask.FromResult<(IReadOnlyList<PlanStep>, IReadOnlyList<PlanSkipped>)>(([
            new PlanStep
            {
                Create = "author",
                PublishedAt = new DateTimeOffset(2019, 5, 14, 8, 0, 0, TimeSpan.Zero),
                Fields = new JsonObject { ["name"] = "Imported" },
            },
        ], []));
}

/// <summary>
/// Steps of plans, content migrations and sync are operations of their own
/// (docs/spec/09-security.md#grant-limits-m21): an actor without limited grants still needs each step operation's scopes
/// and permissions, and a permission it lacks isn't skipped anywhere (publishing a recorded delete included).
/// </summary>
public sealed class PlanStepPermissionTests
{
    private const string Author = "author@example.com";
    private const string Publisher = "publisher@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Author}:Roles:0"] = "author",
            [$"Aronia:Access:Grants:{Publisher}:Roles:0"] = "publisherNoDelete",
            ["Aronia:Access:Roles:publisherNoDelete:0"] = "content.read",
            ["Aronia:Access:Roles:publisherNoDelete:1"] = "content.write",
            ["Aronia:Access:Roles:publisherNoDelete:2"] = "content.publish",
            ["Aronia:Access:Roles:publisherNoDelete:3"] = "content.visibility",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>()
            .AddContentMigration<MakeAuthorsMembersOnlyMigration>().AddContentMigration<DeleteAuthorsMigration>().AddContentMigration<ImportAuthorMigration>(),
            configuration: configuration);
    }

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user, params string[] scopes) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, scopes, Ct));

    private sealed record Site(string Home, string Blog, string Post, string About);

    private static async Task<Site> SiteAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var blog = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("blog", site: "main", parent: home));
        var post = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("first", site: "main", parent: blog));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", site: "main", parent: home));
        return new Site(home, blog, post, about);
    }

    private static JsonObject Plan(string step, bool publish = false) => new()
    {
        ["version"] = 1,
        ["namespace"] = "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b31",
        ["changeset"] = new JsonObject { ["title"] = "Plan" },
        ["steps"] = JsonNode.Parse("[" + step + "]"),
        ["publish"] = publish,
    };

    private static JsonObject Refused(Reply reply, string reason) => reply.Problem(HttpStatusCode.Forbidden, "refused", reason);

    private static Task<Reply> ApplyAsync(HttpClient client, string step, bool publish = false) =>
        client.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(step, publish) });

    private static async Task<string?> StatusAsync(AroniaTestHost host, string entry) =>
        (string?)(await host.Authoring.GetJson($"entries/{entry}")).Expect(HttpStatusCode.OK).Json["sys"]!["status"];

    [Fact]
    public async Task Plan_steps_check_the_step_operations_scopes_and_permissions_without_limited_grants()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        var delete = $$"""{ "delete": "{{site.About}}" }""";
        var unpublish = $$"""{ "unpublish": "{{site.Post}}" }""";
        var move = $$"""{ "move": "{{site.Post}}", "parent": "{{site.About}}" }""";

        // A write-only author's token lacks the scopes the delete, unpublish and move operations ask for.
        using var writeOnly = await ClientAsync(host, Author, "content:read", "content:write");
        Refused(await ApplyAsync(writeOnly, delete), "missingScope");
        Refused(await ApplyAsync(writeOnly, unpublish), "missingScope");
        Refused(await ApplyAsync(writeOnly, move), "missingScope");

        // With the scopes on the token, the author's role still lacks the permissions those operations need.
        using var scoped = await ClientAsync(host, Author, "content:read", "content:write", "content:publish", "content:delete");
        Refused(await ApplyAsync(scoped, delete), "missingPermission");
        Refused(await ApplyAsync(scoped, unpublish), "missingPermission");
        Refused(await ApplyAsync(scoped, move), "missingPermission");

        // An editor without content.delete can publish, but deleted through a publishing plan before: refused at the step.
        using var publisher = await ClientAsync(host, Publisher, "content:read", "content:write", "content:publish");
        Refused(await ApplyAsync(publisher, delete, publish: true), "missingScope");
        using var publisherWithDeleteScope = await ClientAsync(host, Publisher, "content:read", "content:write", "content:publish", "content:delete");
        Refused(await ApplyAsync(publisherWithDeleteScope, delete, publish: true), "missingPermission");

        // Nothing the refused plans named was changed.
        Assert.Equal("published", await StatusAsync(host, site.About));
        Assert.Equal("published", await StatusAsync(host, site.Post));
        Assert.Equal(site.Blog, (string?)(await host.Authoring.GetJson($"entries/{site.Post}")).Expect(HttpStatusCode.OK).Json["sys"]!["parent"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
    }

    [Fact]
    public async Task Publishing_a_recorded_delete_needs_content_delete_without_limited_grants()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        var changeset = await Cs.CreateAsync(host, "Delete");
        (await host.Authoring.PostJson($"entries/{site.About}/delete", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        // The publisher has content.publish and even the content:delete scope, but its role never gives content.delete.
        using var publisher = await ClientAsync(host, Publisher, "content:read", "content:write", "content:publish", "content:delete");
        var problem = Refused(await publisher.PostJson($"changesets/{changeset}/publish"), "missingPermission");
        var named = problem["errors"]?.AsArray().Select(e => (string?)e!["entry"]).ToHashSet() ?? [];
        Assert.Contains(site.About, named);
        // A permission the actor lacks everywhere is named as missing, not as a grant limit.
        Assert.Contains("doesn't have", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains("content.delete", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain("limits leave it out", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains("role", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Contains("token", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("grants cover", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Equal("published", await StatusAsync(host, site.About));
    }

    [Fact]
    public async Task Plan_publish_and_publishedAt_steps_check_their_permissions_without_limited_grants()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);

        // A plan create with publishedAt needs content.backdate; the author lacks it (a migration's publishedAt step too).
        using var scopedAuthor = await ClientAsync(host, Author, "content:read", "content:write", "content:publish");
        var published = $$"""{ "create": "author", "key": "imported", "publishedAt": "2019-05-14T08:00:00Z", "fields": { "name": "Imported" } }""";
        Refused(await ApplyAsync(scopedAuthor, published), "missingPermission");
        Refused(await scopedAuthor.PostJson("migrations/2027-03-import-author/run", new JsonObject()), "missingPermission");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));

        // A plan that publishes needs content.publish beyond its content.write write permission.
        using var writer = await ClientAsync(host, Author, "content:read", "content:write");
        var set = $$"""{ "set": "{{site.Post}}", "fields": { "heading": "Plan edit" } }""";
        Refused(await ApplyAsync(writer, set, publish: true), "missingPermission");

        // The publish step itself asks for content:publish's scope: an actor whose permission has it but whose token lacks the scope
        // reaches the step and is refused there.
        var access = host.Services.GetRequiredService<AccessOptions>();
        var noPublishScope = Actor.ForUser(Author, access, ["content:read", "content:write"]) with
        {
            Permissions = ["content.read", "content.write", "content.publish"],
        };
        var operation = host.Executor.Catalog.Find("plans.apply")!;
        var input = host.Executor.BindInput(operation, new JsonObject { ["plan"] = Plan(set, publish: true) });
        var refusal = await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(operation, input, new ExecutionOptions(noPublishScope), Ct));
        Assert.Equal("refused", refusal.Problem.Code.WireName());
        Assert.Equal("missingScope", refusal.Problem.Reason);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
    }

    [Fact]
    public async Task Sync_finish_publish_step_checks_the_publish_operations_scope()
    {
        await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var changes = await source.ExecuteAsync(new GetSyncChanges { Entries = kari });
        var entry = changes.Items.Single().Entry;
        await using var target = await StartAsync();
        var access = target.Services.GetRequiredService<AccessOptions>();
        // The actor has content.publish as a permission, but its token scopes don't carry content:publish.
        var noPublishScope = Actor.ForUser(Author, access, ["content:read", "content:write"]) with
        {
            Permissions = ["content.read", "content.write", "content.publish"],
        };
        await target.Executor.ExecuteAsync(new SyncPush { Changes = changes, Reset = true }, new ExecutionOptions(noPublishScope), Ct);
        var refusal = await Assert.ThrowsAsync<ProblemException>(() =>
            target.Executor.ExecuteAsync(new SyncPush { Changes = changes with { Items = [] }, Reset = true, Finish = true }, new ExecutionOptions(noPublishScope), Ct));
        Assert.Equal("refused", refusal.Problem.Code.WireName());
        Assert.Equal("missingScope", refusal.Problem.Reason);
        (await target.Query.GetJson($"entries/{entry}?site=docs")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Fact]
    public async Task A_content_write_only_actor_gets_type_and_key_but_no_title_on_dry_run_real_call_and_replay()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:writerOnly:0"] = "content.write",
        });
        var created = await host.ExecuteAsync(new CreateToken { Kind = "service", Name = "Writer", Roles = ["writerOnly"], Scopes = ["content:write"] });
        using var writer = host.CreateAuthoringClient(created.Secret!);
        var body = new JsonObject { ["plan"] = Plan("""{ "create": "author", "key": "kari", "fields": { "name": "Kari" } }""") };
        var dry = (await writer.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        var real = (await writer.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Idempotency-Key", "write-only-plan"))).Expect(HttpStatusCode.OK).Json;
        var replay = (await writer.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Idempotency-Key", "write-only-plan"))).Expect(HttpStatusCode.OK).Json;
        foreach (var result in new[] { dry, real, replay })
        {
            var step = Assert.Single(result["steps"]!.AsArray())!;
            Assert.Equal(("author", "kari", (string?)null), ((string?)step["type"], (string?)step["key"], (string?)step["title"]));
            Assert.True(step.AsObject().ContainsKey("title"));
        }
    }

    [Fact]
    public async Task A_site_limited_actors_step_on_another_site_is_not_found_with_no_title_in_the_problem()
    {
        const string limited = "limited-writer@example.com";
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:siteWriter:0"] = "content.read",
            ["Aronia:Access:Roles:siteWriter:1"] = "content.write",
            ["Aronia:Access:Grants:siteWriter:Roles:0"] = "siteWriter",
            ["Aronia:Access:Grants:siteWriter:User"] = limited,
            ["Aronia:Access:Grants:siteWriter:Site"] = "main",
        });
        var docs = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Docs secret title", site: "docs"));
        using var client = await ClientAsync(host, limited, "content:read", "content:write");
        var body = new JsonObject { ["plan"] = Plan($$"""{ "set": "{{docs}}", "fields": { "heading": "Changed" } }""") };
        foreach (var path in new[] { "plans/apply?dryRun=true", "plans/apply" })
        {
            var problem = (await client.PostJson(path, body.DeepClone())).Problem(HttpStatusCode.NotFound, "not_found", "entry");
            Assert.DoesNotContain("Docs secret title", problem.ToJsonString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Migration_steps_check_the_step_operations_permissions_without_limited_grants()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));

        // A migration's set is content.write, and its visibility step needs content.visibility: the author's role lacks it.
        using var writeOnly = await ClientAsync(host, Author, "content:read", "content:write");
        Refused(await writeOnly.PostJson("migrations/2027-03-make-author-members-only/run", new JsonObject()), "missingPermission");
        // Its delete step needs content:delete (scope first, then the permission): a write-only token lacks the scope.
        Refused(await writeOnly.PostJson("migrations/2027-03-delete-authors/run", new JsonObject()), "missingScope");
        using var withDeleteScope = await ClientAsync(host, Author, "content:read", "content:write", "content:delete");
        Refused(await withDeleteScope.PostJson("migrations/2027-03-delete-authors/run", new JsonObject()), "missingPermission");

        // The author is still published and public, and no migration changeset was written.
        Assert.Equal("published", await StatusAsync(host, author));
        (await host.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE kind = 'migration'"));
    }

    [Fact]
    public async Task Sync_push_steps_check_the_step_operations_permissions_without_limited_grants()
    {
        await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var changes = await source.ExecuteAsync(new GetSyncChanges { Entries = kari });
        await using var target = await StartAsync();
        await target.ExecuteAsync(new SyncPush { Changes = changes, Reset = true });
        await target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [] }, Finish = true, Reset = true });
        (await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK);

        (await source.Authoring.PostJson($"entries/{kari}/delete")).Expect(HttpStatusCode.OK);
        var deleted = await source.ExecuteAsync(new GetSyncChanges { Entries = kari });
        Assert.False(deleted.Items.Single().Live);
        var access = target.Services.GetRequiredService<AccessOptions>();

        // sync.push is content.write; its delete step is entries.delete, which needs content:delete.
        var writeOnly = Actor.ForUser(Author, access, ["content:read", "content:write"]);
        var refused = await Assert.ThrowsAsync<ProblemException>(() =>
            target.Executor.ExecuteAsync(new SyncPush { Changes = deleted, Reset = true }, new ExecutionOptions(writeOnly), Ct));
        Assert.Equal("refused", refused.Problem.Code.WireName());
        Assert.Equal("missingScope", refused.Problem.Reason);

        var withDeleteScope = Actor.ForUser(Author, access, ["content:read", "content:write", "content:delete"]);
        refused = await Assert.ThrowsAsync<ProblemException>(() =>
            target.Executor.ExecuteAsync(new SyncPush { Changes = deleted, Reset = true }, new ExecutionOptions(withDeleteScope), Ct));
        Assert.Equal("refused", refused.Problem.Code.WireName());
        Assert.Equal("missingPermission", refused.Problem.Reason);

        (await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Sync_pull_steps_check_the_step_operations_permissions_without_limited_grants()
    {
        await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);
        var sourceToken = (await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
        await using var target = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
            ["Aronia:Sync:Sources:prod:Token"] = sourceToken,
        });

        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        await WaitForFeedAsync(source, kari, live: true);
        for (var more = true; more;)
        {
            var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
            more = (bool?)step["more"] == true;
        }
        (await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK);

        (await source.Authoring.PostJson($"entries/{kari}/delete")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, kari, live: false, since: await CursorAsync(target));

        // The pull's actor has content.publish (sync.pull's outer permission) but no content.delete for the delete step.
        using var publisher = await ClientAsync(target, Publisher, "content:read", "content:write", "content:publish");
        Refused(await publisher.PostJson("sync/pull", new JsonObject { ["source"] = "prod" }), "missingScope");
        using var publisherWithDeleteScope = await ClientAsync(target, Publisher, "content:read", "content:write", "content:publish", "content:delete");
        Refused(await publisherWithDeleteScope.PostJson("sync/pull", new JsonObject { ["source"] = "prod" }), "missingPermission");

        (await target.Query.GetJson($"entries/{kari}?site=docs")).Expect(HttpStatusCode.OK);
    }

    private static async Task<string?> CursorAsync(AroniaTestHost target) =>
        (string?)(await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().FirstOrDefault()?["cursor"];

    private static async Task WaitForFeedAsync(AroniaTestHost source, string entry, bool live, string? since = null)
    {
        var id = Guid.Parse(entry);
        await source.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!(await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since })).Items.Any(i => i.Entry == id && i.Live == live))
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the change");
            await Task.Delay(50, Ct);
        }
    }
}
