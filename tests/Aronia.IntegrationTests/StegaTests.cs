using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.IntegrationTests.GraphQL;

namespace Aronia.IntegrationTests;

/// <summary>
/// Stega marks in the Query API (M17-A, docs/spec/06-api.md#stega-marks, 07-frontend.md#stega): a preview token with
/// <c>Aronia-Stega: 1</c> gets the text a person reads marked with its field's address over REST, <c>batch</c> and
/// GraphQL; published reads, a preview without the header and a host with <c>Aronia:Preview:Stega=false</c> never do;
/// cleaning a marked answer gives the unmarked one back.
/// </summary>
public sealed class StegaTests
{
    private static readonly Guid Article = SampleContent.Id("hello-world");
    private static readonly Guid Author = SampleContent.Id("kari");

    private static Action<HttpRequestMessage> Marked(string? token) => r =>
    {
        if (token is not null)
        {
            PreviewTests.With(token)(r);
        }
        r.Headers.Add("Aronia-Stega", "1");
    };

    private static string Addr(Guid entry, string path) => $"{entry}:en:{path}";

    /// <summary>Every string in a JSON value without its marks, and whether any had one.</summary>
    private static JsonNode? Clean(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Clean(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Clean)]),
        JsonValue v when v.TryGetValue<string>(out var s) => Stega.Clean(s),
        _ => node?.DeepClone(),
    };

    private static int CountMarks(JsonNode? node) => node switch
    {
        JsonObject o => o.Sum(p => CountMarks(p.Value)),
        JsonArray a => a.Sum(CountMarks),
        JsonValue v when v.TryGetValue<string>(out var s) => Stega.Split(s).Count(x => x.Address is not null),
        _ => 0,
    };

    [Fact]
    public async Task A_preview_read_that_asks_gets_readable_text_marked_and_nothing_else()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var path = "sites/main/resolve?path=/news/2027/hello-world";

        var reply = (await host.Query.GetJson(path, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", reply.Header("Aronia-Stega"));
        Assert.Contains("Aronia-Stega", reply.Header("Vary")!, StringComparison.Ordinal);
        var fields = reply.Json["entry"]!["fields"]!;
        Assert.Equal(Addr(Article, "heading"), Stega.Decode((string)fields["heading"]!));
        Assert.Equal(Addr(Article, "summary"), Stega.Decode((string)fields["summary"]!));
        Assert.Equal(Addr(Article, "seo.title"), Stega.Decode((string)fields["seo"]!["title"]!));
        Assert.Equal(Addr(Article, "sections[k:start].headline"), Stega.Decode((string)fields["sections"]![0]!["fields"]!["headline"]!));
        Assert.Equal(Addr(Article, "sections[k:editor].attribution"), Stega.Decode((string)fields["sections"]![1]!["fields"]!["attribution"]!));
        // Rich text: the first text node of each top-level block.
        Assert.Equal(Addr(Article, "body"), Stega.Decode((string)fields["body"]!["content"]![0]!["content"]![0]!["text"]!));
        // Never: slugs, enums, dates, references, sys, keys.
        Assert.Equal("hello-world", (string?)fields["slug"]);
        Assert.Equal("guide", (string?)fields["kind"]);
        Assert.Equal("2027-03-02", (string?)fields["publishedOn"]);
        Assert.Equal("start", (string?)fields["sections"]![0]!["key"]);
        Assert.Equal(0, CountMarks(fields["author"]) + CountMarks(fields["tags"]) + CountMarks(reply.Json["entry"]!["sys"]) + CountMarks(reply.Json["breadcrumbs"]));

        // Cleaning the marked answer gives the unmarked one back (the ETag aside).
        var plain = (await host.Query.GetJson(path, PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.Null(plain.Header("Aronia-Stega"));
        Assert.Equal(0, CountMarks(plain.Json));
        Assert.True(JsonNode.DeepEquals(plain.Json, Clean(reply.Json)), $"{plain.Json.ToJsonString()}\n{Clean(reply.Json)!.ToJsonString()}");
    }

    [Fact]
    public async Task An_expanded_reference_carries_its_own_entrys_addresses()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var reply = (await host.Query.GetJson($"entries/{Article}?site=main&select=heading,author{{name,bio,email}}", Marked(token))).Expect(HttpStatusCode.OK);
        var author = reply.Json["fields"]!["author"]!;
        Assert.Equal(Addr(Author, "name"), Stega.Decode((string)author["fields"]!["name"]!));
        Assert.Equal(Addr(Author, "bio"), Stega.Decode((string)author["fields"]!["bio"]!));

        // A keyed list of objects is addressed by key; a singleton's menu label maps to its field.
        var settings = (await host.Query.GetJson("sites/main/singletons/siteSettings", Marked(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal($"{SampleContent.Id("settings")}:en:menu[k:home].label", Stega.Decode((string)settings["fields"]!["menu"]![0]!["fields"]!["label"]!));
    }

    [Fact]
    public async Task Published_reads_and_previews_that_dont_ask_are_never_marked()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        foreach (var reply in new[]
        {
            await host.Query.GetJson("sites/main/resolve?path=/news/2027/hello-world", Marked(null)),
            await host.Query.GetJson("entries?site=main&type=article&select=heading,summary", Marked(null)),
            await host.Query.GetJson("sites/main/resolve?path=/news/2027/hello-world", PreviewTests.With(token)),
            await host.Query.GetJson("sites/main/resolve?path=/news/2027/hello-world", r => { PreviewTests.With(token)(r); r.Headers.Add("Aronia-Stega", "yes"); }),
        })
        {
            reply.Expect(HttpStatusCode.OK);
            Assert.Equal(0, CountMarks(reply.Json));
            Assert.Null(reply.Header("Aronia-Stega"));
            Assert.DoesNotContain("Aronia-Stega", reply.Header("Vary") ?? "", StringComparison.Ordinal);
        }
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = $"{{ entry(id: \"{Article}\") {{ ... on Article {{ heading author {{ name }} }} }} }}" }, Marked(null)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(0, CountMarks(graphql.Json));
        Assert.Null(graphql.Header("Aronia-Stega"));
    }

    [Fact]
    public async Task Batch_and_graphql_mark_the_same_values_as_rest()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var batch = new JsonObject
        {
            ["page"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/news/2027/hello-world" } },
            ["list"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["select"] = "heading" } },
        };
        var reply = (await host.Query.PostJson("batch", batch, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", reply.Header("Aronia-Stega"));
        Assert.Equal(Addr(Article, "heading"), Stega.Decode((string)reply.Json["page"]!["entry"]!["fields"]!["heading"]!));
        Assert.All(reply.Json["list"]!["items"]!.AsArray(), item => Assert.Equal($"{item!["id"]}:en:heading", Stega.Decode((string)item["fields"]!["heading"]!)));

        var query = $$"""{ entry(id: "{{Article}}", locale: "en") { ... on Article { heading slug kind author { name } tags { label } } } }""";
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = query }, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", graphql.Header("Aronia-Stega"));
        Assert.Contains("Aronia-Stega", graphql.Header("Vary")!, StringComparison.Ordinal);
        var entry = graphql.Json["data"]!["entry"]!;
        Assert.Equal(Addr(Article, "heading"), Stega.Decode((string)entry["heading"]!));
        Assert.Equal(Addr(Author, "name"), Stega.Decode((string)entry["author"]!["name"]!));
        Assert.Equal(Addr(SampleContent.Id("guides"), "label"), Stega.Decode((string)entry["tags"]![0]!["label"]!));
        Assert.Equal("hello-world", (string?)entry["slug"]);
        var plain = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = query }, PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.True(JsonNode.DeepEquals(plain.Json["data"], Clean(graphql.Json["data"])));
    }

    [Fact]
    public async Task A_host_with_stega_off_ignores_the_header()
    {
        await using var host = await SampleContent.StartAsync(new Dictionary<string, string?> { ["Aronia:Preview:Stega"] = "false" });
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var reply = (await host.Query.GetJson("sites/main/resolve?path=/news/2027/hello-world", Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(0, CountMarks(reply.Json));
        Assert.Null(reply.Header("Aronia-Stega"));
    }
}
