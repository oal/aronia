using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A page's URLs from before its prefix (a category's, a mount's) moved, once its path below the prefix changed too and the
/// prefix moved again (#201; docs/spec/03-content-model.md, reference prefixes).
/// </summary>
public sealed class EarlierPrefixRedirectTests
{
    private static JsonObject Product(string slug, string category) => new()
    {
        ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category },
    };

    private static Task<string> CategoryAsync(AroniaTestHost host, string slug) =>
        Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } });

    private static async Task SetAsync(AroniaTestHost host, string entry, string field, string value, string? locale = null)
    {
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Cs.PatchAsync(host, entry, null, new JsonObject { [field] = value }, locale)).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, entry);
    }

    private static async Task<string> UrlAsync(AroniaTestHost host, string entry)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.kind = 'canonical' AND r.entry_id = $1::uuid", entry);
        return (string)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>The entry a URL leads to through its redirects; the last status and reason when it leads to none.</summary>
    private static async Task<string> FollowAsync(AroniaTestHost host, string url)
    {
        for (var hop = 0; ; hop++)
        {
            Assert.True(hop < 6, $"'{url}' keeps redirecting");
            var reply = await Routes.ResolveAsync(host, url);
            if (reply.Status != HttpStatusCode.OK)
            {
                return $"{(int)reply.Status} {(string?)reply.Json["reason"]}";
            }
            if ((string?)reply.Json["entry"]?["id"] is { } entry)
            {
                return entry;
            }
            url = (string)reply.Json["location"]!;
        }
    }

    [Fact]
    public async Task A_page_renamed_between_moves_of_its_category_is_found_at_every_url_it_had()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var product = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var urls = new List<string> { await UrlAsync(host, product) };
        foreach (var (entry, slug) in new[] { (bikes, "cycles"), (product, "racer"), (bikes, "wheels"), (product, "tourer"), (bikes, "rides") })
        {
            await SetAsync(host, entry, "slug", slug, entry == bikes ? "en" : null);
            urls.Add(await UrlAsync(host, product));
        }
        Assert.Equal(6, urls.Distinct().Count());
        foreach (var url in urls)
        {
            Assert.Equal(product, await FollowAsync(host, url));
        }
        // Its second path never was below the first prefix, so it left no redirect there.
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command("SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND path = $1", urls[0].Replace("roadster", "racer", StringComparison.Ordinal));
        Assert.Equal(0L, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_page_that_left_its_category_is_found_after_the_category_moves_on()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var product = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        await Entries.CreateAndPublishAsync(host, Product("stays", bikes));
        var first = await UrlAsync(host, product);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await SetAsync(host, product, "category", cars);
        // Another product takes the path below the category's present prefix.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var next = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var second = await UrlAsync(host, next);
        await SetAsync(host, bikes, "slug", "wheels", "en");

        Assert.Equal(product, await FollowAsync(host, first));
        Assert.Equal(next, await FollowAsync(host, second));
    }

    [Fact]
    public async Task An_unpublished_page_is_gone_at_its_urls_from_before_its_prefix_moved()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var product = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        await Entries.CreateAndPublishAsync(host, Product("stays", bikes));
        var first = await UrlAsync(host, product);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        (await host.Authoring.PostConfirmed($"entries/{product}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        await SetAsync(host, bikes, "slug", "wheels", "en");

        Assert.Equal("404 gone", await FollowAsync(host, first));
    }

    [Fact]
    public async Task A_mounted_page_renamed_between_moves_of_its_mount_is_found_at_its_first_url()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var first = await UrlAsync(host, story);
        await SetAsync(host, news, "slug", "stories");
        await SetAsync(host, story, "slug", "retold");
        await SetAsync(host, news, "slug", "archive");

        Assert.Equal(story, await FollowAsync(host, first));
    }
}
