using System.Diagnostics;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a moved mount pays to find that no page below it gets the URL of a page below another anchor (#311, docs/perf/v1.md): the mount
/// has 100 000 stories, and there is no other anchor, a small or an equally large category, or a thousand of them at or below its new path.
/// Runs only with ARONIA_PERF=1; the same moves with a few hundred pages always run, for the answers.
/// </summary>
public sealed class AnchorCollisionBenchmark(ITestOutputHelper output)
{
    private static int Pages => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var n) && n > 0 ? n : 100_000;

    [Fact]
    public async Task A_large_mount_moves()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the anchor collision benchmark (docs/perf/v1.md).");
        await MoveAsync(Pages, 1000);
    }

    [Fact]
    public Task Anchors_with_hundreds_of_pages_are_compared_from_either_side() => MoveAsync(1500, 20);

    private async Task MoveAsync(int pages, int categories)
    {
        EditedModel.Use(m =>
        {
            SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray("ref:category:slug", "slug");
            SchemaPlanTests.Type(m, "story")["route"]!["tokens"] = new JsonArray("mount:settings:newsPage", "slug");
        });
        await using var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var settings = await Routes.SettingsAsync(host, news);
        await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        await CategoryAsync("small", pages / 1000 + 70, "small");
        for (var i = 0; i < categories; i++)
        {
            await CategoryAsync($"category-{i}", 5, "many");
        }
        // The large ones last: a write costs more with them there.
        await CategoryAsync("large", pages, "large");
        await SeedAsync(host, $"FROM {{0}}routes m WHERE m.kind = 'mount'", "'story-' || n || '/x'", pages);

        foreach (var (what, slug) in new[] { ("to a free path", "free"), ("on to another", "free-2"), ("to a small category's path", "small"), ("to a large category's path", "large"), ("back", "news") })
        {
            await TimeAsync(what, news, "slug", slug);
        }
        await TimeAsync($"above {categories + 2} categories", settings, "newsPage", root);
        await TimeAsync("back below the home page", settings, "newsPage", news);
        // A category comes to the mount's path, and goes.
        var category = await Database.ScalarTextAsync(host, "SELECT entry_id::text FROM aronia.routes WHERE kind = 'anchor' AND path = '/small'");
        await TimeAsync("and a small category comes to its path", category!, "slug", "news", "en");
        await TimeAsync("and leaves", category!, "slug", "small", "en");

        // One page of each at one URL is found, from the smaller side and from either of two large ones, at one path and below.
        foreach (var (slug, rest) in new[] { ("small", "small-7/x"), ("large", $"large-{pages - 1}/x") })
        {
            await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = $1 WHERE path = 'story-9/x'", rest);
            await RefusedAsync(news, "slug", "news", slug, $"/{slug}/{rest}");
            await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = $1 WHERE path = $2", $"{slug}/{rest}", rest.Replace(slug, "nowhere", StringComparison.Ordinal));
            await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = 'story-9/x' WHERE path = $1 AND entry_id IN (SELECT id FROM aronia.entries WHERE type = 'story')", rest);
            await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = $1 WHERE path = 'story-9/x'", $"{slug}/{rest}");
            await RefusedAsync(settings, "newsPage", news, root, $"/{slug}/{rest}");
            await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = 'story-9/x' WHERE path = $1", $"{slug}/{rest}");
        }

        async Task CategoryAsync(string slug, int products, string rest)
        {
            var id = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } });
            await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "first", ["name"] = slug, ["category"] = id } });
            await SeedAsync(host, $"FROM {{0}}routes m WHERE m.kind = 'anchor' AND m.path = '/{slug}'", $"'{rest}-' || n || '/x'", products);
        }

        async Task TimeAsync(string what, string entry, string field, string value, string? locale = null)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            (await Cs.PatchAsync(host, entry, null, new JsonObject { [field] = value }, locale)).Expect(System.Net.HttpStatusCode.OK);
            await AnalyzeAsync();
            var started = Stopwatch.GetTimestamp();
            await Routes.PublishAsync(host, entry);
            output.WriteLine($"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, a mount with {pages} pages, {what}: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
        }

        // The draft of a move derives a path for every page below it, and a delete among them planned without knowing can take minutes on Postgres.
        async Task AnalyzeAsync()
        {
            if (!SqliteTestStorage.Selected)
            {
                await Database.ExecuteAsync(host, "ANALYZE aronia.draft_routes");
            }
        }

        async Task RefusedAsync(string entry, string field, string was, string value, string path)
        {
            (await Cs.PatchAsync(host, entry, null, new JsonObject { [field] = value })).Expect(System.Net.HttpStatusCode.OK);
            await AnalyzeAsync();
            var problem = (await host.Authoring.PostJson($"entries/{entry}/publish")).Problem(System.Net.HttpStatusCode.Conflict, "conflict", "routeTaken");
            Assert.Equal(path, (string?)problem["path"]);
            (await Cs.PatchAsync(host, entry, null, new JsonObject { [field] = was })).Expect(System.Net.HttpStatusCode.OK);
        }
    }

    /// <summary>Entries with a route below an anchor only, straight into the tables, of the anchor's type.</summary>
    private static async Task SeedAsync(AroniaTestHost host, string anchor, string path, int count)
    {
        await using var connection = await TestDb.OpenAsync(host);
        var q = connection.IsSqlite ? "" : "aronia.";
        var numbers = connection.IsSqlite ? $"(WITH RECURSIVE g (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < {count}) SELECT n FROM g)" : $"generate_series(1, {count})";
        var from = string.Format(System.Globalization.CultureInfo.InvariantCulture, anchor, q);
        var sql = $"CREATE TEMP TABLE seed AS SELECT s.n AS n, uuidv7() AS id FROM {numbers} AS s{(connection.IsSqlite ? "" : "(n)")}; " +
            $"INSERT INTO {q}entries (id, type, site_id, lifecycle, created_at, created_by, revision) " +
            $"SELECT seed.id, CASE WHEN m.kind = 'mount' THEN 'story' ELSE 'product' END, 'main', 'active', m.created_at, (SELECT created_by FROM {q}entries LIMIT 1), 1 {from.Replace("routes m", "routes m CROSS JOIN seed", StringComparison.Ordinal)}; " +
            $"INSERT INTO {q}routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, anchor_entry_id, created_at) " +
            $"SELECT 'main', 'en', {path}, seed.id, 'canonical', m.id, m.anchor_key, m.anchor_entry_id, m.created_at {from.Replace("routes m", "routes m CROSS JOIN seed", StringComparison.Ordinal)}; DROP TABLE seed;" +
            (connection.IsSqlite || count < 1000 ? "" : "ANALYZE aronia.routes; ANALYZE aronia.entries;");
        await using var command = connection.Command(connection.Of(sql, sql));
        command.CommandTimeout = 600;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
