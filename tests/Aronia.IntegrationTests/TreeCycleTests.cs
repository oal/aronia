using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Moves that would put a page under its own descendant as a changeset has the tree are refused (<c>treeCycle</c>, #211), as
/// they are outside one: the walk up from the new parent follows the changeset's own moves first. A loop can still form
/// across layers (a changeset's move, then a publish under the moved page): publishing the changeset is refused, and every
/// read of the changeset's tree, a preview of it and its pages answers, each page at most once.
/// </summary>
public sealed class TreeCycleTests
{
    [Fact]
    public async Task A_move_under_a_page_the_changeset_already_put_below_it_is_refused()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        var c = await Routes.PageAsync(host, "c", root);
        var c1 = await Routes.PageAsync(host, "c1", c);
        var cs = await Cs.CreateAsync(host);

        (await Routes.MoveAsync(host, a, new JsonObject { ["parent"] = b, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        // b under a: a is under b in the changeset.
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = a, ["changeset"] = cs })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        // Through a published page: c under a there, then b under c1, which is under c (published), under a, under b.
        (await Routes.MoveAsync(host, c, new JsonObject { ["parent"] = a, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = c1, ["changeset"] = cs })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        // The dry run says the same.
        (await host.Authoring.PostJson($"entries/{b}/move?dryRun=true", new JsonObject { ["parent"] = c1, ["changeset"] = cs }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");

        // Moving a page back out of the way first lets the other move in.
        (await Routes.MoveAsync(host, a, new JsonObject { ["parent"] = root, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, c, new JsonObject { ["parent"] = root, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = c1, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        // Another changeset's moves aren't this one's: a under b there is no loop.
        var other = await Cs.CreateAsync(host, "Other");
        (await Routes.MoveAsync(host, c, new JsonObject { ["parent"] = b, ["changeset"] = other })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(b, await Routes.EntryAtAsync(host, "/c/c1/b"));
    }

    [Fact]
    public async Task Two_moves_at_once_that_would_close_a_loop_in_one_changeset_dont_both_succeed()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        var cs = await Cs.CreateAsync(host);

        Task<Reply> Move(string page, string parent) => host.Authoring.PostJson($"entries/{page}/move",
            new JsonObject { ["parent"] = parent, ["changeset"] = cs }, r => r.Headers.Add("Idempotency-Key", $"move-{page}"));

        Task<Reply> first, second;
        await using (var blocker = new NpgsqlConnection(host.ConnectionString))
        {
            await blocker.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await using (var command = new NpgsqlCommand("LOCK TABLE aronia.idempotency_keys IN SHARE MODE", blocker, transaction))
            {
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            // The first stops where it stores its answer, the last thing before its commit; the second waits for its lock.
            first = Move(a, b);
            await WaitingAsync(host, 1);
            second = Move(b, a);
            await WaitingAsync(host, 2);
            Assert.True(await TestDb.WaitsForLockAsync(host), "the second move waits for the first one's lock");
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        (await first).Expect(HttpStatusCode.OK);
        (await second).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(a, await Routes.EntryAtAsync(host, "/b/a"));
    }

    [Fact]
    public async Task A_loop_made_across_layers_is_refused_when_the_changeset_publishes_and_every_read_of_it_answers()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var c = await Routes.PageAsync(host, "c", root);
        var d = await Routes.PageAsync(host, "d", root);
        var c1 = await Routes.PageAsync(host, "c1", c);
        var cs = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, c, new JsonObject { ["parent"] = d, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        // Published after the changeset's move, as other changes made after a changeset's are: the changeset can't publish as it stands.
        (await Routes.MoveAsync(host, d, new JsonObject { ["parent"] = c })).Expect(HttpStatusCode.OK);

        var validated = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validated["valid"]!);
        Assert.Equal("treeCycle", (string?)validated["problem"]!["reason"]);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK);

        await ReadsAnswerAsync(host, cs, root, [c, d, c1]);
        // Moving c back out of the loop in the changeset is allowed, and the changeset publishes again.
        (await Routes.MoveAsync(host, c, new JsonObject { ["parent"] = root, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(c1, await Routes.EntryAtAsync(host, "/c/c1"));
    }

    [Fact]
    public async Task A_loop_already_stored_in_a_changeset_never_holds_up_a_read()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        var a1 = await Routes.PageAsync(host, "a1", a);
        var c = await Routes.PageAsync(host, "c", root);
        var cs = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, a, new JsonObject { ["parent"] = b, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = c, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        // Stored before the move was refused: b's recorded move and its draft document say it is under a.
        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.changes WHERE changeset_id = $1::uuid AND entry_id = $2::uuid AND kind = 'move'", cs, b))!)!.AsObject();
        payload["parent"] = a;
        await Database.ExecuteAsync(host, "UPDATE aronia.changes SET payload = $1::jsonb WHERE changeset_id = $2::uuid AND entry_id = $3::uuid AND kind = 'move'",
            payload.ToJsonString(), cs, b);
        await Database.ExecuteAsync(host, "UPDATE aronia.draft_documents SET doc = jsonb_set(doc, '{sys,parent}', $1::jsonb) WHERE layer_id = $2::uuid AND entry_id = $3::uuid",
            $"\"{a}\"", cs, b);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        await ReadsAnswerAsync(host, cs, root, [a, b, a1]);
        // A move in the changeset still answers: b under a1, which is under a, under b there, is refused; a back at the top isn't.
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = a1, ["changeset"] = cs }).WaitAsync(Bound, TestContext.Current.CancellationToken))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        (await Routes.MoveAsync(host, a, new JsonObject { ["parent"] = root, ["changeset"] = cs }).WaitAsync(Bound, TestContext.Current.CancellationToken))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>c moved under d in a changeset, then d published under c1, which is under c: a loop of three pages across layers.</summary>
    private static async Task<(string Changeset, string C, string C1, string D)> LoopAsync(AroniaTestHost host)
    {
        var root = await Routes.PageAsync(host, "home");
        var c = await Routes.PageAsync(host, "c", root);
        var d = await Routes.PageAsync(host, "d", root);
        var c1 = await Routes.PageAsync(host, "c1", c);
        var cs = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, c, new JsonObject { ["parent"] = d, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, c, cs, new JsonObject { ["heading"] = "Heading c, drafted" })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, d, new JsonObject { ["parent"] = c1 })).Expect(HttpStatusCode.OK);
        return (cs, c, c1, d);
    }

    private static List<(string? Entry, string? Type, string? Title)> Pages(JsonNode? pages) =>
        [.. pages!.AsArray().Select(p => ((string?)p!["entry"], (string?)p["type"], (string?)p["title"]))];

    [Fact]
    public async Task A_refused_changeset_names_the_pages_of_the_loop_and_the_way_out_of_it()
    {
        await using var host = await Routes.StartAsync();
        var (cs, c, c1, d) = await LoopAsync(host);
        // Each under the next, the last under the first, by the titles the changeset has.
        (string?, string?, string?)[] loop = [(c, "landingPage", "Heading c, drafted"), (d, "landingPage", "Heading d"), (c1, "landingPage", "Heading c1")];

        var validated = (await host.Authoring.PostJson($"changesets/{cs}/validate")).Expect(HttpStatusCode.OK).Json;
        var found = Assert.Single(validated["problems"]!.AsArray())!;
        Assert.Equal(c, (string?)found["entry"]);
        Assert.Equal(c, (string?)found["problem"]!["errors"]![0]!["entry"]);
        Assert.Equal(loop, Pages(found["problem"]!["extensions"]!["pages"]));
        Assert.True((bool)found["problem"]!["extensions"]!["acrossLayers"]!);
        Assert.StartsWith("In the changeset, move one of these pages out of the loop", (string?)found["problem"]!["hint"], StringComparison.Ordinal);

        var refused = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        Assert.Equal(loop, Pages(refused["pages"]));
        Assert.StartsWith("In the changeset, move one of these pages out of the loop", (string?)refused["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_move_names_its_pages_and_keeps_its_own_hint()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var a1 = await Routes.PageAsync(host, "a1", a);
        var cs = await Cs.CreateAsync(host);
        foreach (var changeset in new[] { null, cs })
        {
            JsonObject To(string parent) => changeset is null ? new() { ["parent"] = parent } : new() { ["parent"] = parent, ["changeset"] = changeset };
            var under = (await Routes.MoveAsync(host, a, To(a1))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
            Assert.Equal([(a, "landingPage", "Heading a"), (a1, "landingPage", "Heading a1")], Pages(under["pages"]));
            Assert.Equal("Choose a parent outside the page's subtree.", (string?)under["hint"]);
            Assert.False(under.ContainsKey("acrossLayers"));
            var self = (await Routes.MoveAsync(host, a, To(a))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
            Assert.Equal([(a, "landingPage", "Heading a")], Pages(self["pages"]));
        }
    }

    [Fact]
    public async Task The_pages_have_no_titles_for_a_reader_of_another_site_or_where_the_problem_is_kept()
    {
        await using var host = await Routes.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var (cs, c, c1, d) = await LoopAsync(host);
        // A changeset of main's pages alone is not there for a reader limited to docs; an entry of docs makes it visible,
        // with the pages of the loop still named only by id and type.
        var docsPage = await Routes.PageAsync(host, "docs-home", site: "docs");
        (await Cs.PatchAsync(host, docsPage, cs, new JsonObject { ["heading"] = "Heading docs, drafted" })).Expect(HttpStatusCode.OK);
        var access = host.Services.GetRequiredService<AccessOptions>();
        var elsewhere = Actor.ForUser("reader@example.com", access, ["admin"]).WithGrants([new GrantedRole("viewer", new GrantLimits { Site = "docs" })], access);
        var read = await host.Executor.ExecuteAsync(new ValidateChangeset { Changeset = Guid.Parse(cs) }, new ExecutionOptions(elsewhere), ct);
        Assert.Equal([(c, "landingPage", null), (d, "landingPage", null), (c1, "landingPage", null)], Pages(read.Problem!.Extensions!["pages"]));
        Assert.DoesNotContain("Heading", JsonSerializer.Serialize(read.Problem, Json.AroniaJsonContext.Default.Problem), StringComparison.Ordinal);

        // Scheduled while it was fine, and failing when due: whoever reads the failure later has their own rights.
        var root = (await Routes.EntryAtAsync(host, "/"))!;
        (await Routes.MoveAsync(host, c, new JsonObject { ["parent"] = root, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.changes WHERE changeset_id = $1::uuid AND entry_id = $2::uuid AND kind = 'move'", cs, c))!)!.AsObject();
        payload["parent"] = d;
        await Database.ExecuteAsync(host, "UPDATE aronia.changes SET payload = $1::jsonb WHERE changeset_id = $2::uuid AND entry_id = $3::uuid AND kind = 'move'",
            payload.ToJsonString(), cs, c);
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(ct);
        var failed = await Cs.GetAsync(host, cs);
        Assert.Equal(("failed", "treeCycle"), ((string?)failed["state"], (string?)failed["failure"]!["reason"]));
        Assert.Equal([c, d, c1], failed["failure"]!["extensions"]!["pages"]!.AsArray().Select(p => (string?)p!["entry"]));
        Assert.DoesNotContain("Heading", failed["failure"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_title_that_is_personal_data_is_withheld()
    {
        await using var host = await Routes.StartAsync();
        var (cs, _, _, _) = await LoopAsync(host);
        var manifest = JsonNode.Parse(host.Services.GetRequiredService<SchemaRegistry>().Schema.Json)!.AsObject();
        manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "landingPage")!["fields"]!.AsArray().Single(f => (string?)f!["key"] == "heading")!["personalData"] = true;
        var schema = ContentSchema.Parse(manifest.ToJsonString());
        var person = Actor.LocalDeveloper("test");
        var assistant = person with { WithholdsPersonalData = true };

        var validation = await host.ExecuteAsync(new ValidateChangeset { Changeset = Guid.Parse(cs) });
        Assert.Same(validation, EntryLoader.Withhold(person, schema, validation));
        var shown = (ChangesetValidation)EntryLoader.Withhold(assistant, schema, validation)!;
        foreach (var problem in new[] { shown.Problem!, Assert.Single(shown.Problems).Problem })
        {
            Assert.All(problem.Extensions!["pages"]!.AsArray(), p => Assert.Equal((null, true), ((string?)p!["title"], (bool)p["withheld"]!)));
            Assert.DoesNotContain("Heading", JsonSerializer.Serialize(problem, Json.AroniaJsonContext.Default.Problem), StringComparison.Ordinal);
        }
        // The model as it is: a title that isn't personal data goes as titles do.
        Assert.Contains("Heading d", JsonSerializer.Serialize(((ChangesetValidation)EntryLoader.Withhold(assistant,
            host.Services.GetRequiredService<SchemaRegistry>().Schema, validation)!).Problem, Json.AroniaJsonContext.Default.Problem), StringComparison.Ordinal);
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    /// <summary>The changeset's tree (from its top and from each page in the loop), a preview of it and its pages: each answers, and lists a page at most once.</summary>
    private static async Task ReadsAnswerAsync(AroniaTestHost host, string cs, string root, string[] pages)
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, cs);
        async Task<JsonObject> Read(Task<Reply> request) => (await request.WaitAsync(Bound, ct)).Expect(HttpStatusCode.OK).Json;
        static void Once(JsonObject tree)
        {
            var ids = tree["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList();
            Assert.Equal(ids.Distinct().Count(), ids.Count);
        }

        Once(await Read(host.Authoring.GetJson($"sites/main/tree?changeset={cs}&limit=50")));
        Once(await Read(host.Query.GetJson("sites/main/tree?limit=50", PreviewTests.With(token))));
        foreach (var page in pages)
        {
            Once(await Read(host.Authoring.GetJson($"sites/main/tree?changeset={cs}&root={page}&limit=50")));
            Once(await Read(host.Authoring.GetJson($"sites/main/tree?changeset={cs}&root={page}&depth=1&limit=50")));
            Once(await Read(host.Query.GetJson($"sites/main/tree?root={page}&limit=50", PreviewTests.With(token))));
            await Read(host.Authoring.GetJson($"entries/{page}?changeset={cs}"));
            await Read(host.Query.GetJson($"entries/{page}?site=main", PreviewTests.With(token)));
            await Read(host.Query.GetJson($"entries?site=main&where[ancestor]={page}", PreviewTests.With(token)));
            await Read(host.Query.GetJson($"entries?site=main&where[parent]={page}", PreviewTests.With(token)));
        }
        await Read(host.Query.GetJson($"entries?site=main&where[ancestor]={root}", PreviewTests.With(token)));
        var routes = await Read(host.Query.GetJson("sites/main/routes?locale=en&limit=50", PreviewTests.With(token)));
        foreach (var path in routes["items"]!.AsArray().Select(r => (string)r!["path"]!))
        {
            var resolved = (await host.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString(path)}", PreviewTests.With(token)).WaitAsync(Bound, ct));
            Assert.True(resolved.Status is HttpStatusCode.OK or HttpStatusCode.NotFound, $"resolving {path} answered {(int)resolved.Status}");
            if (resolved.Status == HttpStatusCode.OK && resolved.Json["breadcrumbs"] is JsonArray crumbs)
            {
                var ids = crumbs.Select(x => (string)x!["id"]!).ToList();
                Assert.Equal(ids.Distinct().Count(), ids.Count);
            }
        }
        await Read(host.Authoring.GetJson($"entries?changeset={cs}&site=main&limit=50"));
        await Read(host.Authoring.GetJson($"changesets/{cs}/diff"));
    }

    private static async Task WaitingAsync(AroniaTestHost host, int transactions)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarAsync(host, "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < transactions)
        {
            Assert.True(DateTime.UtcNow < deadline, $"{transactions} of the host's transactions wait for a lock");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
