using System.Net;
using System.Text.Json.Nodes;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Earlier-prefix redirects cover a page's fallback route as well as its canonical one: a mount moving news -> blog,
/// a story getting its own nb variant with another slug, then the mount moving to tid keeps the old fallback address
/// leading to the page (docs/spec/03-content-model.md#route-history).
/// </summary>
public sealed class FallbackMountRouteHistoryTests
{
    private static async Task<(AroniaTestHost Host, string News, string Story)> StartAsync()
    {
        EditedModel.Use(m =>
        {
            m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!["fallbackRouting"] = "canonical";
        });
        var host = await EditedModel.StartAsync();
        var root = await Routes.PageAsync(host, "home", site: "docs");
        var news = await Routes.PageAsync(host, "news", root, "docs");
        await Routes.SettingsAsync(host, news, "docs");
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("x", site: "docs", locale: "en"));
        return (host, news, story);
    }

    [Fact]
    public async Task A_fallback_pages_old_address_after_its_mount_moves_twice_leads_to_the_page()
    {
        var (host, news, story) = await StartAsync();
        await using var _ = host;
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/nb/news/2027/x", "docs"));

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Routes.SlugAsync(host, news, "blog")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PostJson($"entries/{story}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["fields"] = new JsonObject { ["slug"] = "y", ["heading"] = "Y" },
        })).Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, story);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Routes.SlugAsync(host, news, "tid")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);

        var answer = (await Routes.ResolveAsync(host, "/nb/news/2027/x", "docs")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("redirect", "/nb/tid/2027/y", 301), ((string?)answer["kind"], (string?)answer["location"], (int?)answer["status"]));
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/nb/tid/2027/y", "docs"));
    }

    [Fact]
    public async Task A_fallback_route_behind_a_prefix_redirect_is_known_and_covered_by_it()
    {
        var (host, news, story) = await StartAsync();
        await using var _ = host;
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Routes.SlugAsync(host, news, "blog")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);

        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(TestContext.Current.CancellationToken);
        var rows = await session.Content.GetPathsBehindPrefixRedirectsAsync("docs", "nb", ["/nb/news"], [], host.Clock.GetUtcNow(), TestContext.Current.CancellationToken);
        var row = Assert.Single(rows);
        Assert.Equal(("/nb/news/2027/x", story, 301), (row.Path, row.EntryId.ToString(), row.Status));
        // The prefix redirect still in place covers this fallback page at that path: no redirect of its own is written.
        var history = rows.Select(r => new RouteHistoryRow(r.SiteId, r.Locale, r.Path, r.EntryId, r.LeftKind ?? RouteRow.Canonical, r.CreatedAt, r.ExpiresAt, Replaces: false)
        {
            AnchorPath = r.AnchorPath,
        }).ToList();
        await session.Content.WriteHistoryRedirectsAsync(history, TestContext.Current.CancellationToken);
        await session.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.routes WHERE site_id = 'docs' AND locale = 'nb' AND path = '/nb/news/2027/x' AND kind = 'redirect' AND source_entry_id IS NULL"));
    }
}
