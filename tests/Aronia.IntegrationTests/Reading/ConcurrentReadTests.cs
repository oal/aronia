using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Media;
using Aronia.Operations.Entries;
using Aronia.Postgres;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Statistics;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests.Reading;

/// <summary>Reads that don't wait for each other: in one round trip inside a read, and at once on a <see cref="SiteReader"/> (docs/spec/07-frontend.md#reading).</summary>
public sealed class ConcurrentReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<AroniaTestHost> StartAsync()
    {
        var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari Nordmann", "Writes."));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        for (var i = 0; i < 4; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.Article($"page-{i}", $"Page {i}", author, parent: root));
        }
        return host;
    }

    /// <summary>What a page and its layout read: the page, then two lists, a tree and an entry at once.</summary>
    private static async Task<(string Answer, IReadOnlyList<string> Tags)> PageAsync(SiteReaders readers, int page, bool atOnce)
    {
        var site = await readers.OpenAsync(new ReadRequest { Site = "docs", Locale = "en" }, cancellationToken: Ct);
        var resolved = Assert.IsType<ResolvedPage>(await site.ResolveAsync($"/en/page-{page}", Ct));
        var reads = new Func<Task<JsonNode>>[]
        {
            async () => new JsonArray([.. (await site.Query<Article>().OrderBy("title").Take(3).ToListAsync(Ct)).Select(a => a.Document.DeepClone())]),
            async () => new JsonArray([.. (await site.TreeAsync(cancellationToken: Ct)).Items.Select(t => (JsonNode)$"{t.Title} {t.Url}")]),
            async () => (await site.EntryAsync<Article>(resolved.Page.Id, cancellationToken: Ct))!.Document.DeepClone(),
            async () => new JsonArray([.. (await site.Query<Article>().OrderByDescending("title").Take(2).ToListAsync(Ct)).Select(a => a.Document.DeepClone())]),
        };
        var answers = new List<JsonNode>();
        if (atOnce)
        {
            answers.AddRange(await Task.WhenAll(reads.Select(r => r())));
        }
        else
        {
            foreach (var read in reads)
            {
                answers.Add(await read());
            }
        }
        var crumbs = string.Join(">", resolved.Breadcrumbs.Select(b => $"{b.Title} {b.Url}"));
        return (resolved.Page.Document.ToJsonString() + crumbs + new JsonArray([.. answers]).ToJsonString(), site.CacheTags);
    }

    /// <summary>The host's reads on the smallest budget there is: one connection for all of them. (On SQLite, as the host has them.)</summary>
    private static (SiteReaders Readers, PostgresStorage? Small) OnOneConnection(AroniaTestHost host)
    {
        if (SqliteTestStorage.Selected)
        {
            return (host.Services.GetRequiredService<SiteReaders>(), null);
        }
        Assert.Equal((2, 1), PostgresStorageOptions.ConnectionSplit(3));
        var small = new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString, MaxConnections = 3 });
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        var overlays = ActivatorUtilities.CreateInstance<StackOverlayBuilder>(host.Services, (IStorage)small);
        var engine = new QueryEngine(small, registry, host.Services.GetRequiredService<QueryOptions>(), overlays, host.Services.GetService<IAssetUrls>());
        return (new SiteReaders(engine, registry, host.Services.GetRequiredService<ReadScopes>(), TimeProvider.System), small);
    }

    /// <summary>
    /// The overlay reads all it needs on the connection it has (#420): pages above and below a renamed one that both layers change,
    /// and those below the mount that moves with it.
    /// </summary>
    [Fact]
    public async Task Many_previews_of_overlapping_layers_get_their_answers_on_one_connection()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.PageAsync(host, "about", news);
        await Routes.SettingsAsync(host, news);
        await Entries.CreateAndPublishAsync(host, Routes.Story("tale"));
        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        (await Routes.SlugAsync(host, news, "blog", lower)).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, news, upper, new JsonObject { ["summary"] = "From upper" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, lower, upper);
        async Task<string> PreviewAsync(SiteReaders from)
        {
            var answers = new List<string>();
            foreach (var path in new[] { "/blog", "/blog/about", "/blog/2027/tale" })
            {
                // Each with a reader of its own, so an overlay of its own.
                var site = await from.OpenAsync(new ReadRequest { Site = "main", PreviewToken = token }, cancellationToken: Ct);
                var page = Assert.IsType<ResolvedPage>(await site.ResolveAsync(path, Ct));
                answers.Add(page.Page.Document.ToJsonString() + string.Join(">", page.Breadcrumbs.Select(b => $"{b.Title} {b.Url}")));
            }
            return string.Join('\n', answers);
        }

        var expected = await PreviewAsync(host.Services.GetRequiredService<SiteReaders>());
        Assert.Contains("From upper", expected, StringComparison.Ordinal);
        var (readers, small) = OnOneConnection(host);
        try
        {
            Assert.Equal(expected, await PreviewAsync(readers));
            var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(() => PreviewAsync(readers), Ct))).WaitAsync(TimeSpan.FromMinutes(2), Ct);
            Assert.All(answers, a => Assert.Equal(expected, a));
        }
        finally
        {
            await (small?.DisposeAsync() ?? ValueTask.CompletedTask);
        }
    }

    /// <summary>
    /// The mount's settings are read while an entry is merged. When that read runs out of time, the preview says so: it isn't an entry
    /// that can't be merged, and on Postgres the overlay's transaction is over.
    /// </summary>
    [Fact]
    public async Task An_overlay_whose_read_runs_out_of_time_is_a_query_timeout()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Query:StatementTimeout"] = "00:00:00.500" });
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var settings = await Routes.SettingsAsync(host, news);
        var tale = await Entries.CreateAndPublishAsync(host, Routes.Story("tale"));
        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        foreach (var (layer, slug) in new[] { (lower, "blog"), (upper, "journal") })
        {
            (await Routes.SlugAsync(host, news, slug, layer)).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, tale, layer, new JsonObject { ["heading"] = "From " + slug })).Expect(HttpStatusCode.OK);
        }
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, lower, upper);
        Task<Reply> PreviewAsync() => host.Query.GetJson("sites/main/resolve?path=/journal/2027/tale", PreviewTests.With(token));
        Assert.Equal("From journal", (string?)(await PreviewAsync()).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);

        // The settings' document alone never comes; every other one is read as before.
        await Database.ExecuteAsync(host, TestDb.Either($"""
            CREATE FUNCTION aronia.test_slow(id uuid) RETURNS boolean LANGUAGE plpgsql STABLE COST 1000000
                AS $$ BEGIN IF id = '{settings}' THEN PERFORM pg_sleep(30); END IF; RETURN true; END $$;
            ALTER TABLE aronia.published_documents RENAME TO real_documents;
            CREATE VIEW aronia.published_documents AS SELECT * FROM aronia.real_documents WHERE aronia.test_slow(entry_id);
            """, $"""
            ALTER TABLE published_documents RENAME TO real_documents;
            CREATE VIEW published_documents AS SELECT * FROM real_documents WHERE CASE WHEN entry_id = '{settings}'
                THEN (WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n) ELSE 1 END;
            """));
        (await PreviewAsync()).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "queryTimeout");
        // A read that needs no overlay still has its answer.
        (await host.Query.GetJson("sites/main/resolve?path=/news")).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("query.cursor")]
    [InlineData("authoring.cursor")]
    [InlineData("statistics.cursor")]
    public async Task Operations_that_have_every_connection_of_theirs_can_still_read_a_key(string key)
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddStatistics());
        var (_, small) = OnOneConnection(host);
        await using var _ = small;
        var storage = small ?? host.Services.GetRequiredService<IStorage>();
        await using var first = await storage.BeginAsync(Ct);
        await using var second = await storage.BeginAsync(Ct);
        // Made at startup: only making one takes an operations connection.
        Assert.Equal(32, (await storage.Query.GetSystemKeyAsync(key, Ct)).Length);
    }

    [Fact]
    public async Task Many_readers_on_one_connection_all_get_the_answers_one_gets()
    {
        await using var host = await StartAsync();
        var (readers, small) = OnOneConnection(host);
        try
        {
            var expected = new List<(string Answer, IReadOnlyList<string> Tags)>();
            for (var i = 0; i < 4; i++)
            {
                expected.Add(await PageAsync(readers, i, atOnce: false));
            }
            // A read that held the connection while it waited for another would end in the pool's timeout.
            var answers = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => PageAsync(readers, i % 4, atOnce: true), Ct))).WaitAsync(TimeSpan.FromMinutes(2), Ct);
            for (var i = 0; i < answers.Length; i++)
            {
                Assert.Equal(expected[i % 4].Answer, answers[i].Answer);
                // In the order the reads were started, whichever ended first.
                Assert.Equal(expected[i % 4].Tags, answers[i].Tags);
            }
        }
        finally
        {
            await (small?.DisposeAsync() ?? ValueTask.CompletedTask);
        }
    }

    [Fact]
    public async Task A_page_takes_three_round_trips_and_a_path_without_one_two()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; SQLite has none.");
        await using var host = await StartAsync();
        var site = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "docs", Locale = "en" }, cancellationToken: Ct);
        // Until the lookups are kept: preparing them takes a round trip once per connection, and none after that.
        for (var i = 0; i < 3; i++)
        {
            Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/page-0", Ct));
            Assert.IsType<ResolvedNothing>(await site.ResolveAsync("/en/nothing", Ct));
        }
        // The first list reads the key cursors are signed with.
        await site.Query<Article>().ToListAsync(Ct);

        // Its route; the document with its URLs; what it references with its breadcrumbs.
        Assert.Equal(3, await DerivedDraftRouteTests.RoundTripsAsync(host, () => site.ResolveAsync("/en/page-1", Ct)));
        // A list, and what its entries reference with their URLs.
        Assert.Equal(2, await DerivedDraftRouteTests.RoundTripsAsync(host, () => site.Query<Article>().ToListAsync(Ct)));
        // No page: its path among the canonical routes; among the fallback routes and redirects, as one.
        Assert.Equal(2, await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
            await host.Services.GetRequiredService<IStorage>().Query.FindRouteAsync("docs", "en", "/en/nothing-here", DateTimeOffset.UtcNow, Ct)));
    }

    [Fact]
    public async Task When_one_of_the_reads_made_together_fails_the_others_have_ended_and_nothing_is_left_unobserved()
    {
        await using var host = await StartAsync();
        var marker = "test-" + Guid.NewGuid();
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.ToString().Contains(marker, StringComparison.Ordinal))
            {
                unobserved.Enqueue(e.Exception);
            }
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        PostgresStorage? small = SqliteTestStorage.Selected ? null
            : new PostgresStorage(new PostgresStorageOptions { ConnectionString = host.ConnectionString, MaxConnections = 3 });
        var store = (small ?? host.Services.GetRequiredService<IStorage>()).Query;
        try
        {
            Task<RouteMatch?> Route(IQueryStore s, string path, CancellationToken ct) => s.FindRouteAsync("docs", "en", path, DateTimeOffset.UtcNow, ct).AsTask();
            for (var i = 0; i < 5; i++)
            {
                var running = 0;
                async Task Counted(Func<Task> read)
                {
                    Interlocked.Increment(ref running);
                    try
                    {
                        await read();
                    }
                    finally
                    {
                        Interlocked.Decrement(ref running);
                    }
                }

                // One that throws before it asks anything.
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.TogetherAsync(
                    [s => Counted(() => Route(s, "/en/page-0", Ct)), _ => throw new InvalidOperationException(marker), s => Counted(() => Route(s, "/en/page-1", Ct))], Ct));
                Assert.Equal(marker, thrown.Message);
                Assert.Equal(0, running);

                if (small is not null)
                {
                    // A statement Postgres refuses fails the ones beside it too.
                    await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await store.TogetherAsync(
                        [s => Counted(() => Route(s, "/en/page-0", Ct)), s => Counted(() => Route(s, "/en/\0" + marker, Ct)), s => Counted(() => Route(s, "/en/page-1", Ct))], Ct));
                    Assert.Equal(0, running);
                }

                using var stopped = new CancellationTokenSource();
                await stopped.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.TogetherAsync(
                    [s => Counted(() => Route(s, "/en/page-0", stopped.Token)), s => Counted(() => Route(s, "/en/page-1", stopped.Token))], stopped.Token));
                Assert.Equal(0, running);
            }

            // The only connection is free again, and a miss (whose later statements each read makes by itself) needs no second one.
            RouteMatch? found = null, missed = null;
            await store.TogetherAsync([async s => missed = await Route(s, "/en/nothing", Ct), async s => found = await Route(s, "/en/page-0", Ct)], Ct);
            Assert.Null(missed);
            Assert.Equal("/en/page-0", found!.Route.Path);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            await (small?.DisposeAsync() ?? ValueTask.CompletedTask);
        }
    }

    [Fact]
    public async Task A_cancelled_read_does_not_take_the_overlay_of_the_requests_other_reads_with_it()
    {
        var cache = new QueryCache();
        var stack = new StackSource([Guid.NewGuid(), Guid.NewGuid()]);
        var overlay = StackOverlay.StoredAt(Guid.NewGuid());
        using var stopped = new CancellationTokenSource();
        var building = new TaskCompletionSource<StackOverlay>();
        var first = cache.OverlayAsync("docs", stack, () => new(building.Task), stopped.Token).AsTask();
        var second = cache.OverlayAsync("docs", stack, () => new(overlay), Ct).AsTask();
        Assert.False(second.IsCompleted);

        await stopped.CancelAsync();
        building.SetCanceled(stopped.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Same(overlay, await second);
    }
}
