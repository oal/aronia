using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

internal static class JsonExtensions
{
    /// <summary>The object with one more property.</summary>
    public static JsonObject With(this JsonObject body, string key, JsonNode? value)
    {
        body[key] = value;
        return body;
    }
}

internal static class Routes
{
    /// <summary>A host serving every site of the test model, the fallback-routing ones included.</summary>
    public static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddSite<RedirectingSite>().AddSite<CanonicalSite>());

    public static Task<string> PageAsync(AroniaTestHost host, string slug, string? parent = null, string site = "main") =>
        Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, "Heading " + slug, site: site, parent: parent));

    public static Task<Reply> ResolveAsync(AroniaTestHost host, string path, string site = "main") =>
        host.Query.GetJson($"sites/{site}/resolve?path={Uri.EscapeDataString(path)}");

    /// <summary>The entry a path resolves to (null for a redirect or a 404).</summary>
    public static async Task<string?> EntryAtAsync(AroniaTestHost host, string path, string site = "main")
    {
        var reply = await ResolveAsync(host, path, site);
        return reply.Status == HttpStatusCode.OK && (string?)reply.Json["kind"] == "entry" ? (string?)reply.Json["entry"]!["id"] : null;
    }

    /// <summary>Where a path redirects (asserting it does), and the status.</summary>
    public static async Task<(string Location, int Status)> RedirectAsync(AroniaTestHost host, string path, string site = "main")
    {
        var json = (await ResolveAsync(host, path, site)).Expect(HttpStatusCode.OK).Json;
        Assert.True((string?)json["kind"] == "redirect", $"Expected '{path}' to redirect: {json.ToJsonString()}");
        return ((string)json["location"]!, (int)json["status"]!);
    }

    /// <summary>A move, confirmed with its dry run's token when it moves a published page now (M14-A2).</summary>
    public static Task<Reply> MoveAsync(AroniaTestHost host, string entry, JsonObject body) =>
        body.ContainsKey("changeset") ? host.Authoring.PostJson($"entries/{entry}/move", body) : host.Authoring.PostConfirmed($"entries/{entry}/move", body);

    public static Task<Reply> SlugAsync(AroniaTestHost host, string entry, string slug, string? changeset = null)
    {
        var body = new JsonObject { ["set"] = new JsonObject { ["slug"] = slug } };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return host.Authoring.PatchJson($"entries/{entry}", body);
    }

    public static async Task PublishAsync(AroniaTestHost host, string entry, JsonObject? body = null) =>
        (await host.Authoring.PostJson($"entries/{entry}/publish", body)).Expect(HttpStatusCode.OK);

    /// <summary>A published settings singleton for a site, pointing its news page at <paramref name="newsPage"/>.</summary>
    public static Task<string> SettingsAsync(AroniaTestHost host, string newsPage, string site = "main") =>
        Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = site, ["fields"] = new JsonObject { ["newsPage"] = newsPage } });

    public static JsonObject Story(string slug, string publishedOn = "2027-03-01", string site = "main", string? locale = null)
    {
        var body = new JsonObject
        {
            ["type"] = "story",
            ["site"] = site,
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Story " + slug, ["publishedOn"] = publishedOn },
        };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        return body;
    }

    public static async Task<IReadOnlyList<string>> ChildrenInOrderAsync(AroniaTestHost host, string parent)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command("SELECT entry_id::text FROM aronia.placements WHERE parent_id = $1::uuid ORDER BY sort_key", parent);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }
}

/// <summary>The tree: moves (now and in changesets), reorders, tree rules, cycles, and subtree routes.</summary>
public sealed class TreeTests
{
    [Fact]
    public async Task Moving_a_page_moves_its_subtree_and_its_old_urls_redirect()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var intro = await Routes.PageAsync(host, "intro", guides);
        var deep = await Routes.PageAsync(host, "deep", intro);
        var about = await Routes.PageAsync(host, "about", root);

