using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Where used for an entry whose part is not published: its draft's references over the last published version's, as
/// entries.get shows its values.
/// </summary>
public sealed class WhereUsedUnpublishedTests
{
    private static async Task<JsonArray> ReferencesAsync(AroniaTestHost host, string entry, string query = "") =>
        (await host.Authoring.GetJson($"entries/{entry}/references{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

    private static JsonObject InternalLink(string target) => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "the guide", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] } ] }
        """)!.AsObject();

    [Fact]
    public async Task Where_used_lists_an_unpublished_entrys_references_until_its_draft_changes_them()
    {
        await using var host = await Hosts.StartAsync();
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", kari, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));

        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);

        // entries.get still shows the article's author; where used lists it from the last version.
        var got = (await host.Authoring.GetJson($"entries/{article}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(kari, (string?)got["fields"]!["author"]!["id"]);
        var incoming = await ReferencesAsync(host, kari);
        var row = Assert.Single(incoming)!;
        Assert.Equal(article, (string?)row["from"]!["id"]);
        Assert.Equal("author", (string?)row["path"]);
        Assert.False((bool)row["published"]!);
        Assert.False((bool)row["draft"]!);
        Assert.Null(row["changeset"]);
        Assert.Equal("Guide", (string?)row["summary"]!["title"]);
        Assert.Equal("unpublished", (string?)row["summary"]!["status"]);
        var tagRow = Assert.Single(await ReferencesAsync(host, tag))!;
        Assert.Equal("tags", (string?)tagRow["path"]);
        Assert.False((bool)tagRow["published"]!);
        Assert.False((bool)tagRow["draft"]!);
        Assert.Empty(await ReferencesAsync(host, kari, "?published=true"));
        Assert.Empty(await ReferencesAsync(host, tag, "?published=true"));

        // Outgoing references show the same, from the article's own values.
        var outgoing = await ReferencesAsync(host, article, "?direction=out");
        var toKari = Assert.Single(outgoing, r => (string?)r!["to"]!["id"] == kari)!;
        Assert.Equal("author", (string?)toKari["path"]);
        Assert.False((bool)toKari["published"]!);
        Assert.False((bool)toKari["draft"]!);
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == tag && (string?)r["path"] == "tags" && !(bool)r["published"]! && !(bool)r["draft"]!);
        Assert.Empty(await ReferencesAsync(host, article, "?direction=out&published=true"));

        // Editing another field keeps the last version's references.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Revised" } })).Expect(HttpStatusCode.OK);
        row = Assert.Single(await ReferencesAsync(host, kari))!;
        Assert.False((bool)row["published"]!);
        Assert.False((bool)row["draft"]!);
        Assert.Equal("Revised", (string?)row["summary"]!["title"]);
        Assert.Single(await ReferencesAsync(host, tag));

        // Changing the author in the draft replaces the last version's author, while tags stay from the last version.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["author"] = ola } })).Expect(HttpStatusCode.OK);
        Assert.Empty(await ReferencesAsync(host, kari));
        var toOla = Assert.Single(await ReferencesAsync(host, ola))!;
        Assert.Equal(article, (string?)toOla["from"]!["id"]);
        Assert.Equal("author", (string?)toOla["path"]);
        Assert.False((bool)toOla["published"]!);
        Assert.True((bool)toOla["draft"]!);
        tagRow = Assert.Single(await ReferencesAsync(host, tag))!;
        Assert.False((bool)tagRow["published"]!);
        Assert.False((bool)tagRow["draft"]!);
        outgoing = await ReferencesAsync(host, article, "?direction=out");
        Assert.DoesNotContain(outgoing, r => (string?)r!["to"]!["id"] == kari);
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == ola && (bool)r["draft"]! && !(bool)r["published"]!);
        Assert.Contains(outgoing, r => (string?)r!["to"]!["id"] == tag && !(bool)r["draft"]! && !(bool)r["published"]!);

        // Removing the tags in the draft removes them from where used too.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["unset"] = new JsonArray("tags") })).Expect(HttpStatusCode.OK);
        Assert.Empty(await ReferencesAsync(host, tag));

        // Publishing again makes the draft's references published ones.
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        toOla = Assert.Single(await ReferencesAsync(host, ola))!;
        Assert.True((bool)toOla["published"]!);
        Assert.False((bool)toOla["draft"]!);
        Assert.Empty(await ReferencesAsync(host, tag));
    }

    [Fact]
    public async Task Where_used_keeps_the_unpublished_variants_references_and_drops_deleted_entries_until_restored()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, extra: new JsonObject { ["body"] = InternalLink(tag) }));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["slug"] = "veiledning", ["heading"] = "Veiledning", ["body"] = InternalLink(tag) },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        // Unpublishing one variant keeps its references, flagged as neither published nor a draft.
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var incoming = await ReferencesAsync(host, tag);
        Assert.Equal(2, incoming.Count);
        var en = incoming.Single(r => (string?)r!["locale"] == "en")!;
        var nb = incoming.Single(r => (string?)r!["locale"] == "nb")!;
        Assert.True((bool)en["published"]!);
        Assert.False((bool)en["draft"]!);
        Assert.False((bool)nb["published"]!);
        Assert.False((bool)nb["draft"]!);
        Assert.Equal("body", (string?)nb["path"]);
        Assert.Single(await ReferencesAsync(host, tag, "?published=true"));
        Assert.Equal(article, (string?)Assert.Single(await ReferencesAsync(host, author))!["from"]!["id"]);

        // Deleting takes an entry out of both directions; restoring brings its last version's references back.
        (await host.Authoring.PostJson($"entries/{article}/delete", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        Assert.Empty(await ReferencesAsync(host, tag));
        Assert.Empty(await ReferencesAsync(host, author));
        (await host.Authoring.GetJson($"entries/{article}/references?direction=out")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.PostJson($"entries/{article}/restore")).Expect(HttpStatusCode.OK);
        var restored = await ReferencesAsync(host, tag);
        Assert.Equal(2, restored.Count);
        Assert.All(restored, r =>
        {
            Assert.Equal(article, (string?)r!["from"]!["id"]);
            Assert.False((bool)r["published"]!);
            Assert.False((bool)r["draft"]!);
        });
        Assert.False((bool)Assert.Single(await ReferencesAsync(host, author))!["published"]!);
    }

    [Fact]
    public async Task A_changeset_that_unpublishes_an_entry_keeps_its_references_in_where_used()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author));
        var changeset = await Cs.CreateAsync(host, "Take the guide down");
        (await host.Authoring.PostJson($"entries/{article}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.True((bool)Assert.Single(await ReferencesAsync(host, author))!["published"]!);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var row = Assert.Single(await ReferencesAsync(host, author))!;
        Assert.Equal(article, (string?)row["from"]!["id"]);
        Assert.False((bool)row["published"]!);
        Assert.False((bool)row["draft"]!);
    }
}
