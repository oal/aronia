using System.Net;
using System.Text.Json.Nodes;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A response whose tags were collapsed carries <c>x:{site}</c> (docs/spec/06-api.md#caching). A publish that can change
/// a site's content emits it; when a site's entry is referenced by a shared entry, the change can appear on every site,
/// so the event carries every site's budget tag.
/// </summary>
public sealed class CacheTagTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A site's entry and a shared entry that points to it, in the docs site of the test model.</summary>
    private static async Task<(string Target, string Hero)> SharedReferrerAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var target = await Entries.CreateAndPublishAsync(host, Entries.Article("target", "Target", author, parent: root));
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero",
            ["fields"] = new JsonObject
            {
                ["headline"] = "Shared hero",
                ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = target },
            },
        });
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND site_id IS NOT NULL", target));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND site_id IS NULL", hero));
        return (target, hero);
    }

    private static async Task<string[]> LatestTagsAsync(AroniaTestHost host, string type, string entry)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT cache_tags FROM aronia.events WHERE type = $1 AND entry_id = $2::uuid ORDER BY position DESC LIMIT 1",
            type, Guid.Parse(entry));
        var result = new List<string[]>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct), $"no {type} event for {entry}");
        return TestDb.Texts(reader, 0);
    }

    private static void AssertEverySite(string[] tags, string hero)
    {
        Assert.Contains($"e:{hero}", tags);
        Assert.Contains("x:docs", tags);
        Assert.Contains("x:main", tags);
    }

    /// <summary>A shared referrer's response shows the target's stub whenever it changes, so the target's publish must
    /// purge it on every site.</summary>
    [Fact]
    public async Task A_stub_changing_publish_of_an_entry_a_shared_entry_refers_to_emits_every_sites_budget_tag()
    {
        await using var host = await Hosts.StartAsync();
        var (target, hero) = await SharedReferrerAsync(host);
        (await host.Authoring.PatchJson($"entries/{target}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["heading"] = "Target renamed" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        AssertEverySite(await LatestTagsAsync(host, "entry.published", target), hero);
    }

    /// <summary>A target's visibility change changes what a shared referrer shows, on every site it is read from.</summary>
    [Fact]
    public async Task A_visibility_change_of_an_entry_a_shared_entry_refers_to_emits_every_sites_budget_tag()
    {
        await using var host = await Hosts.StartAsync();
        var (target, hero) = await SharedReferrerAsync(host);
        (await host.Authoring.PostJson($"entries/{target}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        AssertEverySite(await LatestTagsAsync(host, "entry.visibilityChanged", target), hero);
    }

    /// <summary>A type's minimum visibility changing recomputes its entries' effective visibility, and a shared
    /// referrer's responses are purged on every site there too.</summary>
    [Fact]
    public async Task A_type_minimum_changing_purges_a_shared_referrer_on_every_site()
    {
        await using var host = await Hosts.StartAsync();
        var (target, hero) = await SharedReferrerAsync(host);
        // As an older manifest, where articles were for members only, left them.
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET effective_visibility = 'members' WHERE type = 'article'");
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE type = 'article'");
        await SchemaPlanTests.PretendAppliedAsync(host, m => SchemaPlanTests.Type(m, "article")["visibility"] = new JsonArray("members"));
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);
        AssertEverySite(await LatestTagsAsync(host, "entry.visibilityChanged", target), hero);
    }
}