        var moved = (await Routes.MoveAsync(host, guides, new JsonObject { ["parent"] = about })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(about, (string?)moved["entry"]!["sys"]!["parent"]);
        Assert.Equal("/about/guides", (string?)moved["entry"]!["sys"]!["url"]);

        Assert.Equal(guides, await Routes.EntryAtAsync(host, "/about/guides"));
        Assert.Equal(intro, await Routes.EntryAtAsync(host, "/about/guides/intro"));
        Assert.Equal(deep, await Routes.EntryAtAsync(host, "/about/guides/intro/deep"));
        Assert.Equal(("/about/guides/intro/deep", 301), await Routes.RedirectAsync(host, "/guides/intro/deep"));
        Assert.Equal(("/about/guides", 301), await Routes.RedirectAsync(host, "/guides"));

        // Breadcrumbs follow the new placement.
        var crumbs = (await Routes.ResolveAsync(host, "/about/guides/intro")).Json["breadcrumbs"]!.AsArray().Select(c => (string?)c!["sys"]!["url"]);
        Assert.Equal(["/", "/about", "/about/guides"], crumbs);

        // Moving back: the page holds its old path again, and the redirect from there is gone.
        (await Routes.MoveAsync(host, guides, new JsonObject { ["parent"] = root })).Expect(HttpStatusCode.OK);
        Assert.Equal(deep, await Routes.EntryAtAsync(host, "/guides/intro/deep"));
        Assert.Equal(("/guides/intro/deep", 301), await Routes.RedirectAsync(host, "/about/guides/intro/deep"));
    }

    [Fact]
    public async Task Reordering_changes_only_the_moved_pages_sort_key()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        var c = await Routes.PageAsync(host, "c", root);
        Assert.Equal([a, b, c], await Routes.ChildrenInOrderAsync(host, root));

