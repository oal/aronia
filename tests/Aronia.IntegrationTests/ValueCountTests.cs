using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>GET /entries/counts</c> (docs/spec/06-api.md#counts): how many of a listing's entries have each value of a field,
/// equal to counting each value's listing, and never naming a target the reader doesn't see.
/// </summary>
public sealed class ValueCountTests
{
    private static Action<HttpRequestMessage> As(string token, string? visitor = null) => r =>
    {
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (visitor is not null)
        {
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", visitor);
        }
    };

    private static JsonObject Tag(string name) => new() { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = name } };

    private static JsonArray Refs(params string[] ids) => new([.. ids.Select(i => (JsonNode)i)]);

    private static async Task<JsonObject> CountsAsync(AroniaTestHost host, string query, Action<HttpRequestMessage>? configure = null) =>
        (await host.Query.GetJson("entries/counts?" + query, configure)).Expect(HttpStatusCode.OK).Json;

    /// <summary>The values as text (a stub by its title) with their counts.</summary>
    private static List<(string Value, int Count)> Pairs(JsonObject counts) =>
        [.. counts["items"]!.AsArray().Select(i => (i!["value"] is JsonObject stub ? (string)stub["sys"]!["title"]! : i["value"]!.ToString(), (int)i["count"]!))];

    private static List<string> Tags(JsonObject counts) => [.. counts["meta"]!["cacheTags"]!.AsArray().Select(t => (string)t!)];

    private static async Task<string> PageAsync(AroniaTestHost host, string slug, string parent, JsonObject extra) =>
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, slug, site: "main", parent: parent, extra: extra));

    [Fact]
    public async Task Enums_booleans_and_list_items_count_what_each_values_listing_has()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        // A repeated item counts its entry once, and an entry without any isn't counted.
        await PageAsync(host, "a", home, new() { ["status"] = "published", ["featured"] = true, ["keywords"] = Refs("sea", "ridge", "sea") });
        await PageAsync(host, "b", home, new() { ["status"] = "published", ["keywords"] = Refs("ridge", "it's \"quoted\""), ["readingMinutes"] = 9 });
        await PageAsync(host, "c", home, new() { ["status"] = "inReview", ["keywords"] = Refs("Ridge") });
        // Neither a draft nor a deleted page counts.
        await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", site: "main", parent: home, extra: new() { ["keywords"] = Refs("sea") }));

        const string Pages = "site=main&type=landingPage";
        Assert.Equal([("published", 2), ("draft", 1), ("inReview", 1)], Pairs(await CountsAsync(host, $"{Pages}&by=status")));
        var featured = await CountsAsync(host, $"{Pages}&by=featured");
        Assert.Equal("""[{"value":false,"count":3},{"value":true,"count":1}]""", featured["items"]!.ToJsonString());
        Assert.Equal(["l:main:landingPage:en"], Tags(featured));
        Assert.False((bool)featured["more"]!);

        var keywords = Pairs(await CountsAsync(host, $"{Pages}&by=keywords"));
        Assert.Equal([("ridge", 2), ("Ridge", 1), ("it's \"quoted\"", 1), ("sea", 1)], keywords);
        foreach (var (value, count) in keywords)
        {
            var listed = (await host.Query.GetJson($"entries?{Pages}&where[keywords][contains]={Uri.EscapeDataString(value)}&count=exact")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal((int)listed["total"]!, count);
        }

        // The listing's where, and the most values asked for.
        Assert.Equal([("it's \"quoted\"", 1), ("ridge", 1)], Pairs(await CountsAsync(host, $"{Pages}&by=keywords&where[readingMinutes][gt]=5")));
        Assert.Equal([("ridge", 1), ("sea", 1)], Pairs(await CountsAsync(host, $"{Pages}&by=keywords&where[or][0][featured]=true")));
        var first = await CountsAsync(host, $"{Pages}&by=keywords&limit=2");
        Assert.Equal(keywords[..2], Pairs(first));
        Assert.True((bool)first["more"]!);
        Assert.False((bool)(await CountsAsync(host, $"{Pages}&by=keywords&limit=4"))["more"]!);
        Assert.Empty(Pairs(await CountsAsync(host, $"{Pages}&by=keywords&where[readingMinutes][gt]=500")));

        // The same in a batch, its own problem included.
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["cloud"] = new JsonObject { ["counts"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["by"] = "keywords", ["where"] = new JsonObject { ["featured"] = false }, ["limit"] = 1 } },
            ["bad"] = new JsonObject { ["counts"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["by"] = "heading" } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("\"count\":1", batch.ToJsonString());
        Assert.Contains("notFilterable", batch.ToJsonString());
        Assert.Contains("\"more\":true", batch.ToJsonString());
    }

    [Fact]
    public async Task References_count_as_stubs_in_the_locale_and_changes_to_their_targets_reach_the_answer()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var hiking = await Entries.CreateAndPublishAsync(host, Tag("Hiking"));
        var camping = await Entries.CreateAndPublishAsync(host, Tag("Camping"));
        var unused = await Entries.CreateAndPublishAsync(host, Tag("Unused"));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        (await host.Authoring.PostJson($"entries/{hiking}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["label"] = "Fottur" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{hiking}/publish")).Expect(HttpStatusCode.OK);
        await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root, extra: new() { ["tags"] = Refs(hiking, camping) }));
        await Entries.CreateAndPublishAsync(host, Entries.Article("two", "Two", other, parent: root, extra: new() { ["tags"] = Refs(hiking) }));

        var tags = await CountsAsync(host, "site=docs&type=article&by=tags&locale=en");
        Assert.Equal([("Hiking", 2), ("Camping", 1)], Pairs(tags));
        var stub = tags["items"]![0]!["value"]!;
        Assert.Equal((hiking, "tag"), ((string)stub["id"]!, (string)stub["type"]!));
        Assert.Contains("l:docs:article:en", Tags(tags));
        Assert.Contains("l:docs:tag:en", Tags(tags));
        Assert.Contains($"e:{hiking}", Tags(tags));
        Assert.DoesNotContain($"e:{unused}", Tags(tags));
        Assert.Equal([("Kari", 2), ("Ola", 1)], Pairs(await CountsAsync(host, "site=docs&type=article&by=author&locale=en")));

        // nb falls back to en for the articles as a listing does, and a target reads in nb where it can.
        var nb = (int)(await host.Query.GetJson("entries?site=docs&type=article&locale=nb&count=exact")).Expect(HttpStatusCode.OK).Json["total"]!;
        Assert.Equal(nb == 0 ? [] : new[] { ("Fottur", 2), ("Camping", 1) }, Pairs(await CountsAsync(host, "site=docs&type=article&by=tags&locale=nb")));

        // A target taken down is left out before the limit, so what is left fills it.
        (await host.Authoring.PostJson($"entries/{hiking}/unpublish")).Expect(HttpStatusCode.OK);
        var left = await CountsAsync(host, "site=docs&type=article&by=tags&locale=en&limit=1");
        Assert.Equal([("Camping", 1)], Pairs(left));
        Assert.False((bool)left["more"]!);
        Assert.DoesNotContain(hiking, left.ToJsonString());
        Assert.Contains("l:docs:tag:en", Tags(left));
    }

    [Fact]
    public async Task A_target_or_an_entry_the_reader_doesnt_see_isnt_counted_and_a_hidden_field_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var open = await Entries.CreateAndPublishAsync(host, Tag("Open"));
        var closed = await Entries.CreateAndPublishAsync(host, Tag("Closed"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root, extra: new() { ["tags"] = Refs(open, closed) }));
        var two = await Entries.CreateAndPublishAsync(host, Entries.Article("two", "Two", author, parent: root, extra: new() { ["tags"] = Refs(closed) }));
        foreach (var id in new[] { closed, two })
        {
            (await host.Authoring.PostJson($"entries/{id}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Front end", ["site"] = "docs", ["groups"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;

        const string ByTag = "site=docs&type=article&by=tags&locale=en";
        var anonymous = await CountsAsync(host, ByTag + "&limit=1");
        Assert.Equal([("Open", 1)], Pairs(anonymous));
        Assert.False((bool)anonymous["more"]!);
        Assert.DoesNotContain(closed, anonymous.ToJsonString());
        Assert.Equal([("Open", 1)], Pairs(await CountsAsync(host, ByTag, As(token, "public"))));
        Assert.Equal([("Closed", 2), ("Open", 1)], Pairs(await CountsAsync(host, ByTag, As(token, "members"))));
        Assert.Equal([("Kari", 2)], Pairs(await CountsAsync(host, "site=docs&type=article&by=author&locale=en")));
        Assert.Equal([("Kari", 3)], Pairs(await CountsAsync(host, "site=docs&type=article&by=author&locale=en", As(token, "members"))));

        // A where on a field the reader doesn't get is refused here too, rather than answering by it.
        (await host.Query.GetJson($"entries/counts?{ByTag}&where[memberNote][exists]=true")).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        // A text field can't be counted by whoever asks.
        (await host.Query.GetJson("entries/counts?site=docs&type=article&by=memberNote")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
    }

    [Fact]
    public async Task A_preview_counts_what_publishing_its_layers_would()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var live = await Entries.CreateAndPublishAsync(host, Tag("Live"));
        var one = await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root, extra: new() { ["tags"] = Refs(live) }));
        var cs = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Tags" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var body = Tag("New");
        body["changeset"] = cs;
        var added = await Entries.CreateAsync(host, body);
        (await host.Authoring.PatchJson($"entries/{one}", new JsonObject { ["locale"] = "en", ["changeset"] = cs, ["set"] = new JsonObject { ["tags"] = Refs(live, added) } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["tags"] = Refs(live) } })).Expect(HttpStatusCode.OK);

        const string ByTag = "site=docs&type=article&by=tags&locale=en";
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true, cs);
        var preview = await CountsAsync(host, ByTag, PreviewTests.With(token));
        Assert.Equal([("Live", 2), ("New", 1)], Pairs(preview));
        Assert.Equal([("Live", 1)], Pairs(await CountsAsync(host, ByTag)));

        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(Pairs(preview), Pairs(await CountsAsync(host, ByTag)));
    }

    [Theory]
    [InlineData("by=status", "badInput")]
    [InlineData("type=landingPage", "badInput")]
    [InlineData("type=landingPage&by=nothing", "notFilterable")]
    [InlineData("type=landingPage&by=rating", "notFilterable")]
    [InlineData("type=landingPage&by=history", "notFilterable")]
    [InlineData("type=landingPage&by=summary", "notFilterable")]
    [InlineData("type=landingPage&by=readingMinutes", "notFilterable")]
    [InlineData("type=landingPage&by=publishedAt", "notFilterable")]
    [InlineData("type=landingPage,product&by=status", "notFilterable")]
    [InlineData("type=landingPage&by=status&sort=status", "badInput")]
    [InlineData("type=landingPage&by=status&limit=501", "badInput")]
    public async Task What_cant_be_counted_is_a_typed_problem(string query, string reason)
    {
        await using var host = await Hosts.StartAsync();
        (await host.Query.GetJson("entries/counts?site=main&" + query)).Problem(HttpStatusCode.BadRequest, "usage", reason);
    }
}
