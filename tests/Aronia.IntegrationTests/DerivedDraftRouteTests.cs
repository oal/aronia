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
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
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
            first = publishFirst ? PublishAsync() : RenameAsync();
            await WaitingAsync(host, 1);
            second = publishFirst ? RenameAsync() : PublishAsync();
            await WaitingAsync(host, 2);
            Assert.True(await TestDb.WaitsForLockAsync(host), "the second waits for the first one's draft-routes lock");
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await first;
        await second;

        Assert.Equal("/handbooks", await PathsAsync(host, section, changeset));
        Assert.Equal("/handbooks/start", await PathsAsync(host, page, changeset));
        Assert.Equal("/handbooks/other", await PathsAsync(host, other, changeset));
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
