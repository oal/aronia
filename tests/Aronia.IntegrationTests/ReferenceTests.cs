using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// References point to entries by id, are recorded in the reference index, come back as stubs, and required ones
/// always resolve in published content.
/// </summary>
public sealed class ReferenceTests
{
    private static JsonObject InternalLink(string target, string text = "the guide") => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "{{text}}", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] } ] }
        """)!.AsObject();

    [Fact]
    public async Task A_required_reference_must_point_to_a_live_entry_to_publish()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));

        var problem = (await host.Authoring.PostJson($"entries/{article}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Equal("/fields/author", (string?)problem["errors"]![0]!["pointer"]);
        Assert.Equal("entries.publish", (string?)problem["fix"]!["operation"]);
        Assert.Equal(author, (string?)problem["fix"]!["input"]!["entry"]);

        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_entry_that_published_content_requires_cant_be_unpublished_or_deleted()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);

        var unpublish = (await host.Authoring.PostJson($"entries/{author}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        Assert.Contains(root, (string?)unpublish["errors"]![0]!["message"]);
        (await host.Authoring.PostJson($"entries/{author}/delete")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1", Guid.Parse(author)));

        // Once the referrer no longer requires it, it can go.
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["author"] = other } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson($"entries/{author}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.deleted"));

        // A deleted entry can't be referenced, and restoring brings it back unpublished.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["author"] = author } })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var restored = (await host.Authoring.PostJson($"entries/{author}/restore")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unpublished", (string?)restored["entry"]!["sys"]!["status"]);
        Assert.Equal("Kari", (string?)restored["entry"]!["fields"]!["name"]);
    }

    [Fact]
    public async Task A_page_with_live_children_cant_be_unpublished()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root));
        (await host.Authoring.PostJson($"entries/{root}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "liveChildren");
    }

    [Fact]
    public async Task Where_used_lists_references_in_both_directions()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["tags"] = new JsonArray(tag), ["body"] = InternalLink(tag) } })).Expect(HttpStatusCode.OK);

        var incoming = (await host.Authoring.GetJson($"entries/{author}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var row = Assert.Single(incoming)!;
        Assert.Equal(root, (string?)row["from"]!["id"]);
        Assert.Equal("Home", (string?)row["from"]!["sys"]!["title"]);
        Assert.Equal("author", (string?)row["path"]);
        Assert.True((bool)row["required"]!);
        Assert.True((bool)row["published"]!);
        Assert.Null(row["locale"]);

        // The draft's new references show up, unless only published ones are asked for.
        var toTag = (await host.Authoring.GetJson($"entries/{tag}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(["body", "tags"], toTag.Select(r => (string?)r!["path"]).Order());
        Assert.Contains(toTag, r => (string?)r!["kind"] == "richTextLink" && (string?)r["locale"] == "en" && (bool)r["draft"]!);
        Assert.Empty((await host.Authoring.GetJson($"entries/{tag}/references?published=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        var outgoing = (await host.Authoring.GetJson($"entries/{root}/references?direction=out")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == author && (string?)r["path"] == "author");
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == tag && (string?)r["kind"] == "ref");
        (await host.Authoring.GetJson($"entries/{root}/references?direction=sideways")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task References_come_back_as_stubs_and_round_trip()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var draftTag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Draft" } });
        var liveTag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Live" } });
        var draftPage = await Entries.CreateAsync(host, Entries.Article("draft", "Draft", author, parent: root));
        var child = await Entries.CreateAsync(host, Entries.Article("child", "Child", author, parent: root, extra: new JsonObject
        {
            ["tags"] = new JsonArray(draftTag, new JsonObject { ["id"] = liveTag }),
            ["related"] = draftPage,
            ["body"] = InternalLink(root, "home"),
            ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = root, ["anchor"] = "#top", ["query"] = "a=1" },
        }));

        var read = (await host.Authoring.GetJson($"entries/{child}")).Expect(HttpStatusCode.OK).Json;
        var fields = read["fields"]!;
        Assert.Equal(author, (string?)fields["author"]!["id"]);
        Assert.Equal("author", (string?)fields["author"]!["type"]);
        Assert.Equal("Kari", (string?)fields["author"]!["sys"]!["title"]);
        Assert.Null(fields["author"]!["sys"]!["url"]);
        Assert.Equal(2, fields["tags"]!.AsArray().Count);
        Assert.Equal("article", (string?)fields["related"]!["type"]);
        Assert.Equal("/en?a=1#top", (string?)fields["callToAction"]!["url"]);
        Assert.Equal("/en", (string?)fields["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["ref"]!["sys"]!["url"]);

        var same = (await host.Authoring.PatchJson($"entries/{child}", new JsonObject { ["set"] = fields.DeepClone(), ["baseRevision"] = read["sys"]!["revision"]!.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!, same.ToJsonString());

        (await host.Authoring.PostJson($"entries/{child}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Query.GetJson("sites/docs/resolve?path=/en/child")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        // Optional references to entries that aren't live are null, and drop out of lists.
        Assert.Null(published["related"]);
        Assert.Equal([liveTag], published["tags"]!.AsArray().Select(t => (string?)t!["id"]));
        Assert.Equal("Live", (string?)published["tags"]![0]!["sys"]!["title"]);
        Assert.Equal("/en?a=1#top", (string?)published["callToAction"]!["url"]);
        Assert.Equal("/en", (string?)published["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["ref"]!["sys"]!["url"]);
    }

    [Fact]
    public async Task References_are_checked_for_existence_and_type_when_written()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var tag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });

        var wrongType = (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["author"] = tag } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/author", (string?)wrongType["errors"]![0]!["pointer"]);
        var missing = (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["tags"] = new JsonArray(tag, Guid.CreateVersion7().ToString()) } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/tags/1", (string?)missing["errors"]![0]!["pointer"]);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["author"] = "not-an-id" } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["callToAction"] = new JsonObject { ["kind"] = "external", ["href"] = "javascript:alert(1)" } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        // Refused writes leave nothing behind.
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1", Guid.Parse(root)));
        _ = author;
    }

    [Fact]
    public async Task Renaming_a_referenced_entry_tags_its_referrers()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);

        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N." } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1 AND $2 = ANY(cache_tags)", Guid.Parse(author), $"e:{root}"));
        var page = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Kari N.", (string?)page["entry"]!["fields"]!["author"]!["sys"]!["title"]);
    }

    [Fact]
    public async Task Assets_are_entries_returned_as_asset_stubs()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "A lighthouse" } });
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["hero"] = image } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["portrait"] = image } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["hero"] = author } })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["hero"] = image } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        var hero = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["hero"]!;
        Assert.Equal(image, (string?)hero["id"]);
        Assert.Equal("image", (string?)hero["type"]);
        Assert.Equal("A lighthouse", (string?)hero["alt"]);
        Assert.Equal("A lighthouse", (string?)hero["sys"]!["title"]);
        Assert.True(hero.AsObject().ContainsKey("url"));
        Assert.True(hero.AsObject().ContainsKey("width"));
    }
}
