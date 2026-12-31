using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>What projecting a draft reads and removes, and that what it leaves out still follows a page that moves.</summary>
public sealed class DraftProjectionCostTests
{
    private static Task<string?> PathAsync(AroniaTestHost host, string entry, string? changeset = null) =>
        Database.ScalarTextAsync(host, "SELECT string_agg(path, ', ' ORDER BY path) FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical'",
            entry, changeset ?? Guid.Empty.ToString());

    /// <summary>Saving a page that stays where it is reads neither the pages below it nor its site's mounts.</summary>
    [Fact]
    public async Task Saving_a_page_that_stays_where_it_is_asks_for_less_than_moving_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        await Routes.SettingsAsync(host, await Routes.PageAsync(host, "news", root));
        var page = await Routes.PageAsync(host, "page", root);
        async Task<long> SaveAsync(JsonObject set) =>
            await Database.StatementsAsync(host, async () => (await Cs.PatchAsync(host, page, null, set)).Expect(HttpStatusCode.OK));
        await SaveAsync(new JsonObject { ["heading"] = "First" });

        var stays = await SaveAsync(new JsonObject { ["heading"] = "Second" });
        var moves = await SaveAsync(new JsonObject { ["slug"] = "elsewhere" });
        var stillAway = await SaveAsync(new JsonObject { ["heading"] = "Third" });

        TestContext.Current.TestOutputHelper?.WriteLine($"stays {stays}, moves {moves}, still away {stillAway}");
        Assert.True(stays <= moves - 3, $"{stays} statements to save a page where it is, {moves} to move it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Drafts_below_a_page_follow_it_away_and_back(bool published)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var page = Entries.LandingPage("page", "Heading", site: "main", parent: root);
        var parent = published ? await Entries.CreateAndPublishAsync(host, page) : await Entries.CreateAsync(host, page);
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", "Heading", site: "main", parent: parent));
        Assert.Equal("/page/child", await PathAsync(host, child));

        (await Routes.SlugAsync(host, parent, "away")).Expect(HttpStatusCode.OK);
        Assert.Equal("/away/child", await PathAsync(host, child));
        (await Cs.PatchAsync(host, parent, null, new JsonObject { ["heading"] = "Still away" })).Expect(HttpStatusCode.OK);
        Assert.Equal("/away/child", await PathAsync(host, child));
        (await Routes.SlugAsync(host, parent, "page")).Expect(HttpStatusCode.OK);
        Assert.Equal("/page/child", await PathAsync(host, child));
    }
}
