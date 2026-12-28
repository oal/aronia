using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Field patch ops (insert, move, remove by key) and components.extract/inline.</summary>
public sealed class FieldOpsTests
{
    private static JsonObject Hero(string key, string headline) =>
        new() { ["key"] = key, ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = headline } };

    private static async Task<(AroniaTestHost Host, string Article)> ArticleAsync()
    {
        var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("ops", "Ops", author, parent: root,
            extra: new JsonObject { ["sections"] = new JsonArray(Hero("a", "A"), Hero("b", "B"), Hero("c", "C")) }));
        return (host, article);
    }

    private static List<string?> Keys(JsonNode entry) => [.. entry["fields"]!["sections"]!.AsArray().Select(s => (string?)s!["key"])];

    [Fact]
    public async Task Ops_insert_move_and_remove_list_items_by_key()
    {
        var (host, article) = await ArticleAsync();
        await using var _ = host;
        var written = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "sections", ["after"] = "a", ["value"] = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "New" } } },
                new JsonObject { ["op"] = "move", ["path"] = "sections", ["key"] = "c", ["before"] = "a" },
                new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        var keys = Keys(written["entry"]!);
        Assert.Equal(3, keys.Count);
        Assert.Equal("c", keys[0]);
        Assert.Equal("a", keys[1]);
        Assert.False(string.IsNullOrEmpty(keys[2]));
        Assert.Equal("New", (string?)written["entry"]!["fields"]!["sections"]![2]!["fields"]!["headline"]);
        Assert.Equal(["sections"], JsonAssert.Strings(written["draft"]!["changedFields"]));

        // A nested list, addressed through its component by key.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "sections", ["value"] = new JsonObject { ["key"] = "f", ["type"] = "faq", ["fields"] = new JsonObject() } }),
        })).Expect(HttpStatusCode.OK);
        var faq = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "sections[k:f].items", ["value"] = new JsonObject { ["type"] = "faqItem", ["fields"] = new JsonObject { ["question"] = "Q?" } } }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Q?", (string?)faq["entry"]!["fields"]!["sections"]![3]!["fields"]!["items"]![0]!["fields"]!["question"]);

        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en", ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "nope" }),
        })).Problem(HttpStatusCode.NotFound, "not_found", "component");
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en", ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections" }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en", ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "heading", ["key"] = "x" }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badPath");
    }

    [Fact]
    public async Task An_insert_op_into_free_form_json_adds_no_key()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["locale"] = "en",
            ["fields"] = new JsonObject
            {
                ["slug"] = "json-ops", ["heading"] = "JSON ops", ["publishedOn"] = "2027-03-01",
                ["extra"] = new JsonArray(new JsonObject { ["b"] = 1 }),
            },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        var body = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "extra", ["value"] = new JsonObject { ["a"] = 2 } }),
        };
        foreach (var dry in new[] { true, false })
        {
            var path = $"entries/{id}" + (dry ? "?dryRun=true" : "");
            var result = (await host.Authoring.PatchJson(path, (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
            var extra = result["entry"]!["fields"]!["extra"]!.AsArray();
            Assert.Equal(2, extra.Count);
            Assert.Equal(1, (int?)extra[0]!["b"]);
            var inserted = extra[1]!.AsObject();
            Assert.Equal(2, (int?)inserted["a"]);
            Assert.False(inserted.ContainsKey("key"));
        }
        var stored = (await host.Authoring.GetJson($"entries/{id}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.False(stored["fields"]!["extra"]![1]!.AsObject().ContainsKey("key"));
    }

    [Fact]
    public async Task Ops_and_sets_inside_a_single_component_address_its_fields_by_path()
    {
        // The sample's article has one fact box (a single component) holding a list of facts and a source object.
        await using var host = await GraphQL.SampleContent.StartAsync();
        var article = GraphQL.SampleContent.Id("autumn-layering");
        JsonObject Fact(string key, string text) => new() { ["key"] = key, ["fields"] = new JsonObject { ["text"] = text } };
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject
            {
                ["factBox"] = new JsonObject { ["key"] = "box", ["type"] = "factBox", ["fields"] = new JsonObject { ["title"] = "Facts", ["facts"] = new JsonArray(Fact("f1", "One"), Fact("f2", "Two")) } },
            },
        })).Expect(HttpStatusCode.OK);

        var written = (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["factBox.title"] = "Key facts", ["factBox.source.name"] = "The archive", ["factBox.facts[k:f3].text"] = "Three!" },
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "factBox.facts", ["after"] = "f1", ["value"] = Fact("f3", "Three") },
                new JsonObject { ["op"] = "move", ["path"] = "factBox.facts", ["key"] = "f2", ["before"] = "f1" },
                new JsonObject { ["op"] = "remove", ["path"] = "factBox.facts", ["key"] = "f1" }),
        })).Expect(HttpStatusCode.OK).Json;
        var box = written["entry"]!["fields"]!["factBox"]!;
        Assert.Equal("box", (string?)box["key"]);
        Assert.Equal("Key facts", (string?)box["fields"]!["title"]);
        Assert.Equal("The archive", (string?)box["fields"]!["source"]!["name"]);
        var facts = box["fields"]!["facts"]!.AsArray();
        Assert.Equal(["f2", "f3"], facts.Select(f => (string?)f!["key"]));
        Assert.Equal("Three!", (string?)facts[1]!["fields"]!["text"]);

        // A key the list doesn't hold, and a path into the component's own list that isn't one.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en", ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "factBox.facts", ["key"] = "f1" }),
        })).Problem(HttpStatusCode.NotFound, "not_found", "component");
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en", ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "factBox.title", ["key"] = "x" }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badPath");
    }

    [Fact]
    public async Task A_component_extracted_into_a_shared_entry_and_inlined_again_round_trips()
    {
        var (host, article) = await ArticleAsync();
        await using var _ = host;
        var extracted = (await host.Authoring.PostJson($"entries/{article}/components/b/extract", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        var shared = (string)extracted["component"]!;
        Assert.Equal("sections[k:b]", (string?)extracted["path"]);
        var section = extracted["entry"]!["entry"]!["fields"]!["sections"]![1]!;
        Assert.Equal("b", (string?)section["key"]);
        Assert.Equal(shared, (string?)section["sys"]!["ref"]);
        var sharedEntry = (await host.Authoring.GetJson($"entries/{shared}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("hero", (string?)sharedEntry["type"]);
        Assert.Equal("B", (string?)sharedEntry["fields"]!["headline"]);
        (await host.Authoring.PostJson($"entries/{article}/components/b/extract", new JsonObject { ["locale"] = "en" })).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");

        // Publish both, then embed the shared component again.
        (await host.Authoring.PostJson($"entries/{shared}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        var inlined = (await host.Authoring.PostJson($"entries/{article}/components/b/inline", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        var embedded = inlined["entry"]!["entry"]!["fields"]!["sections"]![1]!;
        Assert.Null((string?)embedded["sys"]!["ref"]);
        Assert.Equal("B", (string?)embedded["fields"]!["headline"]);
        (await host.Authoring.PostJson($"entries/{article}/components/zz/inline", new JsonObject { ["locale"] = "en" })).Problem(HttpStatusCode.NotFound, "not_found", "component");
    }
}
