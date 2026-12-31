using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>What projecting a draft reads and removes, and that what it leaves out still follows a page that moves.</summary>
public sealed class DraftProjectionCostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    /// <summary>Drafts of several entries go together, each but in the layers it is kept in. A route from another page and a mount aren't theirs.</summary>
    [Fact]
    public async Task Drafts_of_several_entries_are_removed_together_but_in_the_layers_each_keeps()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var settings = await Routes.SettingsAsync(host, section);
        var (one, two) = (await Cs.CreateAsync(host), await Cs.CreateAsync(host));
        var pages = new List<string>();
        foreach (var slug in new[] { "a", "b", "c", "d" })
        {
            var page = await Routes.PageAsync(host, slug, section);
            pages.Add(page);
            foreach (var layer in new[] { null, one, two })
            {
                (await Cs.PatchAsync(host, page, layer, new JsonObject { ["heading"] = "Drafted " + slug })).Expect(HttpStatusCode.OK);
            }
        }
        var derived = await Routes.PageAsync(host, "derived", section);
        (await Routes.SlugAsync(host, section, "renamed", one)).Expect(HttpStatusCode.OK);
        const string other = "SELECT string_agg(entry_id::text || layer_id::text || kind || path, ' ' ORDER BY entry_id, layer_id, kind, path) FROM aronia.draft_routes WHERE derived_from IS NOT NULL OR kind = 'mount'";
        var others = await Database.ScalarTextAsync(host, other);
        Assert.Contains("mount", others, StringComparison.Ordinal);
        Assert.Contains(derived, others, StringComparison.Ordinal);
        Guid first = Guid.Parse(one), second = Guid.Parse(two);
        var keep = new Dictionary<Guid, IReadOnlyCollection<Guid>>
        {
            [Guid.Parse(pages[0])] = [ChangesetRules.SharedLayer, second],
            [Guid.Parse(pages[1])] = [first],
            [Guid.Parse(pages[2])] = [],
            [Guid.Parse(settings)] = [],
            [Guid.Parse(derived)] = [],
        };

        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Content.DeleteDraftDocumentsAsync(new Dictionary<Guid, IReadOnlyCollection<Guid>>(), Ct);
            await session.Content.DeleteDraftDocumentsAsync(keep, Ct);
            await session.CommitAsync(Ct);
        }

        foreach (var table in new[] { "draft_documents", "draft_routes" })
        {
            var own = table == "draft_routes" ? " AND derived_from IS NULL AND kind = 'canonical'" : "";
            for (var i = 0; i < pages.Count; i++)
            {
                Guid[] kept = i == 3 ? [ChangesetRules.SharedLayer, first, second] : [.. keep[Guid.Parse(pages[i])]];
                var layers = await Database.ScalarTextAsync(host, $"SELECT string_agg(l.layer, ' ' ORDER BY l.layer) FROM (SELECT DISTINCT layer_id::text AS layer FROM aronia.{table} WHERE entry_id = $1::uuid{own}) l", pages[i]);
                Assert.Equal(string.Join(' ', kept.Select(k => k.ToString()).Order(StringComparer.Ordinal)), layers ?? "");
            }
        }
        Assert.Equal(others, await Database.ScalarTextAsync(host, other));
    }
}
