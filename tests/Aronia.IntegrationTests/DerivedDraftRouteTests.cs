using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The routes a page drafted in a layer gives the pages below it there (docs/spec/03-content-model.md#routes) last as long as
/// its draft: publishing a page below it, or undoing a draft of one, doesn't take them away.
/// </summary>
public sealed class DerivedDraftRouteTests
{
    private static Task<string?> PathAsync(AroniaTestHost host, string entry, string changeset) =>
        Database.ScalarTextAsync(host, "SELECT path FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical'", entry, changeset);

    [Theory]
    [InlineData("heading")]
    [InlineData("slug")]
    [InlineData("discard")]
    public async Task A_page_below_one_a_changeset_renames_keeps_its_route_there(string change)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var setup = await Routes.PageAsync(host, "setup", guides);
        var deep = await Routes.PageAsync(host, "deep", setup);
        var changeset = await Cs.CreateAsync(host);
        var drafted = await Entries.CreateAsync(host, Entries.LandingPage("drafted", "Drafted", "main", setup).With("changeset", changeset));
        (await Routes.SlugAsync(host, guides, "manuals", changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal("/manuals/setup/drafted", await PathAsync(host, drafted, changeset));

        (await Cs.PatchAsync(host, setup, null, change == "slug" ? new JsonObject { ["slug"] = "start" } : new JsonObject { ["heading"] = "Other" })).Expect(HttpStatusCode.OK);
        if (change == "discard")
        {
            (await host.Authoring.PostConfirmed($"entries/{setup}/drafts/discard", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        }
        else
        {
            await Routes.PublishAsync(host, setup);
        }

        var segment = change == "slug" ? "start" : "setup";
        Assert.Equal($"/manuals/{segment}", await PathAsync(host, setup, changeset));
        Assert.Equal($"/manuals/{segment}/deep", await PathAsync(host, deep, changeset));
        Assert.Equal($"/manuals/{segment}/drafted", await PathAsync(host, drafted, changeset));
    }

    /// <summary>The page's routes in a layer, its own and derived ones: there is never more than one in a site and locale.</summary>
    private static Task<string?> PathsAsync(AroniaTestHost host, string entry, string layer) =>
        Database.ScalarTextAsync(host, "SELECT string_agg(path, ', ' ORDER BY path) FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical'", entry, layer);

    /// <summary>A page dropped from a changeset follows the one above it that is still renamed there, with the pages it moved itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_follow_the_next_renamed_page_above_when_one_is_not_drafted_any_more(bool undone)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var setup = await Routes.PageAsync(host, "setup", guides);
        var deep = await Routes.PageAsync(host, "deep", setup);
        var changeset = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, guides, "manuals", changeset)).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, setup, "start", changeset)).Expect(HttpStatusCode.OK);
        var drafted = await Entries.CreateAsync(host, Entries.LandingPage("drafted", "Drafted", "main", deep).With("changeset", changeset));
        Assert.Equal("/manuals/start", await PathsAsync(host, setup, changeset));
        Assert.Equal("/manuals/start/deep", await PathsAsync(host, deep, changeset));
        Assert.Equal("/manuals/start/deep/drafted", await PathsAsync(host, drafted, changeset));

        (undone ? await Routes.SlugAsync(host, setup, "setup", changeset) : await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{setup}/remove", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("/manuals/setup", await PathsAsync(host, setup, changeset));
        Assert.Equal("/manuals/setup/deep", await PathsAsync(host, deep, changeset));
        Assert.Equal("/manuals/setup/deep/drafted", await PathsAsync(host, drafted, changeset));
    }

    [Fact]
    public async Task A_page_published_below_one_a_changeset_renames_gets_a_route_there()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var changeset = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, guides, "manuals", changeset)).Expect(HttpStatusCode.OK);

        var setup = await Routes.PageAsync(host, "setup", guides);
        Assert.Equal("/manuals/setup", await PathsAsync(host, setup, changeset));

        (await host.Authoring.PostConfirmed($"entries/{setup}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Null(await PathsAsync(host, setup, changeset));
    }

    /// <summary>
    /// A page created in a changeset under one the changeset renames goes back under the parent's own path when the parent
    /// leaves the changeset or its rename is undone, with a page created below it (#195).
    /// </summary>
    [Theory]
    [InlineData("remove")]
    [InlineData("undo")]
    [InlineData("discard")]
    public async Task Pages_created_in_a_changeset_follow_their_parent_when_it_is_not_renamed_there_any_more(string how)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "a", root);
        var parent = await Routes.PageAsync(host, "a1", section);
        var changeset = await Cs.CreateAsync(host);
        var created = await Entries.CreateAsync(host, Entries.LandingPage("n", "N", "main", parent).With("changeset", changeset));
        var below = await Entries.CreateAsync(host, Entries.LandingPage("m", "M", "main", created).With("changeset", changeset));
        (await Routes.SlugAsync(host, parent, "renamed", changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal("/a/renamed/n", await PathsAsync(host, created, changeset));
        Assert.Equal("/a/renamed/n/m", await PathsAsync(host, below, changeset));

        (how switch
        {
            "remove" => await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{parent}/remove", new JsonObject()),
            "undo" => await Routes.SlugAsync(host, parent, "a1", changeset),
            _ => await host.Authoring.PostConfirmed($"entries/{parent}/drafts/discard", new JsonObject { ["changeset"] = changeset }),
        }).Expect(HttpStatusCode.OK);

        Assert.Equal(how == "undo" ? "/a/a1" : null, await PathsAsync(host, parent, changeset));
        Assert.Equal("/a/a1/n", await PathsAsync(host, created, changeset));
        Assert.Equal("/a/a1/n/m", await PathsAsync(host, below, changeset));
    }

    /// <summary>
    /// Pages a changeset drafts below a page another publish moves (now or from a changeset) follow it there, whether the
    /// changeset created them or drafts published ones (#195).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_drafted_in_a_changeset_follow_a_rename_published_above_them(bool fromChangeset)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "b", root);
        var parent = await Routes.PageAsync(host, "b1", section);
        var deep = await Routes.PageAsync(host, "c", parent);
        var drafted = await Routes.PageAsync(host, "d", deep);
        var changeset = await Cs.CreateAsync(host);
        var created = await Entries.CreateAsync(host, Entries.LandingPage("n", "N", "main", parent).With("changeset", changeset));
        var below = await Entries.CreateAsync(host, Entries.LandingPage("m", "M", "main", created).With("changeset", changeset));
        var under = await Entries.CreateAsync(host, Entries.LandingPage("u", "U", "main", deep).With("changeset", changeset));
        (await Cs.PatchAsync(host, drafted, changeset, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
        Assert.Equal("/b/b1/n", await PathsAsync(host, created, changeset));
        Assert.Equal("/b/b1/c/d", await PathsAsync(host, drafted, changeset));

        if (fromChangeset)
        {
            var other = await Cs.CreateAsync(host, "Rename");
            (await Routes.SlugAsync(host, section, "renamed", other)).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{other}/publish")).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await Routes.SlugAsync(host, section, "renamed")).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, section);
        }

        Assert.Equal("/renamed/b1/n", await PathsAsync(host, created, changeset));
        Assert.Equal("/renamed/b1/n/m", await PathsAsync(host, below, changeset));
        Assert.Equal("/renamed/b1/c/u", await PathsAsync(host, under, changeset));
        Assert.Equal("/renamed/b1/c/d", await PathsAsync(host, drafted, changeset));
        Assert.Null(await PathsAsync(host, deep, changeset));
    }

    /// <summary>
    /// A page a changeset creates under one that isn't live has no path there until the parent goes live: published for the
    /// first time, or again after it was unpublished (#195).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_created_in_a_changeset_get_their_path_when_their_parent_goes_live(bool again)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        string parent;
        if (again)
        {
            parent = await Routes.PageAsync(host, "p", root);
            (await host.Authoring.PostConfirmed($"entries/{parent}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        }
        else
        {
            parent = await Entries.CreateAsync(host, Entries.LandingPage("p", "P", "main", root));
        }
        var changeset = await Cs.CreateAsync(host);
        var created = await Entries.CreateAsync(host, Entries.LandingPage("n", "N", "main", parent).With("changeset", changeset));
        Assert.Null(await PathsAsync(host, created, changeset));

        await Routes.PublishAsync(host, parent);

        Assert.Equal("/p/n", await PathsAsync(host, created, changeset));
    }

    /// <summary>The same for a page whose path starts with another entry's slug.</summary>
    [Fact]
    public async Task A_page_below_a_category_a_changeset_renames_keeps_its_route_there()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        Task<string> Product(string slug) => Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = bikes },
        });
        var (first, second) = (await Product("roadster"), await Product("cruiser"));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, bikes, changeset, new JsonObject { ["slug"] = "cycles" })).Expect(HttpStatusCode.OK);
        Assert.Equal("/products/cycles/roadster", await PathsAsync(host, first, changeset));

        (await Routes.SlugAsync(host, first, "racer")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, first);

        Assert.Equal("/products/cycles/racer", await PathsAsync(host, first, changeset));
        Assert.Equal("/products/cycles/cruiser", await PathsAsync(host, second, changeset));
    }

    /// <summary>
    /// Publishing pages below a section that a changeset renames costs the same however many other pages are in the section, and
    /// leaves the other pages' rows alone. It once derived the routes of the whole section again.
    /// </summary>
    [Fact]
    public async Task Publishing_below_a_renamed_section_does_not_cost_more_in_a_larger_one()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var trips = new Dictionary<int, long>();
        foreach (var size in new[] { 5, 60 })
        {
            var section = await Routes.PageAsync(host, $"section-{size}", root);
            var pages = new List<string>();
            for (var i = 0; i < size; i++)
            {
                pages.Add(await Routes.PageAsync(host, $"page-{i}", section));
            }
            var changeset = await Cs.CreateAsync(host);
            (await Routes.SlugAsync(host, section, $"renamed-{size}", changeset)).Expect(HttpStatusCode.OK);
            const string others = "SELECT string_agg(ctid::text || path, ' ' ORDER BY entry_id) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND entry_id <> $2::uuid";
            var before = await Database.ScalarTextAsync(host, others, changeset, pages[0]);

            (await Routes.SlugAsync(host, pages[0], "first")).Expect(HttpStatusCode.OK);
            trips[size] = await RoundTripsAsync(host, () => Routes.PublishAsync(host, pages[0]));

            Assert.Equal($"/renamed-{size}/first", await PathsAsync(host, pages[0], changeset));
            Assert.Equal(before, await Database.ScalarTextAsync(host, others, changeset, pages[0]));
        }
        Assert.Equal(trips[5], trips[60]);
    }

    /// <summary>Nor does it read once per page when many are published at once.</summary>
    [Fact]
    public async Task Publishing_many_pages_below_a_renamed_section_does_not_read_for_each()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var extra = new Dictionary<int, long>();
        foreach (var size in new[] { 5, 40 })
        {
            var trips = new List<long>();
            foreach (var renamed in new[] { false, true })
            {
                var section = await Routes.PageAsync(host, $"section-{size}-{renamed}".ToLowerInvariant(), root);
                var changeset = await Cs.CreateAsync(host);
                for (var i = 0; i < size; i++)
                {
                    var page = await Routes.PageAsync(host, $"page-{i}", section);
                    (await Routes.SlugAsync(host, page, $"moved-{i}", changeset)).Expect(HttpStatusCode.OK);
                }
                if (renamed)
                {
                    (await Routes.SlugAsync(host, section, $"renamed-{size}", await Cs.CreateAsync(host))).Expect(HttpStatusCode.OK);
                }
                trips.Add(await RoundTripsAsync(host, async () => (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK)));
                if (renamed)
                {
                    Assert.Equal(size, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.draft_routes WHERE path LIKE '/renamed-{size}/moved-%'"));
                }
            }
            extra[size] = trips[1] - trips[0];
        }
        Assert.Equal(extra[5], extra[40]);
    }

    /// <summary>
    /// Publishing a changeset of new pages costs the same however many pages it holds: a page going live has nothing placed below
    /// it, so no subtree is read for it, and the pages drafted under the new pages are found in one statement.
    /// </summary>
    [Fact]
    public async Task Publishing_a_changeset_of_new_pages_does_not_read_for_each()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var trips = new Dictionary<int, long>();
        foreach (var size in new[] { 10, 100 })
        {
            var section = await Routes.PageAsync(host, $"section-{size}", root);
            var changeset = await Cs.CreateAsync(host);
            for (var i = 0; i < size; i++)
            {
                await Entries.CreateAsync(host, Entries.LandingPage($"page-{i}", $"Page {i}", "main", section).With("changeset", changeset));
            }
            trips[size] = await RoundTripsAsync(host, async () => (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK));
            Assert.Equal(size, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND path LIKE '/section-{size}/page-%'"));
        }
        Assert.Equal(trips[10], trips[100]);
    }

    /// <summary>How many times the host's database was asked something while <paramref name="act"/> ran (a batch counts once).</summary>
    internal static async Task<long> RoundTripsAsync(AroniaTestHost host, Func<Task> act)
    {
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                // A host that has just started may still be opening its listeners, and the pool may open another connection: neither is
                // part of what is measured.
                var statement = (activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) as string;
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database
                    && statement?.StartsWith("LISTEN ", StringComparison.Ordinal) != true
                    && !activity.DisplayName.StartsWith("CONNECT ", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await act();
        Assert.True(count > 0, "Npgsql names its database in its activities");
        return Interlocked.Read(ref count);
    }

    /// <summary>
    /// A schema plan that renames a type rewrites its pages' draft routes without the draft-routes lock. A rename above such a page that
    /// waits for the row then replaces the row as it has become, rather than leave it beside the new one (#324).
    /// </summary>
    [Fact]
    public async Task A_derived_route_another_transaction_updates_meanwhile_is_still_replaced()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a row's lock in a second transaction; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var page = await Routes.PageAsync(host, "setup", section);
        var changeset = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, section, "manuals", changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal("/manuals/setup", await PathsAsync(host, page, changeset));

        Task rename;
        await using (var blocker = new NpgsqlConnection(host.ConnectionString))
        {
            await blocker.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await using (var command = new NpgsqlCommand($"UPDATE aronia.draft_routes SET anchor_key = anchor_key WHERE entry_id = '{page}' AND layer_id = '{changeset}'", blocker, transaction))
            {
                Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            }
            rename = RenameAsync();
            await WaitingAsync(host, 1);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await rename;

        Assert.Equal("/handbooks/setup", await PathsAsync(host, page, changeset));

        async Task RenameAsync() => (await Routes.SlugAsync(host, section, "handbooks", changeset)).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// Renaming a section in a changeset while a page below it is published under a new slug: each derives the page's route
    /// from what the other changes, so whoever comes second waits for the first to commit (ADR 0022), and neither's is lost.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renaming_a_section_and_publishing_a_page_below_it_at_once_gives_the_page_one_route(bool publishFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var page = await Routes.PageAsync(host, "setup", section);
        var other = await Routes.PageAsync(host, "other", section);
        var changeset = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, section, "manuals", changeset)).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, page, "start")).Expect(HttpStatusCode.OK);

        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = changeset }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"entries/{page}/publish", null, r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);

        await AtOnceAsync(host, publishFirst ? PublishAsync : RenameAsync, publishFirst ? RenameAsync : PublishAsync);

        Assert.Equal("/handbooks", await PathsAsync(host, section, changeset));
        Assert.Equal("/handbooks/start", await PathsAsync(host, page, changeset));
        Assert.Equal("/handbooks/other", await PathsAsync(host, other, changeset));
    }

    /// <summary>
    /// The same for a mount page that exists only in the changeset: renaming it moves the changeset's mount, and with it the routes
    /// of the published pages below the published mount, which a story published there at that moment gets as well.
    /// </summary>
    [Theory]
    [InlineData(false, "slug")]
    [InlineData(true, "slug")]
    [InlineData(false, "undo")]
    [InlineData(true, "undo")]
    public async Task Renaming_a_changesets_mount_page_and_publishing_below_the_mount_at_once_gives_the_page_its_route(bool publishFirst, string how)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var settings = await Routes.SettingsAsync(host, news);
        var changeset = await Cs.CreateAsync(host);
        var page = news;
        if (how == "slug")
        {
            // Only drafted, so it has no published route to move away from.
            page = await Entries.CreateAsync(host, Entries.LandingPage("mine", "Mine", "main", root).With("changeset", changeset));
            (await Cs.PatchAsync(host, settings, changeset, new JsonObject { ["newsPage"] = page })).Expect(HttpStatusCode.OK);
        }
        else
        {
            // Published, and back at its published path, with another edit left in the changeset.
            (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["slug"] = "mine", ["heading"] = "Mine" })).Expect(HttpStatusCode.OK);
        }
        var story = await Entries.CreateAsync(host, Routes.Story("story"));
        var slug = how == "slug" ? "renamed" : "news";

        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{page}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = slug }, ["changeset"] = changeset }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"entries/{story}/publish", null, r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, publishFirst ? PublishAsync : RenameAsync, publishFirst ? RenameAsync : PublishAsync);

        Assert.Equal(how == "slug" ? "/renamed/2027/story" : null, await PathsAsync(host, story, changeset));
    }

    /// <summary>
    /// A changeset without a mount of its own gets one at a page while the page is renamed there: whichever is written first, the
    /// mount is at the page's new path, and with it the routes of the published pages below the published mount.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pointing_a_changesets_mount_at_a_page_and_renaming_the_page_at_once_mounts_it_at_the_new_path(bool renameFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAsync(host, Routes.Story("story"));
        await Routes.PublishAsync(host, story);
        var changeset = await Cs.CreateAsync(host);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("mine", "Mine", "main", root).With("changeset", changeset));

        async Task WriteAsync(string entry, string field, string value) => (await host.Authoring.PatchJson($"entries/{entry}",
            new JsonObject { ["set"] = new JsonObject { [field] = value }, ["changeset"] = changeset }, r => r.Headers.Add("Idempotency-Key", field))).Expect(HttpStatusCode.OK);
        Task RenameAsync() => WriteAsync(page, "slug", "renamed");
        Task PointAsync() => WriteAsync(settings, "newsPage", page);
        await AtOnceAsync(host, renameFirst ? RenameAsync : PointAsync, renameFirst ? PointAsync : RenameAsync);

        Assert.Equal("/renamed/2027/story", await PathsAsync(host, story, changeset));
    }

    /// <summary>
    /// Publishing headings of pages another changeset has renamed again while its section is renamed a second time: the publish
    /// waits for the rename's draft-routes lock and must read the section's new path afterwards, for every page in the batch.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Publishing_headings_while_their_section_is_renamed_again_elsewhere_keeps_the_new_path(int pages)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var ids = new List<string>();
        for (var i = 0; i < pages; i++)
        {
            ids.Add(await Routes.PageAsync(host, $"p{i}", section));
        }
        var layer = await Cs.CreateAsync(host, "Layer");
        (await Routes.SlugAsync(host, section, "manuals", layer)).Expect(HttpStatusCode.OK);
        var other = await Cs.CreateAsync(host, "Headings");
        foreach (var id in ids)
        {
            (await Cs.PatchAsync(host, id, layer, new JsonObject { ["slug"] = "drafted-" + id[^4..] })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, id, other, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        }
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"changesets/{other}/publish", new JsonObject(), r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, RenameAsync, PublishAsync);
        foreach (var id in ids)
        {
            Assert.Equal("/handbooks/drafted-" + id[^4..], await PathsAsync(host, id, layer));
        }
    }

    /// <summary>
    /// Publishing headings of pages whose section a changeset renames for the first time: whichever commits first, the pages'
    /// draft routes in that changeset follow the section's new path.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Publishing_headings_while_their_section_is_renamed_for_the_first_time_keeps_the_new_path(int pages, bool publishFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var ids = new List<string>();
        for (var i = 0; i < pages; i++)
        {
            ids.Add(await Routes.PageAsync(host, $"p{i}", section));
        }
        var layer = await Cs.CreateAsync(host, "Layer");
        var other = await Cs.CreateAsync(host, "Headings");
        foreach (var id in ids)
        {
            (await Cs.PatchAsync(host, id, layer, new JsonObject { ["summary"] = "S" })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, id, other, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        }
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"changesets/{other}/publish", new JsonObject(), r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, publishFirst ? PublishAsync : RenameAsync, publishFirst ? RenameAsync : PublishAsync);
        foreach (var id in ids)
        {
            Assert.Equal($"/handbooks/p{ids.IndexOf(id)}", await PathsAsync(host, id, layer));
        }
    }

    /// <summary>
    /// Moving a section in a changeset for the first time while another changeset publishes headings of a page below it:
    /// whichever commits first, the page's draft route in the changeset follows the section's new path.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_headings_while_their_section_is_moved_for_the_first_time_keeps_the_new_path(bool publishFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var other = await Routes.PageAsync(host, "other", root);
        var page = await Routes.PageAsync(host, "p0", section);
        var layer = await Cs.CreateAsync(host, "Layer");
        var headings = await Cs.CreateAsync(host, "Headings");
        (await Cs.PatchAsync(host, page, layer, new JsonObject { ["summary"] = "S" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, headings, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        async Task MoveAsync() => (await host.Authoring.PostJson($"entries/{section}/move",
            new JsonObject { ["parent"] = other, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "move"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"changesets/{headings}/publish", new JsonObject(), r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, publishFirst ? PublishAsync : MoveAsync, publishFirst ? MoveAsync : PublishAsync);
        Assert.Equal("/other/guides/p0", await PathsAsync(host, page, layer));
    }

    /// <summary>
    /// Pointing a changeset's mount settings at another page for the first time while another changeset publishes a heading of
    /// a page drafted below the mount: the page's draft route in the first changeset follows the new mount, whichever commits first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_headings_below_a_mount_pointed_at_another_page_for_the_first_time_keeps_the_new_path(bool publishFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var guides = await Routes.PageAsync(host, "guides", root);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("story"));
        var layer = await Cs.CreateAsync(host, "Layer");
        var headings = await Cs.CreateAsync(host, "Headings");
        (await Cs.PatchAsync(host, story, layer, new JsonObject { ["heading"] = "Drafted" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, story, headings, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        async Task PointAsync() => (await host.Authoring.PatchJson($"entries/{settings}",
            new JsonObject { ["set"] = new JsonObject { ["newsPage"] = guides }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "point"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"changesets/{headings}/publish", new JsonObject(), r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, publishFirst ? PublishAsync : PointAsync, publishFirst ? PointAsync : PublishAsync);
        Assert.Equal("/guides/2027/story", await PathsAsync(host, story, layer));
    }

    /// <summary>
    /// Renaming a category a changeset prefixes product routes with for the first time while another changeset publishes a
    /// heading of a product drafted there: the product's draft route follows the new prefix, whichever commits first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_headings_below_a_reference_prefix_renamed_for_the_first_time_keeps_the_new_path(bool publishFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var roadster = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes },
        });
        var layer = await Cs.CreateAsync(host, "Layer");
        var headings = await Cs.CreateAsync(host, "Headings");
        (await Cs.PatchAsync(host, roadster, layer, new JsonObject { ["name"] = "Drafted" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, roadster, headings, new JsonObject { ["name"] = "New" })).Expect(HttpStatusCode.OK);
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{bikes}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "cycles" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"changesets/{headings}/publish", new JsonObject(), r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, publishFirst ? PublishAsync : RenameAsync, publishFirst ? RenameAsync : PublishAsync);
        Assert.Equal("/products/cycles/roadster", await PathsAsync(host, roadster, layer));
    }

    /// <summary>A publish that only changes a page's visibility takes the global draft-routes lock, so a first rename in a changeset waits for it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_a_visibility_change_while_its_section_is_renamed_for_the_first_time_keeps_the_new_path(bool publishFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var page = await Routes.PageAsync(host, "p0", section);
        var layer = await Cs.CreateAsync(host, "Layer");
        var other = await Cs.CreateAsync(host, "Visibility");
        (await Cs.PatchAsync(host, page, layer, new JsonObject { ["summary"] = "S" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/visibility",
            new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = other })).Expect(HttpStatusCode.OK);
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task PublishAsync() => (await host.Authoring.PostJson($"changesets/{other}/publish", new JsonObject(), r => r.Headers.Add("Idempotency-Key", "publish"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, publishFirst ? PublishAsync : RenameAsync, publishFirst ? RenameAsync : PublishAsync);
        Assert.Equal("/handbooks/p0", await PathsAsync(host, page, layer));
    }

    /// <summary>Discarding a page's draft while its section is renamed there for the first time leaves it at the section's new derived path.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discarding_a_draft_while_its_section_is_renamed_for_the_first_time_keeps_the_new_path(bool renameFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var page = await Routes.PageAsync(host, "p0", section);
        var layer = await Cs.CreateAsync(host, "Layer");
        (await Cs.PatchAsync(host, page, layer, new JsonObject { ["summary"] = "S" })).Expect(HttpStatusCode.OK);
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task DiscardAsync() => (await host.Authoring.PostJson($"entries/{page}/drafts/discard",
            new JsonObject { ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "discard"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, renameFirst ? RenameAsync : DiscardAsync, renameFirst ? DiscardAsync : RenameAsync);
        Assert.Equal("/handbooks/p0", await PathsAsync(host, page, layer));
    }

    /// <summary>An autosave of a page below a section renamed in the same changeset for the first time keeps the section's new path.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Autosaving_below_a_section_renamed_in_the_same_changeset_for_the_first_time_keeps_the_new_path(bool renameFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var page = await Routes.PageAsync(host, "p0", section);
        var layer = await Cs.CreateAsync(host, "Layer");
        (await Cs.PatchAsync(host, page, layer, new JsonObject { ["summary"] = "S" })).Expect(HttpStatusCode.OK);
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task SaveAsync() => (await host.Authoring.PatchJson($"entries/{page}",
            new JsonObject { ["set"] = new JsonObject { ["heading"] = "New" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "save"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, renameFirst ? RenameAsync : SaveAsync, renameFirst ? SaveAsync : RenameAsync);
        Assert.Equal("/handbooks/p0", await PathsAsync(host, page, layer));
    }

    /// <summary>A page created below a section renamed in the same changeset for the first time takes the section's new path.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creating_below_a_section_renamed_in_the_same_changeset_for_the_first_time_takes_the_new_path(bool renameFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var layer = await Cs.CreateAsync(host, "Layer");
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task CreateAsync()
        {
            var body = Entries.LandingPage("n", "N", "main", section).With("changeset", layer);
            (await host.Authoring.PostJson("entries", body, r => r.Headers.Add("Idempotency-Key", "create"))).Expect(HttpStatusCode.Created);
        }
        await AtOnceAsync(host, renameFirst ? RenameAsync : CreateAsync, renameFirst ? CreateAsync : RenameAsync);
        var created = await Database.ScalarTextAsync(host, "SELECT id::text FROM aronia.entries WHERE created_in = $1::uuid", layer);
        Assert.Equal("/handbooks/n", await PathsAsync(host, created!, layer));
    }

    /// <summary>Adding a locale to a page below a section renamed in the same changeset for the first time keeps the new path.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Adding_a_locale_below_a_section_renamed_in_the_same_changeset_for_the_first_time_keeps_the_new_path(bool renameFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("guides", "Guides", author, parent: root));
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("setup", "Setup", author, parent: section));
        var layer = await Cs.CreateAsync(host, "Layer");
        (await Cs.PatchAsync(host, page, layer, new JsonObject { ["summary"] = "S" }, locale: "en")).Expect(HttpStatusCode.OK);
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{section}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "handbooks" }, ["changeset"] = layer }, r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task AddLocaleAsync() => (await host.Authoring.PostJson($"entries/{page}/locales",
            new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "start", ["heading"] = "Start" }, ["changeset"] = layer },
            r => r.Headers.Add("Idempotency-Key", "locale"))).Expect(HttpStatusCode.Created);
        await AtOnceAsync(host, renameFirst ? RenameAsync : AddLocaleAsync, renameFirst ? AddLocaleAsync : RenameAsync);
        Assert.Equal("/en/handbooks/setup", await Database.ScalarTextAsync(host,
            "SELECT path FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND locale = 'en' AND kind = 'canonical'", page, layer));
    }

    /// <summary>
    /// A product anchored to a category that has never been published is created while that category's slug changes in the
    /// same layer: whichever commits first, the new entry's draft route has the category's new path.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Creating_an_anchored_entry_below_a_never_published_category_while_its_slug_changes_takes_the_new_path(bool inChangeset, bool renameFirst)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        await using var host = await Routes.StartAsync();
        var layer = inChangeset ? await Cs.CreateAsync(host, "Layer") : null;
        JsonObject InLayer(JsonObject body) => layer is null ? body : body.With("changeset", layer);
        var category = await Entries.CreateAsync(host, InLayer(new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } }));
        var created = Guid.CreateVersion7().ToString();
        var createBody = InLayer(new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["id"] = created,
            ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = category },
        });
        async Task RenameAsync() => (await host.Authoring.PatchJson($"entries/{category}",
            new JsonObject { ["set"] = new JsonObject { ["slug"] = "cycles" }, ["changeset"] = layer },
            r => r.Headers.Add("Idempotency-Key", "rename"))).Expect(HttpStatusCode.OK);
        async Task CreateAsync() => (await host.Authoring.PostJson("entries", createBody, r => r.Headers.Add("Idempotency-Key", "create"))).Expect(HttpStatusCode.Created);
        await AtOnceHoldingBothAsync(host, renameFirst ? RenameAsync : CreateAsync, renameFirst ? CreateAsync : RenameAsync);
        Assert.Equal("/products/cycles/roadster", await PathsAsync(host, created, layer ?? Guid.Empty.ToString()));
    }

    /// <summary>
    /// Starts two writes at once and holds both after their reads and writes but before either commits: each waits on
    /// the idempotency table unless it is already waiting on the other's layer lock.
    /// </summary>
    private static async Task AtOnceHoldingBothAsync(AroniaTestHost host, Func<Task> one, Func<Task> other)
    {
        Task first, second;
        await using (var blocker = new NpgsqlConnection(host.ConnectionString))
        {
            await blocker.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await using (var command = new NpgsqlCommand("LOCK TABLE aronia.idempotency_keys IN SHARE MODE", blocker, transaction))
            {
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            first = one();
            await WaitingAsync(host, 1);
            second = other();
            await WaitingAsync(host, 2);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await first;
        await second;
    }

    /// <summary>Runs two writes that take the draft-routes lock at once: the first is held at its last step until the second waits for its lock.</summary>
    private static async Task AtOnceAsync(AroniaTestHost host, Func<Task> one, Func<Task> other)
    {
        Task first, second;
        await using (var blocker = new NpgsqlConnection(host.ConnectionString))
        {
            await blocker.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await using (var command = new NpgsqlCommand("LOCK TABLE aronia.idempotency_keys IN SHARE MODE", blocker, transaction))
            {
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            // Each stops where it stores its answer, the last thing it does before it commits.
            first = one();
            await WaitingAsync(host, 1);
            second = other();
            await WaitingAsync(host, 2);
            Assert.True(await TestDb.WaitsForLockAsync(host), "the second waits for the first one's draft-routes lock");
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await first;
        await second;
    }

    private static async Task WaitingAsync(AroniaTestHost host, int transactions)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarAsync(host, "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < transactions)
        {
            Assert.True(DateTime.UtcNow < deadline, $"{transactions} of the host's transactions wait for a lock");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
