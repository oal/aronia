using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Moving pages in one changeset and renaming a page above them in the next keeps every stored path and placement in
/// step (#926).
/// </summary>
public sealed class MovedRenamedTests
{
    private static readonly int[] Parents = [-1, -1, 1, 0, 0, 0, 1, -1, 2, 4, 1];

    private static string Id(int n) => $"01900000-0000-7000-8000-{n:x12}";

    private static async Task<Dictionary<int, string>> TreeAsync(AroniaTestHost host, bool outerIdAfterInner = false)
    {
        var pages = new Dictionary<int, string> { [-1] = Id(0) };
        for (var i = 0; i < Parents.Length; i++)
        {
            var number = i + 1;
            if (outerIdAfterInner && i == 1)
            {
                number = 3;
            }
            else if (outerIdAfterInner && i == 2)
            {
                number = 2;
            }
            pages[i] = Id(number);
        }
        for (var i = -1; i < Parents.Length; i++)
        {
            var parent = i < 0 ? null : pages[Parents[i]];
            var body = Entries.LandingPage($"p{i}", $"Heading p{i}", site: "main", parent: parent);
            if (i >= 0)
            {
                body["id"] = pages[i];
            }
            else
            {
                body["id"] = pages[-1];
            }
            await Entries.CreateAndPublishAsync(host, body);
        }
        return pages;
    }

