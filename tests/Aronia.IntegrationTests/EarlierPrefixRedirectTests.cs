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

    internal static async Task<string> UrlAsync(AroniaTestHost host, string entry)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT CASE WHEN a.id IS NULL THEN r.path ELSE a.path || '/' || r.path END FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.kind = 'canonical' AND r.entry_id = $1::uuid", entry);
        return (string)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>The entry a URL leads to through its redirects; the last status and reason when it leads to none.</summary>
    internal static async Task<string> FollowAsync(AroniaTestHost host, string url, string? preview = null)
    {
        for (var hop = 0; ; hop++)
        {
            Assert.True(hop < 6, $"'{url}' keeps redirecting");
            var reply = await host.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString(url)}", preview is null ? null : PreviewTests.With(preview));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_that_leaves_its_path_as_its_mount_moves_back_is_known_at_its_first_url(bool unpublish)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var first = await UrlAsync(host, story);
        await SetAsync(host, news, "slug", "stories");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, news, changeset, new JsonObject { ["slug"] = "news" })).Expect(HttpStatusCode.OK);
        (unpublish ? await host.Authoring.PostJson($"entries/{story}/unpublish", new JsonObject { ["changeset"] = changeset })
            : await Cs.PatchAsync(host, story, changeset, new JsonObject { ["slug"] = "retold" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(unpublish ? "404 gone" : story, await FollowAsync(host, first));
    }

    [Fact]
    public async Task An_editors_redirect_of_an_earlier_prefix_still_answers_after_a_page_below_it_moves()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var product = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var url = await UrlAsync(host, product);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = url[..url.LastIndexOf('/')] + "/*", ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/old-bikes" } },
        });
        await SetAsync(host, product, "slug", "racer");

        Assert.StartsWith("https://example.com/old-bikes", (string?)(await Routes.ResolveAsync(host, url)).Expect(HttpStatusCode.OK).Json["location"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gone_redirect_of_an_earlier_prefix_does_not_hide_a_pages_own_old_url()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var product = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var url = await UrlAsync(host, product);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = url[..url.LastIndexOf('/')] + "/*", ["status"] = 410 },
        });

        // The editor's gone prefix answers the old URL, before and after the page below is renamed.
        async Task GoneAsync()
        {
            var gone = (await Routes.ResolveAsync(host, url)).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(("gone", "en"), ((string?)gone["kind"], (string?)gone["locale"]));
        }
        await GoneAsync();
        await SetAsync(host, product, "slug", "racer");
        await GoneAsync();
    }

    [Fact]
    public async Task A_url_leads_to_the_last_page_there_when_a_prefix_moves_back_over_it()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var first = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var url = await UrlAsync(host, first);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await SetAsync(host, first, "slug", "racer");
        var second = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        Assert.Equal(first, await FollowAsync(host, url));

        await SetAsync(host, bikes, "slug", "bikes", "en");
        Assert.Equal(url, await UrlAsync(host, second));
        await SetAsync(host, bikes, "slug", "wheels", "en");

        Assert.Equal(second, await FollowAsync(host, url));
    }

    [Fact]
    public async Task A_url_leads_to_the_last_page_there_when_a_mount_moves_back_over_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var first = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var url = await UrlAsync(host, first);
        await SetAsync(host, news, "slug", "stories");
        await SetAsync(host, first, "slug", "retold");
        var second = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        await SetAsync(host, news, "slug", "news");
        await SetAsync(host, news, "slug", "archive");

        Assert.Equal(second, await FollowAsync(host, url));
    }

    [Fact]
    public async Task A_url_that_another_page_has_now_is_left_to_it()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var first = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var url = await UrlAsync(host, first);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        // Another category at the first one's old prefix, with a page at the first page's old URL.
        var next = await CategoryAsync(host, "bikes");
        var second = await Entries.CreateAndPublishAsync(host, Product("roadster", next));
        Assert.Equal(url, await UrlAsync(host, second));
        await SetAsync(host, first, "slug", "racer");
        await SetAsync(host, next, "slug", "wheels", "en");

        Assert.Equal(second, await FollowAsync(host, url));
    }

    [Fact]
    public async Task A_page_first_published_with_its_prefixs_move_never_was_below_the_earlier_prefix()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        await Entries.CreateAndPublishAsync(host, Product("stays", bikes));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, bikes, changeset, new JsonObject { ["slug"] = "cycles" }, "en")).Expect(HttpStatusCode.OK);
        var create = Product("roadster", bikes);
        create["changeset"] = changeset;
        var product = await Entries.CreateAsync(host, create);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var second = await UrlAsync(host, product);
        Assert.EndsWith("/cycles/roadster", second, StringComparison.Ordinal);
        await SetAsync(host, product, "slug", "racer");

        Assert.Equal(product, await FollowAsync(host, second));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND entry_id = $1::uuid", product));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_comparison_and_its_overlay_have_the_path_the_changeset_took_a_page_from(bool unpublish)
    {
        // Enough pages that rows dated alike, whose ids are random within a millisecond on SQLite, can't all come out right by chance.
        const int Pages = 12;
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        await Entries.CreateAndPublishAsync(host, Product("stays", bikes));
        var products = new List<string>();
        for (var i = 0; i < Pages; i++)
        {
            products.Add(await Entries.CreateAndPublishAsync(host, Product($"p-{i}", bikes)));
        }
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await SetAsync(host, bikes, "slug", "wheels", "en");
        var paths = new Dictionary<string, string>();
        foreach (var product in products)
        {
            paths[product] = await UrlAsync(host, product);
        }
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = await Cs.CreateAsync(host);
        foreach (var (product, i) in products.Select((p, i) => (p, i)))
        {
            (unpublish ? await host.Authoring.PostJson($"entries/{product}/unpublish", new JsonObject { ["changeset"] = changeset })
                : await Cs.PatchAsync(host, product, changeset, new JsonObject { ["slug"] = $"renamed-{i}" })).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        var comparison = (await host.Authoring.GetJson($"changesets/{changeset}/compare")).Expect(HttpStatusCode.OK).Json;
        var previous = comparison["entries"]!.AsArray().ToDictionary(e => (string)e!["entry"]!, e => (string?)e!["pages"]!.AsArray().Single()!["previousPath"]);
        Assert.All(products, product => Assert.Equal(paths[product], previous[product]));
        if (unpublish)
        {
            var before = await VersionOverlayTests.TokenAsync(host, changeset, "before", "main");
            foreach (var product in products)
            {
                var resolved = (await host.Query.GetJson($"sites/main/resolve?path={paths[product]}", PreviewTests.With(before))).Expect(HttpStatusCode.OK).Json;
                Assert.Equal(product, (string?)resolved["entry"]?["id"]);
            }
        }
    }

    // A prefix that moves onto a path another prefix left (#278).

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_url_from_before_a_prefix_left_its_path_survives_another_prefix_there(bool oneChangeset, bool otherFirst)
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var shared = await Entries.CreateAndPublishAsync(host, Product("shared", bikes));
        var van = await Entries.CreateAndPublishAsync(host, Product("van", cars));
        var other = await Entries.CreateAndPublishAsync(host, Product("shared", cars));
        var (roadsterUrl, sharedUrl, vanUrl) = (await UrlAsync(host, roadster), await UrlAsync(host, shared), await UrlAsync(host, van));
        if (oneChangeset)
        {
            await MoveTogetherAsync(host, otherFirst ? [(cars, "bikes"), (bikes, "cycles")] : [(bikes, "cycles"), (cars, "bikes")]);
        }
        else
        {
            await SetAsync(host, bikes, "slug", "cycles", "en");
            await SetAsync(host, cars, "slug", "bikes", "en");
        }

        Assert.Equal(roadster, await FollowAsync(host, roadsterUrl));
        Assert.Equal(van, await FollowAsync(host, vanUrl));
        // The other category's page has the URL now, and keeps it once its category moves on.
        Assert.Equal(sharedUrl, await UrlAsync(host, other));
        Assert.Equal(other, await FollowAsync(host, sharedUrl));
        await SetAsync(host, cars, "slug", "trucks", "en");
        Assert.Equal(roadster, await FollowAsync(host, roadsterUrl));
        Assert.Equal(other, await FollowAsync(host, sharedUrl));
        Assert.Equal(van, await FollowAsync(host, vanUrl));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND entry_id = $1::uuid", shared));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prefixes_that_swap_paths_and_swap_back_keep_every_url(bool otherFirst)
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var van = await Entries.CreateAndPublishAsync(host, Product("van", cars));
        var (roadsterUrl, vanUrl) = (await UrlAsync(host, roadster), await UrlAsync(host, van));
        foreach (var (first, second) in new[] { ("cars", "bikes"), ("bikes", "cars"), ("cycles", "trucks") })
        {
            await MoveTogetherAsync(host, otherFirst ? [(cars, second), (bikes, first)] : [(bikes, first), (cars, second)]);
            foreach (var slug in new[] { "bikes", "cars" })
            {
                Assert.Equal(roadster, await FollowAsync(host, roadsterUrl.Replace("bikes", slug, StringComparison.Ordinal)));
                Assert.Equal(van, await FollowAsync(host, vanUrl.Replace("cars", slug, StringComparison.Ordinal)));
            }
        }
    }

    [Fact]
    public async Task A_preview_of_another_prefixs_move_leads_an_old_url_where_publishing_it_does()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var first = await Entries.CreateAndPublishAsync(host, Product("shared", bikes));
        await Entries.CreateAndPublishAsync(host, Product("shared", cars));
        var url = await UrlAsync(host, first);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        // The other category takes the path that the first one's prefix redirect leads to.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, bikes, changeset, new JsonObject { ["slug"] = "wheels" }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, cars, changeset, new JsonObject { ["slug"] = "cycles" }, "en")).Expect(HttpStatusCode.OK);
        var token = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(changeset) }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;

        Assert.Equal(first, await FollowAsync(host, url, token));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(first, await FollowAsync(host, url));
    }

    [Fact]
    public async Task A_prefix_that_returns_to_its_path_after_another_was_there_finds_both_ones_pages()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var shared = await Entries.CreateAndPublishAsync(host, Product("shared", bikes));
        var van = await Entries.CreateAndPublishAsync(host, Product("van", cars));
        await Entries.CreateAndPublishAsync(host, Product("shared", cars));
        var (roadsterUrl, sharedUrl) = (await UrlAsync(host, roadster), await UrlAsync(host, shared));
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await SetAsync(host, cars, "slug", "bikes", "en");
        var vanUrl = await UrlAsync(host, van);
        await SetAsync(host, cars, "slug", "trucks", "en");
        await SetAsync(host, bikes, "slug", "bikes", "en");

        Assert.Equal(roadsterUrl, await UrlAsync(host, roadster));
        Assert.Equal(roadster, await FollowAsync(host, roadsterUrl));
        Assert.Equal(shared, await FollowAsync(host, sharedUrl));
        Assert.Equal(van, await FollowAsync(host, vanUrl));
        await SetAsync(host, bikes, "slug", "wheels", "en");
        Assert.Equal(roadster, await FollowAsync(host, roadsterUrl));
        Assert.Equal(shared, await FollowAsync(host, sharedUrl));
        Assert.Equal(van, await FollowAsync(host, vanUrl));
    }

    [Fact]
    public async Task A_new_category_that_was_at_an_old_prefix_and_moved_on_leaves_the_urls_from_before_it()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var shared = await Entries.CreateAndPublishAsync(host, Product("shared", bikes));
        var (roadsterUrl, sharedUrl) = (await UrlAsync(host, roadster), await UrlAsync(host, shared));
        await SetAsync(host, bikes, "slug", "cycles", "en");
        var next = await CategoryAsync(host, "bikes");
        var second = await Entries.CreateAndPublishAsync(host, Product("shared", next));
        await SetAsync(host, next, "slug", "wheels", "en");

        Assert.Equal(roadster, await FollowAsync(host, roadsterUrl));
        Assert.Equal(second, await FollowAsync(host, sharedUrl));
        // Also when the first category's page leaves its path afterwards.
        await SetAsync(host, shared, "slug", "alone");
        Assert.Equal(second, await FollowAsync(host, sharedUrl));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_that_leaves_as_another_prefix_arrives_is_known_at_its_first_url(bool unpublish)
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        await Entries.CreateAndPublishAsync(host, Product("van", cars));
        var url = await UrlAsync(host, roadster);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, cars, changeset, new JsonObject { ["slug"] = "bikes" }, "en")).Expect(HttpStatusCode.OK);
        (unpublish ? await host.Authoring.PostJson($"entries/{roadster}/unpublish", new JsonObject { ["changeset"] = changeset })
            : await Cs.PatchAsync(host, roadster, changeset, new JsonObject { ["slug"] = "racer" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(unpublish ? "404 gone" : roadster, await FollowAsync(host, url));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_mount_that_comes_to_a_categorys_old_path_leaves_its_products_urls(bool newMount)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var products = await Routes.PageAsync(host, "products", root);
        var news = await Routes.PageAsync(host, "news", products);
        if (!newMount)
        {
            await Routes.SettingsAsync(host, news);
        }
        var bikes = await CategoryAsync(host, "bikes");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        var roadsterUrl = await UrlAsync(host, roadster);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await SetAsync(host, news, "slug", "bikes");
        if (newMount)
        {
            await Routes.SettingsAsync(host, news);
        }
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var storyUrl = await UrlAsync(host, story);
        Assert.StartsWith("/products/bikes/", storyUrl, StringComparison.Ordinal);
        Assert.Equal(roadster, await FollowAsync(host, roadsterUrl));

        // And a category that comes to the mount's.
        await SetAsync(host, news, "slug", "archive");
        await SetAsync(host, bikes, "slug", "bikes", "en");
        Assert.Equal(story, await FollowAsync(host, storyUrl));
        Assert.Equal(roadster, await FollowAsync(host, roadsterUrl));
    }

    [Theory]
    [InlineData("/news/*")]
    [InlineData("/news/2027/*")]
    [InlineData("/news/2027/told")]
    public async Task An_editors_redirect_below_an_old_prefix_still_answers_after_a_mounted_page_below_it_moves(string from)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var url = await UrlAsync(host, story);
        Assert.Equal("/news/2027/told", url);
        await SetAsync(host, news, "slug", "stories");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/old" } },
        });
        await SetAsync(host, story, "slug", "retold");
        Assert.StartsWith("https://example.com/old", (string?)(await Routes.ResolveAsync(host, url)).Expect(HttpStatusCode.OK).Json["location"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_editors_redirect_of_an_old_prefix_still_answers_when_another_prefix_comes_there_and_goes()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        await Entries.CreateAndPublishAsync(host, Product("van", cars));
        var url = await UrlAsync(host, roadster);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = url[..url.LastIndexOf('/')] + "/*", ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/old-bikes" } },
        });
        foreach (var slug in new[] { "bikes", "trucks" })
        {
            await SetAsync(host, cars, "slug", slug, "en");
            Assert.StartsWith("https://example.com/old-bikes", (string?)(await Routes.ResolveAsync(host, url)).Expect(HttpStatusCode.OK).Json["location"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_redirects_end_when_the_prefix_redirect_they_replace_would_have()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await CategoryAsync(host, "bikes");
        var cars = await CategoryAsync(host, "cars");
        var roadster = await Entries.CreateAndPublishAsync(host, Product("roadster", bikes));
        await Entries.CreateAndPublishAsync(host, Product("van", cars));
        var url = await UrlAsync(host, roadster);
        await SetAsync(host, bikes, "slug", "cycles", "en");
        host.Clock.Advance(TimeSpan.FromDays(2 * 365));
        await SetAsync(host, cars, "slug", "bikes", "en");
        Assert.Equal(roadster, await FollowAsync(host, url));
        host.Clock.Advance(TimeSpan.FromDays(364));
        Assert.Equal(roadster, await FollowAsync(host, url));
        host.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal("404 route", await FollowAsync(host, url));
    }

    private static async Task MoveTogetherAsync(AroniaTestHost host, IReadOnlyList<(string Category, string Slug)> moves)
    {
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = await Cs.CreateAsync(host);
        foreach (var (category, slug) in moves)
        {
            (await Cs.PatchAsync(host, category, changeset, new JsonObject { ["slug"] = slug }, "en")).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
    }
}
