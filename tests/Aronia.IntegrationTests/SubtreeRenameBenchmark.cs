using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Moving a page or a mount with many pages below it (#279, docs/perf/v1.md), by the number of pages, which the time should follow
/// in proportion, without and with a changeset approved, whose approval the move may stale. Runs only with ARONIA_PERF=1.
/// </summary>
public sealed class SubtreeRenameBenchmark(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1_000, false)]
    [InlineData(4_000, false)]
    [InlineData(16_000, false)]
    [InlineData(1_000, true)]
    [InlineData(4_000, true)]
    [InlineData(16_000, true)]
    public async Task Many_pages_below_what_moves(int pages, bool approved)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the subtree rename benchmark (docs/perf/v1.md).");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var below = await Routes.PageAsync(host, "below", section);
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var told = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        await SeedAsync(host, below, pages, tree: true);
        await SeedAsync(host, told, pages, tree: false);
        await ApproveAsync(host, root, approved);

        foreach (var (what, entry, slug) in new[]
        {
            ("the page is renamed", section, "renamed"), ("the page is renamed again", section, "again"), ("the page gets its first name back", section, "section"),
            ("the mount is renamed", news, "stories"), ("the mount gets its first name back", news, "news"),
        })
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            (await Routes.SlugAsync(host, entry, slug)).Expect(System.Net.HttpStatusCode.OK);
            await MeasureAsync(pages, approved, what, () => Routes.PublishAsync(host, entry));
        }

        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Rename" });
        await MeasureAsync(pages, approved, "the page is renamed in a changeset",
            () => host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(section), Changeset = changeset.Id, Set = new JsonObject { ["slug"] = "drafted" } }));
        await MeasureAsync(pages, approved, "the changeset is published", () => host.ExecuteAsync(new PublishChangeset { Changeset = changeset.Id }));

        Assert.Equal(pages + 1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND path LIKE '/drafted/%'"));
        Assert.Equal(pages + 1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND path LIKE '/section/%'"));
        Assert.Equal(pages + 2, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents d JOIN aronia.routes r ON r.entry_id = d.entry_id AND r.locale = d.locale AND r.kind = 'canonical' " +
            "WHERE r.path LIKE '/drafted%' AND d.doc->'sys'->>'url' = r.path"));
    }

    /// <summary>What other publishes pay for a section with many pages that is scheduled to move (#327).</summary>
    [Theory]
    [InlineData(100_000, false)]
    [InlineData(100_000, true)]
    public async Task Many_pages_below_what_is_scheduled_to_move(int pages, bool scheduled)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the subtree rename benchmark (docs/perf/v1.md).");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var below = await Routes.PageAsync(host, "below", section);
        var other = await Routes.PageAsync(host, "other", root);
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var told = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        await SeedAsync(host, below, pages, tree: true);
        await SeedAsync(host, told, 1_000, tree: false);
        if (scheduled)
        {
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Move" });
            await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(section), Changeset = changeset.Id, Set = new JsonObject { ["slug"] = "moved" } });
            await AnalyzeAsync();
            await MeasureAsync(pages, false, "its move is scheduled", () => host.ExecuteAsync(new ScheduleChangeset { Changeset = changeset.Id, PublishAt = host.Clock.GetUtcNow().AddDays(1) }));
        }
        await AnalyzeAsync();
        for (var round = 1; round <= 3; round++)
        {
            await PublishAsync("another page is edited", other, new JsonObject { ["heading"] = $"Edited {round}" });
            await PublishAsync("another page is renamed", other, new JsonObject { ["slug"] = $"other-{round}" });
            await PublishAsync("a mount with 1 000 pages is renamed", news, new JsonObject { ["slug"] = $"news-{round}" });
        }

        async Task PublishAsync(string what, string entry, JsonObject set)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(entry), Set = set });
            await AnalyzeAsync();
            long asked = 0;
            await MeasureAsync(pages, false, $"{(scheduled ? "scheduled to move" : "nothing scheduled")}, {what}", async () =>
            {
                if (SqliteTestStorage.Selected)
                {
                    await Routes.PublishAsync(host, entry);
                    return;
                }
                asked = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Routes.PublishAsync(host, entry));
            });
            output.WriteLine($"  {asked} round trips");
        }

        Task AnalyzeAsync() => SqliteTestStorage.Selected ? Task.CompletedTask : Database.ExecuteAsync(host, "ANALYZE");
    }

    /// <summary>What another page's publish pays for changesets scheduled one after another (#327): one with many pages before those that rename a section each.</summary>
    [Theory]
    [InlineData("a changeset with 1 000 stories", 1_000, 0)]
    [InlineData("a changeset with 1 000 pages", 1_000, 0)]
    [InlineData("nothing", 0, 40)]
    public async Task Many_changesets_scheduled_after(string what, int pages, int below)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the subtree rename benchmark (docs/perf/v1.md).");
        const int Later = 50;
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var sections = new List<string>();
        for (var n = 0; n < Later; n++)
        {
            sections.Add(await Routes.PageAsync(host, $"section-{n}", root));
            for (var i = 0; i < below; i++)
            {
                await Routes.PageAsync(host, $"page-{i}", sections[n]);
            }
        }
        if (pages > 0)
        {
            await ScheduleAsync(1, async changeset =>
            {
                for (var i = 0; i < pages; i++)
                {
                    await Entries.CreateAsync(host, (what.EndsWith("stories", StringComparison.Ordinal) ? Routes.Story($"new-{i}") : Entries.LandingPage($"new-{i}", "New", "main", news)).With("changeset", changeset.ToString()));
                }
            });
        }
        for (var n = 0; n < Later; n++)
        {
            await ScheduleAsync(2 + n, changeset => host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(sections[n]), Changeset = changeset, Set = new JsonObject { ["slug"] = $"moved-{n}" } }));
        }
        var unrelated = await Entries.CreateAsync(host, Entries.LandingPage("unrelated", "Unrelated", "main", root));
        if (!SqliteTestStorage.Selected)
        {
            await Database.ExecuteAsync(host, "ANALYZE");
        }
        for (var round = 1; round <= 3; round++)
        {
            long asked = 0;
            Func<Task> publish = async () => (await host.Authoring.PostJson($"entries/{unrelated}/publish?dryRun=true")).Expect(System.Net.HttpStatusCode.OK);
            await MeasureAsync(pages, false, $"{Later} sections with {below} pages scheduled to be renamed after {what}, another page's publish (dry run)", async () =>
            {
                if (SqliteTestStorage.Selected)
                {
                    await publish();
                    return;
                }
                asked = await DerivedDraftRouteTests.RoundTripsAsync(host, publish);
            });
            output.WriteLine($"  {asked} round trips");
        }

        async Task ScheduleAsync(int hours, Func<Guid, Task> change)
        {
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Later" });
            await change(changeset.Id);
            await host.ExecuteAsync(new ScheduleChangeset { Changeset = changeset.Id, PublishAt = host.Clock.GetUtcNow().AddHours(hours) });
        }
    }

    /// <summary>The pages have drafts of their own, in the shared draft and in a changeset, which are projected again when something above them moves.</summary>
    [Theory]
    [InlineData(1_000, false)]
    [InlineData(4_000, false)]
    [InlineData(1_000, true)]
    [InlineData(4_000, true)]
    public async Task Many_drafted_pages_below_what_moves(int pages, bool approved)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the subtree rename benchmark (docs/perf/v1.md).");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Drafts" });
        for (var i = 0; i < pages; i++)
        {
            foreach (var id in new[] { await Routes.PageAsync(host, $"page-{i}", section), await Entries.CreateAndPublishAsync(host, Routes.Story($"story-{i}")) })
            {
                await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(id), Set = new JsonObject { ["heading"] = "Later" } });
                await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(id), Changeset = changeset.Id, Set = new JsonObject { ["heading"] = "Later" } });
            }
        }
        await ApproveAsync(host, root, approved);
        if (!SqliteTestStorage.Selected)
        {
            await Database.ExecuteAsync(host, "ANALYZE");
        }
        foreach (var (what, entry) in new[] { ("the page", section), ("the mount", news) })
        {
            await MeasureAsync(pages, approved, $"{what} above drafted ones is renamed in their changeset",
                () => host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(entry), Changeset = changeset.Id, Set = new JsonObject { ["slug"] = "there" + entry[^4..] } }));
            (await Routes.SlugAsync(host, entry, "here" + entry[^4..])).Expect(System.Net.HttpStatusCode.OK);
            await MeasureAsync(pages, approved, $"{what} above drafted ones is renamed", () => Routes.PublishAsync(host, entry));
        }
    }

    /// <summary>
    /// The planner's numbers for the draft routes are from when there were none, as they are until autovacuum comes by after a move is
    /// drafted (#324), and some of the pages are drafted.
    /// </summary>
    [Theory]
    [InlineData(100_000, 0)]
    [InlineData(100_000, 1_000)]
    public async Task Many_pages_below_a_mount_that_moves_with_statistics_from_before(int pages, int drafted)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the subtree rename benchmark (docs/perf/v1.md).");
        await using var host = await Routes.StartAsync();
        var news = await Routes.PageAsync(host, "news", await Routes.PageAsync(host, "home"));
        await Routes.SettingsAsync(host, news);
        var told = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        for (var i = 0; i < drafted; i++)
        {
            var id = await Entries.CreateAndPublishAsync(host, Routes.Story($"story-{i}"));
            await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(id), Set = new JsonObject { ["heading"] = "Later" } });
        }
        if (!SqliteTestStorage.Selected)
        {
            await Database.ExecuteAsync(host, "ALTER TABLE aronia.draft_routes SET (autovacuum_enabled = off)");
            await Database.ExecuteAsync(host, "DELETE FROM aronia.draft_routes");
            await Database.ExecuteAsync(host, "VACUUM ANALYZE aronia.draft_routes");
        }
        await SeedAsync(host, told, pages, tree: false);

        for (var round = 1; round <= 3; round++)
        {
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Rename" });
            foreach (var (what, layer, slug) in new[] { ("drafted", (Guid?)null, "a"), ("drafted in a changeset", changeset.Id, "b"), ("drafted again", null, "c") })
            {
                await MeasureAsync(pages, false, $"{drafted} of them drafted, the mount's name is {what}",
                    () => host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(news), Changeset = layer, Set = new JsonObject { ["slug"] = $"{slug}-{round}" } }));
            }
            await MeasureAsync(pages, false, $"{drafted} of them drafted, the mount is published", () => Routes.PublishAsync(host, news));
        }
    }

    /// <summary>
    /// The planner's numbers are from before the pages, as they are until autovacuum comes by after a seed, an import or a sync, and one changeset
    /// is approved: publishing the mount asks whether it can stale it (#337). What is approved is another page, or all the pages below the mount.
    /// </summary>
    [Theory]
    [InlineData(10_000, true, false)]
    [InlineData(10_000, false, false)]
    [InlineData(10_000, true, true)]
    [InlineData(10_000, false, true)]
    [InlineData(40_000, true, false)]
    [InlineData(40_000, true, true)]
    public async Task Many_pages_below_a_mount_with_a_changeset_approved(int pages, bool before, bool held)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the subtree rename benchmark (docs/perf/v1.md).");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var told = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var below = await Routes.PageAsync(host, "below", section);
        await ApproveAsync(host, root, true);
        if (!SqliteTestStorage.Selected)
        {
            foreach (var table in (string[])["entries", "routes", "placements", "changes"])
            {
                await Database.ExecuteAsync(host, $"ALTER TABLE aronia.{table} SET (autovacuum_enabled = off)");
                await Database.ExecuteAsync(host, $"VACUUM ANALYZE aronia.{table}");
            }
        }
        await SeedAsync(host, told, pages, tree: false, analyze: !before);
        await SeedAsync(host, below, 2 * pages, tree: true, analyze: !before);
        if (held)
        {
            var q = SqliteTestStorage.Selected ? "" : "aronia.";
            await using var connection = await TestDb.OpenAsync(host);
            await using var command = connection.Command($"INSERT INTO {q}changes (changeset_id, entry_id, kind, payload, created_at, created_by) " +
                $"SELECT c.id, e.id, 'unpublish', '{{}}', c.created_at, c.owner FROM {q}changesets c, {q}entries e WHERE c.state = 'approved' AND e.type = 'story'" +
                (before || SqliteTestStorage.Selected ? "" : "; ANALYZE aronia.changes"));
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var what = $"{(before ? "statistics from before, " : "")}{(held ? "they are approved" : "another page is approved")}";
        foreach (var (asked, id) in new[] { ("the mount", news), ("a page", told) })
        {
            await MeasureAsync(pages, true, $"{what}, asked for {asked}", async () =>
            {
                await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(TestContext.Current.CancellationToken);
                await session.Content.GetApprovedChangesetIdsAffectedByEntriesAsync([Guid.Parse(id)], TestContext.Current.CancellationToken);
            });
        }
        (await Routes.SlugAsync(host, news, "stories")).Expect(System.Net.HttpStatusCode.OK);
        await MeasureAsync(pages, true, $"{what}, the mount is published", () => Routes.PublishAsync(host, news));
    }

    /// <summary>Publishing an edit of each of many pages of one parent (#319), where every page keeps its place among the others.</summary>
    [Theory]
    [InlineData(1_000)]
    [InlineData(4_000)]
    [InlineData(8_000)]
    public async Task Many_pages_of_one_parent_edited_in_a_changeset(int pages)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to run the subtree rename benchmark (docs/perf/v1.md).");
        await using var host = await Routes.StartAsync();
        var section = await Routes.PageAsync(host, "section", await Routes.PageAsync(host, "home"));
        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Edits" });
        for (var i = 0; i < pages; i++)
        {
            var id = await Routes.PageAsync(host, $"page-{i}", section);
            await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(id), Changeset = changeset.Id, Set = new JsonObject { ["heading"] = "Later" } });
        }
        if (!SqliteTestStorage.Selected)
        {
            await Database.ExecuteAsync(host, "ANALYZE");
        }
        await MeasureAsync(pages, false, "the changeset that edits them is published", () => host.ExecuteAsync(new PublishChangeset { Changeset = changeset.Id }));
    }

    /// <summary>An approved changeset that has nothing to do with what moves.</summary>
    private static async Task ApproveAsync(AroniaTestHost host, string root, bool approved)
    {
        if (approved)
        {
            var alone = await Routes.PageAsync(host, "alone", root);
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Approved" });
            await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(alone), Changeset = changeset.Id, Set = new JsonObject { ["heading"] = "Approved" } });
            await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = 'approved' WHERE id = $1", changeset.Id);
        }
    }

    private async Task MeasureAsync(int pages, bool approved, string what, Func<Task> run)
    {
        var started = Stopwatch.GetTimestamp();
        await run();
        output.WriteLine($"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {pages} pages, {(approved ? "one changeset approved" : "none approved")}, {what}: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
    }

    /// <summary>Copies of a published page straight into the tables, with what a publish reads and writes of a page it moves: beside it in the tree, or below its mount.</summary>
    private static async Task SeedAsync(AroniaTestHost host, string page, int pages, bool tree, bool analyze = true)
    {
        await using var connection = await TestDb.OpenAsync(host);
        var q = connection.IsSqlite ? "" : "aronia.";
        var numbers = connection.IsSqlite
            ? $"(WITH RECURSIVE g (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < {pages}) SELECT n FROM g) AS s"
            : $"generate_series(1, {pages}) AS s(n)";
        var url = tree ? "'/section/p-' || n" : "'/news/p-' || n";
        var doc = connection.IsSqlite ? $"json_set(d.doc, '$.sys.id', s.id, '$.sys.url', {url})"
            : $"jsonb_set(jsonb_set(d.doc, '{{sys,id}}', to_jsonb(s.id::text)), '{{sys,url}}', to_jsonb({url}))";
        var sql = $"CREATE TEMP TABLE seed AS SELECT s.n AS n, uuidv7() AS id FROM {numbers}; " +
            $"INSERT INTO {q}entries (id, type, site_id, lifecycle, created_at, created_by, revision) " +
            $"SELECT s.id, e.type, e.site_id, 'active', e.created_at, e.created_by, 1 FROM seed s, {q}entries e WHERE e.id = '{page}'; " +
            (tree
                ? $"INSERT INTO {q}placements (entry_id, parent_id, sort_key, site_id, tree_path) " +
                  $"SELECT s.id, p.parent_id, 'b' || (100000000 + n) || '1', p.site_id, (SELECT t.tree_path FROM {q}placements t WHERE t.entry_id = p.parent_id) || '/' || s.id " +
                  $"FROM seed s, {q}placements p WHERE p.entry_id = '{page}'; "
                : "") +
            $"INSERT INTO {q}routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, created_at) " +
            $"SELECT r.site_id, r.locale, {(tree ? url : "'p-' || n")}, s.id, r.kind, r.anchor_route_id, r.anchor_key, r.created_at FROM seed s, {q}routes r WHERE r.entry_id = '{page}' AND r.kind = 'canonical'; " +
            $"INSERT INTO {q}published_documents (site_id, entry_id, locale, type, schema_hash, doc, etag, published_at, visibility, parent_id, sort_key) " +
            $"SELECT d.site_id, s.id, d.locale, d.type, d.schema_hash, {doc}, d.etag, d.published_at, d.visibility, d.parent_id, {(tree ? "'b' || (100000000 + n) || '1'" : "d.sort_key")} " +
            $"FROM seed s, {q}published_documents d WHERE d.entry_id = '{page}'; DROP TABLE seed; " +
            (connection.IsSqlite ? "DELETE FROM deferred_checks;" : !analyze ? "" : "ANALYZE aronia.routes; ANALYZE aronia.entries; ANALYZE aronia.placements; ANALYZE aronia.published_documents;");
        await using var command = connection.Command(connection.Of(sql, sql));
        command.CommandTimeout = 600;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