    private static async Task MoveAsync(AroniaTestHost host, string page, string parent, string changeset) =>
        (await Routes.MoveAsync(host, page, new JsonObject { ["parent"] = parent, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

    private static async Task RenameAsync(AroniaTestHost host, string page, string slug, string changeset, string? locale = null)
    {
        var body = new JsonObject
        {
            ["set"] = new JsonObject { ["slug"] = slug },
            ["changeset"] = changeset,
        };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        (await host.Authoring.PatchJson($"entries/{page}", body)).Expect(HttpStatusCode.OK);
    }

    private static async Task PublishChangesetAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

    private static async Task AssertRoutesAsync(AroniaTestHost host, IReadOnlyDictionary<int, string> pages, IReadOnlyDictionary<int, string> expected,
        string site = "main", string locale = "en")
    {
        foreach (var (page, path) in expected)
        {
            var stored = await Database.ScalarTextAsync(host,
                "SELECT path FROM aronia.routes WHERE entry_id = $1::uuid AND site_id = $2 AND locale = $3 AND kind = 'canonical'",
                pages[page], site, locale);
            Assert.Equal(path, stored);
            Assert.Equal(pages[page], await Routes.EntryAtAsync(host, path, site));
        }
    }

    private static readonly Dictionary<int, int?> MainParents =
        Enumerable.Range(-1, Parents.Length + 1).ToDictionary(i => i, i => i < 0 ? (int?)null : Parents[i]);

    private static readonly Dictionary<int, int?> MainMovedParents = new(MainParents) { [1] = 8, [2] = 9 };

    private static readonly Dictionary<int, int?> DocsParents = new() { [-1] = null, [0] = -1, [1] = 0, [2] = 1, [3] = 0, [4] = -1 };

    private static readonly Dictionary<int, int?> DocsMovedParents = new(DocsParents) { [0] = 2, [1] = 4 };

    private static async Task AssertPlacementsAsync(AroniaTestHost host, IReadOnlyDictionary<int, string> pages, IReadOnlyDictionary<int, int?> parents)
    {
        var stored = new Dictionary<Guid, (Guid? Parent, string TreePath)>();
        await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
        await using (var command = connection.Command("SELECT entry_id, parent_id, tree_path FROM aronia.placements"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                stored[reader.GetGuid(0)] = (reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2));
            }
        }
        Assert.Equal(pages.Count, stored.Count);
        foreach (var (page, id) in pages)
        {
            var expected = new List<Guid>();
            for (int? at = page; at is { } index; at = parents[index])
            {
                expected.Add(Guid.Parse(pages[index]));
            }
            expected.Reverse();
            var parent = parents[page] is { } parentIndex ? Guid.Parse(pages[parentIndex]) : (Guid?)null;
            var actual = stored[Guid.Parse(id)];
            Assert.Equal(parent, actual.Parent);
            Assert.Equal(string.Join("/", expected), actual.TreePath);
        }
    }

    private static async Task AssertRedirectAsync(AroniaTestHost host, string from, string to, string site = "main")
    {
        var (location, status) = await Routes.RedirectAsync(host, from, site);
        Assert.Equal(to, location);
        Assert.Equal(301, status);
    }

    private static Dictionary<int, string> RoutesAfterRename(bool renamed = true)
    {
        var paths = new Dictionary<int, string>
        {
            [0] = "/p0", [1] = "/p0/p4/p9/p2/p8/p1", [2] = "/p0/p4/p9/p2", [3] = "/p0/p3", [4] = "/p0/p4",
            [5] = "/p0/p5", [6] = "/p0/p4/p9/p2/p8/p1/p6", [7] = "/p7", [8] = "/p0/p4/p9/p2/p8", [9] = "/p0/p4/p9",
            [10] = "/p0/p4/p9/p2/p8/p1/p10",
        };
        if (renamed)
        {
            paths[2] = "/p0/p4/p9/r2-2";
            paths[8] = "/p0/p4/p9/r2-2/p8";
            paths[1] = "/p0/p4/p9/r2-2/p8/p1";
            paths[6] = "/p0/p4/p9/r2-2/p8/p1/p6";
            paths[10] = "/p0/p4/p9/r2-2/p8/p1/p10";
        }
        return paths;
    }

    private static async Task AssertMovedAsync(AroniaTestHost host, IReadOnlyDictionary<int, string> pages)
    {
        await AssertRoutesAsync(host, pages, RoutesAfterRename(renamed: false));
        await AssertPlacementsAsync(host, pages, MainMovedParents);
        await AssertRedirectAsync(host, "/p1/p6", "/p0/p4/p9/p2/p8/p1/p6");
    }

    private static async Task AssertRenamedAsync(AroniaTestHost host, IReadOnlyDictionary<int, string> pages)
    {
        await AssertRoutesAsync(host, pages, RoutesAfterRename());
        await AssertPlacementsAsync(host, pages, MainMovedParents);
        await AssertRedirectAsync(host, "/p0/p4/p9/p2", "/p0/p4/p9/r2-2");
        await AssertRedirectAsync(host, "/p0/p4/p9/p2/p8/p1/p6", "/p0/p4/p9/r2-2/p8/p1/p6");
    }

    [Fact]
    public async Task Moving_two_pages_then_renaming_one_moves_pages_far_below_it_too()
    {
        await using var host = await Routes.StartAsync();
        var pages = await TreeAsync(host);
        Assert.Equal(pages[6], await Routes.EntryAtAsync(host, "/p1/p6"));
        var first = await Cs.CreateAsync(host);
        await MoveAsync(host, pages[2], pages[9], first);
        await MoveAsync(host, pages[1], pages[8], first);
        await PublishChangesetAsync(host, first);
        await AssertMovedAsync(host, pages);
        await AssertRedirectAsync(host, "/p1", "/p0/p4/p9/p2/p8/p1");
        await AssertRedirectAsync(host, "/p1/p2", "/p0/p4/p9/p2");
        await AssertRedirectAsync(host, "/p1/p2/p8", "/p0/p4/p9/p2/p8");
        await AssertRedirectAsync(host, "/p1/p6", "/p0/p4/p9/p2/p8/p1/p6");
        await AssertRedirectAsync(host, "/p1/p10", "/p0/p4/p9/p2/p8/p1/p10");

        var second = await Cs.CreateAsync(host);
        await RenameAsync(host, pages[2], "r2-2", second);
        await PublishChangesetAsync(host, second);
        await AssertRenamedAsync(host, pages);
        await AssertRedirectAsync(host, "/p0/p4/p9/p2/p8", "/p0/p4/p9/r2-2/p8");
        await AssertRedirectAsync(host, "/p0/p4/p9/p2/p8/p1", "/p0/p4/p9/r2-2/p8/p1");
        await AssertRedirectAsync(host, "/p0/p4/p9/p2/p8/p1/p10", "/p0/p4/p9/r2-2/p8/p1/p10");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_moves_and_the_rename_publish_the_same_whichever_order_the_pages_are_planned_in(bool outerIdAfterInner)
    {
        await using var host = await Routes.StartAsync();
        var pages = await TreeAsync(host, outerIdAfterInner);
        var first = await Cs.CreateAsync(host);
        await MoveAsync(host, pages[2], pages[9], first);
        await MoveAsync(host, pages[1], pages[8], first);
        await PublishChangesetAsync(host, first);
        await AssertMovedAsync(host, pages);

        var second = await Cs.CreateAsync(host);
        await RenameAsync(host, pages[2], "r2-2", second);
        await PublishChangesetAsync(host, second);
        await AssertRenamedAsync(host, pages);
    }

    [Fact]
    public async Task A_move_and_a_rename_in_one_changeset_move_the_whole_subtree()
    {
        await using var host = await Routes.StartAsync();
        var pages = await TreeAsync(host);
        var changeset = await Cs.CreateAsync(host);
        await MoveAsync(host, pages[2], pages[9], changeset);
        await MoveAsync(host, pages[1], pages[8], changeset);
        await RenameAsync(host, pages[2], "r2-2", changeset);
        await RenameAsync(host, pages[1], "r1-1", changeset);
        await PublishChangesetAsync(host, changeset);

        var expected = new Dictionary<int, string>
        {
            [0] = "/p0", [1] = "/p0/p4/p9/r2-2/p8/r1-1", [2] = "/p0/p4/p9/r2-2", [3] = "/p0/p3", [4] = "/p0/p4",
            [5] = "/p0/p5", [6] = "/p0/p4/p9/r2-2/p8/r1-1/p6", [7] = "/p7", [8] = "/p0/p4/p9/r2-2/p8", [9] = "/p0/p4/p9",
            [10] = "/p0/p4/p9/r2-2/p8/r1-1/p10",
        };
        await AssertRoutesAsync(host, pages, expected);
        await AssertPlacementsAsync(host, pages, MainMovedParents);
        await AssertRedirectAsync(host, "/p1/p6", "/p0/p4/p9/r2-2/p8/r1-1/p6");
        await AssertRedirectAsync(host, "/p1/p10", "/p0/p4/p9/r2-2/p8/r1-1/p10");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_move_below_a_page_with_a_wrong_stored_path_from_before_follows_the_real_parents(bool wrongPathNamesTheMovedPage)
    {
        await using var host = await Routes.StartAsync();
        var pages = await TreeAsync(host);
        // Page 6 is below page 1; its stored path says it is far below page 2, or below page 7, as an earlier publish could leave it.
        var wrong = wrongPathNamesTheMovedPage ? new[] { -1, 1, 2, 8, 1, 6 } : [-1, 7, 6];
        await Database.ExecuteAsync(host, "UPDATE aronia.placements SET tree_path = $2 WHERE entry_id = $1::uuid",
            Guid.Parse(pages[6]), string.Join('/', wrong.Select(n => pages[n])));

        var changeset = await Cs.CreateAsync(host);
        await MoveAsync(host, pages[2], pages[6], changeset);
        await PublishChangesetAsync(host, changeset);

        foreach (var (page, path) in new[] { (2, new[] { -1, 1, 6, 2 }), (8, [-1, 1, 6, 2, 8]) })
        {
            Assert.Equal(string.Join('/', path.Select(n => pages[n])),
                await Database.ScalarTextAsync(host, "SELECT tree_path FROM aronia.placements WHERE entry_id = $1::uuid", Guid.Parse(pages[page])));
        }
        Assert.Equal(pages[2], await Routes.EntryAtAsync(host, "/p1/p6/p2"));
        Assert.Equal(pages[8], await Routes.EntryAtAsync(host, "/p1/p6/p2/p8"));
        Assert.Equal(pages[6], await Routes.EntryAtAsync(host, "/p1/p6"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_upgrade_corrects_wrong_stored_paths_so_pages_below_follow_a_rename(bool addressesAreOld)
    {
        await using var host = await Routes.StartAsync();
        var pages = await TreeAsync(host);
        // Page 1 and all below it but page 2 say they are below page 7: wrong, and agreeing with each other.
        foreach (var (page, path) in new[] { (1, new[] { -1, 7, 1 }), (6, [-1, 7, 1, 6]), (10, [-1, 7, 1, 10]), (8, [-1, 7, 1, 2, 8]) })
        {
            await Database.ExecuteAsync(host, "UPDATE aronia.placements SET tree_path = $2 WHERE entry_id = $1::uuid",
                Guid.Parse(pages[page]), string.Join('/', path.Select(n => pages[n])));
        }
        if (addressesAreOld)
        {
            // Page 2 is renamed while page 8's path is wrong, so page 8 keeps its old address.
            await RenameAndPublishAsync(host, pages[2], "r2");
            Assert.Equal(pages[8], await Routes.EntryAtAsync(host, "/p1/p2/p8"));
        }

        await RunPathsMigrationAsync(host);
        await AssertPlacementsAsync(host, pages, MainParents);

        // A page below is published first, then the one above it is renamed.
        await ChangeAndPublishAsync(host, pages[6]);
        await ChangeAndPublishAsync(host, pages[8]);
        await RenameAndPublishAsync(host, pages[1], "r1");

        var second = addressesAreOld ? "r2" : "p2";
        await AssertRoutesAsync(host, pages, new Dictionary<int, string>
        {
            [1] = "/r1", [2] = $"/r1/{second}", [6] = "/r1/p6", [8] = $"/r1/{second}/p8", [10] = "/r1/p10", [7] = "/p7",
        });
        await AssertPlacementsAsync(host, pages, MainParents);
        await AssertRedirectAsync(host, "/p1/p6", "/r1/p6");
        await AssertRedirectAsync(host, "/p1/p2/p8", $"/r1/{second}/p8");
    }

    private static async Task RenameAndPublishAsync(AroniaTestHost host, string page, string slug)
    {
        var changeset = await Cs.CreateAsync(host);
        await RenameAsync(host, page, slug, changeset);
        await PublishChangesetAsync(host, changeset);
    }

    private static async Task ChangeAndPublishAsync(AroniaTestHost host, string page)
    {
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
    }

    private static async Task RunPathsMigrationAsync(AroniaTestHost host)
    {
        const string name = "_placement_paths";
        await using var database = await TestDb.OpenAsync(host);
        await database.ExecuteAsync(database.Of(
            "SET search_path TO aronia; " + Postgres.Migrator.Migrations.Single(m => m.Name.EndsWith(name, StringComparison.Ordinal)).Sql,
            Sqlite.Migration.All.Single(m => m.Name.EndsWith(name, StringComparison.Ordinal)).Sql));
    }

    [Fact]
    public async Task Moving_a_page_under_its_own_descendant_is_refused_and_writes_nothing()
    {
        await using var host = await Routes.StartAsync();
        var pages = await TreeAsync(host);
        var before = new Dictionary<int, string>
        {
            [-1] = "/", [0] = "/p0", [1] = "/p1", [2] = "/p1/p2", [3] = "/p0/p3", [4] = "/p0/p4",
            [5] = "/p0/p5", [6] = "/p1/p6", [7] = "/p7", [8] = "/p1/p2/p8", [9] = "/p0/p4/p9", [10] = "/p1/p10",
        };
        var changeset = await Cs.CreateAsync(host);
        var refused = await Routes.MoveAsync(host, pages[1], new JsonObject { ["parent"] = pages[8], ["changeset"] = changeset });
        refused.Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        await AssertRoutesAsync(host, pages, before);
        await AssertPlacementsAsync(host, pages, MainParents);
    }

    [Fact]
    public async Task Pages_below_a_moved_and_renamed_page_follow_it_in_every_language()
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        async Task<string> PageAsync(int n, string slug, string nbSlug, string? parent)
        {
            var body = Entries.Article(slug, slug, author, parent);
            body["id"] = Id(n);
            body["site"] = "docs";
            var id = await Entries.CreateAndPublishAsync(host, body);
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
            {
                ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = nbSlug, ["slug"] = nbSlug },
            })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            return id;
        }
        var pages = new Dictionary<int, string>();
        pages[-1] = await PageAsync(1, "home", "heim", null);
        pages[0] = await PageAsync(2, "section", "seksjon", pages[-1]);
        pages[1] = await PageAsync(3, "inner", "indre", pages[0]);
        pages[2] = await PageAsync(4, "child", "barn", pages[1]);
        pages[3] = await PageAsync(5, "leaf", "blad", pages[0]);
        pages[4] = await PageAsync(6, "target", "mal", pages[-1]);
        var first = await Cs.CreateAsync(host);
        await MoveAsync(host, pages[1], pages[4], first);
        await MoveAsync(host, pages[0], pages[2], first);
        await PublishChangesetAsync(host, first);

        var moved = new Dictionary<int, (string En, string Nb)>
        {
            [-1] = ("/en", "/nb"), [0] = ("/en/target/inner/child/section", "/nb/mal/indre/barn/seksjon"),
            [1] = ("/en/target/inner", "/nb/mal/indre"), [2] = ("/en/target/inner/child", "/nb/mal/indre/barn"),
            [3] = ("/en/target/inner/child/section/leaf", "/nb/mal/indre/barn/seksjon/blad"), [4] = ("/en/target", "/nb/mal"),
        };
        foreach (var (page, (en, nb)) in moved)
        {
            await AssertRoutesAsync(host, pages, new Dictionary<int, string> { [page] = en }, "docs", "en");
            await AssertRoutesAsync(host, pages, new Dictionary<int, string> { [page] = nb }, "docs", "nb");
        }
        await AssertPlacementsAsync(host, pages, DocsMovedParents);
        await AssertRedirectAsync(host, "/en/section/leaf", "/en/target/inner/child/section/leaf", "docs");
        await AssertRedirectAsync(host, "/nb/seksjon/blad", "/nb/mal/indre/barn/seksjon/blad", "docs");

        var second = await Cs.CreateAsync(host);
        await RenameAsync(host, pages[1], "renamed", second, "en");
        await RenameAsync(host, pages[1], "omdopt", second, "nb");
        await PublishChangesetAsync(host, second);
        var renamed = new Dictionary<int, (string En, string Nb)>
        {
            [1] = ("/en/target/renamed", "/nb/mal/omdopt"),
            [2] = ("/en/target/renamed/child", "/nb/mal/omdopt/barn"),
            [0] = ("/en/target/renamed/child/section", "/nb/mal/omdopt/barn/seksjon"),
            [3] = ("/en/target/renamed/child/section/leaf", "/nb/mal/omdopt/barn/seksjon/blad"),
        };
        foreach (var (page, (en, nb)) in renamed)
        {
            await AssertRoutesAsync(host, pages, new Dictionary<int, string> { [page] = en }, "docs", "en");
            await AssertRoutesAsync(host, pages, new Dictionary<int, string> { [page] = nb }, "docs", "nb");
        }
        await AssertPlacementsAsync(host, pages, DocsMovedParents);
        await AssertRedirectAsync(host, "/en/target/inner/child/section/leaf", "/en/target/renamed/child/section/leaf", "docs");
        await AssertRedirectAsync(host, "/nb/mal/indre/barn/seksjon/blad", "/nb/mal/omdopt/barn/seksjon/blad", "docs");
    }
}
