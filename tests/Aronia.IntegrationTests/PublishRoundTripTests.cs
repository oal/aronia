using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A changeset's dry run and publish ask the database the same number of things however many entries of a kind it holds:
/// what they ask about an entry is read for all of them at once, and nothing in the write loop reads (docs/perf/v1.md).
/// </summary>
public sealed class PublishRoundTripTests
{
    [Theory]
    [InlineData("new")]
    [InlineData("moved")]
    [InlineData("sections")]
    [InlineData("renamed")]
    [InlineData("stories")]
    [InlineData("renamedStories")]
    public async Task Publishing_a_changeset_does_not_read_for_each_entry(string kind)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read and written is decided in the core, for both storages.");
        await using var host = await Routes.StartAsync();
        var home = await Routes.PageAsync(host, "home");
        var blog = await Routes.PageAsync(host, "blog", home);
        await Routes.SettingsAsync(host, blog);
        var trips = new Dictionary<int, long[]>();
        foreach (var size in new[] { 4, 24 })
        {
            var changeset = await Cs.CreateAsync(host);
            for (var i = 0; i < size; i++)
            {
                var name = $"{size}-{i}";
                switch (kind)
                {
                    case "new":
                        await Entries.CreateAsync(host, Entries.LandingPage($"new-{name}", "New", "main", blog).With("changeset", changeset));
                        break;
                    case "moved" or "sections":
                        // Each under a parent of its own, and in "sections" with a page below it that goes along.
                        var from = await Routes.PageAsync(host, $"from-{name}", blog);
                        var to = await Routes.PageAsync(host, $"to-{name}", blog);
                        var page = await Routes.PageAsync(host, "page", from);
                        if (kind == "sections")
                        {
                            await Routes.PageAsync(host, "below", page);
                        }
                        (await Routes.MoveAsync(host, page, new JsonObject { ["parent"] = to, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
                        break;
                    case "renamed":
                        var section = await Routes.PageAsync(host, $"section-{name}", blog);
                        await Routes.PageAsync(host, "below", section);
                        (await Routes.SlugAsync(host, section, $"renamed-{name}", changeset)).Expect(HttpStatusCode.OK);
                        break;
                    case "stories":
                        await Entries.CreateAsync(host, Routes.Story($"story-{name}").With("changeset", changeset));
                        break;
                    default:
                        var story = await Entries.CreateAndPublishAsync(host, Routes.Story($"story-{name}"));
                        (await Routes.SlugAsync(host, story, $"again-{name}", changeset)).Expect(HttpStatusCode.OK);
                        break;
                }
            }
            trips[size] =
            [
                await DerivedDraftRouteTests.RoundTripsAsync(host, async () => (await host.Authoring.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK)),
                await DerivedDraftRouteTests.RoundTripsAsync(host, async () => (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK)),
            ];
        }
        Assert.Equal(trips[4], trips[24]);
    }

    /// <summary>
    /// What a publish read ahead about places follows what it writes: a page moved below one that moves too, with a page further
    /// down changed in the same changeset through a page that isn't, and two pages that change places.
    /// </summary>
    [Fact]
    public async Task Places_read_ahead_follow_the_pages_that_move_before_them()
    {
        await using var host = await Routes.StartAsync();
        var home = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", home);
        var b = await Routes.PageAsync(host, "b", home);
        var between = await Routes.PageAsync(host, "between", a);
        var deep = await Routes.PageAsync(host, "deep", between);
        var left = await Routes.PageAsync(host, "left", home);
        var right = await Routes.PageAsync(host, "right", home);
        var x = await Routes.PageAsync(host, "x", left);
        var y = await Routes.PageAsync(host, "y", right);
        var changeset = await Cs.CreateAsync(host);
        foreach (var (page, parent) in new[] { (a, b), (x, right), (y, left) })
        {
            (await Routes.MoveAsync(host, page, new JsonObject { ["parent"] = parent, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        }
        (await Routes.SlugAsync(host, deep, "deeper", changeset)).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, b, "section", changeset)).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal(deep, await Routes.EntryAtAsync(host, "/section/a/between/deeper"));
        Assert.Equal(x, await Routes.EntryAtAsync(host, "/right/x"));
        Assert.Equal(y, await Routes.EntryAtAsync(host, "/left/y"));
        Assert.Equal(0, await Database.ScalarAsync(host, """
            SELECT count(*) FROM aronia.placements p LEFT JOIN aronia.placements above ON above.entry_id = p.parent_id
            WHERE p.tree_path <> coalesce(above.tree_path || '/', '') || cast(p.entry_id AS text)
            """));
    }
}
