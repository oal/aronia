using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Diffs and write results per component (by key, with the list's order), and the changeset diff's pages.</summary>
public sealed class ComponentDiffTests
{
    private static JsonObject Hero(string key, string headline) =>
        new() { ["key"] = key, ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = headline } };

    private static JsonObject Faq(string key, string itemKey, string question) => new()
    {
        ["key"] = key,
        ["type"] = "faq",
        ["fields"] = new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject { ["key"] = itemKey, ["type"] = "faqItem", ["fields"] = new JsonObject { ["question"] = question, ["answer"] = new JsonObject { ["$markdown"] = "Because." } } }),
        },
    };

    private static async Task<(AroniaTestHost Host, string Article)> ArticleAsync()
    {
        var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("ops", "Ops", author, parent: root,
            extra: new JsonObject { ["sections"] = new JsonArray(Hero("a", "A"), Hero("b", "B"), Hero("c", "C"), Faq("f", "q1", "Why?")) }));
        return (host, article);
    }

    private static List<string?> Paths(JsonNode? changes) => [.. changes!.AsArray().Select(c => (string?)c!["path"])];

    private static JsonObject Change(JsonNode? changes, string path) => changes!.AsArray().Single(c => (string?)c!["path"] == path)!.AsObject();

    private static List<string?> Order(JsonNode? order) => [.. order!.AsArray().Select(i => (string?)i!["key"])];

    [Fact]
    public async Task A_changeset_diff_reports_a_component_list_per_component_with_its_order()
    {
        var (host, article) = await ArticleAsync();
        await using var _ = host;
        var cs = await Cs.CreateAsync(host);
        var byPath = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["changeset"] = cs,
            ["set"] = new JsonObject { ["heading"] = "Ops, again", ["sections[k:a].headline"] = "A2", ["sections[k:f].items[k:q1].question"] = "Why not?" },
        })).Expect(HttpStatusCode.OK).Json;
        // A write by path names the component it changed in.
        Assert.Equal("faqItem", (string?)Change(byPath["changes"], "sections[k:f].items[k:q1].question")["component"]);
        Assert.Equal("hero", (string?)Change(byPath["changes"], "sections[k:a].headline")["component"]);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["changeset"] = cs,
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "b" },
                new JsonObject { ["op"] = "insert", ["path"] = "sections", ["after"] = "a", ["value"] = Hero("d", "D") },
                new JsonObject { ["op"] = "move", ["path"] = "sections", ["key"] = "c", ["before"] = "a" }),
        })).Expect(HttpStatusCode.OK);

        var diff = (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, (int)diff["total"]!);
        Assert.Null(diff["next"]);
        var part = diff["entries"]![0]!["parts"]!.AsArray().Single(p => (string?)p!["locale"] == "en")!;
        var changes = part["changes"];
        Assert.Equal(["heading", "sections[k:b]", "sections[k:a].headline", "sections[k:d]", "sections[k:f].items[k:q1].question", "sections#order"], Paths(changes));

        // A scalar stays whole.
        Assert.Equal(("Ops", "Ops, again"), ((string?)Change(changes, "heading")["before"], (string?)Change(changes, "heading")["after"]));
        // Removed: the component before, nothing after. Inserted: the reverse.
        var removed = Change(changes, "sections[k:b]");
        Assert.Equal("B", (string?)removed["before"]!["fields"]!["headline"]);
        Assert.Null(removed["after"]);
        var inserted = Change(changes, "sections[k:d]");
        Assert.Null(inserted["before"]);
        Assert.Equal(("hero", "D"), ((string?)inserted["after"]!["type"], (string?)inserted["after"]!["fields"]!["headline"]));
        // Changed inside, down to a nested component's field.
        Assert.Equal(("A", "A2"), ((string?)Change(changes, "sections[k:a].headline")["before"], (string?)Change(changes, "sections[k:a].headline")["after"]));
        Assert.Equal("Why not?", (string?)Change(changes, "sections[k:f].items[k:q1].question")["after"]);
        // Each change names the component it is of or in (the innermost); a field of the entry names none.
        Assert.Equal(["hero", "hero", "hero", "faqItem"], new[] { "sections[k:a].headline", "sections[k:b]", "sections[k:d]", "sections[k:f].items[k:q1].question" }
            .Select(p => (string?)Change(changes, p)["component"]));
        Assert.Null(Change(changes, "heading")["component"]);
        // The order: every item before and after, with its type.
        var order = Change(changes, "sections#order");
        Assert.Equal(["a", "b", "c", "f"], Order(order["before"]));
        Assert.Equal(["c", "a", "d", "f"], Order(order["after"]));
        Assert.Equal("faq", (string?)order["after"]![3]!["type"]);
    }

    [Fact]
    public async Task Write_results_report_list_ops_and_whole_list_sets_per_component()
    {
        var (host, article) = await ArticleAsync();
        await using var _ = host;

        var inserted = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "sections", ["after"] = "a", ["value"] = Hero("n", "New") }),
        })).Expect(HttpStatusCode.OK).Json;
        // Inserted anywhere but the end: the order says where it landed.
        Assert.Equal(["sections[k:n]", "sections#order"], Paths(inserted["changes"]));
        Assert.Equal("hero", (string?)inserted["changes"]![0]!["component"]);
        Assert.Null(inserted["changes"]![0]!["before"]);
        Assert.Equal("New", (string?)inserted["changes"]![0]!["after"]!["fields"]!["headline"]);
        Assert.Equal(["a", "n", "b", "c", "f"], Order(Change(inserted["changes"], "sections#order")["after"]));
        // Appended at the end, it needs no order.
        var appended = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "sections", ["value"] = Hero("z", "Last") }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["sections[k:z]"], Paths(appended["changes"]));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "z" }),
        })).Expect(HttpStatusCode.OK);
        // Merging stays per top-level field.
        Assert.Equal(["sections"], JsonAssert.Strings(inserted["draft"]!["changedFields"]));

        var moved = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = "sections", ["key"] = "c", ["before"] = "a" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["sections#order"], Paths(moved["changes"]));
        Assert.Equal(["a", "n", "b", "c", "f"], Order(moved["changes"]![0]!["before"]));
        Assert.Equal(["c", "a", "n", "b", "f"], Order(moved["changes"]![0]!["after"]));

        var removed = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["sections[k:b]"], Paths(removed["changes"]));
        Assert.Null(removed["changes"]![0]!["after"]);

        // A nested list's op is reported under its component.
        var nested = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections[k:f].items", ["key"] = "q1" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["sections[k:f].items[k:q1]"], Paths(nested["changes"]));

        // A whole list set again: only what differs, per component.
        var sections = nested["entry"]!["fields"]!["sections"]!.AsArray();
        var reordered = new JsonArray([.. sections.Reverse().Select(s => s!.DeepClone())]);
        reordered[0]!["fields"]!["items"] = new JsonArray();
        reordered[1]!["fields"]!["headline"] = "Changed";
        var set = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["sections"] = reordered },
        })).Expect(HttpStatusCode.OK).Json;
        var changedKey = (string?)reordered[1]!["key"];
        Assert.Equal([$"sections[k:{changedKey}].headline", "sections#order"], Paths(set["changes"]));
    }

    [Fact]
    public async Task The_changeset_diff_pages_through_its_entries_in_id_order()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var cs = await Cs.CreateAsync(host);
        var other = await Cs.CreateAsync(host, "Another");
        var created = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var body = Entries.LandingPage($"p{i}", $"Page {i}", site: "main", parent: root);
            body["changeset"] = cs;
            created.Add((string)(await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!);
        }
        (await Cs.PatchAsync(host, root, other, new JsonObject { ["heading"] = "Elsewhere" })).Expect(HttpStatusCode.OK);

        var seen = new List<string>();
        var hashes = new HashSet<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = (await host.Authoring.GetJson($"changesets/{cs}/diff?limit=3" + (cursor is null ? "" : "&cursor=" + cursor))).Expect(HttpStatusCode.OK).Json;
            pages++;
            Assert.Equal(7, (int)page["total"]!);
            hashes.Add((string)page["contentHash"]!);
            var entries = page["entries"]!.AsArray();
            Assert.Equal(pages < 3 ? 3 : 1, entries.Count);
            seen.AddRange(entries.Select(e => (string)e!["entry"]!));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(3, pages);
        Assert.Equal([.. created.Order(StringComparer.Ordinal)], seen);
        // Every page carries the whole changeset's hash, the one changesets.get reports and approvals bind to.
        Assert.Equal((string)(await Cs.GetAsync(host, cs))["contentHash"]!, Assert.Single(hashes));

        // The default page holds everything here; limits are bounded.
        var all = (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(7, all["entries"]!.AsArray().Count);
        Assert.Null(all["next"]);
        (await host.Authoring.GetJson($"changesets/{cs}/diff?limit=0")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson($"changesets/{cs}/diff?limit=501")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson($"changesets/{cs}/diff?limit=500")).Expect(HttpStatusCode.OK);

        // A cursor belongs to its changeset, and a changed one doesn't check.
        var first = (string)(await host.Authoring.GetJson($"changesets/{cs}/diff?limit=3")).Expect(HttpStatusCode.OK).Json["next"]!;
        (await host.Authoring.GetJson($"changesets/{other}/diff?cursor={first}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        var tampered = first[..^2] + (first[^2] == 'A' ? 'B' : 'A') + first[^1];
        (await host.Authoring.GetJson($"changesets/{cs}/diff?cursor={tampered}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Authoring.GetJson($"changesets/{cs}/diff?cursor=not-a-cursor")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
    }
    private static JsonObject Link(string key, string label, string href) => new()
    {
        ["key"] = key,
        ["fields"] = new JsonObject { ["label"] = label, ["target"] = new JsonObject { ["kind"] = "external", ["href"] = href } },
    };

    [Fact]
    public async Task Every_path_a_diff_reports_can_be_set_back_through_entries_update()
    {
        var (host, article) = await ArticleAsync();
        await using var _ = host;
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main",
            extra: new JsonObject { ["links"] = new JsonArray(Link("l1", "One", "https://example.com/1"), Link("l2", "Two", "https://example.com/2")) }));

        // In a changeset: lists set whole, so the diff finds what changed inside them by key.
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, home, cs, new JsonObject { ["links"] = new JsonArray(Link("l1", "Uno", "https://example.com/1"), Link("l2", "Two", "https://example.com/two")) }))
            .Expect(HttpStatusCode.OK);
        var sections = new JsonArray(Hero("a", "A2"), Hero("b", "B"), Hero("c", "C"), Faq("f", "q1", "Why not?"));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["changeset"] = cs, ["set"] = new JsonObject { ["sections"] = sections } }))
            .Expect(HttpStatusCode.OK);
        var diff = (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK).Json;
        var changes = diff["entries"]!.AsArray()
            .SelectMany(e => e!["parts"]!.AsArray().SelectMany(p => p!["changes"]!.AsArray()).Select(c => (Entry: (string)e!["entry"]!, Change: c!.AsObject())))
            .ToList();
        Assert.Equal(["links[k:l1].label", "links[k:l2].target", "sections[k:a].headline", "sections[k:f].items[k:q1].question"],
            changes.Select(c => (string)c.Change["path"]!).Order(StringComparer.Ordinal));

        // Each path, set in the shared draft with the value after: the write reports the same change and reads it back.
        foreach (var (entry, change) in changes)
        {
            var path = (string)change["path"]!;
            var written = (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject
            {
                ["locale"] = "en",
                ["target"] = "shared",
                ["set"] = new JsonObject { [path] = change["after"]!.DeepClone() },
            })).Expect(HttpStatusCode.OK).Json;
            var reported = Assert.Single(written["changes"]!.AsArray())!;
            Assert.Equal(path, (string?)reported["path"]);
            Assert.True(JsonNode.DeepEquals(change["after"], reported["after"]), $"{path}: {reported["after"]?.ToJsonString()}");
            // It holds now: sending it again changes nothing.
            var again = (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject
            {
                ["locale"] = "en",
                ["target"] = "shared",
                ["set"] = new JsonObject { [path] = change["after"]!.DeepClone() },
            })).Expect(HttpStatusCode.OK).Json;
            Assert.True((bool)again["unchanged"]!, path);
        }
        // The shared drafts now hold what the changeset holds.
        foreach (var (entry, field) in new[] { (home, "links"), (article, "sections") })
        {
            var shared = (await host.Authoring.GetJson($"entries/{entry}?locale=en")).Expect(HttpStatusCode.OK).Json["fields"]![field];
            var inChangeset = (await host.Authoring.GetJson($"entries/{entry}?locale=en&changeset={cs}")).Expect(HttpStatusCode.OK).Json["fields"]![field];
            Assert.True(JsonNode.DeepEquals(shared, inChangeset), field);
        }
    }

    [Fact]
    public async Task A_set_and_list_ops_on_the_same_list_compose()
    {
        var (host, article) = await ArticleAsync();
        await using var _ = host;

        // The set moves with its item; the list is reported once, its draftSaved event names top-level fields only.
        var moved = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["sections[k:a].headline"] = "A moved", ["heading"] = "Composed" },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = "sections", ["key"] = "a", ["after"] = "c" }),
        })).Expect(HttpStatusCode.OK).Json;
        var after = moved["entry"]!["fields"]!["sections"]!.AsArray();
        Assert.Equal(["b", "c", "a", "f"], after.Select(s => (string?)s!["key"]));
        Assert.Equal("A moved", (string?)after[2]!["fields"]!["headline"]);
        Assert.Equal(["heading", "sections[k:a].headline", "sections#order"], Paths(moved["changes"]));
        var fields = await Database.ScalarTextAsync(host,
            "SELECT payload->>'fields' FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' ORDER BY position DESC LIMIT 1", Guid.Parse(article));
        Assert.Equal(["heading", "sections"], JsonNode.Parse(fields!)!.AsArray().Select(f => (string?)f).Order(StringComparer.Ordinal));

        // A set inside an item an op removes would be lost: refused, and nothing is written.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["sections[k:b].headline"] = "Lost" },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "b" }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badPath");
        // So is an op on a list inside an item set whole.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["sections[k:f]"] = Faq("f", "q9", "New?") },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections[k:f].items", ["key"] = "q1" }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badPath");
        var read = (await host.Authoring.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["b", "c", "a", "f"], read["fields"]!["sections"]!.AsArray().Select(s => (string?)s!["key"]));
        Assert.Equal("B", (string?)read["fields"]!["sections"]![0]!["fields"]!["headline"]);
    }
}
