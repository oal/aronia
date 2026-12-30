using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// An entry's history by what was saved or published together (docs/spec/03-content-model.md#history): one item for a language with the shared
/// fields, the versions that are the entry as it was then, and restoring both in one write.
/// </summary>
public sealed class WholeHistoryTests
{
    private static async Task<JsonArray> TogetherAsync(AroniaTestHost host, string id, string query = "") =>
        (await host.Authoring.GetJson($"entries/{id}/versions?locale=en&together=true{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

    private static async Task SetAsync(AroniaTestHost host, string id, JsonObject set, string? changeset = null)
    {
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var patch = new JsonObject { ["locale"] = "en", ["set"] = set };
        if (changeset is not null)
        {
            patch["changeset"] = changeset;
        }
        (await host.Authoring.PatchJson($"entries/{id}", patch)).Expect(HttpStatusCode.OK);
    }

    private static async Task PublishAsync(AroniaTestHost host, string id)
    {
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
    }

    private static string Locales(JsonNode? item) => string.Join(", ", item!["whole"]!.AsArray().Select(w => (string?)w!["locale"] ?? "shared"));

    private static string Fields(JsonNode? item) =>
        string.Join(", ", item!["whole"]!.AsArray().SelectMany(w => JsonAssert.Strings(w!["changedFields"])).Order(StringComparer.Ordinal));

    private static async Task<string> ArticleAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        return await Entries.CreateAsync(host, Entries.Article("hello", "Hello", author, parent: root,
            extra: new JsonObject { ["summary"] = "First", ["publishedOn"] = "2027-01-01" }));
    }

    [Fact]
    public async Task What_was_published_together_is_one_item_with_the_entry_as_it_was_then()
    {
        await using var host = await Hosts.StartAsync();
        var id = await ArticleAsync(host);
        await PublishAsync(host, id);
        await SetAsync(host, id, new JsonObject { ["heading"] = "Hello again" });
        await PublishAsync(host, id);
        await SetAsync(host, id, new JsonObject { ["publishedOn"] = "2027-02-02" });
        await PublishAsync(host, id);
        await SetAsync(host, id, new JsonObject { ["summary"] = "Fourth", ["publishedOn"] = "2027-03-03" });
        await PublishAsync(host, id);

        var items = await TogetherAsync(host, id, "&kind=published");
        Assert.Equal(4, items.Count);
        var (fourth, third, second, first) = (items[0]!, items[1]!, items[2]!, items[3]!);

        // Both parts in one publish: one item, the language's version first, what each changed.
        Assert.Equal("en, shared", Locales(fourth));
        Assert.Equal("publishedOn, summary", Fields(fourth));
        Assert.All(fourth["whole"]!.AsArray(), w => Assert.True((bool)w!["made"]! && (bool)w["current"]! && !(bool)w["first"]!));
        // Only one part: the other is the one the entry had then, not the newest.
        Assert.Equal("shared, en", Locales(third));
        Assert.Equal("publishedOn", Fields(third));
        Assert.Equal((string?)second["id"], (string?)third["whole"]![1]!["id"]);
        Assert.False((bool)third["whole"]![1]!["made"]!);
        Assert.Equal("heading", Fields(second));
        Assert.Equal((string?)first["whole"]![1]!["id"], (string?)second["whole"]![1]!["id"]);
        // The first version of each part.
        Assert.All(first["whole"]!.AsArray(), w => Assert.True((bool)w!["first"]!));
        Assert.Contains("heading", Fields(first));

        // Page by page gives the same items, and a language of its own isn't in another's.
        var paged = new List<string?>();
        string? cursor = null;
        do
        {
            var page = (await host.Authoring.GetJson($"entries/{id}/versions?locale=en&together=true&kind=published&limit=1{(cursor is null ? "" : $"&cursor={cursor}")}")).Expect(HttpStatusCode.OK).Json;
            paged.Add((string?)Assert.Single(page["items"]!.AsArray())!["id"]);
            Assert.Equal(items[paged.Count - 1]!["whole"]!.ToJsonString(), page["items"]![0]!["whole"]!.ToJsonString());
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(items.Select(i => (string?)i!["id"]), paged);

        (await host.Authoring.GetJson($"entries/{id}/versions?locale=invariant&together=true")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        // Without it, a version is an item, as before.
        var plain = (await host.Authoring.GetJson($"entries/{id}/versions?kind=published")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(6, plain.Count);
        Assert.Null(plain[0]!["whole"]);
    }

    [Fact]
    public async Task A_saved_draft_has_the_other_part_as_its_own_draft_had_it()
    {
        await using var host = await Hosts.StartAsync();
        var id = await ArticleAsync(host);
        await PublishAsync(host, id);
        await SetAsync(host, id, new JsonObject { ["summary"] = "Draft", ["publishedOn"] = "2027-02-02" });
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["locale"] = "en", ["note"] = "Both" })).Expect(HttpStatusCode.Created);

        var saved = (await TogetherAsync(host, id))[0]!;
        Assert.Equal("Both", (string?)saved["note"]);
        Assert.Equal("en, shared", Locales(saved));
        Assert.Equal("publishedOn, summary", Fields(saved));

        // A changeset's save doesn't take the shared draft's: its shared fields are the published ones.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Other" })).Expect(HttpStatusCode.Created).Json["id"]!;
        await SetAsync(host, id, new JsonObject { ["heading"] = "In the changeset" }, changeset);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.Created);
        var items = await TogetherAsync(host, id);
        Assert.Equal(changeset, (string?)items[0]!["changeset"]);
        Assert.Equal((string?)items[^1]!["whole"]![1]!["id"], (string?)items[0]!["whole"]![1]!["id"]);

        // A shared field drafted before the save and kept in no version: the draft still has it, so none is named.
        await PublishAsync(host, id);
        await SetAsync(host, id, new JsonObject { ["publishedOn"] = "2027-05-05" });
        await SetAsync(host, id, new JsonObject { ["summary"] = "Later" });
        host.Clock.Advance(TimeSpan.FromMinutes(30));
        await SetAsync(host, id, new JsonObject { ["summary"] = "Later still" });
        var autosave = (await TogetherAsync(host, id))[0]!;
        Assert.Equal("autosave", (string?)autosave["reason"]);
        Assert.Equal("en", Locales(autosave));
    }

