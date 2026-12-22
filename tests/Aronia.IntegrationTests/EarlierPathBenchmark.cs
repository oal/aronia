using System.Diagnostics;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Publishing pages that leave their paths below a mount that has moved (#201, docs/perf/v1.md): 200 stories renamed in one
/// changeset while the mount holds 100 000 other routes, and the same while a section of the tree moves in the changeset too,
/// so that the transaction has written as many redirects before. Runs only with ARONIA_PERF=1.
/// </summary>
public sealed class EarlierPathBenchmark(ITestOutputHelper output)
{
    private const int Stories = 200;

    private static int Others => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var n) && n > 0 ? n : 100_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Many_pages_leave_their_paths_below_a_large_mount(bool withSection)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the earlier-path benchmark (docs/perf/v1.md).");
        Assert.SkipWhen(withSection && SqliteTestStorage.Selected,
            "On SQLite a section's move costs quadratic time in its pages before this is reached, and its planner reads no statistics that could be stale.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var section = await Routes.PageAsync(host, "section", root);
        await Routes.SettingsAsync(host, news);
        var stories = new List<string>();
        for (var i = 0; i < Stories; i++)
        {
            stories.Add(await Entries.CreateAndPublishAsync(host, Routes.Story($"story-{i}")));
        }
        foreach (var slug in new[] { "stories", "archive" })
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            (await Routes.SlugAsync(host, news, slug)).Expect(System.Net.HttpStatusCode.OK);
            await Routes.PublishAsync(host, news);
        }
        await SeedAsync(host, withSection ? section : null);

        for (var run = 1; run <= 3; run++)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = $"Renames {run}" });
            foreach (var (story, i) in stories.Select((s, i) => (s, i)))
            {
                await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(story), Changeset = changeset.Id, Set = new JsonObject { ["slug"] = $"run-{run}-{i}" } });
            }
            if (withSection)
            {
                await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(section), Changeset = changeset.Id, Set = new JsonObject { ["slug"] = $"section-{run}" } });
            }
            var started = Stopwatch.GetTimestamp();
            await host.ExecuteAsync(new PublishChangeset { Changeset = changeset.Id });
            output.WriteLine($"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {Stories} stories{(withSection ? $" and a section of {Others} pages" : $", {Others} others mounted")}, run {run}: " +
                $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
        }
        // Each story's first path below each of the mount's two earlier ones.
        Assert.Equal(2 * Stories, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND (path LIKE '/news/%' OR path LIKE '/stories/%')"));
    }

    /// <summary>
    /// A category that comes to the path a mount left, with 100 000 pages still below the mount (#278): each gets a redirect of its own.
    /// Then the category moves on, and the mount returns, which clears them.
    /// </summary>
    [Fact]
    public async Task A_prefix_comes_to_the_path_a_large_mount_left()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the earlier-path benchmark (docs/perf/v1.md).");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var products = await Routes.PageAsync(host, "products", root);
        var news = await Routes.PageAsync(host, "news", products);
        await Routes.SettingsAsync(host, news);
        await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var category = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "vans", ["slug"] = "vans" } });
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "other-1", ["name"] = "Van", ["category"] = category },
        });
        await SeedAsync(host, null);
        foreach (var (what, entry, slug, locale) in new[]
        {
            ("the mount leaves", news, "stories", null), ("a category comes to its old path", category, "news", "en"),
            ("the category moves on", category, "trucks", "en"), ("the mount returns", news, "news", null),
        })
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            (await Cs.PatchAsync(host, entry, null, new JsonObject { ["slug"] = slug }, locale)).Expect(System.Net.HttpStatusCode.OK);
            var started = Stopwatch.GetTimestamp();
            await Routes.PublishAsync(host, entry);
            output.WriteLine($"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {Others} pages below the mount, {what}: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
            if (slug == "news" && entry == category)
            {
                // The story, and every other page but the one whose URL the category's product has now.
                Assert.Equal(Others, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND path LIKE '/products/news/%'"));
            }
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND path LIKE '/products/news/%'"));
    }

    /// <summary>Entries with routes only, straight into the tables: below the mount, or as pages below a section of the tree.</summary>
    private static async Task SeedAsync(AroniaTestHost host, string? section)
    {
        await using var connection = await TestDb.OpenAsync(host);
        var numbers = connection.Of($"generate_series(1, {Others}) AS s(n)", $"(WITH RECURSIVE g (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < {Others}) SELECT n FROM g) AS s");
        var q = connection.IsSqlite ? "" : "aronia.";
        var (temp, now) = connection.IsSqlite ? ("CREATE TEMP TABLE", "(SELECT max(created_at) FROM routes)") : ("CREATE TEMP TABLE", "(SELECT max(created_at) FROM aronia.routes)");
        var like = section is null ? "story" : "landingPage";
        var sql = $"{temp} seed AS SELECT s.n AS n, uuidv7() AS id FROM {numbers}; " +
            $"INSERT INTO {q}entries (id, type, site_id, lifecycle, created_at, created_by, revision) " +
            $"SELECT id, '{like}', 'main', 'active', {now}, (SELECT created_by FROM {q}entries LIMIT 1), 1 FROM seed; " +
            (section is null
                ? $"INSERT INTO {q}routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, created_at) " +
                  $"SELECT 'main', 'en', 'other-' || n, seed.id, 'canonical', m.id, m.anchor_key, {now} FROM seed, {q}routes m WHERE m.kind = 'mount' AND m.site_id = 'main' AND m.locale = 'en'; "
                : $"INSERT INTO {q}placements (entry_id, parent_id, sort_key, site_id, tree_path) " +
                  $"SELECT id, '{section}', 'b' || (100000000 + n) || '1', 'main', (SELECT tree_path FROM {q}placements WHERE entry_id = '{section}') || '/' || id FROM seed; " +
                  $"INSERT INTO {q}routes (site_id, locale, path, entry_id, kind, created_at) SELECT 'main', 'en', '/section/p-' || n, id, 'canonical', {now} FROM seed; ") +
            (connection.IsSqlite ? "" : "ANALYZE aronia.routes; ANALYZE aronia.entries; ANALYZE aronia.placements;");
        await using var command = connection.Command(connection.Of(sql, sql));
        command.CommandTimeout = 600;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
