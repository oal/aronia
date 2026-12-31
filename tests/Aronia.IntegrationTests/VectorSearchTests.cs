using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Reading;
using Aronia.Query;
using Aronia.Search;
using Aronia.Search.Vector;
using Aronia.Testing;
using Aronia.TestModel;
using static Aronia.IntegrationTests.RunningHostTests;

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

    /// <summary>Every text the provider got.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Sent { get; } = new();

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
        list.ForEach(Sent.Enqueue);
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

    private static async Task<(AroniaTestHost Host, ConceptEmbeddings Provider)> StartAsync(int dimensions = 32, string model = "concepts-v1", int chunkCharacters = 1500, int candidates = 200,
        IReadOnlyDictionary<string, string?>? configuration = null)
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
        }, configuration: configuration, server: await AroniaPostgres.GetVectorAsync());
        return (host, provider);
    }

    /// <summary>
    /// A host whose HNSW scans stop after 100 tuples: a few hundred near chunks of documents the query filters out
    /// exhaust the scan, so the approximate branch comes back short with little data.
    /// </summary>
    private static async Task<AroniaTestHost> StartShortScanAsync(int dimensions = 32, int candidates = 200,
        IReadOnlyDictionary<string, string?>? configuration = null, int maxScanTuples = 100)
    {
        var (host, _) = await StartAsync(dimensions: dimensions, candidates: candidates, configuration: configuration);
        try
        {
            await Database.ExecuteAsync(host, $"""
                DO $$
                BEGIN
                    EXECUTE format('ALTER DATABASE %I SET hnsw.max_scan_tuples = {maxScanTuples}', current_database());
                    EXECUTE format('ALTER DATABASE %I SET enable_sort = off', current_database());
                    EXECUTE format('ALTER DATABASE %I SET enable_seqscan = off', current_database());
                END $$;
                """);
            return await host.RestartAsync();
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static string Vector(params (int At, float Value)[] components)
    {
        var vector = new float[32];
        foreach (var (at, value) in components)
        {
            vector[at] = value;
        }
        return SearchVectors.Literal(vector);
    }

    private static float[] Near(int chunk)
    {
        // Almost the query vector for "automobile" (concept 1 at full weight), so every chunk is nearer than the far documents.
        var vector = new float[32];
        vector[1] = 1;
        vector[0] = (chunk % 100 + 1) * 0.0001f;
        vector[2] = (chunk / 100) * 0.0001f;
        return vector;
    }

    private static string Doc(string id, string type, string locale, string title, string date = "2027-01-01")
    {
        var document = new JsonObject
        {
            ["id"] = id,
            ["type"] = type,
            ["locale"] = locale,
            ["sys"] = new JsonObject { ["title"] = title },
            ["fields"] = type == "landingPage"
                ? new JsonObject { ["heading"] = title, ["publishedOn"] = date, ["readingMinutes"] = 1 }
                : new JsonObject { ["heading"] = title, ["summary"] = "Common words", ["publishedOn"] = date },
        };
        return document.ToJsonString().Replace("'", "''", StringComparison.Ordinal);
    }

    private static string ExtensionSql(string extension) => $"SET search_path = aronia, {extension}, public;";

    /// <summary>Publishes <paramref name="count"/> articles matching "bike" and gives each one chunk, far from the query.</summary>
    private static async Task<List<string>> SeedBikeArticlesAsync(AroniaTestHost host, int count)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var ids = new List<string>();
        for (var i = 0; i < count; i++)
        {
            ids.Add(await Entries.CreateAndPublishAsync(host, Entries.Article($"bike-{i}", $"Bike {i}", author, parent: root,
                extra: new JsonObject { ["summary"] = "Bike route" })));
        }
        await host.WaitForEventsAsync(Ct);
        for (var deadline = DateTime.UtcNow.AddSeconds(15); ; await Task.Delay(50, Ct))
        {
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = ANY($1::uuid[])", ids) == count || DateTime.UtcNow > deadline)
            {
                break;
            }
        }
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        var values = string.Join(",\n", ids.Select(id => $"('docs', '{id}', 'en', 0, 'article', 'public', 'x'::bytea, '{Vector((1, 1f))}'::vector)"));
        await Database.ExecuteAsync(host, $"""
            {ExtensionSql(extension)}
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding) VALUES
            {values};
            ANALYZE vector_chunks;
            """);
        return ids;
    }

    /// <summary>
    /// The issue's case in a small form: <paramref name="crowd"/> documents with <paramref name="crowdChunks"/> near
    /// chunks each and <paramref name="far"/> documents with one far chunk each. Every ID is deterministic, crowding
    /// documents rank first in order, then far documents.
    /// </summary>
    private static async Task<(List<string> Crowd, List<string> Far)> SeedCrowdedAsync(AroniaTestHost host, int crowd = 11, int crowdChunks = 64, int far = 180,
        Func<int, string>? farDate = null, Func<int, bool>? crowdMembers = null)
    {
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        string Id(int n) => $"00000000-0000-7000-8000-{n:D12}";
        const string seed = """'{"kind":"system","id":"seed","client":null}'""";
        var crowdIds = Enumerable.Range(0, crowd).Select(i => Id(i + 1)).ToList();
        var farIds = Enumerable.Range(0, far).Select(j => Id(1000 + j)).ToList();
        var entries = new List<string>();
        var docs = new List<string>();
        var chunks = new List<string>();
        for (var i = 0; i < crowd; i++)
        {
            var id = crowdIds[i];
            var visibility = crowdMembers?.Invoke(i) == true ? "members" : "public";
            entries.Add($"('{id}', 'article', 'docs', 'active', '2026-01-01T00:00:00Z', {seed}::jsonb, '{visibility}', '{visibility}')");
            docs.Add($"('docs', '{id}', 'en', 'article', '{Doc(id, "article", "en", $"Crowd {i}", "2027-01-01")}'::jsonb, 'seed', '2026-01-01T00:00:00Z', 'crowd-{i}', '{visibility}')");
            for (var c = 0; c < crowdChunks; c++)
            {
                var embedding = new float[32];
                embedding[0] = (i + 1) * 0.01f;
                embedding[1] = 1f;
                embedding[2] = c * 0.00001f;
                chunks.Add($"('docs', '{id}', 'en', {c}, 'article', '{visibility}', 'x'::bytea, '{SearchVectors.Literal(embedding)}'::vector)");
            }
        }
        for (var j = 0; j < far; j++)
        {
            var id = farIds[j];
            entries.Add($"('{id}', 'article', 'docs', 'active', '2026-01-01T00:00:00Z', {seed}::jsonb, 'public', 'public')");
            docs.Add($"('docs', '{id}', 'en', 'article', '{Doc(id, "article", "en", $"Far {j}", farDate?.Invoke(j) ?? "2027-01-01")}'::jsonb, 'seed', '2026-01-01T00:00:00Z', 'far-{j}', 'public')");
            var embedding = new float[32];
            embedding[0] = 1f;
            embedding[1] = 0.95f - j * 0.0005f;
            chunks.Add($"('docs', '{id}', 'en', 0, 'article', 'public', 'x'::bytea, '{SearchVectors.Literal(embedding)}'::vector)");
        }
        await Database.ExecuteAsync(host, $"""
            {ExtensionSql(extension)}
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, visibility, effective_visibility) VALUES
            {string.Join(",\n", entries)};
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, visibility) VALUES
            {string.Join(",\n", docs)};
            INSERT INTO aronia.vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding) VALUES
            {string.Join(",\n", chunks)};
            ANALYZE vector_chunks;
            ANALYZE published_documents;
            """);
        return (crowdIds, farIds);
    }

    private static async Task<List<string>> AllPagesAsync(AroniaTestHost host, string mode, int limit, string extra = "")
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var url = $"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit={limit}{extra}"
                + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await host.Query.GetJson(url);
            page.Expect(HttpStatusCode.OK);
            ids.AddRange(Ids(page.Json));
            cursor = (string?)page.Json["next"];
        }
        while (cursor is not null);
        return ids;
    }

    [Fact]
    public async Task Semantic_and_hybrid_rank_documents_when_many_chunks_crowd_the_first_chunks()
    {
        // Eleven documents with 64 near chunks each fill the 800-chunk limit and group to 11 documents; 180 documents
        // with one far chunk each hold the rest. The crowded list must rank every document by its nearest chunk (up to
        // Candidates) semantic and hybrid alike, and paging must walk it once in order.
        var (host, _) = await StartAsync();
        await using var keep = host;
        var (crowd, far) = await SeedCrowdedAsync(host);
        var expected = crowd.Concat(far).ToList();
        foreach (var mode in new[] { "semantic", "hybrid" })
        {
            var reply = await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=500");
            reply.Expect(HttpStatusCode.OK);
            Assert.Equal(expected, Ids(reply.Json));
            Assert.Null(reply.Json["meta"]!["warnings"]);
            Assert.True(reply.Response.Headers.CacheControl!.Public);

            var paged = await AllPagesAsync(host, mode, 17);
            Assert.Equal(expected, paged);
            Assert.Equal(paged.Count, paged.Distinct(StringComparer.Ordinal).Count());

            // Semantic and hybrid count what they ranked, always marked as ranked; offset pages walk that list.
            var counted = (await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=5&offset=10&count=exact"))
                .Expect(HttpStatusCode.OK);
            Assert.Equal(expected.Skip(10).Take(5), Ids(counted.Json));
            Assert.Equal(((long?)expected.Count, "ranked"), ((long?)counted.Json["total"], (string?)counted.Json["totalKind"]));
            var past = (await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=10&offset=1000&count=exact"))
                .Expect(HttpStatusCode.OK).Json;
            Assert.Empty(Ids(past));
            Assert.Null(past["next"]);
            Assert.Equal(((long?)expected.Count, "ranked"), ((long?)past["total"], (string?)past["totalKind"]));
        }
    }

    [Fact]
    public async Task A_filtered_crowded_vector_search_ranks_every_matching_document()
    {
        var (host, _) = await StartAsync();
        await using var keep = host;
        var (crowd, far) = await SeedCrowdedAsync(host, farDate: j => j < 160 ? "2027-01-01" : "2020-01-01");
        var expected = crowd.Concat(far.Take(160)).ToList();
        foreach (var mode in new[] { "semantic", "hybrid" })
        {
            var reply = await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&where[publishedOn][gte]=2027-01-01&limit=500");
            reply.Expect(HttpStatusCode.OK);
            Assert.Equal(expected, Ids(reply.Json));
        }
    }

    [Fact]
    public async Task A_preview_stack_keeps_a_crowded_vector_search_and_its_replaced_document_out()
    {
        var (host, _) = await StartAsync();
        await using var keep = host;
        var (crowd, far) = await SeedCrowdedAsync(host);
        // One more document made through the Authoring API so the changeset can patch it; its chunk is farthest.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var extra = await Entries.CreateAndPublishAsync(host, Entries.Article("extra", "Far extra", author));
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        var embedding = new float[32];
        embedding[0] = 1f;
        embedding[1] = 0.5f;
        await Database.ExecuteAsync(host, $"""
            {ExtensionSql(extension)}
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
            VALUES ('docs', '{extra}', 'en', 0, 'article', 'public', 'x'::bytea, '{SearchVectors.Literal(embedding)}'::vector);
            ANALYZE vector_chunks;
            """);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, extra, changeset, new JsonObject { ["summary"] = "Changed far." })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);
        var expected = crowd.Concat(far).ToList();
        foreach (var mode in new[] { "semantic", "hybrid" })
        {
            var preview = await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=500", PreviewTests.With(token));
            preview.Expect(HttpStatusCode.OK);
            Assert.Equal(expected, Ids(preview.Json));
            Assert.Equal([.. expected, extra], Ids((await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=500")).Expect(HttpStatusCode.OK).Json));
        }
    }

    [Fact]
    public async Task A_reader_who_may_not_see_the_crowding_documents_still_finds_every_visible_match()
    {
        var (host, _) = await StartAsync();
        await using var keep = host;
        var (crowd, far) = await SeedCrowdedAsync(host, crowd: 18, crowdMembers: i => i >= 13);
        var visible = crowd.Take(13).Concat(far).ToList();
        var member = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        foreach (var mode in new[] { "semantic", "hybrid" })
        {
            var anonymous = await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=500");
            anonymous.Expect(HttpStatusCode.OK);
            Assert.Equal(visible, Ids(anonymous.Json));
            var admitted = await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=500", PreviewTests.With(member));
            admitted.Expect(HttpStatusCode.OK);
            Assert.Equal(crowd.Concat(far), Ids(admitted.Json));
        }
    }

    [Fact]
    public async Task A_crowded_vector_search_whose_exact_ranking_times_out_keeps_the_approximate_rows()
    {
        // 20 crowding documents with 64 near chunks each and 5,000 with one far chunk: the first 800 chunks group
        // into about 14 documents while more matching chunks exist, so the exact statement runs, and its 1 ms deadline
        // cancels it on 6,280 chunks.
        var (host, _) = await StartAsync(configuration: new Dictionary<string, string?>
        {
            ["Aronia:Query:ExactSearchTimeout"] = "00:00:00.001",
        });
        await using var keep = host;
        var (crowd, far) = await SeedCrowdedAsync(host, crowd: 20, far: 5000);

        async Task<Reply> TimedOutAsync(int limit)
        {
            var reply = await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode=semantic&limit={limit}&count=exact");
            reply.Expect(HttpStatusCode.OK);
            Assert.True(reply.Response.Headers.CacheControl!.NoStore);
            var warnings = reply.Json["meta"]!["warnings"] as JsonArray;
            Assert.NotNull(warnings);
            Assert.Contains(warnings!, w => (string?)w!["code"] == SearchApproximateWarning.Code);
            return reply;
        }

        var reply = await TimedOutAsync(500);
        var ids = Ids(reply.Json);
        Assert.NotEmpty(ids);
        Assert.True(ids.Count < 200, $"The exact ranking should have been cancelled; {ids.Count} documents came back.");
        Assert.All(ids, id => Assert.Contains(id, crowd.Concat(far)));
        // The count is the approximate list's, kept when the exact statement runs out of time.
        Assert.Equal(((long?)ids.Count, "ranked"), ((long?)reply.Json["total"], (string?)reply.Json["totalKind"]));

        // The timed-out transaction rolled back to its savepoint; the host answers the next search with the same
        // approximate rows and total.
        var later = await TimedOutAsync(5);
        Assert.Equal(ids.Take(5).ToList(), Ids(later.Json));
        Assert.Equal(((long?)ids.Count, "ranked"), ((long?)later.Json["total"], (string?)later.Json["totalKind"]));
    }

    [Fact]
    public async Task The_ordinary_vector_search_and_one_with_no_more_chunks_still_send_one_statement()
    {
        // 1 000 one-chunk documents fill the first 800 chunks with at least 200 documents: no exact statement.
        {
            var (host, _) = await StartAsync(configuration: new Dictionary<string, string?> { ["Aronia:Query:ExactSearchTimeout"] = "00:00:00" });
            await using var keep = host;
            await SeedCrowdedAsync(host, crowd: 0, far: 1000);
            var trips = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
            {
                var reply = await host.Query.GetJson("search?site=docs&type=article&locale=en&q=automobile&mode=semantic&limit=500");
                reply.Expect(HttpStatusCode.OK);
                Assert.Null(reply.Json["meta"]!["warnings"]);
                Assert.True(reply.Response.Headers.CacheControl!.Public);
                Assert.Equal(200, Ids(reply.Json).Count);
            });
            // Npgsql counts the search batch and the route lookup for the hits: no cursor key lookup.
            Assert.Equal(2, trips);
        }
        // Exactly 800 chunks across 44 documents (fewer than Candidates): there are no more chunks to find.
        {
            var (host, _) = await StartAsync(configuration: new Dictionary<string, string?> { ["Aronia:Query:ExactSearchTimeout"] = "00:00:00" });
            await using var keep = host;
            var (crowd, far) = await SeedCrowdedAsync(host, crowd: 12, far: 32);
            var trips = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
            {
                var reply = await host.Query.GetJson("search?site=docs&type=article&locale=en&q=automobile&mode=semantic&limit=500");
                reply.Expect(HttpStatusCode.OK);
                Assert.Null(reply.Json["meta"]!["warnings"]);
                Assert.True(reply.Response.Headers.CacheControl!.Public);
                Assert.Equal(crowd.Concat(far), Ids(reply.Json));
            });
            // Npgsql counts the search batch and the route lookup for the hits: no cursor key lookup.
            Assert.Equal(2, trips);
        }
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
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            await host.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct);
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            if (await done())
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, "The index didn't come to hold what the test waits for.");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task A_renamed_reference_title_makes_no_embedding_call_and_hybrid_search_finds_the_entry()
    {
        EditedModel.Use(m => EditedModel.Field(m, "article", "author")["searchable"] = "B");
        var provider = new ConceptEmbeddings(32);
        await using var host = await EditedModel.StartAsync(configure: cms =>
        {
            cms.AddVectorSearch(o =>
            {
                o.Model = "concepts-v1";
                o.Dimensions = 32;
                o.ChunkCharacters = 1500;
                o.ChunkOverlap = 20;
                o.MaxRequestsPerMinute = 0;
                o.Candidates = 200;
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        }, server: await AroniaPostgres.GetVectorAsync());
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Welcome", owner));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Oldword"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root,
            extra: new JsonObject { ["summary"] = "A garden story.", ["body"] = Paragraphs("Plants in the soil.") }));
        await IndexUntilAsync(host, async () =>
            await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", article) > 0
            && await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1::uuid", article) == 1);
        // Referenced titles are not in the article's paragraphs sent to the provider.
        var articleTexts = provider.Sent.Where(t => t.Contains("A garden story.", StringComparison.Ordinal) || t.Contains("Plants in the soil.", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(articleTexts);
        Assert.DoesNotContain(articleTexts, t => t.Contains("Oldword", StringComparison.Ordinal));
        var sentBefore = provider.Sent.Count;
        var hashBefore = await Database.ScalarTextAsync(host, "SELECT referenced_titles FROM aronia.search_documents WHERE entry_id = $1::uuid AND locale = 'en'", article);
        Assert.False(string.IsNullOrEmpty(hashBefore));

        // Renaming the author updates the search document, and the vector indexer has nothing new to embed:
        // referenced titles are never in the paragraphs sent to the provider.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Newword" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await IndexUntilAsync(host, async () =>
            await Database.ScalarTextAsync(host, "SELECT referenced_titles FROM aronia.search_documents WHERE entry_id = $1::uuid AND locale = 'en'", article) != hashBefore);
        // The author's own title is embedded (it is its document), but the referring article isn't embedded again.
        var added = provider.Sent.Skip(sentBefore).ToList();
        Assert.Equal(["Newword"], added);

        Assert.Equal([article], Ids((await host.Query.GetJson("search?site=docs&type=article&q=Newword")).Expect(HttpStatusCode.OK).Json));
        var hybrid = Ids((await host.Query.GetJson("search?site=docs&type=article&q=Newword&mode=hybrid")).Expect(HttpStatusCode.OK).Json);
        Assert.Contains(article, hybrid);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", article) >= 1);
        EditedModel.Use(_ => { });
    }

    [Fact]
    public async Task A_reference_only_in_a_plain_object_is_indexed_after_vector_startup_and_a_rename_reaches_it()
    {
        // Only SeoMeta.editor is searchable: no own searchable text at all, so WithoutReferences must not clear the
        // cached full-text rules when vector search builds its field list.
        var seoEditor = JsonNode.Parse("""
            {"key":"editor","kind":"ref","format":null,"required":false,"nullable":true,"localized":false,"default":null,"constraints":{},"builtIn":false,"targets":["author"],"searchable":"C"}
            """)!.AsObject();
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "article", "summary").Remove("searchable");
            EditedModel.Field(m, "article", "body").Remove("searchable");
            m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray().Add(seoEditor);
        });
        var provider = new ConceptEmbeddings(32);
        await using var host = await EditedModel.StartAsync(configure: cms =>
        {
            cms.AddVectorSearch(o =>
            {
                o.Model = "concepts-v1";
                o.Dimensions = 32;
                o.ChunkCharacters = 1500;
                o.ChunkOverlap = 20;
                o.MaxRequestsPerMinute = 0;
                o.Candidates = 200;
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        }, server: await AroniaPostgres.GetVectorAsync());
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Welcome", owner));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Oldword"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("plain", "Plain object article", author, parent: root,
            extra: new JsonObject { ["summary"] = "Unsearchable own text", ["social"] = new JsonObject { ["editor"] = author } }));
        await IndexUntilAsync(host, async () =>
            await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", article) > 0
            && await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1::uuid", article) == 1);
        var articleTexts = provider.Sent.Where(t => t.Contains("Plain object article", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(articleTexts);
        Assert.DoesNotContain(articleTexts, t => t.Contains("Oldword", StringComparison.Ordinal));
        Assert.Equal([article], Ids((await host.Query.GetJson("search?site=docs&type=article&q=Oldword")).Expect(HttpStatusCode.OK).Json));

        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Newword" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await IndexUntilAsync(host, async () =>
        {
            try
            {
                return Ids((await host.Query.GetJson("search?site=docs&type=article&q=Newword")).Expect(HttpStatusCode.OK).Json).Contains(article);
            }
            catch (HttpRequestException)
            {
                return false;
            }
        });
        Assert.Equal([article], Ids((await host.Query.GetJson("search?site=docs&type=article&q=Newword")).Expect(HttpStatusCode.OK).Json));
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&type=article&q=Oldword")).Expect(HttpStatusCode.OK).Json));
        Assert.DoesNotContain(provider.Sent, t => t.Contains("Unsearchable own text", StringComparison.Ordinal));
        EditedModel.Use(_ => { });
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
    public async Task A_vector_search_without_a_where_finds_every_match_when_the_HNSW_scan_is_short()
    {
        // #538: visibility, type, locale and site filters sit inside the HNSW scan; when nearer chunks the reader,
        // type, locale or site leaves out exhaust hnsw.max_scan_tuples, the approximate branch comes back short even
        // with no where. The exact branch ranks every matching chunk for both semantic and hybrid, on REST, batch and
        // GraphQL, and in a preview stack. A reader whose filters leave nothing out keeps the HNSW-only path.
        await using var host = await StartShortScanAsync();
        const string seed = """'{"kind":"system","id":"seed"}'""";
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        string Id(int n) => $"00000000-0000-7000-8000-{n:D12}";
        var rows = new (int Id, string Type, string? Site, string Locale, string Visibility, string Vector, string Title)[]
        {
            // Each near document is left out by exactly one filter of the main query below.
            (1, "article", "docs", "en", "members", SearchVectors.Literal(Near(0)), "Members near"),
            (2, "landingPage", "docs", "en", "public", SearchVectors.Literal(Near(0)), "Type near"),
            (3, "article", "docs", "nb", "public", SearchVectors.Literal(Near(0)), "Locale near"),
            (4, "article", "main", "en", "public", SearchVectors.Literal(Near(0)), "Site near"),
            // The public documents the main query ranks, farthest last: distances 0.9005, 0.9501, 1.0 and 1.196.
            (5, "article", "docs", "en", "public", Vector((0, 1f), (1, 0.1f)), "Far A"),
            (6, "article", "docs", "en", "public", Vector((0, 1f), (1, -0.2f)), "Far B"),
            (7, "article", "docs", "en", "public", Vector((0, 1f)), "Far C"),
            (8, "article", "docs", "nb", "public", Vector((0, 1f), (1, 0.1f)), "Nb far"),
            (9, "article", null, "en", "public", Vector((0, 1f), (1, 0.05f)), "Shared far"),
        };
        var entries = string.Join(",\n", rows.Select(r =>
            $"('{Id(r.Id)}', '{r.Type}', {(r.Site is null ? "NULL" : $"'{r.Site}'")}, 'active', '2026-01-01T00:00:00Z', {seed}::jsonb, '{r.Visibility}', '{r.Visibility}')"));
        var docs = string.Join(",\n", rows.Select(r =>
            $"({(r.Site is null ? "NULL" : $"'{r.Site}'")}, '{Id(r.Id)}', '{r.Locale}', '{r.Type}', '{Doc(Id(r.Id), r.Type, r.Locale, r.Title, r.Id <= 4 ? "2020-01-01" : "2027-01-01")}'::jsonb, 'seed', '2026-01-01T00:00:00Z', 'etag-{r.Id}', '{r.Visibility}')"));
        var chunks = string.Join(";\n", rows.Where(r => r.Id <= 4).Select(r => $"""
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
            SELECT {(r.Site is null ? "NULL" : $"'{r.Site}'")}, '{Id(r.Id)}', '{r.Locale}', c, '{r.Type}', '{r.Visibility}', 'x'::bytea, '{r.Vector}'::vector
            FROM generate_series(0, 499) c
            """));
        var visibleChunks = string.Join(",\n", rows.Where(r => r.Id > 4).Select(r =>
            $"({(r.Site is null ? "NULL" : $"'{r.Site}'")}, '{Id(r.Id)}', '{r.Locale}', 0, '{r.Type}', '{r.Visibility}', 'x'::bytea, '{r.Vector}'::vector)"));
        await Database.ExecuteAsync(host, $"""
            {ExtensionSql(extension)}
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, visibility, effective_visibility) VALUES
            {entries};
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, visibility) VALUES
            {docs};
            {chunks};
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding) VALUES
            {visibleChunks};
            ANALYZE vector_chunks;
            ANALYZE published_documents;
            """);

        var expected = new List<string> { Id(5), Id(9), Id(7), Id(6) };
        async Task<List<string>> RestAsync(string mode, string query = "q=automobile&site=docs&type=article&locale=en&limit=50")
        {
            var json = (await host.Query.GetJson($"search?{query}&mode={mode}")).Expect(HttpStatusCode.OK).Json;
            return Ids(json);
        }

        foreach (var mode in new[] { "semantic", "hybrid" })
        {
            Assert.Equal(expected, await RestAsync(mode));
            // A locale search reads its own chunks, not an entry fallback's; the locale near document there is public.
            Assert.Equal([Id(3), Id(8)], await RestAsync(mode, "q=automobile&site=docs&type=article&locale=nb&limit=50"));
            // GraphQL ranks the same list as its REST counterpart.
            var graphql = (await host.Query.PostJson("graphql", new JsonObject
            {
                ["query"] = "query S($q: String!, $m: SearchMode) { search(site: \"docs\", locale: \"en\", types: [article], q: $q, mode: $m, first: 50) { nodes { id } } }",
                ["variables"] = new JsonObject { ["q"] = "automobile", ["m"] = mode == "semantic" ? "SEMANTIC" : "HYBRID" },
            })).Expect(HttpStatusCode.OK).Json;
            Assert.Null(graphql["errors"]);
            Assert.Equal(expected, [.. graphql["data"]!["search"]!["nodes"]!.AsArray().Select(n => (string)n!["id"]!)]);
        }
        // The batch sub-query takes the same filter through JSON.
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["s"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["locale"] = "en", ["type"] = "article", ["q"] = "automobile", ["mode"] = "semantic", ["limit"] = 50 } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(expected, Ids(batch["s"]!));

        // A where still filters before the candidates are chosen, and a reader without filters over matching chunks
        // keeps the HNSW-only path when the scan comes back full (the direct plan test above).
        var dated = (await host.Query.GetJson("search?site=docs&type=article&locale=en&q=automobile&mode=semantic&where[publishedOn][gte]=2027-01-01&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(expected, Ids(dated));
        // A preview stack applies the same filters: an empty changeset leaves the published rows in place.
        var changeset = await Cs.CreateAsync(host);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);
        // A preview token reads every visibility, so the members-only near document also ranks there.
        var preview = (await host.Query.GetJson("search?site=docs&type=article&locale=en&q=automobile&mode=semantic&limit=50", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([Id(1), .. expected], Ids(preview));
    }

    [Fact]
    public async Task A_reader_tracks_an_approximate_vector_search_as_uncacheable()
    {
        await using var host = await StartShortScanAsync(configuration: new Dictionary<string, string?>
        {
            ["Aronia:Query:ExactSearchTimeout"] = "00:00:00",
        });
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        var (author, root) = await Entries.DocsRootAsync(host);
        var bike = await Entries.CreateAndPublishAsync(host, Entries.Article("bike", "Bike ride", author, parent: root,
            extra: new JsonObject { ["summary"] = "Bike route" }));
        await Database.ExecuteAsync(host, $"""
            {ExtensionSql(extension)}
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
            VALUES ('docs', '{bike}', 'en', 0, 'article', 'public', 'x'::bytea, '{Vector((1, 1f))}'::vector);
            ANALYZE vector_chunks;
            """);
        var readers = host.Services.GetRequiredService<SiteReaders>();
        var reader = await readers.OpenAsync(new ReadRequest { Site = "docs", Locale = "en" }, cancellationToken: Ct);
        Assert.True(reader.Cacheable);
        await reader.SearchAsync<Article>(new SearchRequest { Q = "bike", Mode = "semantic", Type = "article" },
            reader.Model.EntryTypes(typeof(Article), reader.Scope.Site), [], Ct);
        Assert.False(reader.Cacheable);
        var exact = await readers.OpenAsync(new ReadRequest { Site = "docs", Locale = "en" }, cancellationToken: Ct);
        await exact.SearchAsync<Article>(new SearchRequest { Q = "bike", Type = "article" },
            exact.Model.EntryTypes(typeof(Article), exact.Scope.Site), [], Ct);
        Assert.True(exact.Cacheable);
    }

    [Fact]
    public async Task A_snippet_statement_after_a_successful_exact_ranking_has_statement_timeout_reset()
    {
        // The exact statement's SET LOCAL statement_timeout must not stay in force for the snippet headline statement when
        // the search's own StatementTimeout is off. The locales view sleeps during ts_headline's FROM unnest query only.
        var (host, _) = await StartAsync(configuration: new Dictionary<string, string?>
        {
            ["Aronia:Query:StatementTimeout"] = "00:00:00",
            ["Aronia:Query:ExactSearchTimeout"] = "00:00:00.500",
        });
        await using var _ = host;
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("bike", "Bike story", author, parent: root,
            extra: new JsonObject { ["summary"] = "Bike route" }));
        await IndexUntilAsync(host, async () =>
            await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", article) == 1
            && await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1::uuid", article) == 1);
        await Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET snippet_text = NULL, snippet_fields = NULL WHERE entry_id = $1::uuid", article);
        await Database.ExecuteAsync(host, """
            ALTER TABLE aronia.locales RENAME TO locales_real;
            CREATE FUNCTION aronia.test_slow_headline() RETURNS boolean LANGUAGE plpgsql VOLATILE AS $$
            BEGIN
                IF current_query() LIKE '%FROM unnest(%' THEN
                    PERFORM pg_sleep(0.7);
                END IF;
                RETURN true;
            END $$;
            CREATE VIEW aronia.locales AS
            SELECT code, CASE WHEN aronia.test_slow_headline() THEN fts_config ELSE fts_config END AS fts_config
            FROM aronia.locales_real;
            """);
        var reply = (await host.Query.GetJson("search?site=docs&type=article&locale=en&q=bike&mode=semantic&snippet=true&limit=10")).Expect(HttpStatusCode.OK);
        var item = reply.Json["items"]![0]!;
        Assert.Equal(article, (string?)item["id"]);
        Assert.NotNull(item["meta"]?["snippet"]?["text"]);
    }

    [Fact]
    public async Task A_vector_search_keeps_its_index_scan_answer_when_the_exact_ranking_runs_out_of_time()
    {
        // The exact ranking has a deadline of its own (ExactSearchTimeout, set here to no time so it always runs out):
        // when it runs out, the answer is what the HNSW scan found (hybrid keeps its full text), uncached and with a
        // warning, for semantic and hybrid, with a where and in a preview stack.
        await using var host = await StartShortScanAsync(configuration: new Dictionary<string, string?>
        {
            ["Aronia:Query:ExactSearchTimeout"] = "00:00:00",
        }, maxScanTuples: 1);
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        var (author, root) = await Entries.DocsRootAsync(host);
        var visible = await Entries.CreateAndPublishAsync(host, Entries.Article("far", "Bike far", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Bike route", ["publishedOn"] = "2027-01-01",
        }));
        var hidden = await Entries.CreateAndPublishAsync(host, Entries.Article("near", "Bike near", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Bike near", ["publishedOn"] = "2020-01-01",
        }));
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", hidden);
        await host.WaitForEventsAsync(Ct);
        for (var deadline = DateTime.UtcNow.AddSeconds(15); ; await Task.Delay(50, Ct))
        {
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id IN ($1::uuid, $2::uuid)", visible, hidden) == 2 || DateTime.UtcNow > deadline)
            {
                break;
            }
        }
        var near = Vector((0, 1f));
        var far = Vector((1, 1f));
        await Database.ExecuteAsync(host, $"""
            {ExtensionSql(extension)}
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
            SELECT 'docs', '{hidden}', 'en', c, 'article', 'members', 'x'::bytea, '{near}'::vector
            FROM generate_series(0, 499) c;
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
            SELECT 'docs', '{visible}', 'en', c, 'article', 'public', 'x'::bytea, '{far}'::vector
            FROM generate_series(0, 2) c;
            ANALYZE vector_chunks;
            ANALYZE published_documents;
            """);

        async Task AssertTimedOutAsync(Reply reply, string what)
        {
            reply.Expect(HttpStatusCode.OK);
            Assert.True(reply.Response.Headers.CacheControl!.NoStore, what + " is no-store");
            var warnings = reply.Json["meta"]!["warnings"] as JsonArray;
            Assert.NotNull(warnings);
            Assert.Contains(warnings!, w => (string?)w!["code"] == SearchApproximateWarning.Code);
        }

        var semantic = await host.Query.GetJson("search?site=docs&type=article&locale=en&q=bike&mode=semantic&limit=50");
        await AssertTimedOutAsync(semantic, "semantic");
        Assert.DoesNotContain(hidden, Ids(semantic.Json));

        var hybrid = await host.Query.GetJson("search?site=docs&type=article&locale=en&q=bike&mode=hybrid&limit=50");
        await AssertTimedOutAsync(hybrid, "hybrid");
        Assert.Contains(visible, Ids(hybrid.Json));

        var dated = await host.Query.GetJson("search?site=docs&type=article&locale=en&q=bike&mode=semantic&where[publishedOn][gte]=2027-01-01&limit=50");
        await AssertTimedOutAsync(dated, "where");
        Assert.DoesNotContain(hidden, Ids(dated.Json));

        // In a preview stack the members-only near document is admitted (preview tokens read every visibility); the exact
        // ranking still times out and leaves the approximate answer with its warning.
        var changeset = await Cs.CreateAsync(host);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);
        var stack = await host.Query.GetJson("search?site=docs&type=article&locale=en&q=bike&mode=semantic&limit=50", PreviewTests.With(token));
        await AssertTimedOutAsync(stack, "stack");

        // GraphQL says the same in its extensions.
        var graphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = "query { search(site: \"docs\", locale: \"en\", types: [article], q: \"bike\", mode: HYBRID, first: 50) { nodes { id } } }",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(graphql["errors"]);
        Assert.Contains(visible, graphql["data"]!["search"]!["nodes"]!.AsArray().Select(n => (string)n!["id"]!));
        Assert.Contains(graphql["extensions"]!["warnings"]!.AsArray(), w => (string?)w!["code"] == SearchApproximateWarning.Code);
    }

    [Fact]
    public async Task A_preview_stack_semantic_search_finds_every_match_when_its_replaced_chunks_exhaust_the_HNSW_scan()
    {
        // A stack's layers replace published documents, whose chunks stay in vector_chunks. When those chunks are the
        // nearest ones, they must be filtered inside the scan too: before, a full approximate scan of replaced chunks
        // made semantic and hybrid preview searches return nothing.
        await using var host = await StartShortScanAsync();
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        var (author, root) = await Entries.DocsRootAsync(host);
        var near = await Entries.CreateAndPublishAsync(host, Entries.Article("near", "Family near", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "A family car.", ["body"] = Paragraphs("Driving a car."),
        }));
        var farA = await Entries.CreateAndPublishAsync(host, Entries.Article("far-a", "Bicycle far", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "A bicycle.", ["body"] = Paragraphs("Riding a bicycle."),
        }));
        var farB = await Entries.CreateAndPublishAsync(host, Entries.Article("far-b", "Dessert far", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "A cake.", ["body"] = Paragraphs("Baking a cake."),
        }));
        var farC = await Entries.CreateAndPublishAsync(host, Entries.Article("far-c", "Car far", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "A vehicle.", ["body"] = Paragraphs("Driving a vehicle."),
        }));
        await Database.ExecuteAsync(host, $"""
            {ExtensionSql(extension)}
            DELETE FROM vector_chunks WHERE entry_id = ANY(ARRAY[{string.Join(", ", new[] { near, farA, farB, farC }.Select(id => $"'{id}'::uuid"))}]);
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
            SELECT 'docs', '{near}', 'en', c, 'article', 'public', 'x'::bytea, '{SearchVectors.Literal(Near(0))}'::vector
            FROM generate_series(0, 499) c;
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding) VALUES
            ('docs', '{farA}', 'en', 0, 'article', 'public', 'x'::bytea, '{Vector((0, 1f), (1, 0.1f))}'::vector),
            ('docs', '{farB}', 'en', 0, 'article', 'public', 'x'::bytea, '{Vector((0, 1f), (1, -0.2f))}'::vector),
            ('docs', '{farC}', 'en', 0, 'article', 'public', 'x'::bytea, '{Vector((0, 1f))}'::vector);
            ANALYZE vector_chunks;
            ANALYZE published_documents;
            """);
        // Published, the near document ranks first, then the far documents in exact distance order.
        Assert.Equal([near, farA, farC, farB], Ids((await host.Query.GetJson("search?site=docs&type=article&locale=en&q=automobile&mode=semantic&limit=50")).Expect(HttpStatusCode.OK).Json));

        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, near, changeset, new JsonObject { ["summary"] = "Now a bicycle.", ["body"] = Paragraphs("Riding a bicycle.") })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);
        var expected = new List<string> { farA, farC, farB };
        foreach (var mode in new[] { "semantic", "hybrid" })
        {
            var preview = (await host.Query.GetJson($"search?site=docs&type=article&locale=en&q=automobile&mode={mode}&limit=50", PreviewTests.With(token))).Expect(HttpStatusCode.OK);
            Assert.Equal(expected, Ids(preview.Json));
        }
        var graphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = "query { search(site: \"docs\", locale: \"en\", types: [article], q: \"automobile\", mode: SEMANTIC, first: 50) { nodes { id } } }",
        }, PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Null(graphql["errors"]);
        Assert.Equal(expected, [.. graphql["data"]!["search"]!["nodes"]!.AsArray().Select(n => (string)n!["id"]!)]);
    }

    [Fact]
    public async Task A_vector_search_finds_every_filtered_match_when_the_exact_ranking_runs()
    {
        // 2,000 far-apart chunks and an HNSW scan that stops after 100: the filter's only match is beyond the scan, so
        // the approximate statement finds nothing and the exact statement ranks it. Both semantic and hybrid.
        var (host, _) = await StartAsync(dimensions: 4);
        await using var _ = host;
        await Database.ExecuteAsync(host, """
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'article', 'docs', 'active', now(), '{"kind":"system","id":"seed"}' FROM generate_series(1, 2000) RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article',
                   jsonb_build_object('id', id::text, 'type', 'article', 'locale', 'en',
                       'sys', jsonb_build_object('title', 'Article ' || n),
                       'fields', jsonb_build_object('heading', 'Article ' || n, 'summary', 'Common words', 'publishedOn', '2027-01-01')),
                   'seed', now(), 'seed'
            FROM (SELECT id, row_number() OVER (ORDER BY id) AS n FROM e) rows;
            """);
        var old = (await Database.ScalarTextAsync(host, "SELECT entry_id::text FROM aronia.published_documents ORDER BY entry_id LIMIT 1"))!;
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,publishedOn}', '\"2020-01-01\"') WHERE entry_id = $1::uuid", Guid.Parse(old));
        var extension = (string)(await Database.ScalarTextAsync(host, "SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'"))!;
        await Database.ExecuteAsync(host, $"""
            SET search_path = aronia, {extension}, public;
            INSERT INTO vector_chunks (site_id, entry_id, locale, chunk, type, visibility, text_hash, embedding)
            SELECT 'docs', entry_id, 'en', 0, type, visibility, 'x'::bytea,
                   ARRAY[CASE WHEN entry_id = '{old}'::uuid THEN -1 ELSE 1 + random() * 0.01 END, random() * 0.01, random() * 0.01, random() * 0.01]::vector
            FROM published_documents;
            ANALYZE vector_chunks;
            ANALYZE published_documents;
            """);
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var types = schema.Types.Where(t => t.Key == "article").ToList();
        var fields = QueryEngine.SearchFields(schema);
        var embedding = new VectorQuery([1, 0, 0, 0], extension, 5);
        var narrow = QueryParser.ParseWhere(new JsonObject { ["publishedOn"] = new JsonObject { ["lt"] = "2021-01-01" } }, types);
        var broad = QueryParser.ParseWhere(new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2020-01-01" } }, types);

        async Task<(List<string> Ids, string Plan)> RunAsync(SearchMode mode, Predicate? where, SearchSql.VectorRanking ranking, bool execute = true)
        {
            var query = new SearchQuery(ReadSource.Published, "docs", "en", ["article"], "zz", ["public"], 10, fields)
            {
                Mode = mode,
                Vector = embedding,
                Where = where,
            };
            var (sql, parameters) = SearchSql.Compile(query, ranking);
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var setup = new NpgsqlCommand(
                "SET LOCAL search_path = aronia; " + SearchSql.VectorPrelude + "; SET LOCAL hnsw.max_scan_tuples = 100; SET LOCAL hnsw.ef_search = 20; SET LOCAL enable_sort = off;", connection, transaction))
            {
                await setup.ExecuteNonQueryAsync(Ct);
            }
            string plan;
            await using (var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, COSTS ON, TIMING OFF) " + sql, connection, transaction))
            {
                explain.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
                var lines = new List<string>();
                await using var reader = await explain.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    lines.Add(reader.GetString(0));
                }
                plan = string.Join("\n", lines);
            }
            var ids = new List<string>();
            if (execute)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    if (!reader.IsDBNull(0))
                    {
                        ids.Add(reader.GetGuid(0).ToString());
                    }
                }
            }
            return (ids, plan);
        }

        foreach (var mode in new[] { SearchMode.Semantic, SearchMode.Hybrid })
        {
            var (filtered, _) = await RunAsync(mode, narrow, SearchSql.VectorRanking.Exact);
            Assert.Equal([old], filtered);
            foreach (var where in new[] { narrow, broad, null })
            {
                var (_, plan) = await RunAsync(mode, where, SearchSql.VectorRanking.Approximate, execute: false);
                Assert.Contains("Index Scan using vector_chunks_embedding on vector_chunks", plan, StringComparison.Ordinal);
            }
        }

        // A preview stack's no-where vector scan keeps the HNSW index too: its replaced/taken-down keys are anti-joins on
        // the stack's drafts and a stored overlay (not the whole stack relation re-walked per chunk).
        foreach (var overlay in new[] { false, true })
        {
            var source = new StackSource([StackSource.SharedLayer])
            {
                Overlay = overlay ? StackOverlay.StoredAt(Guid.Parse("00000000-0000-0000-0000-000000000001")) : null,
            };
            var query = new SearchQuery(source, "docs", "en", ["article"], "zz", ["public"], 10, fields)
            {
                Mode = SearchMode.Semantic,
                Vector = embedding,
            };
            var (sql, parameters) = SearchSql.Compile(query, SearchSql.VectorRanking.Approximate);
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var setup = new NpgsqlCommand(
                "SET LOCAL search_path = aronia; " + SearchSql.VectorPrelude + ";", connection, transaction))
            {
                await setup.ExecuteNonQueryAsync(Ct);
            }
            var plan = new List<string>();
            await using (var explain = new NpgsqlCommand("EXPLAIN (COSTS ON) " + sql, connection, transaction))
            {
                explain.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
                await using var reader = await explain.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    plan.Add(reader.GetString(0));
                }
            }
            Assert.Contains("Index Scan using vector_chunks_embedding on vector_chunks", string.Join("\n", plan), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_full_HNSW_scan_never_runs_the_exact_statement_and_pages_hybrid_hits_once()
    {
        // Candidates=1 gives a 4-chunk limit: 12 matching chunks fill it, so the scan is full. Exact timeout 0 turns any
        // wrongly run exact statement into a warning and no-store. Pages past the single vector hit are full-text only;
        // every page must still know the scan was full, stay cacheable and page all 12 hits once.
        await using var host = await StartShortScanAsync(candidates: 1, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Query:ExactSearchTimeout"] = "00:00:00",
        });
        var expected = await SeedBikeArticlesAsync(host, 12);
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var url = "search?site=docs&type=article&locale=en&q=bike&mode=hybrid&limit=3" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = (await host.Query.GetJson(url)).Expect(HttpStatusCode.OK);
            Assert.True(page.Response.Headers.CacheControl!.Public, "a full scan's page is cacheable");
            Assert.Null(page.Json["meta"]!["warnings"]);
            seen.AddRange(Ids(page.Json));
            cursor = (string?)page.Json["next"];
        }
        while (cursor is not null);
        Assert.Equal(expected.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(seen.Count, seen.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Paging_a_short_scan_pages_every_hit_once()
    {
        // A small site has fewer matching chunks than the 800-chunk limit, so every page's scan is short and the exact
        // statement ranks every page; the cursor still reads each hit once.
        await using var host = await StartShortScanAsync(candidates: 200);
        var expected = await SeedBikeArticlesAsync(host, 12);
        foreach (var mode in new[] { "semantic", "hybrid" })
        {
            var seen = new List<string>();
            string? cursor = null;
            do
            {
                var url = $"search?site=docs&type=article&locale=en&q=bike&mode={mode}&limit=3&count=exact" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                var page = (await host.Query.GetJson(url)).Expect(HttpStatusCode.OK);
                Assert.True(page.Response.Headers.CacheControl!.Public);
                Assert.Null(page.Json["meta"]!["warnings"]);
                Assert.Equal(((long?)expected.Count, "ranked"), ((long?)page.Json["total"], (string?)page.Json["totalKind"]));
                seen.AddRange(Ids(page.Json));
                cursor = (string?)page.Json["next"];
            }
            while (cursor is not null);
            Assert.Equal(expected.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
            Assert.Equal(seen.Count, seen.Distinct(StringComparer.Ordinal).Count());
        }
    }

    [Fact]
    public async Task Vector_search_embeds_the_text_of_components_and_plain_objects()
    {
        var (host, _) = await StartAsync();
        await using var _ = host;
        var (root, _, _, _) = await SeedAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        // Nothing here says "flowers": only by meaning (garden, soil) does it match.
        var nested = await Entries.CreateAndPublishAsync(host, Entries.Article("nested", "Notes", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Short notes.",
            ["sections"] = new JsonArray(new JsonObject
            {
                ["key"] = "f", ["type"] = "faq",
                ["fields"] = new JsonObject
                {
                    ["items"] = new JsonArray(new JsonObject
                    {
                        ["key"] = "i", ["type"] = "faqItem",
                        ["fields"] = new JsonObject { ["question"] = "Soil for the garden.", ["answer"] = Paragraphs("Nothing else.") },
                    }),
                },
            }),
            ["social"] = new JsonObject { ["title"] = "Garden notes" },
        }));
        await IndexUntilAsync(host, async () =>
            await Database.ScalarAsync(host, "SELECT count(DISTINCT entry_id) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", nested) == 1
            && await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1::uuid", nested) == 1);

        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=flowers&type=article")).Expect(HttpStatusCode.OK).Json));
        Assert.Contains(nested, Ids((await host.Query.GetJson("search?site=docs&q=flowers&type=article&mode=semantic")).Expect(HttpStatusCode.OK).Json));
        Assert.Contains(nested, Ids((await host.Query.GetJson("search?site=docs&q=Garden+notes&type=article")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task A_vector_search_where_reads_the_previews_stack()
    {
        var (host, _) = await StartAsync();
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
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, car, changeset, new JsonObject { ["publishedOn"] = "2026-01-01" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);

        async Task<List<string>> FindAsync(string mode, string query, string where, bool preview) => Ids((await host.Query.GetJson(
            $"search?site=docs&type=article&q={query}&mode={mode}&{where}", preview ? PreviewTests.With(token) : null)).Expect(HttpStatusCode.OK).Json);

        // Published, both published documents match at least one side of the range; the nearest (car) comes first.
        static List<string> Set(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];
        const string published = "where[publishedOn][gte]=2027-01-01&where[publishedOn][lt]=2027-03-01";
        Assert.Equal(Set(bike, car), [.. (await FindAsync("semantic", "automobile", published, preview: false)).Order(StringComparer.Ordinal)]);
        var page = (await host.Query.GetJson($"search?site=docs&type=article&q=automobile&mode=semantic&limit=1&{published}")).Expect(HttpStatusCode.OK).Json;
        Assert.Single(page["items"]!.AsArray());
        var next = Uri.EscapeDataString((string)page["next"]!);
        (await host.Query.GetJson($"search?site=docs&type=article&q=automobile&mode=semantic&limit=1&{published}&cursor={next}")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"search?site=docs&type=article&q=automobile&mode=semantic&limit=1&where[publishedOn][gte]=2027-02-01&where[publishedOn][lt]=2027-03-01&cursor={next}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        // In the stack car is drafted with 2026: it has no vector, and its stack field decides the full-text side too.
        Assert.Equal([bike], await FindAsync("semantic", "automobile", published, preview: true));
        Assert.Equal([bike], await FindAsync("hybrid", "automobile", published, preview: true));
        Assert.Empty(await FindAsync("hybrid", "car", "where[publishedOn][lt]=2027-01-01", preview: false));
        Assert.Equal([car], await FindAsync("hybrid", "car", "where[publishedOn][lt]=2027-01-01", preview: true));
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
        await host.WaitForEventsAsync(Ct);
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
        // A change of the text rule's version (what chunks are made of) drops the chunks too, so they are embedded again by the new rule.
        await Database.ExecuteAsync(again, "UPDATE aronia.vector_meta SET text_version = 'old', built_at = now()");
        var (_, rebuiltText) = await store.EnsureAsync("concepts-v3", 8, Ct);
        Assert.True(rebuiltText);
        Assert.Equal(0, await store.CountAsync(Ct));
        Assert.False(await store.IsBuiltAsync(Ct));
    }

    [Fact]
    public async Task Hiding_a_field_that_holds_searchable_components_drops_the_chunks_before_the_vector_indexer_runs()
    {
        EditedModel.Use(_ => { });
        var provider = new ConceptEmbeddings();
        await using var old = await EditedModel.StartAsync(configure: cms =>
        {
            cms.AddVectorSearch(o =>
            {
                o.Model = "concepts-v1";
                o.Dimensions = 32;
                o.MaxRequestsPerMinute = 0;
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        }, server: await AroniaPostgres.GetVectorAsync());
        var (author, root) = await Entries.DocsRootAsync(old);
        var article = await Entries.CreateAndPublishAsync(old, Entries.Article("vector-sections", "Vector sections", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(new JsonObject
            {
                ["key"] = "f",
                ["type"] = "faq",
                ["fields"] = new JsonObject
                {
                    ["items"] = new JsonArray(new JsonObject
                    {
                        ["key"] = "i",
                        ["type"] = "faqItem",
                        ["fields"] = new JsonObject
                        {
                            ["question"] = "Cycling every day",
                            ["answer"] = new JsonObject { ["$markdown"] = "Bicycle rides." },
                        },
                    }),
                },
            }),
        }));
        await IndexUntilAsync(old, async () =>
            await Database.ScalarAsync(old, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", article) > 0
            && await Database.ScalarAsync(old, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1::uuid", article) > 0);
        Assert.Contains(article, Ids((await old.Query.GetJson("search?site=docs&q=bicycle&mode=semantic")).Expect(HttpStatusCode.OK).Json));
        Assert.Contains(article, Ids((await old.Query.GetJson("search?site=docs&q=cycling")).Expect(HttpStatusCode.OK).Json));

        EditedModel.Use(m => EditedModel.Field(m, "article", "sections")["visibility"] = new JsonArray("members"));
        await using var newer = await old.RestartAsync();
        // Before either indexer runs, the schema plan has dropped the search documents and the chunks: neither search finds it.
        Assert.Equal(0, await Database.ScalarAsync(newer, "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid", article));
        Assert.Equal(0, await Database.ScalarAsync(newer, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1::uuid", article));
        Assert.DoesNotContain(article, Ids((await newer.Query.GetJson("search?site=docs&q=bicycle&mode=semantic")).Expect(HttpStatusCode.OK).Json));
        Assert.DoesNotContain(article, Ids((await newer.Query.GetJson("search?site=docs&q=cycling")).Expect(HttpStatusCode.OK).Json));
        EditedModel.Use(_ => { });
    }

    [Fact]
    public void Chunks_follow_the_same_rules_as_full_text_and_stop_at_embedded_components()
    {
        var callout = new Query.SearchRuleSet("callout", [new Query.SearchRule("text", new Query.SearchField("text", "C", true), null)]);
        var rules = new Query.SearchRules(
            new Dictionary<string, Query.SearchRuleSet>(StringComparer.Ordinal)
            {
                ["article"] = new("article", [
                    new Query.SearchRule("body", new Query.SearchField("body", "C", true), new Query.SearchChild("body", Query.SearchChildKind.RichText, ["callout"])),
                ]),
            },
            new Dictionary<string, Query.SearchRuleSet>(StringComparer.Ordinal) { ["callout"] = callout });
        var document = new JsonObject
        {
            ["sys"] = new JsonObject { ["title"] = "Title" },
            ["fields"] = new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["type"] = "doc",
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Outer words." }) },
                        new JsonObject
                        {
                            ["type"] = "component",
                            ["attrs"] = new JsonObject
                            {
                                ["componentType"] = "callout",
                                ["fields"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Inner words." }) }) } },
                            },
                        }),
                },
            },
        };
        // The component's rich text is read only through its own searchable field, and in document order.
        Assert.Equal(["Title", "Outer words.", "Inner words."], DocumentParagraphs(document, "Title", rules, "article"));
        var withoutComponent = new Query.SearchRules(
            new Dictionary<string, Query.SearchRuleSet>(StringComparer.Ordinal)
            {
                ["article"] = new("article", [new Query.SearchRule("body", new Query.SearchField("body", "C", true), null)]),
            });
        Assert.Equal(["Title", "Outer words."], DocumentParagraphs(document, "Title", withoutComponent, "article"));
        Assert.Equal("2", DocumentText.Version);
    }

    private static async Task<AroniaTestHost> StartVersionedAsync(ConceptEmbeddings provider) => await AroniaTestHost.StartAsync<Versioned>(cms =>
    {
        cms.AddSite<MainSite>().AddSite<DocsSite>().AddVectorSearch(o =>
        {
            (o.Model, o.Dimensions, o.MaxRequestsPerMinute) = ("concepts-v1", 32, 0);
        });
        cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
    }, server: await AroniaPostgres.GetVectorAsync());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_data_is_never_sent_and_leaves_the_index_when_the_rule_starts_to_apply(bool upgraded)
    {
        var provider = new ConceptEmbeddings();
        await using var host = await StartVersionedAsync(provider);
        var (_, bikes, cars, cakes) = await SeedAsync(host);
        const string OfThem = "SELECT count(DISTINCT entry_id) FROM aronia.vector_chunks WHERE entry_id IN ($1::uuid, $2::uuid, $3::uuid)";
        Assert.Contains(provider.Sent, t => t.Contains("Picking a car", StringComparison.Ordinal));
        if (upgraded)
        {
            // An index from before it remembered whose text it holds.
            await Database.ExecuteAsync(host, "UPDATE aronia.vector_meta SET fields = NULL");
        }

        // The model marks the summary and the title as personal data while the provider is down: the chunks go all the same.
        await using var newer = await Versioned.StartAsync(host, "sha256:personal", m =>
        {
            Field(m, "article", "summary")["personalData"] = true;
            Field(m, "article", "heading")["personalData"] = true;
        });
        provider.Failing = true;
        provider.Sent.Clear();
        var indexer = newer.Services.GetRequiredService<VectorIndexer>();
        await Assert.ThrowsAsync<HttpRequestException>(() => indexer.RunAsync(Ct));
        Assert.Equal(0, await Database.ScalarAsync(newer, OfThem, bikes, cars, cakes));
        Assert.False(await newer.Services.GetRequiredService<VectorStore>().IsBuiltAsync(Ct));

        // Then the index is built again from the rest.
        provider.Failing = false;
        await IndexUntilAsync(newer, async () => await Database.ScalarAsync(newer, OfThem, bikes, cars, cakes) == 3);
        Assert.Equal(3, await Database.ScalarAsync(newer, OfThem, bikes, cars, cakes));
        Assert.Contains("Driving long distances with children.", provider.Sent);
        Assert.DoesNotContain(provider.Sent, t => t.Contains("Picking a car", StringComparison.Ordinal) || t.Contains("A family choice", StringComparison.Ordinal));
        Assert.Contains(cars, Ids((await newer.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK).Json));
        // Full text still has it.
        Assert.Equal([cars], Ids((await newer.Query.GetJson("search?site=docs&q=picking")).Expect(HttpStatusCode.OK).Json));

        // So it is for what is published afterwards, and nothing is built again without a reason.
        provider.Sent.Clear();
        (await Cs.PatchAsync(newer, cakes, null, new JsonObject { ["summary"] = "Sailing with Kari.", ["body"] = Paragraphs("Waves on the beach.") })).Expect(HttpStatusCode.OK);
        (await newer.Authoring.PostJson($"entries/{cakes}/publish")).Expect(HttpStatusCode.OK);
        await IndexUntilAsync(newer, () => Task.FromResult(!provider.Sent.IsEmpty));
        Assert.Equal(["Waves on the beach."], provider.Sent);

        // A chunk that a host on the previous version embeds meanwhile stays, until the statement the spec gives has the index built again
        // (docs/spec/10-platform.md#search).
        const string Late = "SELECT count(*) FROM aronia.vector_chunks WHERE text_hash = 'late'";
        await Database.ExecuteAsync(newer, $"UPDATE aronia.vector_chunks SET text_hash = 'late' WHERE entry_id = '{cars}'");
        await indexer.RunAsync(Ct);
        Assert.NotEqual(0, await Database.ScalarAsync(newer, Late));
        await Database.ExecuteAsync(newer, "UPDATE aronia.vector_meta SET fields = NULL, built_at = NULL WHERE id = 1");
        await IndexUntilAsync(newer, async () => await Database.ScalarAsync(newer, Late) == 0 && await newer.Services.GetRequiredService<VectorStore>().IsBuiltAsync(Ct));
        Assert.Equal((0, 3), (await Database.ScalarAsync(newer, Late), await Database.ScalarAsync(newer, OfThem, bikes, cars, cakes)));
    }

    [Fact]
    public async Task Text_in_a_component_leaves_the_index_when_its_field_starts_to_ask_for_a_permission()
    {
        var provider = new ConceptEmbeddings();
        await using var host = await StartVersionedAsync(provider);
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("nested-vector", "Nested vector", author, parent: root, extra: new JsonObject
        {
            ["sections"] = JsonNode.Parse("""[ { "key": "f", "type": "faq", "fields": { "items": [ { "key": "i", "type": "faqItem", "fields": { "question": "Cycling every day", "answer": { "$markdown": "Bicycle rides." } } } ] } } ]"""),
        }));
        const string OfIt = "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid";
        await IndexUntilAsync(host, async () => await Database.ScalarAsync(host, OfIt, article) > 0);
        Assert.Contains(provider.Sent, t => t.Contains("Cycling every day", StringComparison.Ordinal));

        await using var newer = await Versioned.StartAsync(host, "sha256:asks", m => Field(m, "faqItem", "question")["requiresPermission"] = "faq.edit");
        provider.Failing = true;
        provider.Sent.Clear();
        await Assert.ThrowsAsync<HttpRequestException>(() => newer.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct));
        Assert.Equal(0, await Database.ScalarAsync(newer, OfIt, article));

        provider.Failing = false;
        await IndexUntilAsync(newer, async () => await Database.ScalarAsync(newer, OfIt, article) > 0);
        Assert.Contains(provider.Sent, t => t.Contains("Bicycle rides.", StringComparison.Ordinal));
        Assert.DoesNotContain(provider.Sent, t => t.Contains("Cycling every day", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("feature")]
    [InlineData("sections")]
    public async Task Text_in_a_component_leaves_the_index_when_one_of_the_fields_that_hold_it_stops_giving_it(string holder)
    {
        var provider = new ConceptEmbeddings();
        await using var host = await StartVersionedAsync(provider);
        var (author, root) = await Entries.DocsRootAsync(host);
        var hero = JsonNode.Parse("""{ "key": "h", "type": "hero", "fields": { "headline": "Cycling every day" } }""")!;
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("held-vector", "Held vector", author, parent: root, extra: new JsonObject
        {
            [holder] = holder == "feature" ? hero : new JsonArray(hero),
        }));
        const string OfIt = "SELECT count(*) FROM aronia.vector_chunks WHERE entry_id = $1::uuid";
        await IndexUntilAsync(host, async () => await Database.ScalarAsync(host, OfIt, article) > 0);
        Assert.Contains(provider.Sent, t => t.Contains("Cycling every day", StringComparison.Ordinal));

        // The other field still holds heroes, so the hero's own field stays among those taken.
        await using var newer = await Versioned.StartAsync(host, "sha256:held", m =>
        {
            if (holder == "feature")
            {
                Field(m, "article", "feature")["requiresPermission"] = "article.feature";
            }
            else
            {
                Field(m, "article", "sections")["components"] = new JsonArray("faq");
            }
        });
        provider.Failing = true;
        provider.Sent.Clear();
        await Assert.ThrowsAsync<HttpRequestException>(() => newer.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct));
        Assert.Equal(0, await Database.ScalarAsync(newer, OfIt, article));

        provider.Failing = false;
        await IndexUntilAsync(newer, async () => await Database.ScalarAsync(newer, OfIt, article) > 0);
        Assert.DoesNotContain(provider.Sent, t => t.Contains("Cycling every day", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_index_with_no_personal_data_in_it_isnt_built_again_when_it_starts_to_remember_its_fields()
    {
        var (host, provider) = await StartAsync();
        await using var _ = host;
        await SeedAsync(host);
        var texts = provider.Texts;
        var store = host.Services.GetRequiredService<VectorStore>();
        var chunks = await store.CountAsync(Ct);
        await Database.ExecuteAsync(host, "UPDATE aronia.vector_meta SET fields = NULL, built_at = '2020-01-01'");
        await host.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct);
        Assert.Equal((texts, chunks), (provider.Texts, await store.CountAsync(Ct)));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.vector_meta WHERE fields IS NOT NULL AND built_at = '2020-01-01'"));
    }

    [Fact]
    public void A_component_in_rich_text_gives_a_provider_none_of_its_values()
    {
        // [Searchable] rich text is its blocks' text; a component's fields aren't in it, whatever they hold.
        var document = JsonNode.Parse("""
            {"fields":{"body":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Before"}]},
              {"type":"component","attrs":{"key":"c1","componentType":"contact","fields":{"email":"kari@example.com",
                "note":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Her note"}]}]}}}},
              {"type":"paragraph","content":[{"type":"text","text":"After"}]}]}}}
            """)!.AsObject();
        Assert.Equal(["Before", "After"], DocumentParagraphs(document, null, [new Query.SearchField("body", "C", true)]));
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
        var paragraphs = DocumentParagraphs(document, "Title", [new Query.SearchField("summary", "B", false), new Query.SearchField("body", "C", true)]);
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

    /// <summary>A typed semantic search filters on the chunks' own type, so the plan that renames a type key renames it there too.</summary>
    [Fact]
    public async Task A_renamed_types_entries_are_found_by_its_new_key_before_the_indexer_runs()
    {
        var (host, _) = await StartAsync();
        await using var running = host;
        var id = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Bicycle" } });
        async Task<string[]> FoundAsync() => [.. (await host.Query.GetJson("search?site=docs&type=tag&q=cycling&mode=semantic")).Expect(HttpStatusCode.OK)
            .Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];
        await IndexUntilAsync(host, async () => (await FoundAsync()).Length > 0);
        await SearchCandidateTests.PretendTagWasLabelAsync(host, "vector_chunks");

        await SchemaPlanTests.ApplyAsync(host);

        Assert.Equal([id], await FoundAsync());
    }

    private static IReadOnlyList<string> DocumentParagraphs(JsonObject document, string? title, SearchRules rules, string type)
    {
        using var parsed = JsonDocument.Parse(document.ToJsonString(), SearchSections.Stored);
        return DocumentText.Paragraphs(parsed.RootElement, title, rules, type);
    }

    private static IReadOnlyList<string> DocumentParagraphs(JsonObject document, string? title, IReadOnlyList<SearchField> fields)
    {
        using var parsed = JsonDocument.Parse(document.ToJsonString(), SearchSections.Stored);
        return DocumentText.Paragraphs(parsed.RootElement, title, fields);
    }
}