    [Fact]
    public async Task A_change_taken_back_is_in_no_later_row()
    {
        await using var host = await Hosts.StartAsync();
        var id = await ArticleAsync(host);
        await PublishAsync(host, id);
        foreach (var set in new JsonObject[] { new() { ["publishedOn"] = "2027-09-09" }, new() { ["publishedOn"] = "2027-01-01" }, new() { ["heading"] = "H1" }, new() { ["heading"] = "H2" } })
        {
            host.Clock.Advance(TimeSpan.FromMinutes(30));
            await SetAsync(host, id, set);
        }

        // Setting the date back to the published one leaves no draft of it, so H1 stood beside what is published.
        var items = await TogetherAsync(host, id);
        var published = items.Single(i => (string?)i!["kind"] == "published")!;
        Assert.Equal("autosave", (string?)items[0]!["reason"]);
        Assert.Equal("en, shared", Locales(items[0]));
        Assert.True((bool)items[0]!["wholeKnown"]!);
        Assert.Equal((string?)published["whole"]!.AsArray().Single(w => w!["locale"] is null)!["id"], (string?)items[0]!["whole"]![1]!["id"]);
    }

    [Fact]
    public async Task A_row_says_when_no_version_holds_the_other_part()
    {
        await using var host = await Hosts.StartAsync();
        var id = await ArticleAsync(host);
        await PublishAsync(host, id);
        // Two dates within one autosave: the first, which H1 stood beside, is kept in no version.
        await SetAsync(host, id, new JsonObject { ["publishedOn"] = "2027-02-02" });
        await SetAsync(host, id, new JsonObject { ["heading"] = "H1" });
        await SetAsync(host, id, new JsonObject { ["publishedOn"] = "2027-03-03" });
        host.Clock.Advance(TimeSpan.FromMinutes(30));
        await SetAsync(host, id, new JsonObject { ["heading"] = "H2" });

        var row = (await TogetherAsync(host, id)).First(i => (string?)i!["kind"] != "published" && i["whole"]!.AsArray().Any(w => (bool)w!["made"]! && (string?)w["locale"] == "en"))!;
        Assert.Equal("en", Locales(row));
        Assert.False((bool)row["wholeKnown"]!);
    }

