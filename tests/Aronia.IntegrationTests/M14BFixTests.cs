using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M14-B verifier's fixes: where used for an entry created in a changeset; where-used cursors signed and bound to
/// their walk, with no row skipped when rows tie on the rest of the key; and an asset without a title named by its
/// file everywhere (documents, entries.find and its title sort, entries.search, where used).
/// </summary>
public sealed class M14BFixTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private Task<AroniaTestHost> StartWithBlobsAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());

    private static JsonObject Links(string target, int count)
    {
        var content = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            content.Add(JsonNode.Parse($$"""
                { "type": "paragraph", "content": [ { "type": "text", "text": "link {{i}}", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] }
                """));
        }
        return new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = content };
    }

    private static async Task<List<JsonNode>> AllPagesAsync(AroniaTestHost host, string entry, string query, int limit)
    {
        var rows = new List<JsonNode>();
        string? cursor = null;
        do
        {
            var page = (await host.Authoring.GetJson($"entries/{entry}/references?limit={limit}{query}" + (cursor is null ? "" : $"&cursor={cursor}"))).Expect(HttpStatusCode.OK).Json;
            Assert.True(page["items"]!.AsArray().Count <= limit);
            rows.AddRange(page["items"]!.AsArray().Select(i => i!.DeepClone()));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        return rows;
    }

    [Fact]
    public async Task Where_used_finds_an_entry_created_in_the_changeset_it_names()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var changeset = await Cs.CreateAsync(host, "New author");
        var authorBody = Entries.Author("Ola");
        authorBody["changeset"] = changeset;
        var author = await Entries.CreateAsync(host, authorBody);
        var articleBody = Entries.Article("by-ola", "By Ola", author, parent: root);
        articleBody["changeset"] = changeset;
        var article = await Entries.CreateAsync(host, articleBody);

        var page = (await host.Authoring.GetJson($"entries/{author}/references?changeset={changeset}")).Expect(HttpStatusCode.OK).Json;
        var item = Assert.Single(page["items"]!.AsArray())!;
        Assert.Equal(article, (string?)item["from"]!["id"]);
        Assert.Equal(changeset, (string?)item["changeset"]);
        Assert.Equal("By Ola", (string?)item["summary"]!["title"]);

        // Outside its changeset the entry doesn't exist, and a changeset that doesn't exist is named as such.
        (await host.Authoring.GetJson($"entries/{author}/references")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"entries/{author}/references?changeset={Guid.NewGuid()}")).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
    }

    [Fact]
    public async Task Where_used_pages_rows_that_tie_on_the_rest_of_the_key_each_once()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        // Each article references the author three times: its author field, and two links in its body (one field
        // path, so those two rows agree on everything but their identity).
        var articles = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            articles.Add(await Entries.CreateAsync(host, Entries.Article($"twice-{i}", $"Twice {i}", author, parent: root, extra: new JsonObject { ["body"] = Links(author, 2) })));
        }
        var everything = await AllPagesAsync(host, author, "", 200);
        foreach (var article in articles)
        {
            Assert.Equal(2, everything.Count(r => (string?)r["from"]!["id"] == article && (string?)r["path"] == "body"));
        }
        // A page boundary falls between every pair of tied rows: none is skipped or repeated.
        for (var limit = 1; limit <= 3; limit++)
        {
            var paged = await AllPagesAsync(host, author, "", limit);
            Assert.Equal(everything.Select(Key), paged.Select(Key));
        }
        // Outgoing pages too.
        var outgoing = await AllPagesAsync(host, articles[0], "&direction=out", 200);
        Assert.Equal(outgoing.Select(Key), (await AllPagesAsync(host, articles[0], "&direction=out", 1)).Select(Key));
        Assert.Equal(3, outgoing.Count(r => (string?)r["to"]!["id"] == author));

        static string Key(JsonNode r) => $"{r["from"]!["id"]}|{r["to"]!["id"]}|{r["locale"]}|{r["draft"]}|{r["changeset"]}|{r["path"]}";
    }

    [Fact]
    public async Task A_where_used_cursor_is_signed_and_bound_to_its_entry_direction_and_layer()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        for (var i = 0; i < 3; i++)
        {
            await Entries.CreateAsync(host, Entries.Article($"a{i}", $"A{i}", author, parent: root));
        }
        var other = await Entries.CreateAndPublishAsync(host, Entries.Author("Other"));
        var changeset = await Cs.CreateAsync(host, "Elsewhere");
        var first = (await host.Authoring.GetJson($"entries/{author}/references?limit=1")).Expect(HttpStatusCode.OK).Json;
        var cursor = (string)first["next"]!;
        (await host.Authoring.GetJson($"entries/{author}/references?limit=1&cursor={cursor}")).Expect(HttpStatusCode.OK);

        // Another entry, direction, published flag or layer.
        foreach (var query in new[]
                 {
                     $"entries/{other}/references?cursor={cursor}",
                     $"entries/{author}/references?direction=out&cursor={cursor}",
                     $"entries/{author}/references?published=true&cursor={cursor}",
                     $"entries/{author}/references?changeset={changeset}&cursor={cursor}",
                 })
        {
            (await host.Authoring.GetJson(query)).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }

        // Any byte changed, the tag dropped, or nonsense.
        var bytes = Convert.FromBase64String(Pad(cursor.Replace('-', '+').Replace('_', '/')));
        for (var at = 0; at < bytes.Length; at += 7)
        {
            var tampered = (byte[])bytes.Clone();
            tampered[at] ^= 0x01;
            (await host.Authoring.GetJson($"entries/{author}/references?cursor={Url(tampered)}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }
        (await host.Authoring.GetJson($"entries/{author}/references?cursor={Url(bytes[..^16])}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Authoring.GetJson($"entries/{author}/references?cursor=x")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        // An unsigned cursor in the old layout isn't one either.
        var old = Url(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', "w", Guid.NewGuid().ToString("N"), "en", "0", Guid.Empty.ToString("N"), "author")));
        (await host.Authoring.GetJson($"entries/{author}/references?cursor={old}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        static string Pad(string text) => text + new string('=', (4 - text.Length % 4) % 4);
        static string Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [Fact]
    public async Task An_asset_without_a_title_goes_by_its_file_name_everywhere_but_its_fields()
    {
        await using var host = await StartWithBlobsAsync();
        var size = 40;
        async Task<string> ImageAsync(string fileName, string? alt)
        {
            // Blobs are content-addressed (and keep the first upload's name): each image its own bytes.
            var upload = (await MediaTests.UploadAsync(host, MediaTests.Jpeg(size++, 48), fileName)).Expect(HttpStatusCode.Created).Json;
            var fields = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = (string)upload["blob"]!["sha256"]! } };
            if (alt is not null)
            {
                fields["alt"] = alt;
            }
            return await Entries.CreateAsync(host, new JsonObject { ["type"] = "image", ["fields"] = fields });
        }
        var lake = await ImageAsync("a-lake.jpg", null);
        var described = await ImageAsync("zz.jpg", "B: a described image");
        var hill = await ImageAsync("c-hill.jpg", "  ");

        // entries.get: the title, while the alt text stays as written.
        var got = (await host.Authoring.GetJson($"entries/{lake}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("a-lake.jpg", (string?)got["sys"]!["title"]);
        Assert.Null(got["fields"]!["alt"]);
        Assert.Equal("c-hill.jpg", (string?)(await host.Authoring.GetJson($"entries/{hill}")).Expect(HttpStatusCode.OK).Json["sys"]!["title"]);

        // entries.find's rows, its title sort (the find keys) and its title filter.
        var sorted = (await host.Authoring.GetJson("entries?type=image&sort=title")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal([lake, described, hill], sorted.Select(r => (string?)r!["id"]));
        Assert.Equal(["a-lake.jpg", "B: a described image", "c-hill.jpg"], sorted.Select(r => (string?)r!["title"]));
        Assert.Equal(lake, (string?)Assert.Single((await host.Authoring.GetJson("entries?type=image&q=lake")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!["id"]);

        // entries.search (the draft search documents), and after publishing the published documents.
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(Ct);
        var hit = Assert.Single((await host.Authoring.GetJson("entries/search?q=a-lake.jpg")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
        Assert.Equal("a-lake.jpg", (string?)hit["entry"]!["title"]);
        (await host.Authoring.PostJson($"entries/{lake}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("a-lake.jpg", await Database.ScalarTextAsync(host, "SELECT doc -> 'sys' ->> 'title' FROM aronia.published_documents WHERE entry_id = $1::uuid", lake));

        // Where used names it so in an article's outgoing references.
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("with-hero", "With a hero", author, parent: root, extra: new JsonObject { ["hero"] = lake }));
        var outgoing = (await host.Authoring.GetJson($"entries/{article}/references?direction=out")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal("a-lake.jpg", (string?)outgoing.Single(r => (string?)r!["to"]!["id"] == lake)!["summary"]!["title"]);
    }
}
