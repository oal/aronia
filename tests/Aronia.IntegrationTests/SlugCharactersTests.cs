using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a slug may hold (docs/spec/04-schema.md#field-types): lowercase letters and digits with hyphens and underscores
/// inside, starting and ending with a letter or digit. Every place that matches paths must keep <c>/a_b/…</c> apart from
/// <c>/axb/…</c>, though <c>_</c> is a wildcard in SQL LIKE; both storage providers are tested by the integration suite.
/// </summary>
public sealed class SlugCharactersTests
{
    private static JsonObject Category(string slug) => new()
    {
        ["type"] = "category", ["site"] = "main", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug },
    };

    private static JsonObject Product(string slug, string category) => new()
    {
        ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category },
    };

    [Fact]
    public async Task Published_slugs_accept_underscores_and_repeated_hyphens_and_refuse_dots_and_upper_case()
    {
        await using var host = await Routes.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        foreach (var slug in new[] { "a_b", "a--b", "a__b", "a-_-b", "reports_2023--q4", "axb" })
        {
            var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, site: "main", parent: root, extra: new JsonObject { ["alias"] = slug }));
            Assert.Equal(page, await Routes.EntryAtAsync(host, "/" + slug));
        }
        foreach (var slug in new[] { "v1.2", "A_b", "a_b-", "-a_b", "_a_b", "a_b_" })
        {
            var id = await Entries.CreateAsync(host, Entries.LandingPage(slug, site: "main", parent: root));
            var problem = (await host.Authoring.PostJson($"entries/{id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
            Assert.Equal("/fields/slug", (string?)problem["errors"]![0]!["pointer"]);
            Assert.Contains("'-' and '_' inside", (string?)problem["errors"]![0]!["message"], StringComparison.Ordinal);
        }

        // A field filter's prefix is literal too: a_ matches a_b and its ilk, never axb.
        var listed = (await host.Query.GetJson("entries?site=main&type=landingPage&where[alias][startsWith]=a_&select=slug")).Expect(HttpStatusCode.OK).Json;
        var slugs = listed["items"]!.AsArray().Select(i => (string?)i!["fields"]!["slug"]).ToList();
        Assert.Contains("a_b", slugs);
        Assert.Contains("a__b", slugs);
        Assert.DoesNotContain("axb", slugs);
    }

    [Fact]
    public async Task Renaming_a_page_below_which_an_underscore_and_an_x_differ_moves_only_its_own_subtree_and_its_tags()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var under = await Routes.PageAsync(host, "a_b", root);
        var underChild = await Routes.PageAsync(host, "child", under);
        var other = await Routes.PageAsync(host, "axb", root);
        var otherChild = await Routes.PageAsync(host, "child", other);

        (await Routes.SlugAsync(host, under, "renamed")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, under);

        Assert.Equal(under, await Routes.EntryAtAsync(host, "/renamed"));
        Assert.Equal(underChild, await Routes.EntryAtAsync(host, "/renamed/child"));
        Assert.Equal(("/renamed/child", 301), await Routes.RedirectAsync(host, "/a_b/child"));
        Assert.Equal(other, await Routes.EntryAtAsync(host, "/axb"));
        Assert.Equal(otherChild, await Routes.EntryAtAsync(host, "/axb/child"));

        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.events WHERE entry_id = $1 AND type IN ('entry.published', 'entry.moved') ORDER BY position DESC LIMIT 1",
            Guid.Parse(under)))!)!;
        Assert.Equal([Guid.Parse(underChild)], payload["moved"]!.AsArray().Select(m => Guid.Parse((string)m!)).ToList());
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type IN ('entry.published', 'entry.moved') AND $2 = ANY(cache_tags)",
            Guid.Parse(under), $"e:{underChild}"));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type IN ('entry.published', 'entry.moved') AND $2 = ANY(cache_tags)",
            Guid.Parse(under), $"e:{otherChild}"));
    }

    [Fact]
    public async Task A_prefix_redirect_from_an_underscore_slug_does_not_catch_the_slug_with_an_x()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var other = await Routes.PageAsync(host, "axb", root);
        var otherChild = await Routes.PageAsync(host, "thing", other);
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = "/a_b/*", ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/old" } },
        });

        Assert.Equal(("https://example.com/old/x", 301), await Routes.RedirectAsync(host, "/a_b/x"));
        Assert.Equal(otherChild, await Routes.EntryAtAsync(host, "/axb/thing"));
    }

    [Fact]
    public async Task Reference_prefixes_that_differ_by_an_underscore_and_an_x_do_not_share_their_redirects()
    {
        await using var host = await Routes.StartAsync();
        var under = await Entries.CreateAndPublishAsync(host, Category("a_b"));
        var other = await Entries.CreateAndPublishAsync(host, Category("axb"));
        var first = await Entries.CreateAndPublishAsync(host, Product("roadster", under));
        var second = await Entries.CreateAndPublishAsync(host, Product("roadster", other));
        Assert.Equal(first, await Routes.EntryAtAsync(host, "/products/a_b/roadster"));
        Assert.Equal(second, await Routes.EntryAtAsync(host, "/products/axb/roadster"));

        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, under, changeset, new JsonObject { ["slug"] = "a_b_new" })).Expect(HttpStatusCode.OK);
        Assert.Equal(first, await PreviewAddressTests.AtAsync(host, await PreviewAddressTests.TokenAsync(host, changeset), "/products/a_b_new/roadster"));
        Assert.Equal(first, await Routes.EntryAtAsync(host, "/products/a_b/roadster"));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(first, await Routes.EntryAtAsync(host, "/products/a_b_new/roadster"));
        Assert.Equal(("/products/a_b_new/roadster", 301), await Routes.RedirectAsync(host, "/products/a_b/roadster"));
        Assert.Equal(second, await Routes.EntryAtAsync(host, "/products/axb/roadster"));
    }

    [Fact]
    public async Task A_mount_page_whose_slug_has_an_underscore_moves_only_its_own_stories()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var mount = await Routes.PageAsync(host, "a_b", root);
        await Routes.SettingsAsync(host, mount);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        var other = await Routes.PageAsync(host, "axb", root);
        var otherYear = await Routes.PageAsync(host, "2027", other);
        var otherChild = await Routes.PageAsync(host, "told", otherYear);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/a_b/2027/told"));
        Assert.Equal(otherChild, await Routes.EntryAtAsync(host, "/axb/2027/told"));

        (await Routes.SlugAsync(host, mount, "a_b_moved")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, mount);

        Assert.Equal(story, await Routes.EntryAtAsync(host, "/a_b_moved/2027/told"));
        Assert.Equal(("/a_b_moved/2027/told", 301), await Routes.RedirectAsync(host, "/a_b/2027/told"));
        Assert.Equal(otherChild, await Routes.EntryAtAsync(host, "/axb/2027/told"));
    }

    [Fact]
    public async Task A_slug_with_an_underscore_works_below_a_locale_prefix()
    {
        await using var host = await Routes.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("reports_2023--q4", "Reports", author, parent: root));
        Assert.Equal(article, await Routes.EntryAtAsync(host, "/en/reports_2023--q4", "docs"));
    }

    [Fact]
    public async Task A_redirects_from_accepts_dots_and_upper_case()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "new-page", root);
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = "/Old.Dir/v1.2/Page", ["to"] = new JsonObject { ["kind"] = "internal", ["ref"] = page } },
        });

        Assert.Equal(("/new-page", 301), await Routes.RedirectAsync(host, "/Old.Dir/v1.2/Page"));
    }
}