    [Fact]
    public async Task Both_parts_are_restored_in_one_write_or_neither()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:writer:0"] = "content.read",
            ["Aronia:Access:Roles:writer:1"] = "content.write",
        });
        var id = await ArticleAsync(host);
        await SetAsync(host, id, new JsonObject { ["seo.title"] = "Search" });
        await PublishAsync(host, id);
        await SetAsync(host, id, new JsonObject { ["heading"] = "Hello again", ["publishedOn"] = "2027-02-02" });
        await PublishAsync(host, id);
        var whole = (await TogetherAsync(host, id, "&kind=published"))[1]!["whole"]!;
        var (text, fields) = ((string)whole[0]!["id"]!, (string)whole[1]!["id"]!);
        var before = (await host.Authoring.GetJson($"entries/{id}?locale=en")).Json;

        // Versions that aren't the two parts of one entry are refused.
        (await host.Authoring.PostJson($"entries/{id}/versions/{text}/restore", new JsonObject { ["with"] = text, ["target"] = "shared" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson($"entries/{id}/versions/{text}/restore", new JsonObject { ["with"] = Guid.NewGuid().ToString(), ["target"] = "shared" }))
            .Problem(HttpStatusCode.NotFound, "not_found", "version");
        // A right the writer lacks for one part's field keeps both as they are.
        await SetAsync(host, id, new JsonObject { ["seo.title"] = "Other" });
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Writer", ["roles"] = new JsonArray("writer"), ["scopes"] = new JsonArray("content:read", "content:write"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var writer = host.CreateAuthoringClient(token);
        (await writer.PostJson($"entries/{id}/versions/{fields}/restore", new JsonObject { ["with"] = text, ["target"] = "shared" }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal("2027-02-02", (string?)(await host.Authoring.GetJson($"entries/{id}?locale=en")).Json["fields"]!["publishedOn"]);

        var revision = (long)(await host.Authoring.GetJson($"entries/{id}?locale=en")).Json["sys"]!["revision"]!;
        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{fields}/restore", new JsonObject { ["with"] = text, ["target"] = "shared", ["baseRevision"] = revision }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(revision + 1, (long)restored["entry"]!["sys"]!["revision"]!);
        Assert.Equal("Hello", (string?)restored["entry"]!["fields"]!["heading"]);
        Assert.Equal("Search", (string?)restored["entry"]!["fields"]!["seo"]!["title"]);
        Assert.Equal("2027-01-01", (string?)restored["entry"]!["fields"]!["publishedOn"]);
        Assert.NotEqual((string?)before["fields"]!["heading"], (string?)restored["entry"]!["fields"]!["heading"]);

        // Fields may be of either part.
        var one = (await host.Authoring.PostJson($"entries/{id}/versions/{(await TogetherAsync(host, id, "&kind=published"))[0]!["id"]}/restore",
            new JsonObject { ["with"] = (await TogetherAsync(host, id, "&kind=published"))[0]!["whole"]![1]!["id"]!.DeepClone(), ["fields"] = new JsonArray("publishedOn"), ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Hello", (string?)one["entry"]!["fields"]!["heading"]);
        Assert.Equal("2027-02-02", (string?)one["entry"]!["fields"]!["publishedOn"]);
    }
}
