using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Reading;

namespace Aronia.IntegrationTests;

/// <summary>
/// References point to entries by id, are recorded in the reference index, come back as stubs, and required ones
/// always resolve in published content.
/// </summary>
public sealed class ReferenceTests
{
    private static JsonObject InternalLink(string target, string text = "the guide", string? anchor = null, string? query = null, bool newTab = false) => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "{{text}}", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" }{{(anchor is null ? "" : $", \"anchor\": \"{anchor}\"")}}{{(query is null ? "" : $", \"query\": \"{query}\"")}}{{(newTab ? ", \"newTab\": true" : "")}} } } ] } ] } ] }
        """)!.AsObject();

    private static JsonObject LinkAttrs(JsonNode? body) => (JsonObject)body!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!;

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
            ["body"] = InternalLink(root, "home", newTab: true),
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
        Assert.True((bool)fields["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["newTab"]!);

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
        Assert.True((bool)published["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["newTab"]!);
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
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "A lighthouse", ["decorative"] = true } });
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["hero"] = image } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["portrait"] = image } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["hero"] = author } })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["hero"] = image } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        var hero = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["hero"]!;
        Assert.Equal(image, (string?)hero["id"]);
        Assert.Equal("image", (string?)hero["type"]);
        Assert.Equal("A lighthouse", (string?)hero["alt"]);
        Assert.True((bool)hero["decorative"]!);
        Assert.Equal("A lighthouse", (string?)hero["sys"]!["title"]);
        Assert.True(hero.AsObject().ContainsKey("url"));
        Assert.True(hero.AsObject().ContainsKey("width"));

        // GraphQL returns the stub's decorative value, and a whole read of the asset has the field too.
        var gql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ entry(id: "{{root}}", site: "docs") { ... on Article { hero { id alt decorative } } } asset: entry(id: "{{image}}", site: "docs") { ... on Image { id alt decorative } } }""",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.True(gql["errors"] is null, gql.ToJsonString());
        Assert.True((bool)gql["data"]!["entry"]!["hero"]!["decorative"]!);
        Assert.True((bool)gql["data"]!["asset"]!["decorative"]!);
    }

    [Fact]
    public async Task A_rich_text_link_with_an_anchor_and_a_query_follows_its_target_over_every_read_and_is_a_reference()
    {
        await using var host = await Hosts.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var (author, root) = await Entries.DocsRootAsync(host);
        var guide = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, parent: root));
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["body"] = InternalLink(guide, "the guide", "install", "tab=all") } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        // The authoring read keeps anchor and query, puts the resolved address beside ref and leaves ref.sys.url the target's own.
        var read = (await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json;
        var attrs = LinkAttrs(read["fields"]!["body"]!);
        Assert.Equal("install", (string?)attrs["anchor"]);
        Assert.Equal("tab=all", (string?)attrs["query"]);
        Assert.Equal("/en/guide?tab=all#install", (string?)attrs["url"]);
        Assert.Equal("/en/guide", (string?)attrs["ref"]!["sys"]!["url"]);
        // It is in the reference index.
        var refs = (await host.Authoring.GetJson($"entries/{guide}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(refs, r => (string?)r!["from"]!["id"] == root && (string?)r["kind"] == "richTextLink");

        // The published address reaches REST, GraphQL and an in-process typed read.
        var rest = (await host.Query.GetJson("sites/docs/resolve?path=/en&select=body")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/en/guide?tab=all#install", (string?)LinkAttrs(rest["entry"]!["fields"]!["body"]!)["url"]);
        var gql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = $$"""{ entry(id: "{{root}}", site: "docs") { ... on Article { body { json } } } }""" })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(gql["errors"]);
        Assert.Equal("/en/guide?tab=all#install", (string?)LinkAttrs(gql["data"]!["entry"]!["body"]!["json"]!)["url"]);
        var site = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "docs", Locale = "en" }, null, ct);
        var resolved = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en", ct));
        Assert.Equal("/en/guide?tab=all#install", (string?)LinkAttrs(resolved.Page.Document["fields"]!["body"]!)["url"]);

        // Moving the target changes the address the link resolves to, with no write to the referrer.
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("section", "Section", author, parent: root));
        (await Routes.MoveAsync(host, guide, new JsonObject { ["parent"] = section })).Expect(HttpStatusCode.OK);
        rest = (await host.Query.GetJson("sites/docs/resolve?path=/en&select=body")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/en/section/guide?tab=all#install", (string?)LinkAttrs(rest["entry"]!["fields"]!["body"]!)["url"]);
        Assert.Equal("/en/section/guide", (string?)LinkAttrs((await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json["fields"]!["body"]!)["ref"]!["sys"]!["url"]);

        // A reader who may not see the target gets no address.
        (await host.Authoring.PostJson($"entries/{guide}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        rest = (await host.Query.GetJson("sites/docs/resolve?path=/en&select=body")).Expect(HttpStatusCode.OK).Json;
        var hidden = LinkAttrs(rest["entry"]!["fields"]!["body"]!);
        Assert.Null(hidden["url"]);
        Assert.Null(hidden["ref"]!["sys"]!["url"]);
        gql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = $$"""{ entry(id: "{{root}}", site: "docs") { ... on Article { body { json } } } }""" })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(LinkAttrs(gql["data"]!["entry"]!["body"]!["json"]!)["url"]);
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var member = (await host.Query.GetJson("sites/docs/resolve?path=/en&select=body", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/en/section/guide?tab=all#install", (string?)LinkAttrs(member["entry"]!["fields"]!["body"]!)["url"]);
    }

}
