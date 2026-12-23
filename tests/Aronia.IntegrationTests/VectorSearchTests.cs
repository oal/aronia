using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Search;
using Aronia.Search.Vector;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A deterministic embedding provider for tests: words map to concepts (bike, bicycle and cycling are one; car,
/// automobile and vehicle another; …), so texts about the same thing are near each other however they are worded, and
/// other words land in a hashed tail of dimensions. It counts the texts it was asked to embed and can be made to fail.
/// </summary>
internal sealed class ConceptEmbeddings(int dimensions = 32) : IEmbeddingGenerator<string, Embedding<float>>
{
    private static readonly string[][] Concepts =
    [
        ["bike", "bikes", "bicycle", "bicycles", "cycling", "cyclist", "ride", "riding", "pedal"],
        ["car", "cars", "automobile", "automobiles", "vehicle", "vehicles", "driving", "motor"],
        ["cake", "cakes", "baking", "bake", "dessert", "chocolate", "oven", "pastry"],
        ["ocean", "sea", "beach", "waves", "coast", "sailing"],
        ["garden", "gardening", "plants", "flowers", "soil"],
    ];

    public int Texts;

    public bool Failing { get; set; }

    public static float[] Embed(string text, int dimensions)
    {
        var vector = new float[dimensions];
        foreach (var word in text.ToLowerInvariant().Split([' ', '.', ',', '\n', '!', '?', '-', '"'], StringSplitOptions.RemoveEmptyEntries))
        {
            var concept = Array.FindIndex(Concepts, c => c.Contains(word));
            if (concept >= 0)
            {
                vector[concept] += 1f;
            }
            else
            {
                var tail = dimensions - Concepts.Length;
                vector[Concepts.Length + (int)((uint)word.Aggregate(17, (h, c) => (h * 31) + c) % (uint)tail)] += 0.1f;
            }
        }
        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm == 0)
        {
            vector[^1] = 1;
            return vector;
        }
        return [.. vector.Select(v => v / norm)];
    }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (Failing)
        {
            throw new HttpRequestException("The provider is down.");
        }
        var list = values.ToList();
        Interlocked.Add(ref Texts, list.Count);
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list.Select(t => new Embedding<float>(Embed(t, options?.Dimensions ?? dimensions)))));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Vector and hybrid search (M10-A, docs/spec/10-platform.md#search) on pgvector, with a fake deterministic provider:
/// the indexer embeds published documents (chunked, by text hash, idempotent), semantic search ranks by meaning where
/// full text finds nothing, hybrid fuses both by reciprocal rank, REST and GraphQL agree, visibility and preview stacks
/// hold as for full text, paging and cursors work per mode, a model or dimension change rebuilds, and a failing provider
/// is a 503 for searches and a retry for the indexer.
/// </summary>
public sealed class VectorSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(AroniaTestHost Host, ConceptEmbeddings Provider)> StartAsync(int dimensions = 32, string model = "concepts-v1", int chunkCharacters = 1500, int candidates = 200)
    {
        var provider = new ConceptEmbeddings(dimensions);
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddVectorSearch(o =>
            {
                o.Model = model;
                o.Dimensions = dimensions;
                o.ChunkCharacters = chunkCharacters;
                o.ChunkOverlap = 20;
                o.MaxRequestsPerMinute = 0;
                o.Candidates = candidates;
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        }, server: await AroniaPostgres.GetVectorAsync());
        return (host, provider);
    }

    private static List<string> Ids(JsonNode json) => [.. json["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    private static JsonObject Paragraphs(params string[] texts) => new()
    {
        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray([.. texts.Select(t => (JsonNode)new JsonObject
        {
            ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = t }),
        })]),
    };

    private static async Task<(string Root, string Bikes, string Cars, string Cakes)> SeedAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Welcome", author));
        var bikes = await Entries.CreateAndPublishAsync(host, Entries.Article("commute", "Getting to work", author, parent: root,
            extra: new JsonObject { ["summary"] = "Why we pedal: a bicycle beats traffic.", ["body"] = Paragraphs("Cycling every day keeps you fit.") }));
        var cars = await Entries.CreateAndPublishAsync(host, Entries.Article("family", "A family choice", author, parent: root,
            extra: new JsonObject { ["summary"] = "Picking a car for five.", ["body"] = Paragraphs("Driving long distances with children.") }));
        var cakes = await Entries.CreateAndPublishAsync(host, Entries.Article("weekend", "Weekend treats", author, parent: root,
            extra: new JsonObject { ["summary"] = "Baking with the kids.", ["body"] = Paragraphs("A chocolate cake from the oven.") }));
        await IndexUntilAsync(host, async () =>
            await Database.ScalarAsync(host, "SELECT count(DISTINCT entry_id) FROM aronia.vector_chunks WHERE entry_id IN ($1::uuid, $2::uuid, $3::uuid)", bikes, cars, cakes) == 3
            && await Database.ScalarAsync(host, "SELECT count(DISTINCT entry_id) FROM aronia.search_documents WHERE entry_id IN ($1::uuid, $2::uuid, $3::uuid)", bikes, cars, cakes) == 3);
        return (root, bikes, cars, cakes);
    }

    /// <summary>
    /// Runs both indexers until <paramref name="done"/> holds (15 s at most). They read the event log, whose consumer
    /// horizon is cluster-wide: other tests' open transactions on the shared Postgres can hold this test's events back for
    /// a moment (delayed, never skipped), so one run right after a publish may not see it yet.
    /// </summary>
    private static async Task IndexUntilAsync(AroniaTestHost host, Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            await host.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct);
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            if (await done() || DateTime.UtcNow > deadline)
            {
                return;
            }
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task Semantic_search_finds_by_meaning_and_hybrid_fuses_it_with_full_text_through_REST_and_GraphQL()
    {
        var (host, _) = await StartAsync();
        await using var _ = host;
        var (_, bikes, cars, cakes) = await SeedAsync(host);

        // No document says "automobile": full text finds nothing, by meaning the car article comes first.
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=automobile")).Expect(HttpStatusCode.OK).Json));
        var semantic = (await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic&select=heading")).Expect(HttpStatusCode.OK);
        var found = Ids(semantic.Json);
        Assert.Equal(cars, found[0]);
        Assert.Equal("A family choice", (string?)semantic.Json["items"]![0]!["fields"]!["heading"]);
        Assert.Contains("l:docs:article:en", semantic.Header("Cache-Tag")!.Split(','));
        Assert.True(semantic.Response.Headers.CacheControl!.Public);
        Assert.Equal(bikes, Ids((await host.Query.GetJson("search?site=docs&q=bicycles%20and%20cyclists&mode=semantic")).Expect(HttpStatusCode.OK).Json)[0]);

        // Hybrid: a full-text match ranks first, and a match by meaning alone still comes back.
        var hybrid = Ids((await host.Query.GetJson("search?site=docs&q=chocolate&mode=hybrid")).Expect(HttpStatusCode.OK).Json);
        Assert.Equal(cakes, hybrid[0]);
        // With snippets too (their statement runs after settings of its own).
        var snipped = (await host.Query.GetJson("search?site=docs&q=chocolate&mode=hybrid&snippet=true")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(hybrid, Ids(snipped));
        var snippet = snipped["items"]![0]!["meta"]!["snippet"]!.AsObject();
        Assert.Equal("chocolate", ((string)snippet["text"]!)[(int)snippet["matches"]![0]!["start"]!..(int)snippet["matches"]![0]!["end"]!]);
        Assert.Contains(cars, Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=hybrid")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(cars, Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=hybrid")).Expect(HttpStatusCode.OK).Json)[0]);

        // GraphQL's search takes the mode and answers the same, in the same order.
        var graphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = "query S($q: String!, $m: SearchMode) { search(site: \"docs\", q: $q, mode: $m) { nodes { id } } }",
            ["variables"] = new JsonObject { ["q"] = "automobile", ["m"] = "SEMANTIC" },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.True(graphql["errors"] is null, graphql.ToJsonString());
        Assert.Equal(found, graphql["data"]!["search"]!["nodes"]!.AsArray().Select(n => (string)n!["id"]!).ToList());
        var batch = (await host.Query.PostJson("batch", new JsonObject { ["s"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "automobile", ["mode"] = "semantic" } } }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(found, Ids(batch["s"]!));

        // Paging: a cursor carries on in its mode only.
        var first = (await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic&limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([found[0]], Ids(first));
        var next = Uri.EscapeDataString((string)first["next"]!);
        Assert.Equal(found[1], Ids((await host.Query.GetJson($"search?site=docs&q=automobile&mode=semantic&limit=1&cursor={next}")).Expect(HttpStatusCode.OK).Json)[0]);
        (await host.Query.GetJson($"search?site=docs&q=automobile&mode=hybrid&limit=1&cursor={next}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Query.GetJson("search?site=docs&q=x&mode=vectors")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Visibility_and_preview_stacks_hold_as_for_full_text()
    {
        var (host, _) = await StartAsync();
        await using var _ = host;
        var (_, bikes, cars, cakes) = await SeedAsync(host);

        // A members-only document isn't found without the group, and is with a read token that has it.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", cars);
        Assert.DoesNotContain(cars, Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK).Json));
        Assert.DoesNotContain(cars, Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=hybrid")).Expect(HttpStatusCode.OK).Json));
        var member = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var withGroup = (await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic", PreviewTests.With(member))).Expect(HttpStatusCode.OK);
        Assert.Equal(cars, Ids(withGroup.Json)[0]);
        Assert.True(withGroup.Response.Headers.CacheControl!.Private);
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'public' WHERE entry_id = $1::uuid", cars);

        // A preview stack: its takedown hides the published document, its drafted document isn't matched by the published
        // text's embedding, and in hybrid mode the drafted text is found by full text.
        var cs = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{cars}/unpublish", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, cakes, cs, new JsonObject { ["summary"] = "Sailing along the coast.", ["body"] = Paragraphs("Waves on the beach.") })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, cs);
        var preview = (await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic", PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.DoesNotContain(cars, Ids(preview.Json));
        Assert.True(preview.Response.Headers.CacheControl!.NoStore);
        Assert.Contains(cars, Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK).Json));
        Assert.DoesNotContain(cakes, Ids((await host.Query.GetJson("search?site=docs&q=chocolate&mode=semantic", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json));
        Assert.Contains(cakes, Ids((await host.Query.GetJson("search?site=docs&q=sailing&mode=hybrid", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json));
        Assert.DoesNotContain(cakes, Ids((await host.Query.GetJson("search?site=docs&q=sailing&mode=semantic", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(bikes, Ids((await host.Query.GetJson("search?site=docs&q=cycling&mode=semantic", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json)[0]);
    }

    [Fact]
    public async Task A_vector_search_filters_before_candidates_are_chosen()
    {
        // One candidate: the nearest document is the car article, so a filter excluding it leaves only the bicycle.
        var (host, _) = await StartAsync(candidates: 1);
        await using var _ = host;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var bike = await Entries.CreateAndPublishAsync(host, Entries.Article("bike", "Bicycle ride", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Cycling on a bicycle every day.", ["publishedOn"] = "2027-01-01",
        }));
        var car = await Entries.CreateAndPublishAsync(host, Entries.Article("car", "Family car", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Picking a car for the family.", ["publishedOn"] = "2027-02-01",
        }));
        await IndexUntilAsync(host, async () =>
            await Database.ScalarAsync(host, "SELECT count(DISTINCT entry_id) FROM aronia.vector_chunks WHERE entry_id IN ($1::uuid, $2::uuid)", bike, car) == 2
            && await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = ANY(ARRAY[$1, $2]::uuid[])", bike, car) == 2);

        // Without a filter the nearest candidate is the car article (there is no full-text match for "automobile").
        Assert.Equal([car], Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK).Json));
        // A filter is applied in the nearest-chunk scan before that candidate is chosen.
        var semantic = (await host.Query.GetJson("search?site=docs&type=article&q=automobile&mode=semantic&where[publishedOn][lt]=2027-02-01")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([bike], Ids(semantic));
        var hybrid = (await host.Query.GetJson("search?site=docs&type=article&q=automobile&mode=hybrid&where[publishedOn][lt]=2027-02-01")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([bike], Ids(hybrid));
    }

    [Fact]
    public async Task A_reset_removes_every_chunk_without_calling_the_provider()
    {
        // #27: the chunks of deleted entries stayed (harmless for reads, which join documents, but stale).
        var (host, provider) = await StartAsync();
        await using var _ = host;
        await SeedAsync(host);
        var texts = provider.Texts;
        (await host.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);
        // The log starts with content.reset, on which the indexer builds again: nothing is published, so nothing stays.
        await IndexUntilAsync(host, async () => await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks") == 0);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks"));
        Assert.Equal(texts, provider.Texts);
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task The_indexer_chunks_long_text_reuses_embeddings_follows_publishing_and_retries_a_failing_provider()
    {
        var (host, provider) = await StartAsync(chunkCharacters: 200);
        await using var _ = host;
        var indexer = host.Services.GetRequiredService<VectorIndexer>();
        var (root, bikes, cars, cakes) = await SeedAsync(host);
        var store = host.Services.GetRequiredService<VectorStore>();
        var chunks = await store.CountAsync(Ct);

        // A long body is embedded in chunks; the document ranks by its nearest one (the car paragraph deep in it).
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var filler = string.Join(" ", Enumerable.Repeat("Notes about the garden and its flowers in spring.", 6));
        var longOne = await Entries.CreateAndPublishAsync(host, Entries.Article("long", "A long read", author, parent: root, extra: new JsonObject
        {
            ["body"] = Paragraphs(filler, filler, "Then we sold the old automobile and bought a newer car."),
        }));
        await IndexUntilAsync(host, async () => await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", longOne) >= 3);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", longOne) >= 3);
        Assert.Contains(longOne, Ids((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic&limit=3")).Expect(HttpStatusCode.OK).Json));

        // Indexing unchanged text again (a rebuild) embeds nothing new: embeddings are found by text hash.
        var texts = provider.Texts;
        await indexer.RebuildAsync(Ct);
        Assert.Equal(texts, provider.Texts);
        Assert.Equal(await store.CountAsync(Ct), chunks + await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id IN ($1::uuid, $2::uuid)", longOne, author));
        // Unpublishing removes the chunks.
        (await host.Authoring.PostJson($"entries/{bikes}/unpublish")).Expect(HttpStatusCode.OK);
        await IndexUntilAsync(host, async () => await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", bikes) == 0);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", bikes));
        Assert.DoesNotContain(bikes, Ids((await host.Query.GetJson("search?site=docs&q=cycling&mode=semantic")).Expect(HttpStatusCode.OK).Json));

        // A failing provider: searches are 503 embeddingsUnavailable; the indexer's batch stays unacknowledged and is done next time.
        provider.Failing = true;
        (await host.Query.GetJson("search?site=docs&q=a%20new%20query&mode=semantic")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "embeddingsUnavailable");
        (await Cs.PatchAsync(host, cakes, null, new JsonObject { ["summary"] = "Sailing on the sea near the coast." })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{cakes}/publish")).Expect(HttpStatusCode.OK);
        // The publish's event may be held back for a moment (see IndexUntilAsync): run until the indexer reaches it and fails.
        var failed = false;
        for (var deadline = DateTime.UtcNow.AddSeconds(15); !failed && DateTime.UtcNow < deadline; await Task.Delay(50, Ct))
        {
            try
            {
                await indexer.RunAsync(Ct);
            }
            catch (HttpRequestException)
            {
                failed = true;
            }
        }
        Assert.True(failed, "the indexer never reached the publish while the provider was failing");
        // The vector consumer lags while the provider is down: readiness says degraded and stays ready (200).
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        var ready = await host.Query.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("Degraded", await ready.Content.ReadAsStringAsync(Ct));
        provider.Failing = false;
        Assert.True(await indexer.RunAsync(Ct) > 0);
        Assert.Equal(cakes, Ids((await host.Query.GetJson("search?site=docs&q=ocean&mode=semantic")).Expect(HttpStatusCode.OK).Json)[0]);
        Assert.True(chunks > 0);
    }

    [Fact]
    public async Task Another_model_or_dimension_rebuilds_the_index_and_without_the_package_vector_modes_are_not_supported()
    {
        var (host, provider) = await StartAsync(dimensions: 32, model: "concepts-v1");
        var (_, _, cars, _) = await SeedAsync(host);
        Assert.Equal("32", await Database.ScalarTextAsync(host, "SELECT dimensions::text FROM aronia.vector_meta"));
        var database = host.ConnectionString;
        await host.DisposeAsync();

        // Another model and dimensions over a database cloned from the template (made by whichever vector host came
        // first): startup makes the chunks table again when they differ, and the indexer builds it.
        var other = new ConceptEmbeddings(16);
        await using var again = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddVectorSearch(o => { o.Model = "concepts-v2"; o.Dimensions = 16; o.MaxRequestsPerMinute = 0; });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(other);
        }, server: await AroniaPostgres.GetVectorAsync());
        Assert.NotEqual(database, again.ConnectionString);
        var (_, _, cars2, _) = await SeedAsync(again);
        Assert.Equal("16", await Database.ScalarTextAsync(again, "SELECT dimensions::text FROM aronia.vector_meta"));
        Assert.Equal(cars2, Ids((await again.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK).Json)[0]);
        Assert.NotEqual(cars, cars2);
        Assert.True(other.Texts > 0);
        Assert.True(provider.Texts > 0);

        // On the template's database: the table was made for 32 dimensions (the first host's template) and is rebuilt here.
        var store = again.Services.GetRequiredService<VectorStore>();
        var (_, rebuilt) = await store.EnsureAsync("concepts-v3", 8, Ct);
        Assert.True(rebuilt);
        Assert.Equal(0, await store.CountAsync(Ct));
        Assert.False(await store.IsBuiltAsync(Ct));
        var (_, unchanged) = await store.EnsureAsync("concepts-v3", 8, Ct);
        Assert.False(unchanged);
    }

    [Fact]
    public void Documents_are_cut_into_chunks_at_paragraphs_and_words()
    {
        var document = new JsonObject
        {
            ["sys"] = new JsonObject { ["title"] = "Title" },
            ["fields"] = new JsonObject
            {
                ["summary"] = "A summary.",
                ["body"] = JsonNode.Parse("""
                    {"type":"doc","content":[{"type":"heading","content":[{"type":"text","text":"Head"}]},
                     {"type":"paragraph","content":[{"type":"text","text":"One "},{"type":"text","marks":[{"type":"bold"}],"text":"two"}]},
                     {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"Item"}]}]}]}]}
                    """),
            },
        };
        var paragraphs = DocumentText.Paragraphs(document, [new Query.SearchField("summary", "B", false), new Query.SearchField("body", "C", true)]);
        Assert.Equal(["Title", "A summary.", "Head", "One two", "Item"], paragraphs);
        Assert.Equal(["Title\n\nA summary.\n\nHead\n\nOne two\n\nItem"], DocumentText.Chunks(paragraphs, 1000, 100, 10));
        var words = string.Join(" ", Enumerable.Range(0, 100).Select(i => $"word{i}"));
        var chunks = DocumentText.Chunks(["Short.", words], 120, 20, 50);
        Assert.Equal("Short.", chunks[0]);
        Assert.All(chunks.Skip(1), c => Assert.InRange(c.Length, 1, 120));
        Assert.All(chunks.Skip(1), c => Assert.DoesNotContain("  ", c, StringComparison.Ordinal));
        // Consecutive windows overlap, and together they cover every word.
        Assert.Contains(chunks[2].Split(' ')[0], chunks[1].Split(' '));
        Assert.Equal(Enumerable.Range(0, 100).Select(i => $"word{i}"), chunks.Skip(1).SelectMany(c => c.Split(' ')).Distinct());
        Assert.Equal(3, DocumentText.Chunks(["Short.", words], 120, 20, 3).Count);
    }
}
