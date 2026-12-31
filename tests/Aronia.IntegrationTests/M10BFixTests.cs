using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Media.NetVips;
using Aronia.Operations.Tokens;
using Aronia.Query;
using Aronia.RateLimits;
using Aronia.Search;
using Aronia.Search.Vector;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M10-A verification's fixes (made in M10-B): a token an API refuses counts against the network, never its user, and read and
/// preview tokens count as themselves; loopback is exempt by default in development only and never with forwarding
/// headers; a network prefix (IPv4 /24, IPv6 /48) is counted as a whole before its networks get keys; query embeddings
/// have their own budget per replica and a search policy, past which a vector search ranks by full text with a warning;
/// AVIF preset renders survive the cleanup, the sweep moves on from a cursor and requests' renders go first; the vector
/// index's first build runs under the consumer's claim; and a restricted reader's semantic search isn't starved by
/// documents it can't see.
/// </summary>
public sealed class M10BFixTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress Somewhere = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress Elsewhere = IPAddress.Parse("198.51.100.9");

    private static Task<AroniaTestHost> StartLimitedAsync(Dictionary<string, string?> limits)
    {
        var configuration = new Dictionary<string, string?> { ["Aronia:RateLimits:Enabled"] = "true" };
        foreach (var (key, value) in limits)
        {
            configuration["Aronia:RateLimits:" + key] = value;
        }
        return AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>(), configuration: configuration);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string? token = null, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new("Bearer", token);
        }
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        return await client.SendAsync(request, Ct);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Rate limits
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_token_an_API_refuses_counts_against_the_network_and_never_spends_its_users_quota()
    {
        await using var host = await StartLimitedAsync(new()
        {
            ["Authoring:PerActor"] = "3", ["Authoring:PerNetwork"] = "2", ["Query:PerActor"] = "2", ["Query:PerNetwork"] = "50",
        });
        var personal = (await host.ExecuteAsync(new CreateToken { Name = "Mine", Scopes = ["admin"] })).Secret;
        var preview = (await host.ExecuteAsync(new CreatePreviewToken { Site = "main", Shared = true })).Secret;
        var another = (await host.ExecuteAsync(new CreatePreviewToken { Site = "main", Shared = true })).Secret;

        // A shared preview token sent to the Authoring API: refused there, so counted against the network it comes from.
        host.RemoteAddress = Somewhere;
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(host.Authoring, "meta", preview)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(host.Authoring, "meta", preview)).StatusCode);
        var blocked = await GetAsync(host.Authoring, "meta", preview);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.StartsWith("\"authoring.network\"", blocked.Headers.GetValues("RateLimit-Policy").Single(), StringComparison.Ordinal);

        // The user who made it still has every request of their own, from another network.
        host.RemoteAddress = Elsewhere;
        var first = await GetAsync(host.Authoring, "meta", personal);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.StartsWith("\"authoring.actor\";r=2;", first.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);

        // On the Query API, a preview token counts as itself (shared by design), never as the user who made it.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", preview)).StatusCode);
        var second = await GetAsync(host.Query, "entries?site=main", preview);
        Assert.Equal("\"query.actor\";q=2;w=60", second.Headers.GetValues("RateLimit-Policy").Single());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main", preview)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", another)).StatusCode);
        // A personal token on the Query API is refused there: the network's count, not the user's.
        var refused = await GetAsync(host.Query, "entries?site=main", personal);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.StartsWith("\"query.network\"", refused.Headers.GetValues("RateLimit-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Authoring, "meta", personal)).StatusCode);
    }

    [Fact]
    public void Loopback_is_exempt_by_default_in_development_only_and_never_with_forwarding_headers()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        // enabledByDefault is true outside development.
        var production = new RateLimiter(new RateLimitOptions(), clock, enabledByDefault: true);
        Assert.False(production.ExemptLoopback);
        Assert.False(production.IsExempt(IPAddress.Loopback));
        Assert.False(production.IsExempt(IPAddress.IPv6Loopback));
        var development = new RateLimiter(new RateLimitOptions(), clock, enabledByDefault: false);
        Assert.True(development.IsExempt(IPAddress.Loopback));
        Assert.False(development.IsExempt(IPAddress.Loopback, forwarded: true));
        var configured = new RateLimiter(new RateLimitOptions { ExemptLoopback = true }, clock, enabledByDefault: true);
        Assert.True(configured.IsExempt(IPAddress.Loopback));
        Assert.False(configured.IsExempt(IPAddress.Loopback, forwarded: true));
        // Exempt networks stay exempt.
        var networks = new RateLimiter(new RateLimitOptions { ExemptNetworks = ["10.0.0.0/8"] }, clock, enabledByDefault: true);
        Assert.True(networks.IsExempt(IPAddress.Parse("10.2.3.4"), forwarded: true));

        // The first refused anonymous Query API reader: once only.
        Assert.True(production.ShouldWarnAnonymousRefusal());
        Assert.False(production.ShouldWarnAnonymousRefusal());
    }

    [Fact]
    public async Task A_proxy_on_the_same_machine_doesnt_switch_the_limits_off()
    {
        // In development loopback is exempt by default; a request carrying X-Forwarded-For that nothing consumed is not.
        await using var host = await StartLimitedAsync(new() { ["Query:PerNetwork"] = "2" });
        host.RemoteAddress = IPAddress.Loopback;
        var plain = await GetAsync(host.Query, "entries?site=main");
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.False(plain.Headers.Contains("RateLimit"));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main", forwardedFor: "203.0.113.50")).StatusCode);
        var counted = await GetAsync(host.Query, "entries?site=main", forwardedFor: "198.51.100.60");
        Assert.Equal(HttpStatusCode.OK, counted.StatusCode);
        Assert.StartsWith("\"query.network\";r=0;", counted.Headers.GetValues("RateLimit").Single(), StringComparison.Ordinal);
        // Every client behind it is the proxy's network (one count) until UseForwardedHeaders applies the header.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(host.Query, "entries?site=main", forwardedFor: "192.0.2.70")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(host.Query, "entries?site=main")).StatusCode);
    }

    [Fact]
    public void A_network_prefix_is_counted_as_a_whole_before_its_networks_get_keys()
    {
        Assert.Equal("2001:db8:1::/48", ClientNetwork.PrefixOf(IPAddress.Parse("2001:db8:1:2:3:4:5:6")));
        Assert.Equal("203.0.113.0/24", ClientNetwork.PrefixOf(IPAddress.Parse("203.0.113.7")));
        Assert.Equal("203.0.113.0/24", ClientNetwork.PrefixOf(IPAddress.Parse("::ffff:203.0.113.200")));

        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(AroniaTestHost.DefaultStart);
        var limiter = new RateLimiter(new RateLimitOptions { PrefixFactor = 2, Query = new() { PerNetwork = 2 } }, clock, enabledByDefault: true);
        RateLimitKey[] Keys(string address)
        {
            var ip = IPAddress.Parse(address);
            return [RateLimitKey.Network(ClientNetwork.Of(ip)), RateLimitKey.Prefix(ClientNetwork.PrefixOf(ip))];
        }
        // One /48: its /64s share the prefix's 2 × 2 requests.
        for (var i = 0; i < 4; i++)
        {
            var allowed = limiter.TryAcquire(RateLimitPolicies.Query, Keys($"2001:db8:1:{i}::1"));
            Assert.True(allowed.Allowed);
            Assert.Equal(["query.network", "query.prefix"], allowed.Limits.Select(l => l.Name));
        }
        var refused = limiter.TryAcquire(RateLimitPolicies.Query, Keys("2001:db8:1:99::1"));
        Assert.False(refused.Allowed);
        Assert.Equal("query.prefix", refused.Limits.Single().Name);
        // The refused network got no key of its own: a party with many addresses can't fill the table.
        Assert.Equal(4, limiter.Size(RateLimitPolicies.Query, RateLimitKind.Network).Keys);
        // Another prefix is counted apart.
        Assert.True(limiter.TryAcquire(RateLimitPolicies.Query, Keys("2001:db8:2::1")).Allowed);
        // An explicit prefix limit wins over the factor.
        var explicitLimit = new RateLimiter(new RateLimitOptions { Query = new() { PerNetwork = 100, PerPrefix = 1 } }, clock, enabledByDefault: true);
        Assert.True(explicitLimit.TryAcquire(RateLimitPolicies.Query, Keys("192.0.2.1")).Allowed);
        Assert.False(explicitLimit.TryAcquire(RateLimitPolicies.Query, Keys("192.0.2.2")).Allowed);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Vector search
    // -----------------------------------------------------------------------------------------------------------------

    private static async Task<(AroniaTestHost Host, ConceptEmbeddings Provider)> StartVectorAsync(Action<VectorSearchOptions>? configure = null,
        Dictionary<string, string?>? configuration = null)
    {
        var provider = new ConceptEmbeddings();
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddVectorSearch(o =>
            {
                o.Model = "concepts-v1";
                o.Dimensions = 32;
                o.ChunkOverlap = 20;
                o.MaxRequestsPerMinute = 0;
                configure?.Invoke(o);
            });
            cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(provider);
        }, configuration: configuration, server: await AroniaPostgres.GetVectorAsync());
        return (host, provider);
    }

    private static List<string> Ids(JsonNode json) => [.. json["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    private static async Task<(string Bikes, string Cars, string Cakes, string Root)> SeedAsync(AroniaTestHost host, bool index = true)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Welcome", author));
        var bikes = await Entries.CreateAndPublishAsync(host, Entries.Article("commute", "Getting to work", author, parent: root,
            extra: new JsonObject { ["summary"] = "Why we pedal: a bicycle beats traffic." }));
        var cars = await Entries.CreateAndPublishAsync(host, Entries.Article("family", "A family choice", author, parent: root,
            extra: new JsonObject { ["summary"] = "Picking a car for five." }));
        var cakes = await Entries.CreateAndPublishAsync(host, Entries.Article("weekend", "Weekend treats", author, parent: root,
            extra: new JsonObject { ["summary"] = "Baking with the kids." }));
        if (index)
        {
            await host.WaitForEventsAsync(Ct);
            await host.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct);
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        }
        return (bikes, cars, cakes, root);
    }

    private static void AssertFellBack(Reply reply, bool expected)
    {
        Assert.Equal(expected, reply.Response.Headers.Contains("Aronia-Search-Fallback"));
        var warnings = reply.Json["meta"]?["warnings"]?.AsArray().Select(w => (string?)w!["code"]).ToList() ?? [];
        Assert.Equal(expected, warnings.Contains(SearchFallbackWarning.Code));
        if (expected)
        {
            Assert.True(reply.Response.Headers.CacheControl!.NoStore);
        }
    }

    [Fact]
    public async Task Query_embeddings_have_their_own_budget_and_past_it_a_search_ranks_by_full_text_with_a_warning()
    {
        var (host, provider) = await StartVectorAsync(o => o.MaxQueryEmbeddingsPerMinute = 2);
        await using var _ = host;
        var (bikes, cars, cakes, _) = await SeedAsync(host);
        var indexed = provider.Texts;

        var automobile = (await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK);
        AssertFellBack(automobile, false);
        Assert.Equal(cars, Ids(automobile.Json)[0]);
        AssertFellBack((await host.Query.GetJson("search?site=docs&q=bicycle&mode=hybrid")).Expect(HttpStatusCode.OK), false);
        Assert.Equal(indexed + 2, provider.Texts);

        // The minute's two provider calls are spent: a new query ranks by full text (found by its words), uncached, with a warning.
        var baking = (await host.Query.GetJson("search?site=docs&q=baking&mode=semantic")).Expect(HttpStatusCode.OK);
        AssertFellBack(baking, true);
        Assert.Equal([cakes], Ids(baking.Json));
        Assert.Equal(indexed + 2, provider.Texts);

        // An offset page that falls back ranks by full text at that offset, says so, and its count is full text's:
        // its next cursor goes on in full text and names the count exactly.
        var fallbackQuery = Uri.EscapeDataString("picking or baking or bicycle");
        var fallbackOffset = (await host.Query.GetJson($"search?site=docs&q={fallbackQuery}&mode=semantic&limit=1&offset=1&count=exact")).Expect(HttpStatusCode.OK);
        AssertFellBack(fallbackOffset, true);
        Assert.Equal((3L, "exact"), ((long?)fallbackOffset.Json["total"], (string?)fallbackOffset.Json["totalKind"]));
        var fallbackNext = (string)fallbackOffset.Json["next"]!;
        var fallbackSecond = (await host.Query.GetJson($"search?site=docs&q={fallbackQuery}&mode=semantic&limit=1&cursor={Uri.EscapeDataString(fallbackNext)}&count=exact")).Expect(HttpStatusCode.OK);
        AssertFellBack(fallbackSecond, true);
        Assert.Equal((3L, "exact"), ((long?)fallbackSecond.Json["total"], (string?)fallbackSecond.Json["totalKind"]));
        Assert.Null(fallbackSecond.Json["next"]);
        Assert.Equal(indexed + 2, provider.Texts);
        var either = Uri.EscapeDataString("picking or baking");
        var firstPage = (await host.Query.GetJson($"search?site=docs&q={either}&mode=semantic&limit=1")).Expect(HttpStatusCode.OK);
        AssertFellBack(firstPage, true);
        var next = (string)firstPage.Json["next"]!;
        // GraphQL says so in its extensions, and a batch's sub-query in its meta.
        var graphql = (await host.Query.GetJson("graphql?query=" + Uri.EscapeDataString("{ search(site: \"docs\", q: \"pastry\", mode: SEMANTIC) { nodes { id } } }")))
            .Expect(HttpStatusCode.OK);
        Assert.Contains(SearchFallbackWarning.Code, graphql.Json["extensions"]!["warnings"]!.AsArray().Select(w => (string?)w!["code"]));
        Assert.True(graphql.Response.Headers.CacheControl!.NoStore);
        var batch = (await host.Query.PostJson("batch", new JsonObject { ["s"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "oven", ["mode"] = "semantic" } } }))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(SearchFallbackWarning.Code, (string?)batch.Json["s"]!["meta"]!["warnings"]![0]!["code"]);

        // A query this replica embedded already costs nothing: it still ranks by meaning.
        AssertFellBack((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK), false);
        // A minute later the budget has room again.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        // The next page of a search that fell back goes on in full text (its cursor says so), spending nothing.
        var texts = provider.Texts;
        var secondPage = (await host.Query.GetJson($"search?site=docs&q={either}&mode=semantic&limit=1&cursor={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK);
        AssertFellBack(secondPage, true);
        Assert.Equal(new[] { cars, cakes }.Order(StringComparer.Ordinal), Ids(firstPage.Json).Concat(Ids(secondPage.Json)).Order(StringComparer.Ordinal));
        Assert.Equal(texts, provider.Texts);
        var later = (await host.Query.GetJson("search?site=docs&q=chocolate&mode=semantic")).Expect(HttpStatusCode.OK);
        AssertFellBack(later, false);
        Assert.Equal(cakes, Ids(later.Json)[0]);
        Assert.NotEmpty(bikes);
    }

    [Fact]
    public async Task The_search_policy_counts_new_query_embeddings_per_network_and_the_cache_forgets_the_least_recently_used()
    {
        var (host, provider) = await StartVectorAsync(o => o.QueryCacheSize = 2, new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true", ["Aronia:RateLimits:Search:PerNetwork"] = "1",
        });
        await using var _ = host;
        await SeedAsync(host);
        host.RemoteAddress = Somewhere;
        AssertFellBack((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK), false);
        // A second new query from this network within the window: full text.
        AssertFellBack((await host.Query.GetJson("search?site=docs&q=bicycle&mode=semantic")).Expect(HttpStatusCode.OK), true);
        // A query the replica has cached isn't counted.
        AssertFellBack((await host.Query.GetJson("search?site=docs&q=automobile&mode=semantic")).Expect(HttpStatusCode.OK), false);
        // Another network has its own count.
        host.RemoteAddress = Elsewhere;
        AssertFellBack((await host.Query.GetJson("search?site=docs&q=bicycle&mode=semantic")).Expect(HttpStatusCode.OK), false);

        // The cache keeps the most recently used (2 here): touching automobile keeps it when a third arrives.
        var embedder = host.Services.GetRequiredService<IQueryEmbedder>();
        Assert.True(embedder.TryGetCached("automobile", out var _));
        Assert.NotNull(await embedder.EmbedQueryAsync("chocolate", Ct));
        Assert.True(embedder.TryGetCached("automobile", out var _));
        Assert.False(embedder.TryGetCached("bicycle", out var _));
        Assert.True(provider.Texts > 0);
    }

    [Fact]
    public async Task The_first_build_waits_for_the_consumers_claim()
    {
        var (host, _) = await StartVectorAsync();
        await using var _ = host;
        await SeedAsync(host, index: false);
        await host.WaitForEventsAsync(Ct);
        var indexer = host.Services.GetRequiredService<VectorIndexer>();
        var store = host.Services.GetRequiredService<VectorStore>();
        await store.EnsureAsync("concepts-v1", 32, Ct);
        await Database.ExecuteAsync(host, "UPDATE aronia.vector_meta SET built_at = NULL");
        Assert.False(await store.IsBuiltAsync(Ct));
        // Another worker holds the consumer: this one neither builds nor indexes.
        await using (var held = await host.Services.GetRequiredService<IStorage>().EventLog.ClaimAsync(VectorIndexer.Consumer, 1, Ct))
        {
            Assert.NotNull(held);
            Assert.Equal(0, await indexer.RunAsync(Ct));
            Assert.False(await store.IsBuiltAsync(Ct));
            Assert.Equal(0, await store.CountAsync(Ct));
        }
        await indexer.RunAsync(Ct);
        Assert.True(await store.IsBuiltAsync(Ct));
        Assert.True(await store.CountAsync(Ct) > 0);
    }

    [Fact]
    public async Task A_restricted_readers_semantic_search_isnt_starved_by_documents_it_cant_see()
    {
        var (host, _) = await StartVectorAsync(o => o.Candidates = 1);
        await using var _ = host;
        var (_, cars, _, root) = await SeedAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var visible = await Entries.CreateAndPublishAsync(host, Entries.Article("second", "Another family choice", author, parent: root,
            extra: new JsonObject { ["summary"] = "A car, a vehicle and some driving." }));
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct);
        // The nearest document is members-only (as published and as indexed): the anonymous reader gets the next one.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", cars);
        await Database.ExecuteAsync(host, "UPDATE aronia.vector_chunks SET visibility = 'members' WHERE entry_id = $1::uuid", cars);
        await Database.ExecuteAsync(host, "UPDATE aronia.vector_chunks SET embedding = (SELECT embedding FROM aronia.vector_chunks WHERE entry_id = $1::uuid LIMIT 1) WHERE entry_id = $2::uuid",
            visible, cars);
        Assert.Equal([visible], Ids((await host.Query.GetJson("search?site=docs&q=car&mode=semantic")).Expect(HttpStatusCode.OK).Json));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // AVIF
    // -----------------------------------------------------------------------------------------------------------------

    private Task<AroniaTestHost> StartMediaAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips(),
            configuration: configuration);

    private static async Task<(string Asset, string Sha)> PublishedImageAsync(AroniaTestHost host, byte[] bytes)
    {
        var upload = (await MediaTests.UploadAsync(host, bytes, "lake.jpg", "image/jpeg")).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        });
        return (asset, sha);
    }

    private static async Task<JsonNode> RunJobAsync(AroniaTestHost host, string job)
    {
        var run = (await host.Authoring.PostJson($"jobs/{job}/run")).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        return (await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["result"]!;
    }

    [Fact]
    public async Task Preset_renders_survive_the_cleanup_and_the_sweep_moves_on_from_a_cursor()
    {
        await using var host = await StartMediaAsync(new Dictionary<string, string?> { ["Aronia:Media:PresetSweepImages"] = "1" });
        // The scheduler registers its jobs (a job keeps state only once registered), as the worker's loop does first.
        await host.Services.GetRequiredService<JobScheduler>().QueueDueAsync(Ct);
        var a = await PublishedImageAsync(host, MediaTests.Jpeg(300, 200));
        var b = await PublishedImageAsync(host, MediaTests.Jpeg(310, 210));
        // The sweep goes by entry id (ids made in one millisecond of the fake clock aren't in creation order).
        var ((first, firstSha), (_, secondSha)) = string.CompareOrdinal(a.Asset, b.Asset) < 0 ? (a, b) : (b, a);

        // One image a run: the first, then the second, then round again with nothing left to do.
        Assert.Equal(4, (int)(await RunJobAsync(host, "transforms.avif"))["queued"]!);
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE blob_sha256 = $1 AND pregenerated", firstSha));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE blob_sha256 = $1", secondSha));
        Assert.Equal(first, await Database.ScalarTextAsync(host, "SELECT state ->> 'after' FROM aronia.jobs WHERE name = 'transforms.avif'"));
        Assert.Equal(4, (int)(await RunJobAsync(host, "transforms.avif"))["queued"]!);
        Assert.Equal(4, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE blob_sha256 = $1 AND pregenerated", secondSha));
        Assert.Equal(0, (int)(await RunJobAsync(host, "transforms.avif"))["queued"]!);

        // A render someone asked for, then 31 days of nobody asking: the cleanup removes it and keeps the preset's.
        var webp = await host.Query.GetAsync(new Uri($"/api/query/v1/assets/{first}/lake.jpg?v={firstSha[..12]}&w=256", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, webp.StatusCode);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE blob_sha256 = $1 AND NOT pregenerated", firstSha));
        host.Clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, (int)(await RunJobAsync(host, "transforms.cleanup"))["transforms"]!);
        Assert.Equal(8, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE pregenerated"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.transform_cache WHERE NOT pregenerated"));
        // The sweep finds them all still there: nothing to render again.
        Assert.Equal(0, (int)(await RunJobAsync(host, "transforms.avif"))["queued"]!);
    }

    [Fact]
    public async Task Renders_a_request_queued_go_before_the_preset_backlog()
    {
        await using var host = await StartMediaAsync();
        var (_, sha) = await PublishedImageAsync(host, MediaTests.Jpeg(300, 200));
        var request = new JsonObject { ["w"] = 64, ["h"] = null, ["fit"] = "cover", ["fmt"] = "avif", ["q"] = 50, ["fp"] = null, ["up"] = false };
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var start = host.Clock.GetUtcNow();
            Assert.True(await session.Platform.EnqueueTransformAsync(new QueuedTransformRow(sha, "preset-old", "w=64&p=1", request, start.AddMinutes(-10), 0) { Preset = true }, 100, Ct));
            Assert.True(await session.Platform.EnqueueTransformAsync(new QueuedTransformRow(sha, "requested", "w=64&p=2", request, start, 0), 100, Ct));
            // A request for a render the sweep queued already moves it up.
            Assert.True(await session.Platform.EnqueueTransformAsync(new QueuedTransformRow(sha, "preset-new", "w=64&p=3", request, start.AddMinutes(-5), 0) { Preset = true }, 100, Ct));
            Assert.True(await session.Platform.EnqueueTransformAsync(new QueuedTransformRow(sha, "preset-new", "w=64&p=3", request, start, 0), 100, Ct));
            // The sweep's own cap leaves room for requests.
            Assert.False(await session.Platform.EnqueueTransformAsync(new QueuedTransformRow(sha, "preset-full", "w=64&p=4", request, start, 0) { Preset = true }, 3, Ct));
            await session.CommitAsync(Ct);
        }
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var order = (await session.Platform.ClaimQueuedTransformsAsync(10, Ct)).Select(q => q.ParamsHash).ToList();
            Assert.Equal(["preset-new", "requested", "preset-old"], order);
        }
    }
}
