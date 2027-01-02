using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.EntityFrameworkCore;
using Aronia.IntegrationTests.EntityFramework;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Query;
using Aronia.Search;
using Aronia.Search.Vector;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// The fixes from M20-A's verification, made in M20-B (docs/spec/09-security.md, "Verification fixes (M20-B)"): each
/// test failed before its fix.
/// </summary>
public sealed class M20AFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The EF Core bridge compared a document's visibility with the reader's names as one value, so a combined
    /// visibility (<c>members|staff</c>, <c>members&amp;staff</c>) was left out for every reader but a preview. It admits
    /// them with <c>visibility_admits</c> now, as the Query API does, after the fallback chain too.
    /// </summary>
    [Fact]
    public async Task The_ef_core_bridge_admits_combined_visibilities_as_the_query_api_does()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "The EF Core bridge reads Postgres.");
        await using var host = await SampleContent.StartAsync();
        await using var db = new ReadOnlyDb(EntityFrameworkTestOptions.For<ReadOnlyDb>(host));
        var either = SampleContent.Id("older");
        var both = SampleContent.Id("ridge-run");
        await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET visibility = 'members|staff' WHERE entry_id = '{either}'");
        await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET visibility = 'members&staff' WHERE entry_id = '{both}'");

        foreach (var locale in new[] { "en", "nb" })
        {
            async Task<List<Guid>> Read(Reader? reader) =>
                [.. (await db.Published<Example.Model.Article>(Example.Model.MainSite.Definition, locale, reader).Select(d => d.Id).ToListAsync(Ct)).Select(r => r.Id)];
            var anonymous = await Read(null);
            Assert.DoesNotContain(either, anonymous);
            Assert.DoesNotContain(both, anonymous);
            var member = await Read(Reader.WithGroups(["members"]));
            Assert.Contains(either, member);
            Assert.DoesNotContain(both, member);
            var staffMember = await Read(Reader.WithGroups(["members", "staff"]));
            Assert.Contains(either, staffMember);
            Assert.Contains(both, staffMember);
            Assert.Equal(anonymous.Count + 2, staffMember.Count);
            Assert.Equal(staffMember.Order(), (await Read(Reader.Preview)).Order());
        }
    }

    /// <summary>
    /// A visibility group's rename rewrote every stored visibility but the vector index's, so a member's semantic search
    /// kept missing what the group's members may read (its chunks still named the old group) until the entry was
    /// indexed again. The rename rewrites the vector chunks too.
    /// </summary>
    [Fact]
    public async Task A_group_rename_rewrites_the_vector_chunks_visibility()
    {
        var provider = new ConceptEmbeddings(32);
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddVectorSearch(o =>
            {
                o.Model = "concepts-v1";
                o.Dimensions = 32;
                o.MaxRequestsPerMinute = 0;
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        }, server: await AroniaPostgres.GetVectorAsync());
        var (author, root) = await Entries.DocsRootAsync(host);
        var body = Entries.Article("cars", "A family choice", author, parent: root, extra: new JsonObject { ["summary"] = "Picking a car for five." });
        body["visibility"] = new JsonArray("members");
        var cars = await Entries.CreateAndPublishAsync(host, body);
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", cars) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the article is indexed");
            await host.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct);
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            await Task.Delay(50, Ct);
        }

        // As stored before the group was renamed from subscribers to members.
        foreach (var table in new[] { "entries", "published_documents", "search_documents", "vector_chunks" })
        {
            var column = table == "entries" ? "effective_visibility" : "visibility";
            await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET {column} = 'subscribers' WHERE {(table == "entries" ? "id" : "entry_id")} = $1::uuid", cars);
        }
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET visibility = 'subscribers' WHERE id = $1::uuid", cars);
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
        {
            var group = (JsonObject)m["visibilityGroups"]!.AsArray().Single(g => (string?)g!["key"] == "members")!;
            group["key"] = "subscribers";
            group.Remove("renamedFrom");
        });
        await SchemaPlanTests.ApplyAsync(host);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE visibility = 'subscribers'"));

        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var found = (await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic", r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "members");
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(cars, found["items"]!.AsArray().Select(i => (string)i!["id"]!));

        // The migration that narrows pages stored too wide corrects the chunks as well.
        foreach (var table in new[] { "entries", "published_documents", "search_documents", "vector_chunks" })
        {
            await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET {(table == "entries" ? "effective_visibility" : "visibility")} = 'public' WHERE {(table == "entries" ? "id" : "entry_id")} = $1::uuid", cars);
        }
        await Database.ExecuteAsync(host, "SET search_path TO aronia; " + Postgres.Migrator.Migrations.Single(m => m.Name.EndsWith("_live_page_visibility", StringComparison.Ordinal)).Sql);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid AND visibility <> 'members'", cars));
    }

    /// <summary>
    /// Environment sync left visibility behind: its items carried values, parent and liveness, so a members-only page
    /// pulled into another environment came over public, and a later visibility change on the source never came at all
    /// (<c>entry.visibilityChanged</c> wasn't in the feed). Items carry the entry's own visibility now (in the three-way
    /// hash when it isn't public), and the target sets it in the sync changeset, as <c>entries.setVisibility</c> does:
    /// widening needs the pull's confirm token.
    /// </summary>
    [Fact]
    public async Task Sync_carries_an_entrys_own_visibility_and_its_changes()
    {
        await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);
        var (author, root) = await Entries.DocsRootAsync(source);
        var narrowed = await Entries.CreateAndPublishAsync(source, Entries.Article("later", "Later", author, parent: root));
        (await source.Authoring.PostJson($"entries/{narrowed}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        var body = Entries.Article("born", "Born members-only", author, parent: root);
        body["visibility"] = new JsonArray("staff");
        var born = await Entries.CreateAndPublishAsync(source, body);
        await WaitForFeedAsync(source, items => items.Any(i => i.Entry == Guid.Parse(narrowed) && i.Visibility is not null) && items.Any(i => i.Entry == Guid.Parse(born)));

        var token = (await source.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
        await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(), ["Aronia:Sync:Sources:prod:Token"] = token });
        await PullAsync(target);
        (await target.Query.GetJson($"entries/{narrowed}?site=docs")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        (await target.Query.GetJson($"entries/{born}?site=docs")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        Assert.Equal("members", await Database.ScalarTextAsync(target, "SELECT visibility FROM aronia.entries WHERE id = $1::uuid", narrowed));
        Assert.Equal("staff", await Database.ScalarTextAsync(target, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", born));
        (await target.Query.GetJson($"entries/{root}?site=docs")).Expect(HttpStatusCode.OK);

        // Made public again on the source: the change comes over, confirmed (it lets more readers read it).
        var cursor = (string?)(await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().FirstOrDefault()?["cursor"];
        (await source.Authoring.PostConfirmed($"entries/{narrowed}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") })).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => items.Any(i => i.Entry == Guid.Parse(narrowed) && i.Visibility is null), cursor);
        (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        await PullAsync(target, confirmed: true);
        (await target.Query.GetJson($"entries/{narrowed}?site=docs")).Expect(HttpStatusCode.OK);
        Assert.Equal("public", await Database.ScalarTextAsync(target, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", narrowed));
        Assert.Equal("upToDate", (string?)(await PullAsync(target))[^1]["step"]);
    }

    /// <summary>
    /// Plans (and so seeds, imports and sync, which apply as plans) had no way to say an entry's visibility. A create or
    /// set step takes one now, set in the plan's changeset as entries.setVisibility sets it.
    /// </summary>
    [Fact]
    public async Task A_plan_step_sets_an_entrys_own_visibility()
    {
        await using var host = await Hosts.StartAsync();
        var ns = Guid.NewGuid();
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{ns}}", "changeset": { "title": "Members" }, "publish": true,
              "steps": [
                { "create": "landingPage", "key": "home", "site": "main", "fields": { "slug": "home", "heading": "Home", "publishedOn": "2027-03-01" } },
                { "create": "landingPage", "key": "club", "site": "main", "parent": { "$key": "home" }, "visibility": ["members"],
                  "fields": { "slug": "club", "heading": "Club", "publishedOn": "2027-03-01" } }
              ]
            }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        var club = Plans.DeterministicId.Create(ns, "club").ToString();
        (await host.Query.GetJson($"entries/{club}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");

        // A set step widens it, confirmed; visibility on another kind of step is refused.
        var widen = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "publish": true, "steps": [ { "set": { "$key": "club" }, "visibility": ["public"] } ] }""")!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = widen.DeepClone() })).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        (await host.Authoring.PostConfirmed("plans/apply", new JsonObject { ["plan"] = widen })).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"entries/{club}?site=main")).Expect(HttpStatusCode.OK);
        var bad = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "move": { "$key": "club" }, "visibility": ["members"] } ] }""")!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = bad })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // It needs content.visibility, as entries.setVisibility does: an author can apply the plan without it only.
        var author = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Writer", ["roles"] = new JsonArray("author"), ["scopes"] = new JsonArray("content:read", "content:write"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var writer = host.CreateAuthoringClient(author);
        var narrow = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "set": { "$key": "club" }, "visibility": ["members"] } ] }""")!;
        (await writer.PostJson("plans/apply", new JsonObject { ["plan"] = narrow })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var plain = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{ns}}", "steps": [ { "set": { "$key": "club" }, "fields": { "heading": "Club house" } } ] }""")!;
        (await writer.PostJson("plans/apply", new JsonObject { ["plan"] = plain })).Expect(HttpStatusCode.OK);
    }

    private static async Task<List<JsonObject>> PullAsync(AroniaTestHost target, bool confirmed = false)
    {
        var steps = new List<JsonObject>();
        for (var i = 0; i < 50; i++)
        {
            var input = new JsonObject { ["source"] = "prod" };
            var step = (confirmed ? await target.Authoring.PostConfirmed("sync/pull", input) : await target.Authoring.PostJson("sync/pull", input)).Expect(HttpStatusCode.OK).Json;
            steps.Add(step);
            if ((bool?)step["more"] != true)
            {
                return steps;
            }
        }
        throw new InvalidOperationException("sync.pull didn't finish");
    }

    private static async Task WaitForFeedAsync(AroniaTestHost source, Func<IReadOnlyList<Sync.SyncItem>, bool> shows, string? since = null)
    {
        await source.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!shows((await source.ExecuteAsync(new Sync.GetSyncChanges { Limit = 500, Since = since })).Items))
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the change");
            await Task.Delay(50, Ct);
        }
    }
}
