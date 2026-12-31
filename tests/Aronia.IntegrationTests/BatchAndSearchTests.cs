using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Search;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Batch (ADR 0018) and full-text search (docs/spec/10-platform.md#search) on the Query API.</summary>
public sealed class BatchAndSearchTests
{
    private static List<string> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    /// <summary>
    /// The deepest content the model allows (rich text at the depth limit, inside a component list, inside a component
    /// embedded in rich text) reads back through every Query API path that wraps it, batch included: no JSON-depth failure.
    /// </summary>
    [Fact]
    public async Task Rich_text_inside_a_component_inside_rich_text_reads_back_through_batch()
    {
        await using var host = await Hosts.StartAsync();
        // Depth 20: the document, 17 block quotes, a paragraph, and a text node with a link mark.
        JsonObject node = new() { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text", ["text"] = "Deep", ["marks"] = new JsonArray(new JsonObject { ["type"] = "link", ["attrs"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" } }),
        }) };
        for (var i = 0; i < 17; i++)
        {
            node = new JsonObject { ["type"] = "blockquote", ["content"] = new JsonArray(node) };
        }
        var answer = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(node) };
        var faq = new JsonObject
        {
            ["type"] = "component",
            ["attrs"] = new JsonObject
            {
                ["componentType"] = "faq",
                ["fields"] = new JsonObject { ["items"] = new JsonArray(new JsonObject { ["type"] = "faqItem", ["fields"] = new JsonObject { ["question"] = "Q?", ["answer"] = answer } }) },
            },
        };
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("deep", "Deep", site: "main", extra: new JsonObject
        {
            ["content"] = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(faq) },
        }));

        string? DeepText(JsonNode? entry)
        {
            JsonNode? n = entry!["fields"]!["content"]!["content"]![0]!["attrs"]!["fields"]!["items"]![0]!["fields"]!["answer"]!["content"]![0];
            for (var i = 0; i < 17; i++)
            {
                n = n!["content"]![0];
            }
            return (string?)n!["content"]![0]!["text"];
        }
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["one"] = new JsonObject { ["entry"] = new JsonObject { ["id"] = page, ["site"] = "main" } },
            ["page"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/" } },
            ["list"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage" } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Deep", DeepText(batch["one"]!["entry"] ?? batch["one"]));
        Assert.Equal("Deep", DeepText(batch["page"]!["entry"]));
        Assert.Equal("Deep", DeepText(batch["list"]!["items"]![0]));
        var single = (await host.Query.GetJson($"entries/{page}?site=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Deep", DeepText(single["entry"] ?? single));
        var authoring = (await host.Authoring.GetJson($"entries/{page}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Deep", DeepText(authoring["entry"] ?? authoring));
    }

    /// <summary>JSON with object keys sorted, as the client encodes a batch.</summary>
    private static string Canonical(JsonNode node) => Sort(node)!.ToJsonString();

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Sort)]),
        _ => node?.DeepClone(),
    };

    [Fact]
    public async Task A_batch_returns_what_each_sub_query_returns_alone_with_merged_tags_and_one_etag()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-02-01" }));
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);

        var singles = new (string Name, string Url, JsonObject Sub)[]
        {
            ("page", "sites/docs/resolve?path=/en/child&select=heading,author{name}",
                new JsonObject { ["resolve"] = new JsonObject { ["site"] = "docs", ["path"] = "/en/child", ["select"] = "heading,author{name}" } }),
            ("list", "entries?site=docs&type=article&where[publishedOn][gte]=2027-01-01&sort=-publishedOn,title&limit=1&select=heading",
                new JsonObject { ["entries"] = new JsonObject { ["site"] = "docs", ["type"] = "article", ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-01-01" } },
                    ["sort"] = new JsonArray("-publishedOn", "title"), ["limit"] = 1, ["select"] = "heading" } }),
            ("one", $"entries/{author}?site=docs", new JsonObject { ["entry"] = new JsonObject { ["site"] = "docs", ["id"] = author } }),
            ("tree", "sites/docs/tree?depth=1&select=heading", new JsonObject { ["tree"] = new JsonObject { ["site"] = "docs", ["depth"] = 1, ["select"] = "heading" } }),
            ("routes", "sites/docs/routes?locale=en", new JsonObject { ["routes"] = new JsonObject { ["site"] = "docs", ["locale"] = "en" } }),
            ("found", "search?site=docs&q=child", new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "child" } }),
            ("missing", "sites/docs/resolve?path=/en/nope", new JsonObject { ["resolve"] = new JsonObject { ["site"] = "docs", ["path"] = "/en/nope" } }),
        };
        var batch = new JsonObject();
        foreach (var (name, _, sub) in singles)
        {
            batch[name] = sub.DeepClone();
        }
        var reply = (await host.Query.GetJson("batch?q=" + Uri.EscapeDataString(Canonical(batch)))).Expect(HttpStatusCode.OK);
        var tags = new List<string>();
        foreach (var (name, url, _) in singles)
        {
            var alone = await host.Query.GetJson(url);
            var fromBatch = reply.Json[name]!.DeepClone().AsObject();
            var expected = alone.Json.DeepClone().AsObject();
            // A problem is the same problem, without the per-request trace id.
            expected.Remove("traceId");
            Assert.Equal(Canonical(expected), Canonical(fromBatch));
            tags.AddRange(alone.Header("Cache-Tag")?.Split(',') ?? []);
        }
        Assert.Equal(tags.Distinct().Order(StringComparer.Ordinal), reply.Header("Cache-Tag")!.Split(',').Order(StringComparer.Ordinal));
        Assert.Equal(tags.Distinct().Order(StringComparer.Ordinal), reply.Json["meta"]!["cacheTags"]!.AsArray().Select(t => (string)t!).Order(StringComparer.Ordinal));
        Assert.True(reply.Response.Headers.CacheControl!.Public);
        var etag = reply.Response.Headers.ETag!.Tag;
        var again = await host.Query.GetJson("batch?q=" + Uri.EscapeDataString(Canonical(batch)), r => r.Headers.TryAddWithoutValidation("If-None-Match", etag));
        Assert.Equal(HttpStatusCode.NotModified, again.Status);

        // POST: the same body, never in shared caches.
        var posted = (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK);
        Assert.Equal(Canonical(reply.Json), Canonical(posted.Json));
        Assert.False(posted.Response.Headers.CacheControl!.Public);
        Assert.Contains(child, Ids(reply.Json["found"]!));
    }

    /// <summary>
    /// Sub-queries share what they load of references, so one finds some of its own there and reads the rest, in an order that
    /// depends on which ended first (#467). One at a time, that order is the batch's own.
    /// </summary>
    [Fact]
    public async Task A_sub_querys_answer_is_the_same_bytes_whichever_sub_query_ends_first()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:BatchConcurrency"] = "1" });
        var (author, root) = await Entries.DocsRootAsync(host);
        var heroes = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            heroes.Add(await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = $"Shared {i}" } }));
        }
        async Task<string> PageAsync(string slug, params string[] shared) => await Entries.CreateAndPublishAsync(host, Entries.Article(slug, slug, author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray([.. shared.Select(id => (JsonNode)new JsonObject { ["type"] = "hero", ["sys"] = new JsonObject { ["ref"] = id } })]),
        }));
        var all = await PageAsync("all", heroes[2], heroes[0], heroes[3], heroes[1]);
        var last = await PageAsync("last", heroes[1]);

        JsonObject Entry(string id) => new() { ["entry"] = new JsonObject { ["site"] = "docs", ["id"] = id } };
        async Task<JsonObject> BatchAsync(params (string Name, string Id)[] queries) =>
            (await host.Query.PostJson("batch", new JsonObject(queries.Select(q => KeyValuePair.Create(q.Name, (JsonNode?)Entry(q.Id)))))).Expect(HttpStatusCode.OK).Json;
        var first = await BatchAsync(("all", all), ("last", last));
        var second = await BatchAsync(("last", last), ("all", all));

        Assert.Equal(first["all"]!.ToJsonString(), second["all"]!.ToJsonString());
        Assert.Equal(first["last"]!.ToJsonString(), second["last"]!.ToJsonString());
        Assert.Equal(first["meta"]!.ToJsonString(), second["meta"]!.ToJsonString());
        var alone = (await host.Query.GetJson($"entries/{all}?site=docs")).Expect(HttpStatusCode.OK);
        Assert.Equal(alone.Json.ToJsonString(), first["all"]!.ToJsonString());
        var tags = alone.Header("Cache-Tag")!.Split(',');
        Assert.Equal(new[] { all }.Concat(heroes).Select(id => $"e:{id}").Order(StringComparer.Ordinal), tags);
    }

    [Fact]
    public async Task A_batch_entry_listing_takes_an_offset_like_rest_and_refuses_as_alone()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        for (var i = 0; i < 5; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"page-{i}", $"Page {i}", site: "main", parent: root,
                extra: new JsonObject { ["publishedOn"] = $"2027-01-0{i + 1}" }));
        }
        var batch = new JsonObject
        {
            ["list"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["sort"] = "-publishedAt", ["limit"] = 2, ["offset"] = 2, ["count"] = "exact", ["select"] = "heading" } },
            ["past"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["sort"] = "-publishedAt", ["limit"] = 2, ["offset"] = 100, ["count"] = "exact" } },
            ["negative"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["offset"] = -1 } },
            ["over"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["offset"] = 10001 } },
            ["huge"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["offset"] = 300000 } },
            ["together"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["offset"] = 0, ["cursor"] = "x" } },
            ["tree"] = new JsonObject { ["tree"] = new JsonObject { ["site"] = "main", ["offset"] = 0 } },
        };
        var page = (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json;
        var rest = (await host.Query.GetJson("entries?site=main&type=landingPage&sort=-publishedAt&limit=2&offset=2&count=exact&select=heading")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Canonical(rest), Canonical(page["list"]!.AsObject()));
        var restPast = (await host.Query.GetJson("entries?site=main&type=landingPage&sort=-publishedAt&limit=2&offset=100&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Canonical(restPast), Canonical(page["past"]!.AsObject()));
        foreach (var key in new[] { "negative", "over", "huge", "together", "tree" })
        {
            Assert.Equal(("usage", "badInput"), ((string?)page[key]!["code"], (string?)page[key]!["reason"]));
        }
        foreach (var key in new[] { "over", "huge" })
        {
            Assert.Equal("/offset", (string?)page[key]!["errors"]![0]!["pointer"]);
            Assert.Contains("cursor", (string?)page[key]!["hint"], StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("/offset", (string?)page["together"]!["errors"]![0]!["pointer"]);
        Assert.Equal("/tree/tree/offset", (string?)page["tree"]!["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task A_batch_search_takes_an_offset_and_count_like_rest_and_refuses_bad_ones_as_alone()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        for (var i = 0; i < 3; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.Article($"page-{i}", $"Bike page {i}", author, parent: root,
                extra: new JsonObject { ["summary"] = $"Bike note {i}" }));
        }
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(TestContext.Current.CancellationToken);
        var batch = new JsonObject
        {
            ["list"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["type"] = "article", ["q"] = "bike", ["limit"] = 1, ["offset"] = 1, ["count"] = "exact" } },
            ["past"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["type"] = "article", ["q"] = "bike", ["limit"] = 2, ["offset"] = 100, ["count"] = "exact" } },
            ["negative"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "bike", ["offset"] = -1 } },
            ["over"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "bike", ["offset"] = 10001 } },
            ["huge"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "bike", ["offset"] = 300000 } },
            ["together"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "bike", ["offset"] = 0, ["cursor"] = "x" } },
            ["count"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "bike", ["count"] = "yes" } },
        };
        var page = (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json;
        var rest = (await host.Query.GetJson("search?site=docs&type=article&q=bike&limit=1&offset=1&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Canonical(rest), Canonical(page["list"]!.AsObject()));
        var restPast = (await host.Query.GetJson("search?site=docs&type=article&q=bike&limit=2&offset=100&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Canonical(restPast), Canonical(page["past"]!.AsObject()));
        foreach (var key in new[] { "negative", "over", "huge", "together", "count" })
        {
            Assert.Equal(("usage", "badInput"), ((string?)page[key]!["code"], (string?)page[key]!["reason"]));
        }
        foreach (var key in new[] { "negative", "over", "huge", "together" })
        {
            Assert.Equal("/offset", (string?)page[key]!["errors"]![0]!["pointer"]);
        }
        Assert.Equal("/count", (string?)page["count"]!["errors"]![0]!["pointer"]);
        (await host.Query.GetJson("search?site=docs&q=bike&count=yes")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("search?site=docs&q=bike&offset=-1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("search?site=docs&q=bike&offset=10001")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("search?site=docs&q=bike&offset=0&cursor=x")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        // A count with a cursor is allowed: every page carries the same total.
        var first = (await host.Query.GetJson("search?site=docs&type=article&q=bike&limit=1&count=exact")).Expect(HttpStatusCode.OK).Json;
        var next = Uri.EscapeDataString((string)first["next"]!);
        var second = (await host.Query.GetJson($"search?site=docs&type=article&q=bike&limit=1&cursor={next}&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((first["total"]!.ToJsonString(), (string?)first["totalKind"]), (second["total"]!.ToJsonString(), (string?)second["totalKind"]));
    }

    [Fact]
    public async Task Batch_limits_and_bad_sub_queries_are_typed_problems()
    {
        await using var host = await Hosts.StartAsync();
        var tooMany = new JsonObject();
        for (var i = 0; i < 11; i++)
        {
            tooMany["q" + i] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/" } };
        }
        (await host.Query.PostJson("batch", tooMany)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.PostJson("batch", new JsonObject { ["meta"] = new JsonObject { ["resolve"] = new JsonObject { ["path"] = "/" } } })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("batch?q=nope")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var mixed = (await host.Query.PostJson("batch", new JsonObject
        {
            ["bad"] = new JsonObject { ["upload"] = new JsonObject() },
            ["unknown"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["bogus"] = 1 } },
            ["site"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "nope" } },
            ["ok"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main" } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("badInput", (string?)mixed["bad"]!["reason"]);
        Assert.Equal("badInput", (string?)mixed["unknown"]!["reason"]);
        Assert.Equal("site", (string?)mixed["site"]!["reason"]);
        Assert.NotNull(mixed["ok"]!["items"]);

        // With a preview token, the whole batch is private and never stored.
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var preview = (await host.Query.GetJson("batch?q=" + Uri.EscapeDataString("""{"ok":{"entries":{"site":"main"}}}"""), PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.True(preview.Response.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task Search_ranks_titles_above_body_text_follows_locales_and_drops_unpublished_entries()
    {
        await using var host = await Hosts.StartAsync();
        var indexer = host.Services.GetRequiredService<SearchIndexer>();
        var ct = TestContext.Current.CancellationToken;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var titled = await Entries.CreateAndPublishAsync(host, Entries.Article("bikes", "Riding bikes", author, parent: root));
        var summarised = await Entries.CreateAndPublishAsync(host, Entries.Article("other", "Other things", author, parent: root,
            extra: new JsonObject { ["summary"] = "Notes on a bike ride" }));
        var bodied = await Entries.CreateAndPublishAsync(host, Entries.Article("third", "Third", author, parent: root, extra: new JsonObject
        {
            ["body"] = JsonNode.Parse("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"We rode our bikes all day."}]}]}"""),
        }));
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=bike")).Expect(HttpStatusCode.OK).Json));
        await indexer.RunAsync(ct);

        // English stemming (bike, bikes, riding, ride), and title (A) above summary (B) above body (C).
        var found = (await host.Query.GetJson("search?site=docs&q=bike&select=heading")).Expect(HttpStatusCode.OK);
        Assert.Equal([titled, summarised, bodied], Ids(found.Json));
        Assert.Contains("l:docs:article:en", found.Header("Cache-Tag")!.Split(','));
        Assert.Equal([titled, summarised], Ids((await host.Query.GetJson("search?site=docs&q=ride%20-day")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([summarised], Ids((await host.Query.GetJson("search?site=docs&q=%22bike%20ride%22")).Expect(HttpStatusCode.OK).Json));
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=bike&type=author")).Expect(HttpStatusCode.OK).Json));
        var paged = (await host.Query.GetJson("search?site=docs&q=bike&limit=2")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([titled, summarised], Ids(paged));
        Assert.Equal([bodied], Ids((await host.Query.GetJson("search?site=docs&q=bike&limit=2&cursor=" + Uri.EscapeDataString((string)paged["next"]!))).Expect(HttpStatusCode.OK).Json));
        Assert.Equal("english", await Database.ScalarTextAsync(host, "SELECT fts_config::text FROM aronia.locales WHERE code = 'en'"));
        Assert.Equal("norwegian", await Database.ScalarTextAsync(host, "SELECT fts_config::text FROM aronia.locales WHERE code = 'nb'"));

        // match on a [Filterable] text field uses the same configuration.
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "P", site: "main", extra: new JsonObject { ["summary"] = "Cycling trips" }));
        Assert.Equal([page], Ids((await host.Query.GetJson("entries?site=main&type=landingPage&where[summary][match]=cycle")).Expect(HttpStatusCode.OK).Json));

        (await host.Authoring.PostJson($"entries/{titled}/unpublish")).Expect(HttpStatusCode.OK);
        await indexer.RunAsync(ct);
        Assert.Equal([summarised, bodied], Ids((await host.Query.GetJson("search?site=docs&q=bike")).Expect(HttpStatusCode.OK).Json));

        (await host.Query.GetJson("search?site=docs")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("search?site=docs&q=x&mode=semantic")).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");

        // A preview stack also matches its drafted documents as they are now.
        (await Cs.PatchAsync(host, root, null, new JsonObject { ["heading"] = "Bike home" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        Assert.Contains(root, Ids((await host.Query.GetJson("search?site=docs&q=bike", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json));
        Assert.DoesNotContain(root, Ids((await host.Query.GetJson("search?site=docs&q=bike")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task A_search_with_snippets_marks_the_matches_in_an_excerpt_of_each_hit()
    {
        await using var host = await Hosts.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var titled = await Entries.CreateAndPublishAsync(host, Entries.Article("bikes", "Riding bikes", author, parent: root));
        // A text split by marks reads as written; a private-use character in the content can't fake a match.
        var bodied = await Entries.CreateAndPublishAsync(host, Entries.Article("third", "Third", author, parent: root, extra: new JsonObject
        {
            ["body"] = JsonNode.Parse("""
                {"type":"doc","attrs":{"schemaVersion":1},"content":[
                  {"type":"paragraph","content":[{"type":"text","text":"We \uE000rode\uE001 our "},{"type":"text","text":"bikes","marks":[{"type":"bold"}]},{"type":"text","text":" all day."}]},
                  {"type":"paragraph","content":[{"type":"text","text":"Then we slept."}]}]}
                """),
        }));
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(ct);

        var plain = (await host.Query.GetJson("search?site=docs&q=bike")).Expect(HttpStatusCode.OK).Json;
        Assert.All(plain["items"]!.AsArray(), item => Assert.Null(item!["meta"]));

        var found = (await host.Query.GetJson("search?site=docs&q=bike&snippet=true")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([titled, bodied], Ids(found));
        JsonObject SnippetOf(string id) => found["items"]!.AsArray().Single(i => (string?)i!["id"] == id)!["meta"]!["snippet"]!.AsObject();
        static string[] Matched(JsonObject snippet) =>
            [.. snippet["matches"]!.AsArray().Select(m => ((string)snippet["text"]!)[(int)m!["start"]!..(int)m["end"]!])];

        // No searchable text of its own: the title.
        Assert.Equal("Riding bikes", (string?)SnippetOf(titled)["text"]);
        Assert.Equal(["bikes"], Matched(SnippetOf(titled)));
        var body = SnippetOf(bodied);
        Assert.Contains("rode our bikes all day", (string)body["text"]!, StringComparison.Ordinal);
        Assert.Equal(["bikes"], Matched(body));

        // The same through batch, and in a preview stack for a drafted document.
        var batch = (await host.Query.GetJson("batch?q=" + Uri.EscapeDataString("""{"found":{"search":{"q":"bike","site":"docs","snippet":true}}}"""))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(found["items"]!.ToJsonString(), batch["found"]!["items"]!.ToJsonString());
        (await Cs.PatchAsync(host, root, null, new JsonObject { ["summary"] = "Where the bike paths start" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        var preview = (await host.Query.GetJson("search?site=docs&q=bike&snippet=true", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        var drafted = preview["items"]!.AsArray().Single(i => (string?)i!["id"] == root)!["meta"]!["snippet"]!.AsObject();
        Assert.Equal("Where the bike paths start", (string?)drafted["text"]);
        Assert.Equal(["bike"], Matched(drafted));

        (await host.Query.GetJson("search?site=docs&q=bike&snippet=yes")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Searching_as_you_type_finds_unfinished_words_and_snippets_name_their_section()
    {
        await using var host = await Hosts.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home page", author));
        var guide = await Entries.CreateAndPublishAsync(host, Entries.Article("routes", "Routes", author, parent: root,
            extra: new JsonObject
            {
                ["summary"] = "How pages get their addresses.",
                ["body"] = JsonNode.Parse("""
                    {"type":"doc","attrs":{"schemaVersion":1},"content":[
                      {"type":"paragraph","content":[{"type":"text","text":"Every page has a path."}]},
                      {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Anchored routes"}]},
                      {"type":"paragraph","content":[{"type":"text","text":"A route follows its page when it moves."}]},
                      {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Redirects"}]},
                      {"type":"paragraph","content":[{"type":"text","text":"Searching for an old path finds the redirect to the new one."}]},
                      {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Install"}]},
                      {"type":"paragraph","content":[{"type":"text","text":"Run the installer, then read the documentation."}]},
                      {"type":"heading","attrs":{"level":3},"content":[{"type":"text","text":"Usage"}]},
                      {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"Wrap <App> in the router to use the configuration."}]}]}]},
                      {"type":"heading","attrs":{"level":2,"id":"filtering"},"content":[{"type":"text","text":"Filters"}]},
                      {"type":"paragraph","content":[{"type":"text","text":"Using posts, pass a Func<T, bool> predicate."}]},
                      {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Types"}]},
                      {"type":"paragraph","content":[{"type":"text","text":"A bool field is a checkbox."}]}]}
                    """),
            }));
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(ct);

        // An unfinished word finds nothing as a whole word; as a prefix it finds the words it begins as written, also past
        // their stem ("searchin" is past "search", which "searching" is indexed as; "usin" past "use", what "using" is), and
        // the words before it keep web-search syntax.
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=redir")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=redir&prefix=true")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=searchin&prefix=true")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=usin&prefix=true")).Expect(HttpStatusCode.OK).Json));
        // A word isn't matched by a shorter one's stem: "postgres" begins no word here, though it begins "post" ("posts").
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=postgres&prefix=true")).Expect(HttpStatusCode.OK).Json));
        // Words before it that are only stop words don't stop it.
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=the%20redir&prefix=true")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=old%20pa&prefix=true")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([root], Ids((await host.Query.GetJson("search?site=docs&q=-old%20pa&prefix=true")).Expect(HttpStatusCode.OK).Json));
        // A prefix that is a stop word ("in", "do") still finds the words it begins, and an unfinished word runs past its
        // stem as far as it likes ("configuratio" past "configur").
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=in&prefix=true")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=do&prefix=true")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=configuratio&prefix=true")).Expect(HttpStatusCode.OK).Json));
        // After "or" the last word is whole: AND would undo the OR.
        Assert.Equal([root], Ids((await host.Query.GetJson("search?site=docs&q=home%20or%20redir&prefix=true")).Expect(HttpStatusCode.OK).Json));
        // A query that ends in a space is whole words, as without prefix.
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=redir%20&prefix=true")).Expect(HttpStatusCode.OK).Json));
        (await host.Query.GetJson("search?site=docs&q=redir&prefix=yes")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // The snippet marks the prefix's match and names the heading above it: the field, the heading's position among
        // its top-level headings, its text and level. A match above the first heading has no section.
        var found = (await host.Query.GetJson("search?site=docs&q=redir&prefix=true&snippet=true")).Expect(HttpStatusCode.OK).Json;
        var snippet = found["items"]![0]!["meta"]!["snippet"]!.AsObject();
        Assert.Contains("redirect", ((string)snippet["text"]!)[(int)snippet["matches"]![0]!["start"]!..(int)snippet["matches"]![0]!["end"]!], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("""{"field":"body","index":1,"heading":"Redirects","level":2}""", snippet["section"]!.ToJsonString());
        // In a list, past text Postgres reads as a tag (which ts_headline gives back as a space).
        var listed = (await host.Query.GetJson("search?site=docs&q=wrap&snippet=true")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("""{"field":"body","index":3,"heading":"Usage","level":3}""", listed["items"]![0]!["meta"]!["snippet"]!["section"]!.ToJsonString());
        // Not past what only looks like a tag: Postgres keeps "Func<T, bool>" as text, so its "bool" is placed under its own
        // heading, not under the other "bool". A heading with its own anchor names it.
        var generic = (await host.Query.GetJson("search?site=docs&q=bool&snippet=true")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("""{"field":"body","index":4,"heading":"Filters","level":2,"id":"filtering"}""", generic["items"]![0]!["meta"]!["snippet"]!["section"]!.ToJsonString());
        var above = (await host.Query.GetJson("search?site=docs&q=path&snippet=true")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(above["items"]![0]!["meta"]!["snippet"]!["section"]);

        // A prefix search pages on with its cursor; a whole-word search refuses it.
        var paged = (await host.Query.GetJson("search?site=docs&q=pa&prefix=true&limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.NotNull(paged["next"]);
        var second = (await host.Query.GetJson("search?site=docs&q=pa&prefix=true&limit=1&cursor=" + Uri.EscapeDataString((string)paged["next"]!))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(new[] { guide, root }.Order(StringComparer.Ordinal), Ids(paged).Concat(Ids(second)).Order(StringComparer.Ordinal));
        (await host.Query.GetJson("search?site=docs&q=pa&limit=1&cursor=" + Uri.EscapeDataString((string)paged["next"]!))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        // The same through batch and GraphQL.
        var batch = (await host.Query.GetJson("batch?q=" + Uri.EscapeDataString("""{"found":{"search":{"prefix":true,"q":"redir","site":"docs","snippet":true}}}"""))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(found["items"]!.ToJsonString(), batch["found"]!["items"]!.ToJsonString());
        var gql = await new GraphQL.GraphQLHarness(host).RunAsync("""
            { search(site: "docs", q: "redir", prefix: true, first: 5) { hits { node { id } snippet { section { field index heading level } } } } }
            """);
        Assert.True(gql["errors"] is null, gql.ToJsonString());
        Assert.Equal(snippet["section"]!.ToJsonString(), gql["data"]!["search"]!["hits"]![0]!["snippet"]!["section"]!.ToJsonString());

        // And read in process, as the model's types.
        var reader = await host.Services.GetRequiredService<Aronia.Reading.SiteReaders>().OpenAsync(new Aronia.Reading.ReadRequest { Site = "docs" }, cancellationToken: ct);
        var hits = await reader.Search<Aronia.TestModel.Article>("redir").AsYouType().WithSnippets().Take(5).ToListAsync(ct);
        var hit = Assert.Single(hits);
        Assert.Equal("Routes", hit.Entry.Entry.Heading);
        Assert.Equal("Redirects", hit.Section?.Heading);
        Assert.Equal(1, hit.Section?.Index);
        Assert.StartsWith("redirect", hit.Snippet![hit.Matches[0]], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("l:docs:article:en", reader.CacheTags);
        Assert.Empty(await reader.Search<Aronia.TestModel.Article>("redir").ToListAsync(ct));
        var plain = Assert.Single(await reader.Search<Aronia.TestModel.Article>("redirect").ToListAsync(ct));
        Assert.Null(plain.Snippet);

        // A search document without its words (as one written by a host from before they were kept) makes the next pass
        // rebuild them all, whatever the recorded configurations say.
        await using (var connection = await TestDb.OpenAsync(host))
        {
            await using var command = connection.Command("UPDATE aronia.search_documents SET words = NULL");
            await command.ExecuteNonQueryAsync(ct);
        }
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=usin&prefix=true")).Expect(HttpStatusCode.OK).Json));
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(ct);
        Assert.Equal([guide], Ids((await host.Query.GetJson("search?site=docs&q=usin&prefix=true")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task The_indexer_never_skips_a_publish_whose_transaction_commits_late()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "With one writer, transactions commit in the order of their events.");
        await using var host = await Hosts.StartAsync();
        var indexer = host.Services.GetRequiredService<SearchIndexer>();
        var ct = TestContext.Current.CancellationToken;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        await indexer.RunAsync(ct);

        // A late transaction starts first and changes the root's published document (as a publish would), with its event.
        await using var late = new NpgsqlConnection(host.ConnectionString);
        await late.OpenAsync(ct);
        await using var transaction = await late.BeginTransactionAsync(ct);
        await using (var xid = new NpgsqlCommand("SELECT pg_current_xact_id()", late, transaction))
        {
            await xid.ExecuteScalarAsync(ct);
        }
        // Another publish commits meanwhile.
        var other = await Entries.CreateAndPublishAsync(host, Entries.Article("zebra", "Zebra crossing", author, parent: root));
        foreach (var sql in new[]
        {
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{sys,title}', '\"Giraffe\"') WHERE entry_id = $1",
            "INSERT INTO aronia.events (id, type, retention, entry_id, actor, payload, at) SELECT gen_random_uuid(), 'entry.published', 'audit', $1, (SELECT actor FROM aronia.events ORDER BY position LIMIT 1), '{}', now()",
        })
        {
            await using var write = new NpgsqlCommand(sql, late, transaction);
            write.Parameters.Add(new NpgsqlParameter { Value = Guid.Parse(root) });
            await write.ExecuteNonQueryAsync(ct);
        }
        // The later commit is held back while the late transaction is in flight.
        await indexer.RunAsync(ct);
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=zebra")).Expect(HttpStatusCode.OK).Json));
        await transaction.CommitAsync(ct);

        // Other tests' transactions on the shared server can hold events back: wait for them, then poll.
        await host.WaitForEventsAsync(ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        List<string> giraffe = [], zebra = [];
        while (DateTime.UtcNow < deadline)
        {
            await indexer.RunAsync(ct);
            giraffe = Ids((await host.Query.GetJson("search?site=docs&q=giraffe")).Expect(HttpStatusCode.OK).Json);
            zebra = Ids((await host.Query.GetJson("search?site=docs&q=zebra")).Expect(HttpStatusCode.OK).Json);
            if (giraffe.Count > 0 && zebra.Count > 0)
            {
                break;
            }
            await Task.Delay(100, ct);
        }
        Assert.Equal([root], giraffe);
        Assert.Equal([other], zebra);
    }
}
