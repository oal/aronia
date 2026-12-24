using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Values round-trip: anything the API returns for a field can be sent back unchanged, and doing so is a no-op
/// that creates no revision and no version. Covers every field kind M1 supports.
/// </summary>
public sealed class RoundTripTests
{
    private static JsonObject EveryKind() => new()
    {
        ["slug"] = "home",
        ["heading"] = "Every kind",
        ["summary"] = "Text with an apostrophe's and ümlauts",
        ["tagline"] = "Changed tagline",
        ["body"] = JsonNode.Parse("""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
              { "type": "heading", "attrs": { "level": 2 }, "content": [ { "type": "text", "text": "Intro" } ] },
              { "type": "paragraph", "content": [ { "type": "text", "text": "Bold", "marks": [ { "type": "bold" } ] } ] } ] }
            """),
        ["readingMinutes"] = 12,
        ["views"] = 9007199254740991,
        ["rating"] = 4.25,
        ["featured"] = true,
        ["publishedOn"] = "2027-03-01",
        ["opensAt"] = "09:30:15",
        ["eventStart"] = "2027-03-01T10:30:00+01:00",
    };

    [Fact]
    public async Task Sending_back_a_published_entry_is_a_no_op()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = EveryKind() });
        var first = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events");

        var reply = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["set"] = first["fields"]!.DeepClone(),
            ["baseRevision"] = first["sys"]!["revision"]!.DeepClone(),
        })).Expect(HttpStatusCode.OK);

        Assert.True((bool)reply.Json["unchanged"]!);
        Assert.Empty(reply.Json["changes"]!.AsArray());
        Assert.Null(reply.Json["draft"]);
        var second = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
        Assert.True(JsonNode.DeepEquals(first, second), $"{first.ToJsonString()}\n{second.ToJsonString()}");
        Assert.Equal("published", (string?)second["sys"]!["status"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(id)));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1", Guid.Parse(id)));
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events"));
    }

    [Fact]
    public async Task Sending_back_a_draft_is_a_no_op()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = EveryKind() });
        var first = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;

        var reply = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = first["fields"]!.DeepClone() })).Expect(HttpStatusCode.OK);

        Assert.True((bool)reply.Json["unchanged"]!);
        Assert.Equal(1, (long)reply.Json["entry"]!["sys"]!["revision"]!);
        Assert.Equal(1, (long)reply.Json["draft"]!["revision"]!);
    }

    [Fact]
    public async Task The_query_api_returns_the_values_the_authoring_api_returns()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = EveryKind() });

        var authoring = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
        var query = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK).Json["entry"]!;

        // The Query API also serves the deprecated alias of the renamed heading; the Authoring API doesn't.
        var served = query["fields"]!.AsObject();
        Assert.Equal((string?)served["heading"], (string?)served["title"]);
        served.Remove("title");
        Assert.True(JsonNode.DeepEquals(authoring["fields"], served));
        Assert.Equal("2027-03-01T09:30:00Z", (string?)query["fields"]!["eventStart"]);
        Assert.Equal("Text with an apostrophe's and ümlauts", (string?)query["fields"]!["summary"]);
    }

    /// <summary>An article with a value of every M2 kind, all pointing to live entries.</summary>
    private static async Task<(string Article, JsonObject Fields)> EveryM2KindAsync(AroniaTestHost host, bool publish)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "A lighthouse" } });
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Shared", ["background"] = image } });
        var body = JsonNode.Parse($$"""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
              { "type": "text", "text": "home", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{root}}" }, "title": "Home" } } ] } ] } ] }
            """)!;
        var fields = new JsonObject
        {
            ["body"] = body,
            ["tags"] = new JsonArray(tag),
            ["related"] = root,
            ["hero"] = image,
            ["seo"] = new JsonObject { ["title"] = "Search", ["noIndex"] = true },
            ["callToAction"] = new JsonObject { ["kind"] = "external", ["href"] = "https://docs.example.org/start" },
            ["sections"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "hero",
                    ["fields"] = new JsonObject
                    {
                        ["headline"] = "Embedded",
                        ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = root, ["anchor"] = "top" },
                        ["background"] = image,
                    },
                },
                new JsonObject { ["type"] = "hero", ["sys"] = new JsonObject { ["ref"] = hero } },
                new JsonObject
                {
                    ["type"] = "faq",
                    ["fields"] = new JsonObject
                    {
                        ["items"] = new JsonArray(new JsonObject { ["type"] = "faqItem", ["fields"] = new JsonObject { ["question"] = "Q", ["answer"] = body.DeepClone() } }),
                    },
                }),
        };
        var create = Entries.Article("guide", "Guide", author, parent: root, extra: fields);
        var id = publish ? await Entries.CreateAndPublishAsync(host, create) : await Entries.CreateAsync(host, create);
        return (id, fields);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sending_back_references_components_objects_and_links_is_a_no_op(bool published)
    {
        await using var host = await Hosts.StartAsync();
        var (id, _) = await EveryM2KindAsync(host, published);
        var first = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(id));

        var reply = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["set"] = first["fields"]!.DeepClone(),
            ["baseRevision"] = first["sys"]!["revision"]!.DeepClone(),
        })).Expect(HttpStatusCode.OK).Json;

        Assert.True((bool)reply["unchanged"]!, reply["changes"]!.ToJsonString());
        var second = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
        Assert.True(JsonNode.DeepEquals(first, second), $"{first.ToJsonString()}\n{second.ToJsonString()}");
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(id)));
    }

    [Fact]
    public async Task The_query_api_and_the_authoring_api_return_the_same_references_when_everything_is_live()
    {
        await using var host = await Hosts.StartAsync();
        var (id, _) = await EveryM2KindAsync(host, publish: true);

        var authoring = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["fields"]!;
        var query = (await host.Query.GetJson("sites/docs/resolve?path=/en/guide")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        // The Query API also serves deprecated aliases of renamed fields (SeoMeta.title was metaTitle).
        foreach (var seo in new[] { query["seo"], query["social"] }.OfType<JsonObject>())
        {
            Assert.True(JsonNode.DeepEquals(seo["title"], seo["metaTitle"]));
            seo.Remove("metaTitle");
        }
        // Fields with a visibility (M20-B) are the authoring view's only: an anonymous read leaves them out.
        foreach (var hidden in new[] { "memberNote", "memberPick", "editorNote", "memberFile", "memberNoteLine", "editorNoteLine" })
        {
            Assert.False(query.AsObject().ContainsKey(hidden));
            authoring.AsObject().Remove(hidden);
        }
        Assert.True(JsonNode.DeepEquals(authoring, query), $"{authoring.ToJsonString()}\n{query.ToJsonString()}");
        Assert.Equal("/en#top", (string?)query["sections"]![0]!["fields"]!["callToAction"]!["url"]);
        Assert.Equal("A lighthouse", (string?)query["sections"]![1]!["fields"]!["background"]!["alt"]);
        Assert.Equal("https://docs.example.org/start", (string?)query["callToAction"]!["url"]);
    }

    [Fact]
    public async Task Patching_back_to_the_published_values_drops_the_draft()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Original", site: "main"));

        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
        var back = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Original" } })).Expect(HttpStatusCode.OK);

        Assert.False((bool)back.Json["unchanged"]!);
        Assert.Null(back.Json["draft"]);
        Assert.Equal("published", (string?)back.Json["entry"]!["sys"]!["status"]);
        Assert.True((bool)(await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK).Json["unchanged"]!);
    }

    [Fact]
    public async Task Unset_restores_defaults_and_the_undo_call_reverses_a_patch()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = EveryKind() });

        var unset = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["unset"] = new JsonArray("tagline", "summary", "readingMinutes") })).Expect(HttpStatusCode.OK);
        var fields = unset.Json["entry"]!["fields"]!;
        Assert.Equal("Welcome", (string?)fields["tagline"]);
        Assert.Null(fields["summary"]);
        Assert.Equal(0, (int)fields["readingMinutes"]!);

        var undo = unset.Json["undo"]!["input"]!.AsObject();
        var reverted = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = undo["set"]!.DeepClone(), ["baseRevision"] = undo["baseRevision"]!.DeepClone() })).Expect(HttpStatusCode.OK);
        Assert.Equal("Changed tagline", (string?)reverted.Json["entry"]!["fields"]!["tagline"]);
        Assert.Equal(12, (int)reverted.Json["entry"]!["fields"]!["readingMinutes"]!);
    }
}
