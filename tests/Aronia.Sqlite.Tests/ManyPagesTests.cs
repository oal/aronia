using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.Storage;
using SQLitePCL;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// Moving a page or a mount takes work in proportion to the pages below it (#279), and publishing many pages of one parent, or creating many pages in a changeset, in proportion to them (#319), counted in the steps of SQLite's virtual machine,
/// which are the same on every machine and every run: with four times the pages no statement takes more than about four times the
/// steps, where one that reads all the pages again for each of them takes sixteen.
/// </summary>
public sealed class ManyPagesTests(ITestOutputHelper output)
{
    private const int Pages = 40, Times = 4;

    /// <summary>Halfway between in proportion and quadratic.</summary>
    private const int Allowed = 8;

    /// <summary>What a statement may take of steps for its few rows, whatever their number, without being looked at.</summary>
    private const int Ignored = 5_000;

    /// <summary>Run before what is measured: a connection drops all its statements at once, so while this one is there no other's steps are lost.</summary>
    private const string Marker = "SELECT 'before what is measured'";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_moves_or_publishes_many_pages_takes_no_statement_that_grows_faster_than_the_pages()
    {
        var few = await StepsAsync(Pages);
        var many = await StepsAsync(Pages * Times);
        Assert.Equal(few.Keys, many.Keys);
        var tooMany = new List<string>();
        foreach (var (what, statements) in many)
        {
            output.WriteLine($"{what}: {few[what].Values.Sum()} steps for {Pages} pages, {statements.Values.Sum()} for {Pages * Times}");
            tooMany.AddRange(from s in statements
                             let before = few[what].GetValueOrDefault(s.Key)
                             where s.Value > Ignored && s.Value > Allowed * (long)before
                             select $"{what}: {before} steps for {Pages} pages, {s.Value} for {Pages * Times}: {s.Key}");
        }
        Assert.True(tooMany.Count == 0, string.Join("\n", tooMany));
    }

    /// <summary>
    /// The visibility sources of a page several levels deep are read through the entries' and placements' own keys,
    /// whatever else the site holds (#353), on the connection's statistics as the host writes them.
    /// </summary>
    [Fact]
    public async Task Reading_a_deep_pages_visibility_sources_does_not_read_the_site()
    {
        const int Small = 1_000, Times = 4;
        await using var host = await SqliteHost.StartAsync();
        var pages = new List<Guid>();
        async Task SeedAsync(int count)
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            await session.BecomeWriterAsync(Ct);
            for (var i = 0; i < count; i++)
            {
                var id = Guid.CreateVersion7();
                var parent = pages.Count is > 0 and < 5 ? pages[^1] : host.Home;
                pages.Add(id);
                session.Db.Execute(
                    "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1,$2,$3,'active','2027-01-01T00:00:00Z','{}',$4)",
                    Sql.Uuid(id), Sql.Text("landingPage"), Sql.Text("main"), Sql.Int(100000 + pages.Count));
                session.Db.Execute(
                    "INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path) VALUES ($1,$2,$3,$4,$5)",
                    Sql.Uuid(id), Sql.Uuid(parent), Sql.Text((100000 + pages.Count).ToString()), Sql.Text("main"), Sql.Text("/x" + (100000 + pages.Count)));
            }
            await session.CommitAsync(Ct);
        }
        async Task<(int Rows, int Steps, string[] Plan)> ReadAsync(Guid leaf)
        {
            await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
            var plan = read.Db.List("EXPLAIN QUERY PLAN " + SqliteContentStore.VisibilitySourcesSql, r => r.GetString(3), Sql.UuidArray([leaf])).ToArray();
            Steps(read.Db);
            read.Db.List(Marker, r => r.GetString(0));
            var rows = (await read.Content.GetVisibilitySourcesAsync([leaf], Ct)).Count;
            return (rows, Steps(read.Db).Values.Sum(), plan);
        }

