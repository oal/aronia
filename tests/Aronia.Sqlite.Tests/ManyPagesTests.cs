using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;
using SQLitePCL;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// Moving a page or a mount takes work in proportion to the pages below it (#279), counted in the steps of SQLite's virtual machine,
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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_moves_many_pages_takes_no_statement_that_grows_faster_than_the_pages()
    {
        var few = await StepsAsync(Pages);
        var many = await StepsAsync(Pages * Times);
        Assert.Equal(few.Keys, many.Keys);
        var tooMany = new List<string>();
        foreach (var (what, statements) in many)
        {
            output.WriteLine($"{what}: {few[what].Values.Sum()} steps for {Pages} pages, {statements.Values.Sum()} for {Pages * Times}");
            // Had the connection dropped its statements meanwhile, their steps would be gone with them.
            Assert.Contains(statements.Keys, sql => sql.StartsWith("DELETE FROM draft_routes WHERE derived_from IS NOT NULL", StringComparison.Ordinal));
            tooMany.AddRange(from s in statements
                             let before = few[what].GetValueOrDefault(s.Key)
                             where s.Value > Ignored && s.Value > Allowed * (long)before
                             select $"{what}: {before} steps for {Pages} pages, {s.Value} for {Pages * Times}: {s.Key}");
        }
        Assert.True(tooMany.Count == 0, string.Join("\n", tooMany));
    }

    /// <summary>The steps of each statement, for each way to move the pages.</summary>
    private static async Task<Dictionary<string, Dictionary<string, int>>> StepsAsync(int pages)
    {
        await using var host = await SqliteHost.StartAsync();
        var (section, other, drafted) = (await host.PageAsync("section"), await host.PageAsync("other"), await host.PageAsync("drafted"));
        var journal = await PublishAsync(new CreateEntry
        {
            Type = "newsPage", Site = "main", Fields = new JsonObject { ["slug"] = "journal", ["heading"] = "Journal" }, Parent = new EntryRef(host.Home),
        });
        await PublishAsync(new CreateEntry { Type = "siteSettings", Site = "main", Fields = new JsonObject { ["newsPage"] = journal.ToString() } });
        var drafts = (await host.RunAsync(new CreateChangeset { Title = "Drafts" })).Id;
        for (var i = 0; i < pages; i++)
        {
            await host.PageAsync($"page-{i}", section);
            await host.PageAsync($"page-{i}", other);
            await ArticleAsync($"article-{i}");
            foreach (var id in new[] { await host.PageAsync($"page-{i}", drafted), await ArticleAsync($"drafted-{i}") })
            {
                await host.RunAsync(new UpdateEntry { Entry = id, Set = new JsonObject { ["heading"] = "Later" } });
                await host.RunAsync(new UpdateEntry { Entry = id, Changeset = drafts, Set = new JsonObject { ["heading"] = "Later" } });
            }
        }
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
        return steps;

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
            await run();
            steps[what] = Steps(session.Db);
            await session.CommitAsync(Ct);
        }
    }

    /// <summary>The steps of every statement the connection keeps prepared, which count from zero again. The driver doesn't show its statements.</summary>
    private static Dictionary<string, int> Steps(SqliteDb db) => Statements(db).ToDictionary(s => s.Key, s =>
        Prepared(s.Value).Sum(p => raw.sqlite3_stmt_status(p.Statement, raw.SQLITE_STMTSTATUS_VM_STEP, 1)), StringComparer.Ordinal);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_statements")]
    private static extern ref Dictionary<string, SqliteCommand> Statements(SqliteDb db);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_preparedStatements")]
    private static extern ref List<(sqlite3_stmt Statement, int Parameters)> Prepared(SqliteCommand command);
}
