using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Preview stacks over the Query API (docs/spec/03-content-model.md#preview): drafts read through the same engine as published content.</summary>
public sealed class PreviewTests
{
    internal static async Task<string> PreviewTokenAsync(AroniaTestHost host, string site, bool shared, params string[] changesets)
    {
        var body = new JsonObject { ["site"] = site, ["shared"] = shared, ["changesets"] = new JsonArray([.. changesets.Select(c => (JsonNode)c)]) };
        return (string)(await host.Authoring.PostJson("preview-tokens", body)).Expect(HttpStatusCode.Created).Json["secret"]!;
    }

    internal static Action<HttpRequestMessage> With(string token) => r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static List<string> Ids(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    private static string? Heading(Reply reply) => (string?)reply.Json["entry"]?["fields"]?["heading"];

    [Fact]
    public async Task An_entry_drafted_in_two_layers_previews_with_both_layers_changes_merged()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var cs = await Cs.CreateAsync(host);
        // The shared draft sets the heading and renames the parent page; the changeset sets the summary and drafts a child.
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Shared heading", ["slug"] = "a2" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["summary"] = "From the changeset" })).Expect(HttpStatusCode.OK);
        var draft = Entries.LandingPage("child", "Child", site: "main", parent: pages[0]);
        draft["changeset"] = cs;
        var child = (string)(await host.Authoring.PostJson("entries", draft)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var token = await PreviewTokenAsync(host, "main", shared: true, cs);

        var page = (await host.Query.GetJson("sites/main/resolve?path=/a2", With(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("Shared heading", Heading(page));
        Assert.Equal("From the changeset", (string?)page.Json["entry"]!["fields"]!["summary"]);
        // The old path redirects to the new one, as route history would after publishing.
        Assert.Equal("/a2", (string?)(await host.Query.GetJson("sites/main/resolve?path=/a", With(token))).Expect(HttpStatusCode.OK).Json["location"]);
        // The child drafted in the changeset sits under the parent's path from the shared draft.
        var below = (await host.Query.GetJson("sites/main/resolve?path=/a2/child", With(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(child, (string?)below.Json["entry"]!["id"]);
        Assert.Equal(["/", "/a2"], below.Json["breadcrumbs"]!.AsArray().Select(c => (string?)c!["sys"]!["url"]));
        // Listings filter on the merged documents.
        var listed = (await host.Query.GetJson("entries?site=main&type=landingPage&where[summary][exists]=true&select=heading,summary", With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([pages[0]], Ids(listed));
        Assert.Equal("Shared heading", (string?)listed["items"]![0]!["fields"]!["heading"]);
        // Batch sub-queries share the overlay.
        var batch = new JsonObject
        {
            ["page"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/a2" } },
            ["routes"] = new JsonObject { ["routes"] = new JsonObject { ["site"] = "main" } },
        };
        var reply = (await host.Query.PostJson("batch", batch, With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("From the changeset", (string?)reply["page"]!["entry"]!["fields"]!["summary"]);
        Assert.Contains("/a2/child", reply["routes"]!["items"]!.AsArray().Select(r => (string?)r!["path"]));
        // Each layer alone still reads as it has the entry.
        var sharedOnly = await PreviewTokenAsync(host, "main", shared: true);
        Assert.Null((string?)(await host.Query.GetJson("sites/main/resolve?path=/a2", With(sharedOnly))).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_shared_draft_is_visible_with_a_preview_token_only_and_never_cached()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["heading"] = "Draft A" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTokenAsync(host, "main", shared: true);

        var published = (await host.Query.GetJson("sites/main/resolve?path=/a")).Expect(HttpStatusCode.OK);
        Assert.Equal("Heading a", Heading(published));
        var preview = (await host.Query.GetJson("sites/main/resolve?path=/a", With(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("Draft A", Heading(preview));
        Assert.Equal("changed", (string?)preview.Json["entry"]!["sys"]!["status"]);
        Assert.True(preview.Response.Headers.CacheControl!.Private);
        Assert.True(preview.Response.Headers.CacheControl.NoStore);
        Assert.Contains($"e:{pages[0]}", preview.Header("Cache-Tag")!.Split(','));

        var entry = (await host.Query.GetJson($"entries/{pages[0]}?site=main", With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Draft A", (string?)entry["fields"]!["heading"]);
        // A preview token is for one site, and the feed lists published changes only.
        (await host.Query.GetJson("entries?site=docs&type=author", With(token))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await host.Query.GetJson("feed?site=main", With(token))).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
    }

    [Fact]
    public async Task Draft_only_pages_and_draft_slug_changes_resolve_in_preview_like_after_a_publish()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a", "b");
        var child = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("c", "Child of a", site: "main", parent: pages[0]));
        var fresh = await Entries.CreateAsync(host, Entries.LandingPage("fresh", "Fresh", site: "main", parent: root));
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["slug"] = "renamed" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTokenAsync(host, "main", shared: true);

        (await host.Query.GetJson("sites/main/resolve?path=/fresh")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        var draftOnly = (await host.Query.GetJson("sites/main/resolve?path=/fresh", With(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(fresh, (string?)draftOnly.Json["entry"]!["id"]);
        Assert.Equal("unpublished", (string?)draftOnly.Json["entry"]!["sys"]!["status"]);
        Assert.Equal("/fresh", (string?)draftOnly.Json["entry"]!["sys"]!["url"]);
        Assert.Equal([root], draftOnly.Json["breadcrumbs"]!.AsArray().Select(c => (string)c!["id"]!));

        // The renamed page and its subtree move in the preview; their old paths redirect, as route history would.
        Assert.Equal(pages[0], (string?)(await host.Query.GetJson("sites/main/resolve?path=/renamed", With(token))).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
        Assert.Equal(child, (string?)(await host.Query.GetJson("sites/main/resolve?path=/renamed/c", With(token))).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
        var old = (await host.Query.GetJson("sites/main/resolve?path=/a", With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("redirect", (string?)old["kind"]);
        Assert.Equal("/renamed", (string?)old["location"]);
        Assert.Equal("/renamed/c", (string?)(await host.Query.GetJson("sites/main/resolve?path=/a/c", With(token))).Expect(HttpStatusCode.OK).Json["location"]);
        (await host.Query.GetJson("sites/main/resolve?path=/renamed")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // Stubs and the tree show the preview too.
        var tree = (await host.Query.GetJson("sites/main/tree?depth=2&select=heading", With(token))).Expect(HttpStatusCode.OK).Json;
        var items = tree["items"]!.AsArray();
        Assert.Equal([root, pages[0], child, pages[1], fresh], items.Select(k => (string)k!["id"]!));
        Assert.Equal([0, 1, 2, 1, 1], items.Select(k => (int)k!["depth"]!));
        Assert.Equal("/renamed", (string?)items[1]!["sys"]!["url"]);
        Assert.Equal("/renamed/c", (string?)items[2]!["sys"]!["url"]);
        var routes = (await host.Query.GetJson("sites/main/routes", With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["/", "/b", "/fresh", "/renamed", "/renamed/c"], routes["items"]!.AsArray().Select(i => (string)i!["path"]!).Order(StringComparer.Ordinal));
        var publishedTree = (await host.Query.GetJson("sites/main/tree?depth=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([root, pages[0], pages[1]], publishedTree["items"]!.AsArray().Select(k => (string)k!["id"]!));
    }

    [Fact]
    public async Task Preview_listings_filter_sort_and_page_over_the_stack()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a", "b", "c");
        // Reading minutes: a=10, b=20, c=30 published.
        for (var i = 0; i < pages.Length; i++)
        {
            (await Cs.PatchAsync(host, pages[i], null, new JsonObject { ["readingMinutes"] = (i + 1) * 10 })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{pages[i]}/publish")).Expect(HttpStatusCode.OK);
        }
        var cs = await Cs.CreateAsync(host);
        // The shared draft moves a to the end; the changeset (over it) moves c to the front and takes b down; a new page appears.
        (await Cs.PatchAsync(host, pages[0], null, new JsonObject { ["readingMinutes"] = 40 })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[2], cs, new JsonObject { ["readingMinutes"] = 1 })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{pages[1]}/unpublish", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        var fresh = await Entries.CreateAsync(host, Entries.LandingPage("fresh", "Fresh", site: "main", parent: root, extra: new JsonObject { ["readingMinutes"] = 25 }));

        var published = Ids((await host.Query.GetJson("entries?site=main&type=landingPage&sort=readingMinutes&where[readingMinutes][gte]=5")).Expect(HttpStatusCode.OK).Json);
        Assert.Equal([pages[0], pages[1], pages[2]], published);

        var token = await PreviewTokenAsync(host, "main", shared: true, cs);
        var preview = Ids((await host.Query.GetJson("entries?site=main&type=landingPage&sort=readingMinutes&where[readingMinutes][gte]=1&count=exact", With(token)))
            .Expect(HttpStatusCode.OK).Json);
        Assert.Equal([pages[2], fresh, pages[0]], preview);
        var offsetPage = (await host.Query.GetJson("entries?site=main&type=landingPage&sort=readingMinutes&where[readingMinutes][gte]=1&limit=1&offset=1&count=exact", With(token)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal([fresh], Ids(offsetPage));
        Assert.Equal(3L, (long?)offsetPage["total"]);
        Assert.NotNull(offsetPage["next"]);
        var pastEnd = (await host.Query.GetJson("entries?site=main&type=landingPage&sort=readingMinutes&where[readingMinutes][gte]=1&limit=2&offset=3&count=exact", With(token)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Ids(pastEnd));
        Assert.Equal(3L, (long?)pastEnd["total"]);
        Assert.Null(pastEnd["next"]);
        var paged = new List<string>();
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson($"entries?site=main&type=landingPage&sort=-readingMinutes&where[readingMinutes][gte]=1&limit=1{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}",
                With(token))).Expect(HttpStatusCode.OK).Json;
            paged.AddRange(Ids(page));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal([pages[0], fresh, pages[2]], paged);

        // The changeset alone: the shared draft doesn't apply; b is gone and c first.
        var csOnly = await PreviewTokenAsync(host, "main", shared: false, cs);
        Assert.Equal([pages[2], pages[0]], Ids((await host.Query.GetJson("entries?site=main&type=landingPage&sort=readingMinutes&where[readingMinutes][gte]=1", With(csOnly)))
            .Expect(HttpStatusCode.OK).Json));
        (await host.Query.GetJson("sites/main/resolve?path=/b", With(csOnly))).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        Assert.Equal("Heading b", Heading((await host.Query.GetJson("sites/main/resolve?path=/b")).Expect(HttpStatusCode.OK)));
    }

    [Fact]
    public async Task A_category_slug_drafted_in_a_layer_moves_the_paths_below_it_in_preview()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var roadster = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes },
        });
        var cruiser = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "cruiser", ["name"] = "Cruiser", ["category"] = bikes },
        });
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, bikes, cs, new JsonObject { ["slug"] = "cycles" })).Expect(HttpStatusCode.OK);
        // A product drafted in the same layer takes the layer's prefix too.
        (await Cs.PatchAsync(host, cruiser, cs, new JsonObject { ["name"] = "Cruiser 2" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTokenAsync(host, "main", shared: false, cs);

        var moved = (await host.Query.GetJson("sites/main/resolve?path=/products/cycles/roadster", With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(roadster, (string?)moved["entry"]!["id"]);
        Assert.Equal("/products/cycles/roadster", (string?)moved["entry"]!["sys"]!["url"]);
        Assert.Equal(cruiser, (string?)(await host.Query.GetJson("sites/main/resolve?path=/products/cycles/cruiser", With(token))).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
        Assert.Equal("/products/cycles/roadster", (string?)(await host.Query.GetJson("sites/main/resolve?path=/products/bikes/roadster", With(token))).Expect(HttpStatusCode.OK).Json["location"]);
        // Published reads are untouched.
        Assert.Equal(roadster, (string?)(await host.Query.GetJson("sites/main/resolve?path=/products/bikes/roadster")).Expect(HttpStatusCode.OK).Json["entry"]!["id"]);

        // Abandoning the changeset takes the derived routes away.
        (await host.Authoring.PostConfirmed($"changesets/{cs}/abandon")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid", cs));
    }
}

/// <summary>The overlay's rules for what lower layers change (ADR 0013): structural changes, mounts, and its limit.</summary>
public sealed class StackOverlayTests
{
    private static Action<HttpRequestMessage> With(string token) => PreviewTests.With(token);

    private static async Task<(HttpStatusCode Status, string? Id, string? Heading)> ReadAsync(AroniaTestHost host, string path, string? token)
    {
        var reply = await host.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString(path)}", token is null ? null : With(token));
        return (reply.Status, (string?)reply.Json["entry"]?["id"], (string?)reply.Json["entry"]?["fields"]?["heading"]);
    }

    [Theory]
    [InlineData("unpublish")]
    [InlineData("delete")]
    public async Task A_lower_layer_taking_an_entry_down_previews_as_publishing_the_layers_in_order_does(string action)
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "x");
        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        (await host.Authoring.PostJson($"entries/{pages[0]}/{action}", new JsonObject { ["changeset"] = lower })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[0], upper, new JsonObject { ["summary"] = "From upper" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, lower, upper);
        var preview = await ReadAsync(host, "/x", token);

        // Publishing in order: an unpublished entry's draft in a later changeset puts it back (with that changeset's
        // change); a deleted entry's draft can't be published, so it stays deleted.
        (await host.Authoring.PostJson($"changesets/{lower}/publish")).Expect(HttpStatusCode.OK);
        var second = await host.Authoring.PostJson($"changesets/{upper}/publish");
        Assert.Equal(action == "delete" ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK, second.Status);
        var published = await ReadAsync(host, "/x", null);
        Assert.Equal(action == "delete" ? HttpStatusCode.NotFound : HttpStatusCode.OK, published.Status);
        Assert.Equal(published, preview);
    }

    /// <summary>
    /// A localized entry taken down in a lower layer comes back in a locale only when the higher layers draft every part it
    /// needs to be live there: the invariant part and the locale's variant after a whole-entry unpublish, the variant
    /// after a variant's. Otherwise publishing in order leaves it down (or refuses the higher publish), and so does the preview.
    /// </summary>
    [Theory]
    [InlineData(null, "invariant")]
    [InlineData(null, "en")]
    [InlineData(null, "invariant,en")]
    [InlineData("nb", "en")]
    [InlineData("nb", "nb")]
    [InlineData("nb", "invariant")]
    public async Task A_lower_unpublish_of_a_localized_entry_holds_per_locale_unless_the_higher_layers_draft_what_it_needs(string? unpublished, string drafted)
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var page = await Entries.CreateAsync(host, Entries.Article("x", "X", author, parent: root));
        (await host.Authoring.PostJson($"entries/{page}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "X nb" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);

        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        var unpublish = new JsonObject { ["changeset"] = lower };
        if (unpublished is not null)
        {
            unpublish["locales"] = new JsonArray(unpublished);
        }
        (await host.Authoring.PostJson($"entries/{page}/unpublish", unpublish)).Expect(HttpStatusCode.OK);
        foreach (var part in drafted.Split(','))
        {
            var set = part == "invariant" ? new JsonObject { ["publishedOn"] = "2027-06-01" } : new JsonObject { ["heading"] = $"Upper {part}" };
            (await Cs.PatchAsync(host, page, upper, set, part == "invariant" ? "en" : part)).Expect(HttpStatusCode.OK);
        }
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, lower, upper);
        var preview = new[] { await DocsReadAsync(host, "/en/x", token), await DocsReadAsync(host, "/nb/x", token) };

        (await host.Authoring.PostJson($"changesets/{lower}/publish")).Expect(HttpStatusCode.OK);
        await host.Authoring.PostJson($"changesets/{upper}/publish");
        var published = new[] { await DocsReadAsync(host, "/en/x", null), await DocsReadAsync(host, "/nb/x", null) };
        Assert.Equal(published, preview);
        // The cases' expectations, so the comparison above can't pass by both sides being wrong the same way.
        var enLive = unpublished == "nb" || drafted == "invariant,en";
        var nbLive = unpublished == "nb" && drafted == "nb";
        Assert.Equal(enLive, published[0].Status == HttpStatusCode.OK);
        Assert.Equal(nbLive, published[1].Status == HttpStatusCode.OK);
    }

    private static async Task<(HttpStatusCode Status, string? Id, string? Heading, string? PublishedOn)> DocsReadAsync(AroniaTestHost host, string path, string? token)
    {
        var reply = await host.Query.GetJson($"sites/docs/resolve?path={Uri.EscapeDataString(path)}", token is null ? null : With(token));
        var entry = reply.Json["entry"];
        return (reply.Status, (string?)entry?["id"], (string?)entry?["fields"]?["heading"], (string?)entry?["fields"]?["publishedOn"]);
    }

    [Fact]
    public async Task A_mount_moved_in_a_lower_layer_holds_for_pages_a_higher_layer_drafts()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("tale"));
        var both = await Entries.CreateAndPublishAsync(host, Routes.Story("saga"));
        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        // The lower layer moves the mount; the upper one edits a story under it, and another story both layers draft.
        (await Routes.SlugAsync(host, news, "blog", lower)).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, story, upper, new JsonObject { ["heading"] = "From upper" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, both, lower, new JsonObject { ["heading"] = "Lower heading" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, both, upper, new JsonObject { ["publishedOn"] = "2027-05-01" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, lower, upper);
        var preview = new[] { await ReadAsync(host, "/blog/2027/tale", token), await ReadAsync(host, "/blog/2027/saga", token) };
        Assert.Equal((HttpStatusCode.OK, story, "From upper"), preview[0]);
        Assert.Equal((HttpStatusCode.OK, both, "Lower heading"), preview[1]);
        Assert.NotEqual(story, (await ReadAsync(host, "/news/2027/tale", token)).Id);

        (await host.Authoring.PostJson($"changesets/{lower}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{upper}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(preview[0], await ReadAsync(host, "/blog/2027/tale", null));
        Assert.Equal(preview[1], await ReadAsync(host, "/blog/2027/saga", null));
    }

    [Fact]
    public async Task Above_the_overlay_limit_the_rest_read_as_their_highest_layer_has_them_with_a_warning()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:OverlayLimit"] = "1" });
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c");
        var cs = await Cs.CreateAsync(host);
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Shared" })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, page, cs, new JsonObject { ["summary"] = "Changeset" })).Expect(HttpStatusCode.OK);
        }
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, cs);
        var reply = (await host.Query.GetJson("entries?site=main&type=landingPage&select=heading,summary&sort=title", With(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("limited; left-out=2", reply.Header("Aronia-Overlay"));
        Assert.Equal("overlayLimited", (string?)reply.Json["meta"]!["warnings"]![0]!["code"]);
        // One entry is merged (both layers' changes); the other two read as the changeset has them (its summary, not the shared heading).
        var items = reply.Json["items"]!.AsArray().Where(i => (string?)i!["fields"]!["summary"] == "Changeset").ToList();
        Assert.Equal(3, items.Count);
        Assert.Equal(1, items.Count(i => (string?)i!["fields"]!["heading"] == "Shared"));

        // Batches say so too; reads without an overlap don't.
        var batch = (await host.Query.PostJson("batch", new JsonObject { ["a"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage" } } }, With(token)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal("overlayLimited", (string?)batch.Json["meta"]!["warnings"]![0]!["code"]);
        Assert.Null((await host.Query.GetJson("entries?site=main&type=landingPage")).Expect(HttpStatusCode.OK).Json["meta"]!["warnings"]);
    }

    /// <summary>
    /// Layers that change an entry together, where one of them alone has no document of it (#270): the entry was never
    /// published, and a changeset writes its invariant part or moves the page while the variants are only in the shared
    /// drafts, or adds a variant while the invariant part is only there.
    /// </summary>
    [Theory]
    [InlineData("author's invariant part")]
    [InlineData("author's variant")]
    [InlineData("invariant part")]
    [InlineData("variant")]
    [InlineData("move")]
    [InlineData("variant, with a page below in each changeset")]
    public async Task A_layer_that_has_no_document_of_an_entry_of_its_own_previews_its_change(string change)
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("section", "Section", author, parent: root));
        var lower = await Cs.CreateAsync(host, "Lower");
        var upper = await Cs.CreateAsync(host, "Upper");
        var shared = new List<string>();
        async Task<string> SharedAsync(JsonObject body)
        {
            shared.Add(await Entries.CreateAsync(host, body));
            return shared[^1];
        }
        async Task AddNbAsync(string entry, string changeset, JsonObject fields) =>
            (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = fields, ["changeset"] = changeset })).Expect(HttpStatusCode.Created);
        async Task PatchAsync(string entry, string? changeset, JsonObject set, string locale = "en") =>
            (await Cs.PatchAsync(host, entry, changeset, set, locale)).Expect(HttpStatusCode.OK);
        switch (change)
        {
            case "author's invariant part":
            {
                var per = await SharedAsync(new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Per" } });
                await PatchAsync(per, null, new JsonObject { ["bio"] = "Shared draft" });
                await PatchAsync(per, lower, new JsonObject { ["handle"] = "per-n" });
                break;
            }
            case "author's variant":
            {
                var per = await SharedAsync(new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Per" } });
                await AddNbAsync(per, lower, new JsonObject { ["bio"] = "Fra endringssettet" });
                break;
            }
            case "invariant part":
                await PatchAsync(await SharedAsync(Entries.Article("x", "X", author, parent: root)), lower, new JsonObject { ["related"] = new JsonObject { ["id"] = section } });
                break;
            case "variant":
                await AddNbAsync(await SharedAsync(Entries.Article("x", "X", author, parent: root)), lower, new JsonObject { ["slug"] = "x", ["heading"] = "X nb" });
                break;
            case "move":
            {
                var page = await SharedAsync(Entries.Article("x", "X", author, parent: root));
                (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = section, ["changeset"] = lower })).Expect(HttpStatusCode.OK);
                break;
            }
            case "variant, with a page below in each changeset":
            {
                var page = await SharedAsync(Entries.Article("x", "X", author, parent: root));
                await AddNbAsync(page, lower, new JsonObject { ["slug"] = "x", ["heading"] = "X nb" });
                foreach (var changeset in new[] { lower, upper })
                {
                    var name = changeset == lower ? "lower" : "upper";
                    await Entries.CreateAsync(host, Entries.Article(name, name, author, parent: page, locale: "nb").With("changeset", changeset));
                }
                break;
            }
        }

        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true, lower, upper);
        var preview = await SiteAsync(host, token);
        foreach (var id in shared)
        {
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"changesets/{lower}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{upper}/publish")).Expect(HttpStatusCode.OK);
        var published = await SiteAsync(host, await PreviewTests.PreviewTokenAsync(host, "docs", shared: true));
        Assert.Equal(published, preview);
    }

    /// <summary>The docs site's authors, articles, routes and tree in both locales, a line for each, without what only a publish sets.</summary>
    private static async Task<List<string>> SiteAsync(AroniaTestHost host, string token)
    {
        var lines = new List<string>();
        foreach (var read in new[] { "entries?site=docs&type=author&sort=title", "entries?site=docs&type=article&sort=title", "sites/docs/routes?limit=50", "sites/docs/tree?depth=5" })
        {
            foreach (var locale in read.Contains("routes", StringComparison.Ordinal) ? [""] : new[] { "&locale=en", "&locale=nb" })
            {
                foreach (var item in (await host.Query.GetJson(read + locale, With(token))).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())
                {
                    if (item!["sys"] is JsonObject sys)
                    {
                        foreach (var key in new[] { "version", "status", "publishedAt", "firstPublishedAt", "updatedAt" })
                        {
                            sys.Remove(key);
                        }
                    }
                    ((JsonObject)item).Remove("lastModified");
                    lines.Add($"{read}{locale}: {item.ToJsonString()}");
                }
            }
        }
        return lines;
    }
}