        await SeedAsync(Small);
        var leaf = pages[4];
        var few = await ReadAsync(leaf);
        await SeedAsync(Small * (Times - 1));
        var many = await ReadAsync(leaf);
        output.WriteLine($"{few.Rows} rows, {few.Steps} steps for {Small} pages; {many.Rows} rows, {many.Steps} steps for {Small * Times} pages");
        Assert.Equal(few.Rows, many.Rows);
        Assert.True(many.Steps <= 2 * few.Steps, $"{many.Steps} steps for {Small * Times} pages, {few.Steps} for {Small}");
        Assert.DoesNotContain(few.Plan, step => step.Contains("SCAN e", StringComparison.Ordinal) || step.Contains("AUTOMATIC", StringComparison.Ordinal));
        Assert.Contains(few.Plan, step => step.StartsWith("SEARCH e USING INDEX", StringComparison.Ordinal));
        Assert.Contains(few.Plan, step => step.StartsWith("SEARCH p USING INDEX", StringComparison.Ordinal));
    }

    /// <summary>The steps of each statement, for each way to move the pages.</summary>
    /// <summary>A count of a page's children (sites.tree's <c>count</c>) takes steps for those it counts, never for more than its limit.</summary>
    [Fact]
    public async Task Counting_a_pages_children_takes_no_more_steps_than_its_limit()
    {
        const int Limit = 500;
        await using var host = await SqliteHost.StartAsync();
        var children = 0;
        async Task SeedAsync(int count)
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            await session.BecomeWriterAsync(Ct);
            for (var i = 0; i < count; i++)
            {
                var (id, key) = (Guid.CreateVersion7(), (100000 + ++children).ToString(System.Globalization.CultureInfo.InvariantCulture));
                session.Db.Execute(
                    "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1,$2,$3,'active','2027-01-01T00:00:00Z','{}',$4)",
                    Sql.Uuid(id), Sql.Text("landingPage"), Sql.Text("main"), Sql.Int(100000 + children));
                session.Db.Execute(
                    "INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path) VALUES ($1,$2,$3,$4,$5)",
                    Sql.Uuid(id), Sql.Uuid(host.Home), Sql.Text(key), Sql.Text("main"), Sql.Text("/x" + key));
            }
            await session.CommitAsync(Ct);
        }
        async Task<(int Count, int Steps)> CountAsync(IReadOnlyCollection<Guid> excluded)
        {
            await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
            Steps(read.Db);
            read.Db.List(Marker, r => r.GetString(0));
            return (await read.Content.CountTreeChildrenAsync("main", host.Home, excluded, Limit, Ct), Steps(read.Db).Values.Sum());
        }

        await SeedAsync(100);
        var few = await CountAsync([]);
        Assert.Equal(100, few.Count);
        await SeedAsync(500);
        var some = await CountAsync([]);
        await SeedAsync(1400);
        var many = await CountAsync([]);
        var excluding = await CountAsync([host.Home]);
        output.WriteLine($"{few.Steps} steps for 100, {some.Steps} for 600, {many.Steps} for 2000, {excluding.Steps} with some left out");
        Assert.Equal((Limit, Limit), (some.Count, many.Count));
        Assert.Equal(some.Steps, many.Steps);
        Assert.True(many.Steps <= 20 * Limit, $"{many.Steps} steps");
        Assert.True(excluding.Steps <= 40 * Limit, $"{excluding.Steps} steps with some left out");
    }

    private static async Task<Dictionary<string, Dictionary<string, int>>> StepsAsync(int pages)
    {
        await using var host = await SqliteHost.StartAsync(fallback: true);
        Assert.True(await host.CountAsync("routes WHERE kind = 'fallback'") > 0, "The root English-only page has a Norwegian fallback route.");
        var (section, other, drafted) = (await host.PageAsync("section"), await host.PageAsync("other"), await host.PageAsync("drafted"));
        var journal = await PublishAsync(new CreateEntry
        {
            Type = "newsPage", Site = "main", Fields = new JsonObject { ["slug"] = "journal", ["heading"] = "Journal" }, Parent = new EntryRef(host.Home),
        });
        await PublishAsync(new CreateEntry { Type = "siteSettings", Site = "main", Fields = new JsonObject { ["newsPage"] = journal.ToString() } });
        var drafts = (await host.RunAsync(new CreateChangeset { Title = "Drafts" })).Id;
        var (below, siblings) = (new List<Guid>(), new List<Guid>());
        for (var i = 0; i < pages; i++)
        {
            below.Add(await host.PageAsync($"page-{i}", section));
            siblings.Add(await host.PageAsync($"page-{i}", other));
            below.Add(await ArticleAsync($"article-{i}"));
            foreach (var id in new[] { await host.PageAsync($"page-{i}", drafted), await ArticleAsync($"drafted-{i}") })
            {
                await host.RunAsync(new UpdateEntry { Entry = id, Set = new JsonObject { ["heading"] = "Later" } });
                await host.RunAsync(new UpdateEntry { Entry = id, Changeset = drafts, Set = new JsonObject { ["heading"] = "Later" } });
            }
        }
        // Approved, one that has nothing to do with the pages and one that changes them all, creates as many below the same page and renames
        // the mount: what moves asks which of them it can stale. Neither has a review to drop, so they stay approved.
        await ApprovedAsync("Another page", [await host.PageAsync("alone")]);
        await ApprovedAsync("The pages", below, async changeset =>
        {
            for (var i = 0; i < pages; i++)
            {
                await host.RunAsync(new CreateEntry
                {
                    Type = "landingPage", Site = "main", Changeset = changeset, Parent = new EntryRef(section), Fields = new JsonObject { ["slug"] = $"new-{i}", ["heading"] = "New" },
                });
            }
            await RenameAsync(journal, "approved", changeset);
        });
        var swap = (await host.RunAsync(new CreateChangeset { Title = "Swap" })).Id;

        var steps = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        await MeasureAsync("a page is renamed", () => RenameNowAsync(section, "renamed"));
        await MeasureAsync("a page gets its earlier name back", () => RenameNowAsync(section, "section"));
        await MeasureAsync("two pages swap names in a changeset", async () =>
        {
            await RenameAsync(section, "other", swap);
            await RenameAsync(other, "section", swap);
        });
        await MeasureAsync("the changeset is published", () => host.RunAsync(new PublishChangeset { Changeset = swap }));
        await MeasureAsync("a page above drafted ones is renamed in their changeset", () => RenameAsync(drafted, "there", drafts));
        await MeasureAsync("a page above drafted ones is renamed", () => RenameNowAsync(drafted, "here"));
        await MeasureAsync("the mount is renamed in the changeset", () => RenameAsync(journal, "stories", drafts));
        await MeasureAsync("the mount is renamed", () => RenameNowAsync(journal, "news"));
        var move = (await host.RunAsync(new CreateChangeset { Title = "Move" })).Id;
        await MeasureAsync("a page moves to another parent in a changeset", () => MoveAsync(section, other, move));
        await MeasureAsync("the move is published", () => host.RunAsync(new PublishChangeset { Changeset = move }));
        await MeasureAsync("a page above drafted ones moves in their changeset", () => MoveAsync(drafted, other, drafts));
        var edits = (await host.RunAsync(new CreateChangeset { Title = "Edits" })).Id;
        foreach (var page in siblings)
        {
            await host.RunAsync(new UpdateEntry { Entry = page, Changeset = edits, Set = new JsonObject { ["heading"] = "Edited" } });
        }
        await MeasureAsync("a changeset that edits many pages of one parent is published", () => host.RunAsync(new PublishChangeset { Changeset = edits }));
        var plan = JsonSerializer.Deserialize(new JsonObject
        {
            ["version"] = 1, ["namespace"] = Guid.NewGuid().ToString(), ["changeset"] = new JsonObject { ["title"] = "Creates" },
            ["steps"] = new JsonArray([.. siblings.Select((page, i) => (JsonNode)new JsonObject
            {
                ["create"] = "landingPage", ["key"] = $"below-{i}", ["site"] = "main", ["parent"] = page.ToString(), ["fields"] = new JsonObject { ["slug"] = "below", ["heading"] = "Below" },
            })]),
        }.ToJsonString(), AroniaJson.Context.PlanDocument)!;
        await MeasureAsync("a plan creates a page below each of many", () => host.RunAsync(new ApplyPlan { Plan = plan }));
        return steps;

        async Task ApprovedAsync(string title, IEnumerable<Guid> entries, Func<Guid, Task>? more = null)
        {
            var id = (await host.RunAsync(new CreateChangeset { Title = title })).Id;
            foreach (var entry in entries)
            {
                await host.RunAsync(new UpdateEntry { Entry = entry, Changeset = id, Set = new JsonObject { ["heading"] = "Approved" } });
            }
            await (more?.Invoke(id) ?? Task.CompletedTask);
            await using var session = await host.Storage.BeginAsync(Ct);
            await session.Content.UpdateChangesetAsync((await session.Content.GetChangesetAsync(id, Ct))! with { State = ChangesetStates.Approved }, Ct);
            await session.CommitAsync(Ct);
        }

        Task MoveAsync(Guid page, Guid parent, Guid changeset) => host.RunAsync(new MoveEntry { Entry = page, Parent = new EntryRef(parent), Changeset = changeset });

        async Task<Guid> PublishAsync(CreateEntry create)
        {
            var id = (await host.RunAsync(create)).Entry.Id;
            await host.RunAsync(new PublishEntry { Entry = id });
            return id;
        }

        Task<Guid> ArticleAsync(string slug) => PublishAsync(new CreateEntry
        {
            Type = "article", Site = "main", Fields = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-03-01" },
        });

        Task RenameAsync(Guid page, string slug, Guid? changeset) => host.RunAsync(new UpdateEntry { Entry = page, Changeset = changeset, Set = new JsonObject { ["slug"] = slug } });

        async Task RenameNowAsync(Guid page, string slug)
        {
            await RenameAsync(page, slug, null);
            await host.RunAsync(new PublishEntry { Entry = page });
        }

        // Inside a session that has the right to write, the operations' own sessions run on its connection, whose statements stay prepared.
        async Task MeasureAsync(string what, Func<Task> run)
        {
            await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
            await session.BecomeWriterAsync(Ct);
            Steps(session.Db);
            session.Db.List(Marker, r => r.GetString(0));
            await run();
            Assert.True(Statements(session.Db).ContainsKey(Marker), $"The connection dropped its statements while {what}.");
            steps[what] = Steps(session.Db);
            await session.CommitAsync(Ct);
        }
    }

    /// <summary>The steps of every statement the connection keeps prepared, which count from zero again. The driver doesn't show its statements.</summary>
    internal static Dictionary<string, int> Steps(SqliteDb db) => Count(db, raw.SQLITE_STMTSTATUS_VM_STEP);

    /// <summary>As <see cref="Steps"/>, another of SQLite's counters of a statement.</summary>
    internal static Dictionary<string, int> Count(SqliteDb db, int counter) => Statements(db).ToDictionary(s => s.Key, s =>
        Prepared(s.Value).Sum(p => raw.sqlite3_stmt_status(p.Statement, counter, 1)), StringComparer.Ordinal);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_statements")]
    private static extern ref Dictionary<string, SqliteCommand> Statements(SqliteDb db);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_preparedStatements")]
    private static extern ref List<(sqlite3_stmt Statement, int Parameters)> Prepared(SqliteCommand command);
}