        (await Routes.MoveAsync(host, c, new JsonObject { ["before"] = a })).Expect(HttpStatusCode.OK);
        Assert.Equal([c, a, b], await Routes.ChildrenInOrderAsync(host, root));
        (await Routes.MoveAsync(host, c, new JsonObject { ["after"] = a })).Expect(HttpStatusCode.OK);
        Assert.Equal([a, c, b], await Routes.ChildrenInOrderAsync(host, root));
        var keys = await Database.ScalarAsync(host, "SELECT count(DISTINCT sort_key) FROM aronia.placements WHERE parent_id = $1::uuid", root);
        Assert.Equal(3, keys);
        // A reorder changes no URL.
        Assert.Equal(c, await Routes.EntryAtAsync(host, "/c"));
    }

    [Fact]
    public async Task A_move_into_its_own_subtree_or_against_the_tree_rules_is_refused()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var parent = await Routes.PageAsync(host, "parent", root);
        var child = await Routes.PageAsync(host, "child", parent);

        (await Routes.MoveAsync(host, parent, new JsonObject { ["parent"] = child })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        (await Routes.MoveAsync(host, parent, new JsonObject { ["parent"] = parent })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");

        // A folder page takes only landing pages; a legal page goes under a landing page and is a leaf.
        var folder = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "folderPage", ["site"] = "main", ["parent"] = root, ["fields"] = new JsonObject { ["slug"] = "folder", ["heading"] = "Folder" },
        });
        var legal = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "legalPage", ["site"] = "main", ["parent"] = root, ["fields"] = new JsonObject { ["slug"] = "terms", ["heading"] = "Terms" },
        });
        (await Routes.MoveAsync(host, legal, new JsonObject { ["parent"] = folder })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        (await Routes.MoveAsync(host, legal, new JsonObject { ["root"] = true })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
        (await Routes.MoveAsync(host, child, new JsonObject { ["parent"] = legal })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");

        // A second root collides on the site's root path.
        (await Routes.MoveAsync(host, child, new JsonObject { ["root"] = true })).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
    }

    [Fact]
    public async Task A_move_whose_subtree_would_collide_is_refused_naming_the_entries()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        await Routes.PageAsync(host, "x", a);
        var bx = await Routes.PageAsync(host, "x", b);

        // Renaming b to a would put b/x on a/x.
        (await Routes.SlugAsync(host, b, "a")).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{b}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(a, (string?)refused["conflictingEntry"]);

        // Moving a page under a parent where a sibling holds its slug is refused too, with the descendants' paths checked.
        var c = await Routes.PageAsync(host, "c", root);
        await Routes.PageAsync(host, "x", c);
        var moved = (await Routes.MoveAsync(host, bx, new JsonObject { ["parent"] = c })).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Contains("/c/x", (string?)moved["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_subtrees_whose_children_share_a_slug_can_swap_in_one_changeset()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        var ax = await Routes.PageAsync(host, "x", a);
        var bx = await Routes.PageAsync(host, "x", b);

        var cs = await Cs.CreateAsync(host);
        (await Routes.SlugAsync(host, a, "b", cs)).Expect(HttpStatusCode.OK);
        (await Routes.SlugAsync(host, b, "a", cs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(a, await Routes.EntryAtAsync(host, "/b"));
        Assert.Equal(ax, await Routes.EntryAtAsync(host, "/b/x"));
        Assert.Equal(b, await Routes.EntryAtAsync(host, "/a"));
        Assert.Equal(bx, await Routes.EntryAtAsync(host, "/a/x"));
    }

    [Fact]
    public async Task Two_new_pages_with_one_path_in_one_changeset_are_refused()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var cs = await Cs.CreateAsync(host);
        var first = (await host.Authoring.PostJson("entries", Entries.LandingPage("same", site: "main", parent: root).With("changeset", cs))).Expect(HttpStatusCode.Created).Json;
        var second = (await host.Authoring.PostJson("entries", Entries.LandingPage("same", site: "main", parent: root).With("changeset", cs))).Expect(HttpStatusCode.Created).Json;

        var refused = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        var ids = new[] { (string?)first["entry"]!["id"], (string?)second["entry"]!["id"] };
        Assert.Contains((string?)refused["conflictingEntry"], ids);
        Assert.Contains((string?)refused["entry"], ids);
        Assert.Equal("/same", (string?)refused["path"]);
    }

    [Fact]
    public async Task A_move_in_a_changeset_happens_when_it_publishes_and_shows_in_its_draft_routes()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var intro = await Routes.PageAsync(host, "intro", guides);
        var about = await Routes.PageAsync(host, "about", root);
        var cs = await Cs.CreateAsync(host);

        var recorded = (await Routes.MoveAsync(host, guides, new JsonObject { ["parent"] = about, ["changeset"] = cs })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changeset", (string?)recorded["target"]!["kind"]);
        Assert.Equal(about, (string?)recorded["entry"]!["sys"]!["parent"]);
        // Published state hasn't moved.
        Assert.Equal(intro, await Routes.EntryAtAsync(host, "/guides/intro"));
        var changes = (await Cs.GetAsync(host, cs))["entries"]!.AsArray().SelectMany(e => e!["changes"]!.AsArray()).Select(c => (string?)c!["kind"]);
        Assert.Contains("move", changes);
        // The changeset's layer routes the page and its subtree at the new place.
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND entry_id = $2::uuid AND path = '/about/guides'", cs, guides));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND entry_id = $2::uuid AND path = '/about/guides/intro' AND derived_from = $3::uuid", cs, intro, guides));

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(intro, await Routes.EntryAtAsync(host, "/about/guides/intro"));
        Assert.Equal(("/about/guides/intro", 301), await Routes.RedirectAsync(host, "/guides/intro"));
    }

    [Fact]
    public async Task Moves_recorded_in_one_changeset_place_pages_among_the_siblings_its_earlier_moves_placed()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        var c = await Routes.PageAsync(host, "c", root);
        var d = await Routes.PageAsync(host, "d", root);
        var other = await Routes.PageAsync(host, "other", root);
        var e = await Routes.PageAsync(host, "e", other);
        var cs = await Cs.CreateAsync(host);

        // d goes first, then c after d: c must land between d and a, as the changeset leaves them, not after d's published place.
        (await Routes.MoveAsync(host, d, new JsonObject { ["before"] = a, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, c, new JsonObject { ["after"] = d, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        // A page the changeset moves in from elsewhere is a sibling too.
        (await Routes.MoveAsync(host, e, new JsonObject { ["parent"] = root, ["after"] = b, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, b, new JsonObject { ["after"] = e, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        Assert.Equal([a, b, c, d, other], await Routes.ChildrenInOrderAsync(host, root));

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([d, c, a, e, b, other], await Routes.ChildrenInOrderAsync(host, root));
    }

    [Fact]
    public async Task A_move_under_a_descendant_that_isnt_placed_is_refused_as_a_cycle()
    {
        // Found by RouteProperties' limited moves (seed 6jBgUhHRbrbe): the cycle check followed stored placements only, so
        // a parent the shared draft has under the page only by its drafted place (never published, or taken down) passed.
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var drafted = await Entries.CreateAsync(host, Entries.LandingPage("drafted", site: "main", parent: section));
        var deeper = await Entries.CreateAsync(host, Entries.LandingPage("deeper", site: "main", parent: drafted));
        var cs = await Cs.CreateAsync(host);

        // A published page recorded under its own unplaced descendant (moved there now, publishing refuses the parent first).
        (await Routes.MoveAsync(host, section, new JsonObject { ["parent"] = deeper, ["changeset"] = cs })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        (await Routes.MoveAsync(host, section, new JsonObject { ["parent"] = drafted })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "parentNotLive");
        // A page that isn't placed, under its own unplaced descendant: its drafted place would close a loop in the shared draft.
        (await Routes.MoveAsync(host, drafted, new JsonObject { ["parent"] = deeper })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        (await Routes.MoveAsync(host, drafted, new JsonObject { ["parent"] = deeper, ["changeset"] = cs })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        Assert.Equal(section, await Database.ScalarTextAsync(host, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1::uuid", drafted));
    }

    [Fact]
    public async Task A_cycle_made_by_two_moves_in_one_changeset_is_refused_at_the_second_move()
    {
        // #211: the second move's walk up from its new parent follows the changeset's first move.
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var b = await Routes.PageAsync(host, "b", root);
        var cs = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, a, new JsonObject { ["parent"] = b, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, b, new JsonObject { ["parent"] = a, ["changeset"] = cs })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "treeCycle");
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(a, await Routes.EntryAtAsync(host, "/b/a"));
    }

    [Fact]
    public async Task A_draft_slug_change_moves_the_subtree_in_its_layer_only()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var guides = await Routes.PageAsync(host, "guides", root);
        var intro = await Routes.PageAsync(host, "intro", guides);
        var draftOnly = await Entries.CreateAsync(host, Entries.LandingPage("draft", site: "main", parent: guides));

        (await Routes.SlugAsync(host, guides, "docs")).Expect(HttpStatusCode.OK);
        var shared = Guid.Empty.ToString();
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND entry_id = $2::uuid AND path = '/docs/intro'", shared, intro));
        // A page that was never published has a draft route too, under its parent's path in the layer.
        (await host.Authoring.PatchJson($"entries/{draftOnly}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Again" } })).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND entry_id = $2::uuid AND path = '/docs/draft'", shared, draftOnly));
        // Published routes don't move until the publish.
        Assert.Equal(intro, await Routes.EntryAtAsync(host, "/guides/intro"));
    }

    [Fact]
    public async Task An_unpublished_page_moves_its_drafted_parent()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var a = await Routes.PageAsync(host, "a", root);
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", site: "main", parent: root));
        var moved = (await Routes.MoveAsync(host, draft, new JsonObject { ["parent"] = a })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(a, (string?)moved["entry"]!["sys"]!["parent"]);
        await Routes.PublishAsync(host, draft);
        Assert.Equal(draft, await Routes.EntryAtAsync(host, "/a/draft"));
    }
}

/// <summary>Collections mounted under a page a singleton points to, and segments from referenced entries: anchored routes.</summary>
public sealed class AnchoredRouteTests
{
    [Fact]
    public async Task A_mounted_collection_is_routed_under_the_page_the_settings_point_to()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);

        // No settings yet: the story has no mount.
        var story = await Entries.CreateAsync(host, Routes.Story("hello"));
        (await host.Authoring.PostJson($"entries/{story}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "mountNotLive");

        await Routes.SettingsAsync(host, news);
        await Routes.PublishAsync(host, story);
        var resolved = (await Routes.ResolveAsync(host, "/news/2027/hello")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(story, (string?)resolved["entry"]!["id"]);
        Assert.Equal("/news/2027/hello", (string?)resolved["entry"]!["sys"]!["url"]);
        Assert.Equal(["/", "/news"], resolved["breadcrumbs"]!.AsArray().Select(c => (string?)c!["sys"]!["url"]));
        // Stored relative to the mount: one row for the mount, the story's row holds the rest.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'mount' AND path = '/news' AND locale = 'en'"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND entry_id = $1::uuid AND path = '2027/hello'", story));
    }

    [Fact]
    public async Task Renaming_the_mount_page_changes_one_row_and_adds_one_prefix_redirect()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var stories = new List<string>();
        foreach (var slug in new[] { "one", "two", "three" })
        {
            stories.Add(await Entries.CreateAndPublishAsync(host, Routes.Story(slug)));
        }
        var before = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND anchor_route_id IS NOT NULL AND created_at IS NOT NULL");

        (await Routes.SlugAsync(host, news, "blog")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);

        Assert.Equal(stories[1], await Routes.EntryAtAsync(host, "/blog/2027/two"));
        Assert.Equal("/blog/2027/two", (string?)(await Routes.ResolveAsync(host, "/blog/2027/two")).Json["entry"]!["sys"]!["url"]);
        Assert.Equal(("/blog/2027/two", 301), await Routes.RedirectAsync(host, "/news/2027/two"));
        Assert.Equal(("/blog", 301), await Routes.RedirectAsync(host, "/news"));
        // The stories' rows weren't rewritten; one prefix redirect covers them all.
        Assert.Equal(before, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'canonical' AND anchor_route_id IS NOT NULL"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'prefixRedirect' AND path = '/news'"));
        // Reference stubs show the new URL too.
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("links", site: "main", parent: root, extra: new JsonObject
        {
            ["body"] = JsonNode.Parse("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"Two","marks":[{"type":"link","attrs":{"kind":"internal","ref":"STORY"}}]}]}]}""".Replace("STORY", stories[1], StringComparison.Ordinal)),
        }));
        var linked = (await Routes.ResolveAsync(host, "/links")).Json;
        Assert.Contains("/blog/2027/two", linked.ToJsonString(), StringComparison.Ordinal);
        _ = page;
    }

    [Fact]
    public async Task Pointing_the_settings_at_another_page_moves_the_collection()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var about = await Routes.PageAsync(host, "about", root);
        var press = await Routes.PageAsync(host, "press", about);
        var settings = await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));

        (await host.Authoring.PatchJson($"entries/{settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = press } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, settings);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/about/press/2027/hello"));
        Assert.Equal(("/about/press/2027/hello", 301), await Routes.RedirectAsync(host, "/news/2027/hello"));

        // Moving the mount page's ancestor moves the mount too.
        (await Routes.SlugAsync(host, about, "company")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, about);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/company/press/2027/hello"));
    }

    [Fact]
    public async Task The_mount_page_cant_go_while_pages_are_mounted_under_it()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var settings = await Routes.SettingsAsync(host, news);
        await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));

        (await host.Authoring.PostJson($"entries/{news}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "mountInUse");
        (await host.Authoring.PostJson($"entries/{settings}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "mountInUse");
        (await host.Authoring.PatchJson($"entries/{settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = null } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{settings}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "mountInUse");
    }

    [Fact]
    public async Task Moving_a_mount_onto_a_path_a_tree_page_holds_is_refused()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var blog = await Routes.PageAsync(host, "blog", root);
        var year = await Routes.PageAsync(host, "2027", blog);
        var taken = await Routes.PageAsync(host, "hello", year);
        var settings = await Routes.SettingsAsync(host, news);
        await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));

        (await host.Authoring.PatchJson($"entries/{settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = blog } })).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{settings}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal(taken, (string?)refused["conflictingEntry"]);
    }

    [Fact]
    public async Task A_segment_from_a_referenced_entry_is_an_anchor_that_moves_with_its_slug()
    {
        await using var host = await Routes.StartAsync();
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" },
        });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes },
        });
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/bikes/roadster"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'anchor' AND path = '/products/bikes' AND anchor_entry_id = $1::uuid", bikes));

        (await host.Authoring.PatchJson($"entries/{bikes}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "cycles" } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, bikes);
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/cycles/roadster"));
        Assert.Equal(("/products/cycles/roadster", 301), await Routes.RedirectAsync(host, "/products/bikes/roadster"));

        // Another category moves the product to another anchor; the empty one goes away.
        var scooters = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Scooters", ["slug"] = "scooters" },
        });
        (await host.Authoring.PatchJson($"entries/{product}", new JsonObject { ["set"] = new JsonObject { ["category"] = scooters } })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, product);
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/scooters/roadster"));
        Assert.Equal(("/products/scooters/roadster", 301), await Routes.RedirectAsync(host, "/products/cycles/roadster"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'anchor' AND anchor_entry_id = $1::uuid", bikes));
    }
}
