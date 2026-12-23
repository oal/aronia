using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>How long a page's path may be and how deep its tree (docs/spec/03-content-model.md#routes): the same on every storage.</summary>
public sealed class PathLimitTests
{
    /// <summary>A slug that doesn't compress: an index's own limit is on what it stores.</summary>
    private static string Slug(int length) => string.Concat(Enumerable.Range(0, (length / 32) + 1).Select(_ => Guid.NewGuid().ToString("n")))[..length];

    private static async Task<string> DraftAsync(AroniaTestHost host, string slug, string? parent, string? changeset = null)
    {
        var body = Entries.LandingPage(slug, "Heading", site: "main", parent: parent);
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return (string)(await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
    }

    [Fact]
    public async Task A_page_whose_path_is_too_long_is_a_draft_without_a_url_and_isnt_published()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        // The root is at "/": the slash and 2047 characters are 2048 bytes.
        var longest = Slug(2047);
        var fits = await DraftAsync(host, longest, root);
        await Routes.PublishAsync(host, fits);
        Assert.Equal(fits, await Routes.EntryAtAsync(host, "/" + longest));

        var over = await DraftAsync(host, "a", fits);
        var below = await DraftAsync(host, "b", over);
        foreach (var id in new[] { over, below })
        {
            var entry = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
            Assert.Null((string?)(entry["entry"] ?? entry)["sys"]?["url"]);
        }
        var problem = (await host.Authoring.PostJson($"entries/{over}/publish", null)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "pathTooLong");
        Assert.Equal("/fields/slug", (string?)problem["errors"]![0]!["pointer"]);

        // A shorter one, and it has a URL again, as the page below it has.
        (await Routes.SlugAsync(host, fits, "short")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, fits);
        await Routes.PublishAsync(host, over);
        await Routes.PublishAsync(host, below);
        Assert.Equal(below, await Routes.EntryAtAsync(host, "/short/a/b"));
    }

    [Fact]
    public async Task A_change_that_makes_a_page_below_it_too_long_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage(Slug(1500), "Page", site: "main", parent: section));
        var slug = Slug(1000);
        (await Routes.SlugAsync(host, section, slug)).Expect(HttpStatusCode.OK);
        var problem = (await host.Authoring.PostJson($"entries/{section}/publish", null)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "pathTooLong");
        Assert.Contains(page, (string?)problem["detail"], StringComparison.Ordinal);

        // In a changeset, which says so when it is validated.
        var changeset = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, section, slug, changeset)).Expect(HttpStatusCode.OK);
        var validated = (await host.Authoring.PostJson($"changesets/{changeset}/validate", null)).Expect(HttpStatusCode.OK).Body!.ToJsonString();
        Assert.Contains("pathTooLong", validated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mount_that_makes_a_page_below_it_too_long_isnt_moved()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var slug = Slug(1500);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story(slug));
        (await Routes.SlugAsync(host, news, Slug(1000))).Expect(HttpStatusCode.OK);
        var problem = (await host.Authoring.PostJson($"entries/{news}/publish", null)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "pathTooLong");
        Assert.Contains(story, (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal(story, await Routes.EntryAtAsync(host, $"/news/2027/{slug}"));
        (await Routes.SlugAsync(host, news, Slug(500))).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);
    }

    [Fact]
    public async Task A_page_is_published_at_most_64_levels_below_the_root()
    {
        await using var host = await Hosts.StartAsync();
        var pages = new List<string>();
        var changeset = await Cs.CreateAsync(host);
        for (var i = 0; i <= RoutePaths.MaxDepth; i++)
        {
            pages.Add(await DraftAsync(host, $"p{i}", pages.LastOrDefault(), changeset));
        }
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(pages[^1], await Routes.EntryAtAsync(host, string.Concat(Enumerable.Range(1, RoutePaths.MaxDepth).Select(i => $"/p{i}"))));

        var over = await host.Authoring.PostJson("entries", Entries.LandingPage("over", "Heading", site: "main", parent: pages[^1]));
        var refused = over.Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
        Assert.Equal("/parent", (string?)refused["errors"]![0]!["pointer"]);

        // Nor does a move bring a page there with the page above it, now or in a changeset, where a page only it has counts too.
        var section = await Routes.PageAsync(host, "section", pages[0]);
        var moving = await Cs.CreateAsync(host);
        await DraftAsync(host, "child", section, moving);
        (await Routes.MoveAsync(host, section, new JsonObject { ["parent"] = pages[^2], ["changeset"] = moving })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
        (await Routes.MoveAsync(host, section, new JsonObject { ["parent"] = pages[^3], ["changeset"] = moving })).Expect(HttpStatusCode.OK);
        await Routes.PageAsync(host, "child", section);
        (await Routes.MoveAsync(host, section, new JsonObject { ["parent"] = pages[^2] })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
        // A page that isn't published yet is moved as any other.
        var draft = await DraftAsync(host, "draft", pages[0]);
        await DraftAsync(host, "below", draft);
        (await Routes.MoveAsync(host, draft, new JsonObject { ["parent"] = pages[^2] })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeTooDeep");
        (await Routes.MoveAsync(host, draft, new JsonObject { ["parent"] = pages[^3] })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public void A_paths_length_is_counted_in_bytes()
    {
        Assert.False(RoutePaths.IsTooLong("/" + new string('a', 2047)));
        Assert.True(RoutePaths.IsTooLong("/" + new string('a', 2048)));
        Assert.False(RoutePaths.IsTooLong("/" + new string('å', 1023)));
        Assert.True(RoutePaths.IsTooLong("/" + new string('å', 1024)));
        // Reading one is bounded in characters, so a page that had a longer path before there was a limit keeps answering.
        Assert.NotNull(RoutePaths.Normalize("/" + new string('山', 700)));
        Assert.Null(RoutePaths.Normalize("/" + new string('山', 2048)));
    }
}
